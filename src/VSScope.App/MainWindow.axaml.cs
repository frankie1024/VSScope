using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit.CodeCompletion;
using VSScope.App.Resources;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class MainWindow : Window
{
    private readonly record struct PluginFunctionItem(string Namespace, string Name, string Arguments)
    {
        public string Display => string.IsNullOrEmpty(Arguments)
            ? $"{Namespace}.{Name}()"
            : $"{Namespace}.{Name}({Arguments})";
        public override string ToString() => Display;
    }

    private sealed record StickyPreviewTarget(
        ScriptDocument Document,
        string VariableName,
        int LineNumber,
        int OccurrenceIndex,
        bool IsCompare);

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m2ts", ".ts", ".mov", ".avi", ".webm", ".y4m", ".flv", ".wmv", ".mpg", ".mpeg"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff"
    };

    private const string DefaultSampleScript = """
        import vapoursynth as vs
        from vsview import set_output

        core = vs.core
        base = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P10, length=240, color=[512, 480, 540])
        clip = base.std.SetFrameProps(_Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0, _PictType="I")
        set_output(clip, "1080p SDR BT.709")
        """;

    private readonly WorkerClient _worker = new();
    private readonly SharedFrameBuffer _shm = new();
    private readonly InstanceBridgeServer _instanceBridge = new();
    private readonly LatestWinsScheduler<(string Content, string Filename)> _diagScheduler;
    private readonly DispatcherTimer _diagDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly List<ScriptDocument> _documents = [];
    private readonly StringBuilder _logBuffer = new();
    private readonly List<PluginFunctionItem> _allPluginFunctions = [];
    private readonly CliRequest? _initialRequest;

    private ScriptDocument _activeDoc;
    private IReadOnlyList<OutputDescriptor> _outputs = [];
    private IReadOnlyList<PipelineNode> _renderedNodes = [];
    private IReadOnlyList<PluginDescriptor> _pluginCatalog = [];
    private IReadOnlyList<ScriptDiagnostic> _latestDiagnostics = [];
    private CompletionWindow? _completionWindow;
    private PreviewWindow? _previewWindow;

    private byte[]? _compositorLuid;
    private AppSettings _settings;
    private bool _workerExternalMemorySupported;
    private bool _suppressUiEvents = true;
    private bool _activeDocWasDirty;
    private int _untitledCounter = 1;
    private bool _isClosing;
    private bool _allowForceClose;
    private bool _checkingUnsavedClose;
    private string? _fePipeName;
    private ScriptDocument? _previewBoundDoc;
    private StickyPreviewTarget? _stickyPreviewTarget;

    public MainWindow() : this(null) { }

    public MainWindow(CliRequest? initialRequest)
    {
        _initialRequest = initialRequest;
        _settings = AppSettingsStore.Load();
        L.SetLanguage(_settings.Language);
        _fePipeName = initialRequest?.FePipeName ?? Environment.GetEnvironmentVariable("VSSCOPE_FE_PIPE");
        InitializeComponent();
        _suppressUiEvents = false;
        RestoreEditorGeometry(_settings);
        ApplySettings(_settings, persist: false);
        ApplyLocalization();
        L.LanguageChanged += OnLanguageChanged;

        _diagScheduler = new LatestWinsScheduler<(string Content, string Filename)>(
            ExecuteDiagnoseRequestAsync,
            _ => { });
        _diagDebounceTimer.Tick += (_, _) =>
        {
            _diagDebounceTimer.Stop();
            ScheduleDiagnostics();
        };

        ApplyEditorThemeHighlighting();
        ActualThemeVariantChanged += (_, _) => ApplyEditorThemeHighlighting();

        _activeDoc = new ScriptDocument("Untitled 1.vpy", DefaultSampleScript);
        _documents.Add(_activeDoc);
        LoadActiveDocumentIntoEditors();

        ScriptEditor.TextChanged += OnEditorTextChanged;
        ScriptEditor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            UpdateCursorIndicator();
            UpdateSignatureHelp(ScriptEditor);
        };
        SecondaryEditor.TextArea.Caret.PositionChanged += (_, _) => UpdateSignatureHelp(SecondaryEditor);
        ScriptEditor.TextArea.TextEntered += (_, ev) =>
        {
            if (ev.Text == ".") TriggerCompletion(ScriptEditor.TextArea);
        };
        SecondaryEditor.TextArea.TextEntered += (_, ev) =>
        {
            if (ev.Text == ".") TriggerCompletion(SecondaryEditor.TextArea);
        };

        _worker.StderrReceived += line => Dispatcher.UIThread.Post(() => AppendLog($"[worker] {line}"));

        AddHandler(DragDrop.DropEvent, OnFileDropped);
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        _instanceBridge.RequestReceived += req => Dispatcher.UIThread.Post(async () => await ApplyCliRequestAsync(req));
        Opened += async (_, _) =>
        {
            _instanceBridge.Start();
            await EnsureWorkerStartedAsync();
            if (_initialRequest is not null)
            {
                await ApplyCliRequestAsync(_initialRequest);
            }
        };
        Closed += async (_, _) =>
        {
            _isClosing = true;
            L.LanguageChanged -= OnLanguageChanged;
            SaveWindowGeometry();
            _completionWindow?.Close();
            _previewWindow?.Close();
            _diagDebounceTimer.Stop();
            _diagScheduler.Dispose();
            _shm.Dispose();
            await _instanceBridge.DisposeAsync();
            await _worker.DisposeAsync();
        };
    }

    private void OnLanguageChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyLocalization();
            RebuildTabStrip();
            RebuildPipelineNodes(force: true);
            UpdatePreviewStateText();
        });
    }

    private void RestoreEditorGeometry(AppSettings s)
    {
        if (s.EditorWidth is >= 760 and <= 3840 && s.EditorHeight is >= 500 and <= 2160)
        {
            Width = s.EditorWidth.Value;
            Height = s.EditorHeight.Value;
        }
        if (s.EditorX is >= -1920 and <= 7680 && s.EditorY is >= -1080 and <= 4320)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(s.EditorX.Value, s.EditorY.Value);
        }
    }

    private void SaveWindowGeometry()
    {
        if (WindowState != WindowState.Normal) return;
        try
        {
            _settings = AppSettingsStore.Normalize(_settings with
            {
                EditorWidth = Width,
                EditorHeight = Height,
                EditorX = Position.X,
                EditorY = Position.Y
            });
            AppSettingsStore.Save(_settings);
        }
        catch { }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowForceClose) return;
        var dirtyDocs = _documents.Where(static d => d.IsDirty).ToList();
        if (dirtyDocs.Count == 0) return;

        e.Cancel = true;
        if (_checkingUnsavedClose) return;
        _checkingUnsavedClose = true;
        try
        {
            foreach (var doc in dirtyDocs)
            {
                SwitchDocument(doc);
                var dlg = new ConfirmSaveDialog(doc.DisplayTitle);
                await dlg.ShowDialog(this);
                if (dlg.Choice == SavePromptChoice.Cancel)
                {
                    return;
                }
                if (dlg.Choice == SavePromptChoice.Save)
                {
                    if (!await SaveDocumentAsync(doc, forceSaveAs: false))
                    {
                        return;
                    }
                }
            }
            _allowForceClose = true;
            Close();
        }
        finally
        {
            _checkingUnsavedClose = false;
        }
    }

    private void ApplyLocalization()
    {
        OpenBtnLabel.Text = L.T("打开", "Open");
        ToolTip.SetTip(OpenSplitButton, L.T("打开 .vpy/.py 或视频文件 (Ctrl+O) / 最近文件", "Open .vpy/.py or video (Ctrl+O) / Recent files"));
        SaveBtnLabel.Text = L.T("保存", "Save");
        ToolTip.SetTip(SaveSplitButton, L.T("保存脚本 (Ctrl+S)", "Save script (Ctrl+S)"));
        SaveAsMenuItem.Header = L.T("另存为...", "Save As...");
        NewScriptMenuItem.Header = L.T("新建脚本", "New Script");
        RestartWorkerSaveMenuItem.Header = L.T("重启独立 Worker 进程", "Restart Isolated Worker");

        ToolTip.SetTip(UndoButton, L.T("撤销 (Ctrl+Z)", "Undo (Ctrl+Z)"));
        ToolTip.SetTip(RedoButton, L.T("重做 (Ctrl+Y)", "Redo (Ctrl+Y)"));

        InsertBtnLabel.Text = L.T("插入", "Insert");
        ToolTip.SetTip(InsertMenuButton, L.T("插入滤镜片段或脚本模板", "Insert filter snippet or script template"));
        ToolsBtnLabel.Text = L.T("工具", "Tools");
        ToolTip.SetTip(ToolsMenuButton, L.T("智能脚本工具、查找替换与压制预检", "Smart script tools, Find/Replace, and Preflight"));
        FindMenuItem.Header = L.T("查找...", "Find...");
        ReplaceMenuItem.Header = L.T("替换...", "Replace...");
        GoToLineMenuItem.Header = L.T("跳转到行...", "Go To Line...");
        PreflightMenuItem.Header = L.T("压制前预检与清理", "Encode Preflight Check");
        RestartWorkerToolsMenuItem.Header = L.T("重启独立 Worker 进程", "Restart Isolated Worker");

        ToolTip.SetTip(SplitEditorToggle, L.T("切换双栏分屏编辑 (Ctrl+\\)", "Toggle split editor (Ctrl+\\)"));
        ToolTip.SetTip(PluginsDrawerToggle, L.T("切换原生 VSAPI 插件浏览器", "Toggle native VSAPI plugin browser"));
        ToolTip.SetTip(SettingsIconButton, L.T("设置 (Ctrl+,)", "Settings (Ctrl+,)"));
        EncodeBtnLabel.Text = L.T("压制 (F9)", "Encode (F9)");
        ToolTip.SetTip(SendToFeButton, L.T("清理预览代码并发送到 FlowEncode (F9)", "Clean preview helpers and send script to FlowEncode (F9)"));
        WindowBtnLabel.Text = L.T("预览窗", "Window");
        ToolTip.SetTip(WindowPreviewButton, L.T("打开或聚焦独立预览窗口 (F6)", "Open or focus separate preview window (F6)"));
        PreviewBtnLabel.Text = L.T("预览", "Preview");
        ToolTip.SetTip(EvalPreviewButton, L.T("求值并在预览窗口热重载 (F5)", "Evaluate and hot-reload in preview window (F5)"));
        ToolTip.SetTip(NewTabButton, L.T("新建标签页 (Ctrl+N)", "New Tab (Ctrl+N)"));
        ToolTip.SetTip(DiagnosticsBadgeButton, L.T("点击跳转到第一条语法/插件诊断", "Click to jump to first syntax/plugin diagnostic"));

        NodesLabelText.Text = L.T("节点链", "Nodes");
        NodePreviewBtnLabel.Text = L.T("预览节点 (Shift+F5)", "Node (Shift+F5)");
        ToolTip.SetTip(PreviewNodeCursorBtn, L.T("预览光标所在行的滤镜变量 (Shift+F5)", "Preview filter variable at cursor line (Shift+F5)"));

        FindLbl.Text = L.T("查找", "Find");
        FindTextBox.Watermark = L.T("搜索文本...", "Search text...");
        ToolTip.SetTip(FindMatchCaseCheck, L.T("区分大小写", "Match case"));
        FindPrevBtn.Content = L.T("上一个", "Prev");
        FindNextBtn.Content = L.T("下一个", "Next");
        ReplaceLbl.Text = L.T("替换", "Replace");
        ReplaceTextBox.Watermark = L.T("替换为...", "Replace with...");
        ReplaceOneBtn.Content = L.T("替换", "Replace");
        ReplaceAllBtn.Content = L.T("全部替换", "Replace All");
        GoToLineLbl.Text = L.T("行号", "Line");
        GoToLineTextBox.Watermark = L.T("输入行号", "Line number");
        GoToLineBtn.Content = L.T("跳转", "Go");

        PluginSearchBox.Watermark = L.T("搜索插件或函数...", "Search plugin or function...");
        InsertPluginFuncBtn.Content = L.T("插入选中调用", "Insert Selected Call");
        LogExpander.Header = L.T("日志与诊断", "Log & Diagnostics");
        LogHintText.Text = L.T("双击含 'line N' 的行即可跳转到编辑器对应行", "Double-click a line with 'line N' to jump in editor");
        CopyLogBtn.Content = L.T("复制", "Copy");
        ClearLogBtn.Content = L.T("清空", "Clear");
    }

    private static string? LocateWorkerExecutable()
    {
        var exeName = OperatingSystem.IsWindows() ? "vsscope-worker.exe" : "vsscope-worker";
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, exeName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "target", "release", exeName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "target", "debug", exeName))
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private async Task EnsureWorkerStartedAsync()
    {
        try
        {
            if (_compositorLuid is null)
            {
                var visual = ElementComposition.GetElementVisual(this);
                var interop = visual is not null ? await visual.Compositor.TryGetCompositionGpuInterop() : null;
                _compositorLuid = interop?.DeviceLuid;
            }

            var path = LocateWorkerExecutable();
            if (path is null)
            {
                RuntimeBadge.Text = "Worker binary missing (run cargo build --release)";
                return;
            }

            var info = await _worker.StartAsync(
                path,
                preferredLuid: _compositorLuid,
                uiPid: (uint)Environment.ProcessId,
                cacheBudgetMb: _settings.CacheBudgetMb);

            _workerExternalMemorySupported = info.ExternalMemorySupported;
            var transport = info.ExternalMemorySupported ? "Zero-Copy GPU" : "SHM Fallback";
            RuntimeBadge.Text = $"{info.VsVersion} · {info.GpuName ?? "CPU"} · {transport}";
            StatusText.Text = "Worker ready — Press F5 to open preview window.";
            await LoadPluginCatalogAsync();
        }
        catch (Exception ex)
        {
            RuntimeBadge.Text = "Worker startup failed";
            ReportError("Worker startup failed", ex.Message);
        }
    }

    private PreviewWindow EnsurePreviewWindowOpen()
    {
        if (_previewWindow is null)
        {
            var win = new PreviewWindow(_worker, _shm, () => _workerExternalMemorySupported, _settings);
            win.ReloadRequested += async () => await ReloadActivePreviewAsync();
            win.SettingsRequested += async () => await OpenSettingsDialogAsync(win);
            win.FocusEditorRequested += () =>
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            };
            win.SnippetInsertRequested += snippet =>
            {
                var clipVar = ScriptPipeline.FindNodeAtOrBeforeLine(_activeDoc.Content, ScriptEditor.TextArea.Caret.Line)?.Name ?? "clip";
                var resolved = snippet.StartsWith("clip = ", StringComparison.Ordinal) && clipVar != "clip"
                    ? snippet.Replace("clip", clipVar, StringComparison.Ordinal)
                    : snippet;
                InsertSnippetIntoEditor(resolved);
            };
            win.SmartCropRequested += async (outputIdx, crop, isAbsolute, clipW, clipH) =>
            {
                var res = SmartScriptEditor.ApplyCrop(_activeDoc.Content, outputIdx, crop, isAbsolute, clipW, clipH);
                ApplySmartEditResult(res, res.UpdatedInPlace
                    ? L.T($"已就地更新 '{res.ResolvedVariableName}' 的裁切参数。", $"Updated crop on '{res.ResolvedVariableName}'.")
                    : L.T($"已应用裁切 -> '{res.ResolvedVariableName}'。", $"Applied crop -> '{res.ResolvedVariableName}'."));
                if (_previewWindow is not null) await EvaluateAndRenderAsync();
            };
            win.SmartRepairRequested += async (outputIdx, report) =>
            {
                var hasFb = _pluginCatalog.Any(p => string.Equals(p.Namespace, "fb", StringComparison.OrdinalIgnoreCase));
                var res = RepairScriptBuilder.ApplyRepair(_activeDoc.Content, outputIdx, report, useFillBorders: hasFb);
                ApplySmartEditResult(res, $"Applied dirty-edge repair -> '{res.ResolvedVariableName}'.");
                if (_previewWindow is not null) await EvaluateAndRenderAsync();
            };
            win.InsertFrameNumberRequested += frameNum =>
            {
                ScriptEditor.Document.Insert(ScriptEditor.CaretOffset, frameNum.ToString());
                StatusText.Text = $"Inserted frame number {frameNum}.";
            };
            win.SmartRangesRequested += async (outputIdx, ranges) =>
            {
                var res = SmartScriptEditor.ApplyReplaceRanges(_activeDoc.Content, outputIdx, ranges);
                ApplySmartEditResult(res, $"Applied replace_ranges ({ranges.Count} range(s)) -> '{res.ResolvedVariableName}'.");
                if (_previewWindow is not null) await EvaluateAndRenderAsync();
            };
            win.SmartAlignmentRequested += async (outputIdx, offsetB, shiftX, shiftY) =>
            {
                var res = SmartScriptEditor.ApplyAlignment(_activeDoc.Content, outputIdx, offsetB, shiftX, shiftY);
                ApplySmartEditResult(res, $"Applied alignment to output [{outputIdx}] -> '{res.ResolvedVariableName}'.");
                if (_previewWindow is not null) await EvaluateAndRenderAsync();
            };
            win.NamingOptionsChanged += opts =>
            {
                ApplySettings(_settings with
                {
                    ComparisonNameTemplate = opts.Template,
                    ComparisonNamePattern = opts.Pattern,
                    ComparisonNameParams = opts.Parameters
                }, persist: true);
            };
            win.FilesDropRequested += async paths => await OpenLocalPathsAsync(paths);
            win.ErrorReported += ReportError;
            win.CurrentFrameChanged += frame => _activeDoc.CurrentFrame = frame;
            win.ActiveOutputChanged += idx => _activeDoc.ActiveOutputIndex = idx;
            win.GeometryChanged += (w, h, x, y) =>
            {
                _settings = AppSettingsStore.Normalize(_settings with
                {
                    PreviewWidth = w,
                    PreviewHeight = h,
                    PreviewX = x,
                    PreviewY = y
                });
                try { AppSettingsStore.Save(_settings); } catch { }
            };
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_previewWindow, win))
                {
                    _previewWindow = null;
                    _previewBoundDoc = null;
                    _stickyPreviewTarget = null;
                    UpdatePreviewStateText();
                }
            };
            _previewWindow = win;
            win.Show();
            UpdatePreviewStateText();
        }
        else
        {
            if (_previewWindow.WindowState == WindowState.Minimized)
            {
                _previewWindow.WindowState = WindowState.Normal;
            }
            _previewWindow.Activate();
        }
        return _previewWindow;
    }

    private void UpdatePreviewStateText()
    {
        if (_previewWindow is null)
        {
            PreviewStateText.Text = L.T("预览：已关闭", "Preview: Closed");
            return;
        }
        if (_previewBoundDoc is not null && !ReferenceEquals(_previewBoundDoc, _activeDoc))
        {
            PreviewStateText.Text = L.T(
                $"预览：{_previewBoundDoc.DisplayTitle}（按 F5 同步当前标签）",
                $"Preview: {_previewBoundDoc.DisplayTitle} (F5 to sync)");
            return;
        }
        if (_stickyPreviewTarget is { } sticky && ReferenceEquals(sticky.Document, _activeDoc))
        {
            PreviewStateText.Text = sticky.IsCompare
                ? L.T($"预览：节点对比 {sticky.VariableName}（F5 恢复完整）", $"Preview: Compare {sticky.VariableName} (F5 full)")
                : L.T($"预览：节点 {sticky.VariableName}（F5 恢复完整）", $"Preview: Node {sticky.VariableName} (F5 full)");
            return;
        }
        PreviewStateText.Text = L.T($"预览：已打开 ({_outputs.Count} 路输出)", $"Preview: Open ({_outputs.Count} out)");
    }

    private void UpdateUndoRedoState()
    {
        UndoButton.IsEnabled = ScriptEditor.CanUndo;
        RedoButton.IsEnabled = ScriptEditor.CanRedo;
    }

    private void LoadActiveDocumentIntoEditors()
    {
        _suppressUiEvents = true;
        try
        {
            ScriptEditor.Text = _activeDoc.Content;
            SecondaryEditor.Document = ScriptEditor.Document;
            DocumentPathText.Text = _activeDoc.FilePath ?? _activeDoc.Title;
            _activeDocWasDirty = _activeDoc.IsDirty;
            Title = _activeDocWasDirty ? $"*{_activeDoc.DisplayTitle} — VSScope" : $"{_activeDoc.DisplayTitle} — VSScope";
        }
        finally
        {
            _suppressUiEvents = false;
        }
        RebuildTabStrip();
        RebuildPipelineNodes(force: true);
        UpdateCursorIndicator();
        UpdateUndoRedoState();
        UpdatePreviewStateText();
        ScheduleDiagnostics();
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        _activeDoc.Content = ScriptEditor.Text ?? string.Empty;
        var dirty = _activeDoc.IsDirty;
        if (dirty != _activeDocWasDirty)
        {
            _activeDocWasDirty = dirty;
            Title = dirty ? $"*{_activeDoc.DisplayTitle} — VSScope" : $"{_activeDoc.DisplayTitle} — VSScope";
            RebuildTabStrip();
        }
        UpdateUndoRedoState();
        UpdateSignatureHelp(SecondaryEditor.IsKeyboardFocusWithin ? SecondaryEditor : ScriptEditor);
        RebuildPipelineNodes(force: false);
        _diagDebounceTimer.Stop();
        _diagDebounceTimer.Start();
    }

    private void UpdateCursorIndicator()
    {
        var loc = ScriptEditor.TextArea.Caret.Location;
        CursorPosText.Text = $"Ln {loc.Line}, Col {loc.Column}";
    }

    private void UpdateSignatureHelp(AvaloniaEdit.TextEditor editor)
    {
        if (_pluginCatalog.Count == 0)
        {
            SignatureHelpBorder.IsVisible = false;
            return;
        }
        var sig = CompletionHelper.QuerySignatureHelp(editor.Text ?? string.Empty, editor.CaretOffset, _pluginCatalog);
        if (sig is null)
        {
            SignatureHelpBorder.IsVisible = false;
            return;
        }

        var prefix = $"{sig.FullName}(";
        var active = string.Empty;
        var suffix = ")";
        if (sig.Parameters.Count > 0)
        {
            var idx = Math.Clamp(sig.ActiveParameterIndex, 0, sig.Parameters.Count - 1);
            if (idx > 0)
            {
                prefix += string.Join(", ", sig.Parameters.Take(idx)) + ", ";
            }
            active = sig.Parameters[idx];
            if (idx + 1 < sig.Parameters.Count)
            {
                suffix = ", " + string.Join(", ", sig.Parameters.Skip(idx + 1)) + ")";
            }
        }
        if (!string.IsNullOrWhiteSpace(sig.ReturnType))
        {
            suffix += $"  →  {sig.ReturnType}";
        }

        SignaturePrefixText.Text = prefix;
        SignatureActiveParamText.Text = active;
        SignatureSuffixText.Text = suffix;
        SignatureHelpBorder.IsVisible = true;
    }

    private void RebuildTabStrip()
    {
        TabStripPanel.Children.Clear();
        foreach (var doc in _documents)
        {
            var isSelected = ReferenceEquals(doc, _activeDoc);
            var header = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
            if (doc.IsPinned)
            {
                header.Children.Add(new TextBlock { Text = "📌", FontSize = 11, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            }
            if (doc.IsDirty)
            {
                header.Children.Add(new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = this.FindResource("AppWarningBrush") as IBrush ?? Brushes.Orange,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                });
            }
            header.Children.Add(new TextBlock
            {
                Text = doc.DisplayTitle,
                FontSize = 12,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });

            if (_documents.Count > 1 && !doc.IsPinned)
            {
                var closeBtn = new Button
                {
                    Content = "×",
                    Padding = new Thickness(4, 0),
                    FontSize = 11,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0)
                };
                closeBtn.Click += async (_, ev) =>
                {
                    ev.Handled = true;
                    await CloseDocumentAsync(doc);
                };
                header.Children.Add(closeBtn);
            }

            var capturedDoc = doc;
            var tabBtn = new Button
            {
                Content = header,
                Padding = new Thickness(10, 4),
                CornerRadius = new CornerRadius(5),
                BorderThickness = isSelected ? new Thickness(1) : new Thickness(0),
                BorderBrush = isSelected
                    ? this.FindResource("CardBorderBrush") as IBrush
                    : Brushes.Transparent,
                Background = isSelected
                    ? this.FindResource("CardAltBrush") as IBrush
                    : Brushes.Transparent
            };
            tabBtn.Click += (_, _) => SwitchDocument(capturedDoc);
            tabBtn.DoubleTapped += (_, _) =>
            {
                capturedDoc.IsPinned = !capturedDoc.IsPinned;
                RebuildTabStrip();
            };

            var tabMenu = new ContextMenu();
            var pinItem = new MenuItem { Header = capturedDoc.IsPinned ? L.T("取消置顶", "Unpin Tab") : L.T("置顶标签页", "Pin Tab") };
            pinItem.Click += (_, _) => { capturedDoc.IsPinned = !capturedDoc.IsPinned; RebuildTabStrip(); };
            var closeItem = new MenuItem { Header = L.T("关闭标签页 (Ctrl+W)", "Close Tab (Ctrl+W)"), IsEnabled = _documents.Count > 1 && !capturedDoc.IsPinned };
            closeItem.Click += async (_, _) => await CloseDocumentAsync(capturedDoc);
            var closeOthersItem = new MenuItem { Header = L.T("关闭其他未置顶标签", "Close Other Tabs"), IsEnabled = _documents.Count > 1 };
            closeOthersItem.Click += async (_, _) => await CloseOtherDocumentsAsync(capturedDoc);
            tabMenu.Items.Add(pinItem);
            tabMenu.Items.Add(closeItem);
            tabMenu.Items.Add(closeOthersItem);
            if (!string.IsNullOrWhiteSpace(capturedDoc.FilePath))
            {
                tabMenu.Items.Add(new Separator());
                var copyPathItem = new MenuItem { Header = L.T("复制完整路径", "Copy File Path") };
                copyPathItem.Click += async (_, _) =>
                {
                    if (Clipboard is not null) await Clipboard.SetTextAsync(capturedDoc.FilePath);
                };
                var revealItem = new MenuItem { Header = L.T("打开所在文件夹", "Open Containing Folder") };
                revealItem.Click += (_, _) => RevealInFolder(capturedDoc.FilePath);
                tabMenu.Items.Add(copyPathItem);
                tabMenu.Items.Add(revealItem);
            }
            tabBtn.ContextMenu = tabMenu;
            ToolTip.SetTip(tabBtn, capturedDoc.FilePath ?? L.T("双击可置顶/取消置顶标签页", "Double-click to pin/unpin tab"));
            TabStripPanel.Children.Add(tabBtn);
        }
    }

    private static void RevealInFolder(string filePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{filePath}\"");
            }
            else if (Path.GetDirectoryName(filePath) is { } dir)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void RebuildPipelineNodes(bool force)
    {
        var nodes = ScriptPipeline.ExtractNodes(_activeDoc.Content);
        if (!force && nodes.SequenceEqual(_renderedNodes)) return;
        _renderedNodes = nodes;
        PipelineNodesPanel.Children.Clear();
        PipelineStripBorder.IsVisible = nodes.Count > 0;

        var subtleBrush = this.FindResource("SubtleTextBrush") as IBrush ?? Brushes.Gray;
        var accentBrush = this.FindResource("AppAccentBrush") as IBrush ?? Brushes.DodgerBlue;
        var monoFont = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;

        for (var i = 0; i < nodes.Count; i++)
        {
            if (i > 0)
            {
                PipelineNodesPanel.Children.Add(new TextBlock
                {
                    Text = "›",
                    FontSize = 12,
                    Foreground = subtleBrush,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(1, 0)
                });
            }

            var captured = nodes[i];
            var nodeIndex = i;
            var labelBlock = new TextBlock
            {
                Text = captured.Name,
                FontSize = 11.5,
                FontFamily = monoFont,
                FontWeight = captured.IsOutputTarget ? FontWeight.SemiBold : FontWeight.Normal
            };
            if (captured.IsOutputTarget) labelBlock.Foreground = accentBrush;

            var chip = new Button { Content = labelBlock };
            chip.Classes.Add("chip");
            ToolTip.SetTip(chip, L.T(
                $"第 {captured.LineNumber} 行 · {captured.Summary}\n左键：跳转行 · 右键：预览或与上一节点对比",
                $"Line {captured.LineNumber} · {captured.Summary}\nClick: jump to line · Right-click: preview or compare with previous"));
            chip.Click += (_, _) => JumpToEditorLine(captured.LineNumber);

            var ctx = new ContextMenu();
            var previewItem = new MenuItem { Header = L.T($"预览节点 '{captured.Name}'", $"Preview '{captured.Name}'") };
            previewItem.Click += async (_, _) => await EvaluateNodeAsync(captured);
            var compareItem = new MenuItem
            {
                Header = L.T($"与上一节点卷帘对比 '{captured.Name}'", $"Compare '{captured.Name}' vs Previous (Wipe)"),
                IsEnabled = nodeIndex > 0
            };
            compareItem.Click += async (_, _) => await CompareNodeWithPreviousAsync(captured);
            var jumpItem = new MenuItem { Header = L.T($"跳转到第 {captured.LineNumber} 行", $"Jump to Line {captured.LineNumber}") };
            jumpItem.Click += (_, _) => JumpToEditorLine(captured.LineNumber);
            ctx.Items.Add(previewItem);
            ctx.Items.Add(compareItem);
            ctx.Items.Add(new Separator());
            ctx.Items.Add(jumpItem);
            chip.ContextMenu = ctx;

            PipelineNodesPanel.Children.Add(chip);
        }
    }

    private void SwitchDocument(ScriptDocument doc)
    {
        if (ReferenceEquals(doc, _activeDoc)) return;
        _completionWindow?.Close();
        _activeDoc = doc;
        LoadActiveDocumentIntoEditors();
    }

    private async Task<bool> CloseDocumentAsync(ScriptDocument doc)
    {
        if (_documents.Count <= 1 || doc.IsPinned) return false;
        if (doc.IsDirty)
        {
            SwitchDocument(doc);
            var dlg = new ConfirmSaveDialog(doc.DisplayTitle);
            await dlg.ShowDialog(this);
            if (dlg.Choice == SavePromptChoice.Cancel) return false;
            if (dlg.Choice == SavePromptChoice.Save && !await SaveDocumentAsync(doc, forceSaveAs: false)) return false;
        }

        var idx = _documents.IndexOf(doc);
        if (idx < 0) return false;
        if (ReferenceEquals(_stickyPreviewTarget?.Document, doc)) _stickyPreviewTarget = null;
        if (ReferenceEquals(_previewBoundDoc, doc)) _previewBoundDoc = null;
        _documents.RemoveAt(idx);
        if (ReferenceEquals(_activeDoc, doc))
        {
            _activeDoc = _documents[Math.Clamp(idx - 1, 0, _documents.Count - 1)];
            LoadActiveDocumentIntoEditors();
        }
        else
        {
            RebuildTabStrip();
        }
        return true;
    }

    private async Task CloseOtherDocumentsAsync(ScriptDocument keep)
    {
        foreach (var doc in _documents.Where(d => !ReferenceEquals(d, keep) && !d.IsPinned).ToList())
        {
            if (!await CloseDocumentAsync(doc)) break;
        }
    }

    private void PersistRecentFile(string path)
    {
        _settings = AppSettingsStore.AddRecentFile(_settings, path);
        try { AppSettingsStore.Save(_settings); } catch { }
    }

    private void OnOpenMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout flyout) return;
        flyout.Items.Clear();

        var openFileItem = new MenuItem { Header = L.T("打开文件... (Ctrl+O)", "Open File... (Ctrl+O)") };
        openFileItem.Click += OnOpenClicked;
        flyout.Items.Add(openFileItem);

        var recents = (_settings.RecentFiles ?? []).Where(File.Exists).ToList();
        if (recents.Count > 0)
        {
            flyout.Items.Add(new Separator());
            foreach (var path in recents)
            {
                var captured = path;
                var item = new MenuItem { Header = Path.GetFileName(captured) };
                ToolTip.SetTip(item, captured);
                item.Click += async (_, _) => await OpenLocalPathAsync(captured);
                flyout.Items.Add(item);
            }
            flyout.Items.Add(new Separator());
            var clearItem = new MenuItem { Header = L.T("清空最近文件", "Clear Recent Files") };
            clearItem.Click += (_, _) =>
            {
                _settings = _settings with { RecentFiles = [] };
                try { AppSettingsStore.Save(_settings); } catch { }
            };
            flyout.Items.Add(clearItem);
        }
    }

    private bool OpenOrCreateTab(string title, string content, string? filePath)
    {
        if (filePath is not null)
        {
            var existing = _documents.FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                SwitchDocument(existing);
                return false;
            }
        }
        var doc = new ScriptDocument(title, content, filePath);
        _documents.Add(doc);
        SwitchDocument(doc);
        return true;
    }

    private void OnNewTabClicked(object? sender, RoutedEventArgs e)
    {
        _untitledCounter++;
        OpenOrCreateTab($"Untitled {_untitledCounter}.vpy", DefaultSampleScript, null);
    }

    private async void OnOpenClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("打开 VapourSynth 脚本、视频或图片", "Open VapourSynth Script, Video, or Image"),
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("VapourSynth Scripts") { Patterns = ["*.vpy", "*.py"] },
                new FilePickerFileType("Video Files") { Patterns = ["*.mkv", "*.mp4", "*.m2ts", "*.ts", "*.mov", "*.avi", "*.webm", "*.y4m"] },
                new FilePickerFileType("Image Files") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.tif", "*.tiff"] },
                FilePickerFileTypes.All
            ]
        });

        var paths = files.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
        if (paths.Count > 0) await OpenLocalPathsAsync(paths);
    }

    private async Task OpenLocalPathsAsync(IReadOnlyList<string> paths)
    {
        var existing = paths.Where(File.Exists).ToList();
        if (existing.Count == 0) return;

        // Dropping or selecting 2+ media/image files builds a multi-source A/B compare script automatically.
        var mediaOrImages = existing.Where(p =>
        {
            var ext = Path.GetExtension(p);
            return MediaExtensions.Contains(ext) || ImageExtensions.Contains(ext);
        }).ToList();

        if (mediaOrImages.Count >= 2)
        {
            foreach (var p in mediaOrImages) PersistRecentFile(p);
            var draft = ScriptPipeline.BuildMultiSourceDraft(mediaOrImages);
            OpenOrCreateTab($"Compare ({mediaOrImages.Count} sources).vpy", draft, null);
            await EvaluateAndRenderAsync(enableCompareWipe: true);
            return;
        }

        await OpenLocalPathAsync(existing[0]);
    }

    private async Task OpenLocalPathAsync(string path)
    {
        if (!File.Exists(path)) return;
        PersistRecentFile(path);
        var ext = Path.GetExtension(path);
        if (MediaExtensions.Contains(ext) || ImageExtensions.Contains(ext))
        {
            var draft = ImageExtensions.Contains(ext)
                ? ScriptPipeline.BuildMultiSourceDraft([path])
                : ScriptPipeline.BuildDraftForMediaFile(path);
            OpenOrCreateTab($"{Path.GetFileNameWithoutExtension(path)}.vpy", draft, null);
            await EvaluateAndRenderAsync();
            return;
        }

        var text = await File.ReadAllTextAsync(path);
        var created = OpenOrCreateTab(Path.GetFileName(path), text, path);
        if (created && ScriptSessionStore.Load(path) is { } savedSession)
        {
            _activeDoc.CurrentFrame = savedSession.LastFrame;
            _activeDoc.ActiveOutputIndex = savedSession.ActiveOutputIndex;
        }
        await EvaluateAndRenderAsync();
    }

    private async void OnFileDropped(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        var paths = files.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
        if (paths.Count > 0) await OpenLocalPathsAsync(paths);
    }

    private async void OnSaveClicked(object? sender, RoutedEventArgs e) => await SaveDocumentAsync(_activeDoc, forceSaveAs: false);
    private async void OnSaveAsClicked(object? sender, RoutedEventArgs e) => await SaveDocumentAsync(_activeDoc, forceSaveAs: true);

    private async Task<bool> SaveDocumentAsync(ScriptDocument doc, bool forceSaveAs)
    {
        var targetPath = forceSaveAs ? null : doc.FilePath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("保存 VapourSynth 脚本", "Save VapourSynth Script"),
                SuggestedFileName = doc.DisplayTitle,
                DefaultExtension = "vpy",
                FileTypeChoices = [new FilePickerFileType("VapourSynth Script") { Patterns = ["*.vpy", "*.py"] }]
            });
            targetPath = picked?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(targetPath)) return false;
        }

        await File.WriteAllTextAsync(targetPath, doc.Content);
        doc.MarkSaved(targetPath);
        PersistRecentFile(targetPath);
        if (ReferenceEquals(doc, _activeDoc))
        {
            // Preserve caret, scroll position, and Undo stack when saving the active document.
            DocumentPathText.Text = _activeDoc.FilePath ?? _activeDoc.Title;
            _activeDocWasDirty = false;
            Title = $"{_activeDoc.DisplayTitle} — VSScope";
            RebuildTabStrip();
            UpdatePreviewStateText();
            UpdateUndoRedoState();
        }
        else
        {
            RebuildTabStrip();
        }
        StatusText.Text = L.T($"已保存 {targetPath}", $"Saved {targetPath}");
        if (_settings.AutoReloadPreviewOnSave && _previewWindow is not null && ReferenceEquals(doc, _activeDoc))
        {
            await ReloadActivePreviewAsync();
        }
        return true;
    }

    private void OnSplitEditorToggled(object? sender, RoutedEventArgs e)
    {
        var split = SplitEditorToggle.IsChecked == true;
        EditorSplitGrid.ColumnDefinitions[1].Width = split ? new GridLength(4) : new GridLength(0);
        EditorSplitGrid.ColumnDefinitions[2].Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        EditorInnerSplitter.IsVisible = split;
        SecondaryEditor.IsVisible = split;
        if (split) SecondaryEditor.Document = ScriptEditor.Document;
    }

    private void OnUndoClicked(object? sender, RoutedEventArgs e) => ScriptEditor.Undo();
    private void OnRedoClicked(object? sender, RoutedEventArgs e) => ScriptEditor.Redo();

    private void OnPluginsDrawerToggled(object? sender, RoutedEventArgs e)
    {
        var show = PluginsDrawerToggle.IsChecked == true;
        PluginsDrawerBorder.IsVisible = show;
        EditorWorkspaceGrid.ColumnDefinitions[1].Width = show ? new GridLength(300) : new GridLength(0);
    }

    private async void OnSettingsClicked(object? sender, RoutedEventArgs e) => await OpenSettingsDialogAsync(this);

    private async Task OpenSettingsDialogAsync(Window owner)
    {
        var dlg = new SettingsWindow(_settings);
        await dlg.ShowDialog(owner);
        if (dlg.SavedSettings is { } updated)
        {
            ApplySettings(updated, persist: true);
            StatusText.Text = "Settings saved.";
        }
    }

    private void ApplySettings(AppSettings s, bool persist)
    {
        _settings = AppSettingsStore.Normalize(s);
        if (persist)
        {
            try { AppSettingsStore.Save(_settings); } catch { }
        }
        L.SetLanguage(_settings.Language);

        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = _settings.Theme switch
            {
                "dark" => ThemeVariant.Dark,
                "light" => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
        }
        ScriptEditor.FontSize = _settings.EditorFontSize;
        SecondaryEditor.FontSize = _settings.EditorFontSize;
        ScriptEditor.ShowLineNumbers = _settings.ShowLineNumbers;
        SecondaryEditor.ShowLineNumbers = _settings.ShowLineNumbers;
        DiagnosticsBadgeButton.IsVisible = _settings.AutoDiagnostics;
        SendToFeButton.IsVisible = _settings.ShowSendToFe || !string.IsNullOrWhiteSpace(_fePipeName);
        ApplyEditorThemeHighlighting();
        _previewWindow?.ApplySettings(_settings);
        if (_settings.AutoDiagnostics) ScheduleDiagnostics();
    }

    private void ApplyEditorThemeHighlighting()
    {
        var def = PythonHighlighting.GetDefinition(ActualThemeVariant == ThemeVariant.Dark);
        ScriptEditor.SyntaxHighlighting = def;
        SecondaryEditor.SyntaxHighlighting = def;
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (e.Key == Key.F5 && shift)
        {
            e.Handled = true;
            await PreviewNodeAtCursorAsync();
            return;
        }
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await EvaluateAndRenderAsync();
            return;
        }
        if (e.Key == Key.F6)
        {
            e.Handled = true;
            await OpenOrFocusPreviewWindowAsync();
            return;
        }
        if (e.Key == Key.F9)
        {
            e.Handled = true;
            await SendOrExportCleanScriptAsync();
            return;
        }
        if (ctrl && e.Key == Key.S)
        {
            e.Handled = true;
            await SaveDocumentAsync(_activeDoc, forceSaveAs: shift);
            return;
        }
        if (ctrl && e.Key == Key.W)
        {
            e.Handled = true;
            await CloseDocumentAsync(_activeDoc);
            return;
        }
        if (ctrl && e.Key == Key.Tab && _documents.Count > 1)
        {
            e.Handled = true;
            var curIdx = _documents.IndexOf(_activeDoc);
            var nextIdx = shift
                ? (curIdx - 1 + _documents.Count) % _documents.Count
                : (curIdx + 1) % _documents.Count;
            SwitchDocument(_documents[nextIdx]);
            return;
        }
        if (ctrl && e.Key == Key.O)
        {
            e.Handled = true;
            OnOpenClicked(null, new RoutedEventArgs());
            return;
        }
        if (ctrl && e.Key == Key.N)
        {
            e.Handled = true;
            OnNewTabClicked(null, new RoutedEventArgs());
            return;
        }
        if (ctrl && e.Key == Key.Space && (ScriptEditor.TextArea.IsFocused || SecondaryEditor.TextArea.IsFocused))
        {
            e.Handled = true;
            TriggerCompletion(SecondaryEditor.TextArea.IsFocused ? SecondaryEditor.TextArea : ScriptEditor.TextArea);
            return;
        }
        if (ctrl && e.Key == Key.OemComma)
        {
            e.Handled = true;
            await OpenSettingsDialogAsync(this);
            return;
        }
        if (ctrl && e.Key == Key.OemBackslash)
        {
            e.Handled = true;
            SplitEditorToggle.IsChecked = !(SplitEditorToggle.IsChecked == true);
            OnSplitEditorToggled(null, new RoutedEventArgs());
            return;
        }
        if (ctrl && e.Key == Key.F)
        {
            e.Handled = true;
            ShowFindBar(showReplace: false);
            return;
        }
        if (ctrl && e.Key == Key.H)
        {
            e.Handled = true;
            ShowFindBar(showReplace: true);
            return;
        }
        if (ctrl && e.Key == Key.G)
        {
            e.Handled = true;
            ShowGoToLineBar();
            return;
        }
        if (e.Key == Key.Escape && FindBarBorder.IsVisible)
        {
            e.Handled = true;
            HideFindBar();
        }
    }

    private async void OnOpenPreviewWindowClicked(object? sender, RoutedEventArgs e) => await OpenOrFocusPreviewWindowAsync();

    private async Task OpenOrFocusPreviewWindowAsync()
    {
        if (_outputs.Count == 0)
        {
            await EvaluateAndRenderAsync();
            return;
        }
        var win = EnsurePreviewWindowOpen();
        win.UpdateOutputs(_outputs, _activeDoc.ActiveOutputIndex, _activeDoc.CurrentFrame, _activeDoc.DisplayTitle);
    }

    private async void OnEvalClicked(object? sender, RoutedEventArgs e) => await EvaluateAndRenderAsync();
    private async void OnPreviewNodeAtCursorClicked(object? sender, RoutedEventArgs e) => await PreviewNodeAtCursorAsync();

    private async Task PreviewNodeAtCursorAsync()
    {
        var line = ScriptEditor.TextArea.Caret.Line;
        var node = ScriptPipeline.FindNodeAtOrBeforeLine(_activeDoc.Content, line);
        if (node is null)
        {
            StatusText.Text = $"No clip assignment found at or before line {line}.";
            return;
        }
        await EvaluateNodeAsync(node);
    }

    private static int CountVariableOccurrencesBefore(string script, PipelineNode node)
    {
        var nodes = ScriptPipeline.ExtractNodes(script);
        return nodes.Count(n => string.Equals(n.Name, node.Name, StringComparison.Ordinal) && n.LineNumber < node.LineNumber);
    }

    private static PipelineNode? ResolveStickyNode(string script, StickyPreviewTarget sticky)
    {
        var nodes = ScriptPipeline.ExtractNodes(script);
        if (nodes.Count == 0) return null;

        var sameVar = nodes.Where(n => string.Equals(n.Name, sticky.VariableName, StringComparison.Ordinal)).ToList();
        if (sticky.OccurrenceIndex >= 0 && sticky.OccurrenceIndex < sameVar.Count)
        {
            var candidate = sameVar[sticky.OccurrenceIndex];
            if (!sticky.IsCompare || nodes.Count <= 1 || candidate != nodes[0])
            {
                return candidate;
            }
        }

        var pool = sticky.IsCompare ? nodes.Skip(1) : nodes;
        return pool.FirstOrDefault(n => string.Equals(n.Name, sticky.VariableName, StringComparison.Ordinal) && n.LineNumber == sticky.LineNumber)
            ?? pool.Where(n => string.Equals(n.Name, sticky.VariableName, StringComparison.Ordinal))
                .OrderBy(n => Math.Abs(n.LineNumber - sticky.LineNumber))
                .FirstOrDefault()
            ?? ScriptPipeline.FindNodeAtOrBeforeLine(script, sticky.LineNumber);
    }

    private async Task ReloadActivePreviewAsync()
    {
        if (_stickyPreviewTarget is { } sticky && ReferenceEquals(sticky.Document, _activeDoc))
        {
            var resolved = ResolveStickyNode(_activeDoc.Content, sticky);
            if (resolved is not null)
            {
                if (sticky.IsCompare)
                {
                    var cmp = SmartScriptEditor.BuildNodeCompareScript(_activeDoc.Content, resolved);
                    if (cmp is not null)
                    {
                        _stickyPreviewTarget = sticky with { LineNumber = resolved.LineNumber };
                        await EvaluateScriptContentAsync(cmp.Script, $"Compare: {cmp.BeforeVariable} → {cmp.AfterVariable}", enableCompareWipe: true);
                        return;
                    }
                }
                else
                {
                    _stickyPreviewTarget = sticky with { LineNumber = resolved.LineNumber };
                    var wrapped = ScriptPipeline.BuildNodePreviewScript(_activeDoc.Content, resolved);
                    await EvaluateScriptContentAsync(wrapped, $"Node: {resolved.Name} @ L{resolved.LineNumber}");
                    return;
                }
            }
            _stickyPreviewTarget = null;
        }
        await EvaluateAndRenderAsync();
    }

    private async Task EvaluateNodeAsync(PipelineNode node)
    {
        var occ = CountVariableOccurrencesBefore(_activeDoc.Content, node);
        _stickyPreviewTarget = new StickyPreviewTarget(_activeDoc, node.Name, node.LineNumber, occ, IsCompare: false);
        var wrapped = ScriptPipeline.BuildNodePreviewScript(_activeDoc.Content, node);
        await EvaluateScriptContentAsync(wrapped, $"Node: {node.Name} @ L{node.LineNumber}");
    }

    private async Task CompareNodeWithPreviousAsync(PipelineNode node)
    {
        var cmp = SmartScriptEditor.BuildNodeCompareScript(_activeDoc.Content, node);
        if (cmp is null)
        {
            StatusText.Text = L.T($"节点 '{node.Name}' 之前没有可对比的上游变量。", $"No earlier clip variable before '{node.Name}' to compare.");
            return;
        }
        var occ = CountVariableOccurrencesBefore(_activeDoc.Content, node);
        _stickyPreviewTarget = new StickyPreviewTarget(_activeDoc, node.Name, node.LineNumber, occ, IsCompare: true);
        await EvaluateScriptContentAsync(cmp.Script, $"Compare: {cmp.BeforeVariable} → {cmp.AfterVariable}", enableCompareWipe: true);
    }

    private void JumpToEditorLine(int lineNumber, int column = 1)
    {
        var clamped = Math.Clamp(lineNumber, 1, Math.Max(1, ScriptEditor.Document.LineCount));
        ScriptEditor.TextArea.Caret.Line = clamped;
        ScriptEditor.TextArea.Caret.Column = Math.Max(1, column);
        ScriptEditor.ScrollToLine(clamped);
        ScriptEditor.Focus();
    }

    private void ApplySmartEditResult(SmartScriptEditResult result, string statusMessage)
    {
        if (!string.Equals(ScriptEditor.Document.Text, result.UpdatedScript, StringComparison.Ordinal))
        {
            ScriptEditor.Document.Replace(0, ScriptEditor.Document.TextLength, result.UpdatedScript);
        }
        JumpToEditorLine(result.TargetLineNumber);
        StatusText.Text = statusMessage;
    }

    private void OnInsertMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout flyout) return;
        flyout.Items.Clear();
        var lib = UserLibraryStore.Load();

        var builtInMenu = new MenuItem { Header = L.T("内置滤镜片段", "Built-in Filter Snippets") };
        foreach (var group in UserLibraryStore.BuiltInSnippets.GroupBy(static s => s.Category ?? "General"))
        {
            var catHeader = group.Key switch
            {
                "Source" => L.T("源滤镜 (Source)", "Source Loaders"),
                "Geometry" => L.T("裁切 / 缩放 / 位深", "Crop / Resize / Bit-Depth"),
                "Denoise & Deband" => L.T("降噪与去色带 (JET)", "Denoise & Deband"),
                "AA / IVTC / Mask" => L.T("反锯齿 / 反交错 / 蒙版", "AA / Deinterlace / IVTC / Mask"),
                "Color & Utility" => L.T("色彩标记与常用工具", "Color Props & Utilities"),
                _ => group.Key
            };
            var catMenu = new MenuItem { Header = catHeader };
            foreach (var snippet in group)
            {
                var captured = snippet;
                var item = new MenuItem { Header = captured.Name };
                item.Click += (_, _) => ApplySnippetToActiveScript(captured);
                catMenu.Items.Add(item);
            }
            builtInMenu.Items.Add(catMenu);
        }
        flyout.Items.Add(builtInMenu);

        if (lib.Snippets.Count > 0)
        {
            flyout.Items.Add(new Separator());
            foreach (var snippet in lib.Snippets.Take(12))
            {
                var captured = snippet;
                var item = new MenuItem { Header = captured.IsPinned ? $"★ {captured.Name}" : captured.Name };
                item.Click += (_, _) => ApplySnippetToActiveScript(captured);
                flyout.Items.Add(item);
            }
        }

        if (lib.ScriptTemplates.Count > 0)
        {
            var tplMenu = new MenuItem { Header = L.T("脚本模板", "Script Templates") };
            foreach (var tpl in lib.ScriptTemplates)
            {
                var captured = tpl;
                var item = new MenuItem { Header = captured.IsPinned ? $"★ {captured.Name}" : captured.Name };
                item.Click += (_, _) => OpenOrCreateTab($"{captured.Name}.vpy", captured.Content, null);
                tplMenu.Items.Add(item);
            }
            flyout.Items.Add(new Separator());
            flyout.Items.Add(tplMenu);
        }

        flyout.Items.Add(new Separator());
        var manageItem = new MenuItem { Header = L.T("管理片段与模板库...", "Manage Snippet & Template Library...") };
        manageItem.Click += async (_, _) => await OpenUserLibraryDialogAsync();
        flyout.Items.Add(manageItem);
    }

    private void ApplySnippetToActiveScript(UserSnippet snippet)
    {
        var res = UserLibraryStore.ApplySnippet(_activeDoc.Content, snippet);
        ApplySmartEditResult(res, $"Inserted snippet '{snippet.Name}' -> '{res.ResolvedVariableName}'.");
    }

    private async Task OpenUserLibraryDialogAsync()
    {
        var dlg = new UserLibraryWindow(_activeDoc.Content);
        await dlg.ShowDialog(this);
        if (dlg.SnippetToInsert is { } snippet)
        {
            ApplySnippetToActiveScript(snippet);
        }
        else if (dlg.TemplateToOpen is { } tpl)
        {
            OpenOrCreateTab($"{tpl.Name}.vpy", tpl.Content, null);
            StatusText.Text = $"Opened template '{tpl.Name}'.";
        }
    }

    private void OnToolsMenuOpening(object? sender, EventArgs e)
    {
        var text = _activeDoc.Content;
        ToggleSmartSamplingMenuItem.Header = SmartScriptEditor.IsSmartSamplingEnabled(text)
            ? L.T("✓ 智能抽帧采样 (已开启)", "✓ Smart Sampling (Active)")
            : L.T("智能抽帧采样 (SelectRangeEvery)", "Smart Sampling (SelectRangeEvery)");
        ToggleAbCompareMenuItem.Header = SmartScriptEditor.IsBeforeAfterCompareEnabled(text)
            ? L.T("✓ 滤镜前后对比 (已开启)", "✓ Before / After Compare (Active)")
            : L.T("滤镜前后对比 (光标所在行)", "Before / After Compare (Cursor)");
        ToggleFrameInfoMenuItem.Header = SmartScriptEditor.IsFrameInfoEnabled(text)
            ? L.T("✓ FrameInfo 信息叠加 (已开启)", "✓ FrameInfo Overlay (Active)")
            : L.T("FrameInfo 信息叠加 (受管开关)", "FrameInfo Overlay (Managed)");
    }

    private async void OnToggleSmartSamplingClicked(object? sender, RoutedEventArgs e)
    {
        var res = SmartScriptEditor.ToggleSmartSampling(_activeDoc.Content);
        var enabled = SmartScriptEditor.IsSmartSamplingEnabled(res.UpdatedScript);
        ApplySmartEditResult(res, enabled ? "Enabled Smart Sampling (SelectRangeEvery)." : "Disabled Smart Sampling.");
        if (_previewWindow is not null) await EvaluateAndRenderAsync();
    }

    private async void OnToggleAbCompareClicked(object? sender, RoutedEventArgs e)
    {
        var res = SmartScriptEditor.ToggleBeforeAfterCompare(_activeDoc.Content, ScriptEditor.TextArea.Caret.Line);
        var enabled = SmartScriptEditor.IsBeforeAfterCompareEnabled(res.UpdatedScript);
        ApplySmartEditResult(res, enabled ? $"Enabled Before/After Compare ({res.ResolvedVariableName})." : "Restored original script outputs.");
        if (_previewWindow is not null) await EvaluateAndRenderAsync(enableCompareWipe: enabled);
    }

    private async void OnToggleFrameInfoClicked(object? sender, RoutedEventArgs e)
    {
        var res = SmartScriptEditor.ToggleFrameInfo(_activeDoc.Content);
        var enabled = SmartScriptEditor.IsFrameInfoEnabled(res.UpdatedScript);
        ApplySmartEditResult(res, enabled ? "Enabled managed FrameInfo overlay." : "Disabled managed FrameInfo overlay.");
        if (_previewWindow is not null) await EvaluateAndRenderAsync();
    }

    private void OnShowFindClicked(object? sender, RoutedEventArgs e) => ShowFindBar(showReplace: false);
    private void OnShowReplaceClicked(object? sender, RoutedEventArgs e) => ShowFindBar(showReplace: true);
    private void OnShowGoToLineClicked(object? sender, RoutedEventArgs e) => ShowGoToLineBar();
    private void OnCloseFindBarClicked(object? sender, RoutedEventArgs e) => HideFindBar();

    private void ShowFindBar(bool showReplace)
    {
        FindBarBorder.IsVisible = true;
        FindRowGrid.IsVisible = true;
        ReplaceRowGrid.IsVisible = showReplace;
        GoToLineRowGrid.IsVisible = false;
        if (!string.IsNullOrEmpty(ScriptEditor.SelectedText) && !ScriptEditor.SelectedText.Contains('\n'))
        {
            FindTextBox.Text = ScriptEditor.SelectedText;
        }
        FindTextBox.Focus();
        FindTextBox.SelectAll();
    }

    private void ShowGoToLineBar()
    {
        FindBarBorder.IsVisible = true;
        FindRowGrid.IsVisible = false;
        ReplaceRowGrid.IsVisible = false;
        GoToLineRowGrid.IsVisible = true;
        GoToLineTextBox.Text = ScriptEditor.TextArea.Caret.Line.ToString();
        GoToLineTextBox.Focus();
        GoToLineTextBox.SelectAll();
    }

    private void HideFindBar()
    {
        FindBarBorder.IsVisible = false;
        FindStatusText.Text = string.Empty;
        ScriptEditor.Focus();
    }

    private void OnFindTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            FindNext(backwards: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideFindBar();
        }
    }

    private void OnReplaceTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ReplaceCurrentOrNext();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideFindBar();
        }
    }

    private void OnGoToLineKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ConfirmGoToLine();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideFindBar();
        }
    }

    private void OnFindPrevClicked(object? sender, RoutedEventArgs e) => FindNext(backwards: true);
    private void OnFindNextClicked(object? sender, RoutedEventArgs e) => FindNext(backwards: false);
    private void OnReplaceOneClicked(object? sender, RoutedEventArgs e) => ReplaceCurrentOrNext();
    private void OnGoToLineConfirmClicked(object? sender, RoutedEventArgs e) => ConfirmGoToLine();

    private void ConfirmGoToLine()
    {
        if (int.TryParse(GoToLineTextBox.Text?.Trim(), out var line) && line >= 1)
        {
            HideFindBar();
            JumpToEditorLine(line);
        }
    }

    private bool FindNext(bool backwards)
    {
        var query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query))
        {
            FindStatusText.Text = string.Empty;
            return false;
        }

        var text = ScriptEditor.Document.Text;
        var cmp = FindMatchCaseCheck.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var idx = -1;
        if (backwards)
        {
            var start = Math.Max(0, ScriptEditor.SelectionStart - 1);
            if (start > 0 && text.Length > 0) idx = text.LastIndexOf(query, Math.Min(start, text.Length - 1), cmp);
            if (idx < 0 && text.Length > 0) idx = text.LastIndexOf(query, text.Length - 1, cmp);
        }
        else
        {
            var start = Math.Min(text.Length, ScriptEditor.SelectionStart + ScriptEditor.SelectionLength);
            idx = text.IndexOf(query, start, cmp);
            if (idx < 0) idx = text.IndexOf(query, 0, cmp);
        }

        if (idx < 0)
        {
            FindStatusText.Text = "No matches";
            return false;
        }

        ScriptEditor.Select(idx, query.Length);
        var loc = ScriptEditor.Document.GetLocation(idx);
        ScriptEditor.ScrollToLine(loc.Line);
        FindStatusText.Text = $"Ln {loc.Line}";
        return true;
    }

    private void ReplaceCurrentOrNext()
    {
        var query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query)) return;
        var replacement = ReplaceTextBox.Text ?? string.Empty;
        var cmp = FindMatchCaseCheck.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        if (string.Equals(ScriptEditor.SelectedText, query, cmp))
        {
            var start = ScriptEditor.SelectionStart;
            ScriptEditor.Document.Replace(start, ScriptEditor.SelectionLength, replacement);
            ScriptEditor.Select(start, replacement.Length);
        }
        FindNext(backwards: false);
    }

    private void OnReplaceAllClicked(object? sender, RoutedEventArgs e)
    {
        var query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query)) return;
        var replacement = ReplaceTextBox.Text ?? string.Empty;
        var cmp = FindMatchCaseCheck.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var text = ScriptEditor.Document.Text;
        var count = 0;
        var sb = new StringBuilder(text.Length);
        var pos = 0;
        while (pos < text.Length)
        {
            var found = text.IndexOf(query, pos, cmp);
            if (found < 0)
            {
                sb.Append(text, pos, text.Length - pos);
                break;
            }
            sb.Append(text, pos, found - pos);
            sb.Append(replacement);
            pos = found + query.Length;
            count++;
        }

        if (count > 0)
        {
            ScriptEditor.Document.Replace(0, ScriptEditor.Document.TextLength, sb.ToString());
            FindStatusText.Text = $"Replaced {count}";
        }
        else
        {
            FindStatusText.Text = "No matches";
        }
    }

    private Task EvaluateAndRenderAsync(bool enableCompareWipe = false)
    {
        _stickyPreviewTarget = null;
        var autoWipe = enableCompareWipe || SmartScriptEditor.IsBeforeAfterCompareEnabled(_activeDoc.Content);
        return EvaluateScriptContentAsync(_activeDoc.Content, null, autoWipe);
    }

    private async Task EvaluateScriptContentAsync(string scriptContent, string? bannerLabel, bool enableCompareWipe = false)
    {
        try
        {
            if (!_worker.IsRunning) await EnsureWorkerStartedAsync();

            var scriptPath = _activeDoc.FilePath ?? _activeDoc.Title;
            var workDir = _activeDoc.FilePath is not null ? Path.GetDirectoryName(_activeDoc.FilePath) : null;
            var eval = await _worker.EvalScriptAsync(scriptContent, scriptPath, workDir);
            _outputs = eval.Outputs;
            if (eval.Outputs.Count == 0)
            {
                StatusText.Text = "Script evaluated with 0 video outputs.";
                UpdatePreviewStateText();
                return;
            }

            var preview = EnsurePreviewWindowOpen();
            _previewBoundDoc = _activeDoc;
            preview.UpdateOutputs(
                eval.Outputs,
                _activeDoc.ActiveOutputIndex,
                _activeDoc.CurrentFrame,
                bannerLabel ?? _activeDoc.DisplayTitle,
                enableCompareWipe,
                sessionScriptPath: _activeDoc.FilePath,
                preserveSessionBinding: _stickyPreviewTarget is not null);
            UpdatePreviewStateText();

            var label = bannerLabel ?? $"[{eval.Outputs[0].Index}] {eval.Outputs[0].Name}";
            StatusText.Text = $"Evaluated {eval.Outputs.Count} output(s) in {eval.EvalMs:F2} ms · {label}";
        }
        catch (Exception ex)
        {
            ReportError("Script error (editor preserved)", ex.Message);
        }
    }

    private void InsertSnippetIntoEditor(string snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return;
        var doc = ScriptEditor.Document;
        var offset = ScriptEditor.CaretOffset;
        var prefix = offset > 0 && doc.GetCharAt(offset - 1) != '\n' ? Environment.NewLine : string.Empty;
        doc.Insert(offset, prefix + snippet + Environment.NewLine);
        StatusText.Text = $"Inserted: {snippet.Split('\n')[0]}";
    }

    private async Task LoadPluginCatalogAsync()
    {
        if (!_worker.IsRunning || _isClosing) return;
        try
        {
            var res = await _worker.IntrospectPluginsAsync();
            if (_isClosing) return;
            _pluginCatalog = res.Plugins;
            _allPluginFunctions.Clear();
            foreach (var p in res.Plugins)
            {
                foreach (var f in p.Functions)
                {
                    _allPluginFunctions.Add(new PluginFunctionItem(p.Namespace, f.Name, f.Arguments));
                }
            }
            PluginSummaryText.Text = $"{res.PluginCount} plugins · {_allPluginFunctions.Count} funcs ({res.ElapsedMs:F2} ms)";
            RefreshPluginFilter();
            ScheduleDiagnostics();
        }
        catch (Exception ex)
        {
            PluginSummaryText.Text = $"Introspection failed: {ex.Message}";
        }
    }

    private void OnPluginSearchChanged(object? sender, TextChangedEventArgs e) => RefreshPluginFilter();

    private void RefreshPluginFilter()
    {
        var query = PluginSearchBox.Text?.Trim();
        PluginFunctionsList.ItemsSource = string.IsNullOrEmpty(query)
            ? _allPluginFunctions.Take(250).ToArray()
            : _allPluginFunctions.Where(item => item.Display.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(250).ToArray();
    }

    private void OnPluginFunctionDoubleTapped(object? sender, TappedEventArgs e) => InsertSelectedPluginFunction();
    private void OnInsertPluginFunctionClicked(object? sender, RoutedEventArgs e) => InsertSelectedPluginFunction();

    private void InsertSelectedPluginFunction()
    {
        if (PluginFunctionsList.SelectedItem is not PluginFunctionItem item) return;
        var clipVar = ScriptPipeline.FindNodeAtOrBeforeLine(_activeDoc.Content, ScriptEditor.TextArea.Caret.Line)?.Name ?? "clip";
        var takesClip = item.Arguments.Contains(":vnode", StringComparison.OrdinalIgnoreCase)
            || item.Arguments.StartsWith("clip:", StringComparison.OrdinalIgnoreCase);
        var call = takesClip
            ? $"{clipVar} = core.{item.Namespace}.{item.Name}({clipVar})"
            : $"clip = core.{item.Namespace}.{item.Name}()";
        InsertSnippetIntoEditor(call);
    }

    private void TriggerCompletion(AvaloniaEdit.Editing.TextArea textArea)
    {
        if (_pluginCatalog.Count == 0) return;
        var query = CompletionHelper.Query(textArea.Document.Text, textArea.Caret.Offset, _pluginCatalog);
        if (query.Items.Count == 0) return;

        _completionWindow?.Close();
        var window = new CompletionWindow(textArea) { StartOffset = query.ReplaceStartOffset };
        foreach (var item in query.Items)
        {
            window.CompletionList.CompletionData.Add(new VsCompletionData(item, query.ReplaceStartOffset));
        }
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_completionWindow, window)) _completionWindow = null;
        };
        _completionWindow = window;
        window.Show();
    }

    private void ScheduleDiagnostics()
    {
        if (!_settings.AutoDiagnostics || !_worker.IsRunning || _isClosing) return;
        _diagScheduler.Schedule((_activeDoc.Content, _activeDoc.FilePath ?? _activeDoc.Title));
    }

    private async Task ExecuteDiagnoseRequestAsync((string Content, string Filename) req, CancellationToken ct)
    {
        if (!_worker.IsRunning) return;
        var res = await _worker.DiagnoseScriptAsync(req.Content, req.Filename, ct).ConfigureAwait(false);
        if (_isClosing) return;

        Dispatcher.UIThread.Post(() =>
        {
            _latestDiagnostics = res.Diagnostics;
            var errs = res.Diagnostics.Count(d => d.Severity == "error");
            var warns = res.Diagnostics.Count(d => d.Severity == "warning");
            if (errs > 0)
            {
                DiagnosticsBadgeButton.Content = $"✕ {errs} err ({res.ElapsedMs:F1} ms)";
                DiagnosticsBadgeButton.Foreground = this.FindResource("AppErrorBrush") as IBrush ?? Brushes.Red;
                ToolTip.SetTip(DiagnosticsBadgeButton, $"L{res.Diagnostics[0].Line}: {res.Diagnostics[0].Message}");
            }
            else if (warns > 0)
            {
                DiagnosticsBadgeButton.Content = $"⚠ {warns} warn ({res.ElapsedMs:F1} ms)";
                DiagnosticsBadgeButton.Foreground = this.FindResource("AppWarningBrush") as IBrush ?? Brushes.Orange;
                ToolTip.SetTip(DiagnosticsBadgeButton, $"L{res.Diagnostics[0].Line}: {res.Diagnostics[0].Message}");
            }
            else
            {
                DiagnosticsBadgeButton.Content = $"✓ OK ({res.ElapsedMs:F1} ms)";
                DiagnosticsBadgeButton.Foreground = this.FindResource("SubtleTextBrush") as IBrush ?? Brushes.Gray;
                ToolTip.SetTip(DiagnosticsBadgeButton, "No syntax or VapourSynth plugin warnings");
            }
        });
    }

    private void OnDiagnosticsBadgeClicked(object? sender, RoutedEventArgs e)
    {
        if (_latestDiagnostics.Count == 0)
        {
            StatusText.Text = "No syntax or VapourSynth plugin diagnostics.";
            return;
        }
        foreach (var d in _latestDiagnostics)
        {
            AppendLog($"[{d.Severity.ToUpperInvariant()}] line {d.Line}, col {d.Column}: {d.Message}");
        }
        LogExpander.IsExpanded = true;

        var first = _latestDiagnostics[0];
        var line = Math.Clamp((int)first.Line, 1, ScriptEditor.Document.LineCount);
        ScriptEditor.TextArea.Caret.Line = line;
        ScriptEditor.TextArea.Caret.Column = Math.Max(1, (int)first.Column);
        ScriptEditor.ScrollToLine(line);
        ScriptEditor.Focus();
    }

    private async void OnSendToFeClicked(object? sender, RoutedEventArgs e) => await SendOrExportCleanScriptAsync();

    private async Task SendOrExportCleanScriptAsync()
    {
        var report = SmartScriptEditor.AnalyzeEncodePreflight(_activeDoc.Content);
        var cleaned = SmartScriptEditor.AutoFixForEncode(_activeDoc.Content);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            StatusText.Text = "Script is empty.";
            return;
        }
        if (report.HasAnyIssue)
        {
            AppendLog($"[Preflight] {report.FormatSummary()}");
            if (report.HasAdvisoryWarnings) LogExpander.IsExpanded = true;
        }

        var pipe = !string.IsNullOrWhiteSpace(_fePipeName) ? _fePipeName : _settings.FePipeName;
        var msg = new FeBridgeMessage("encode_script", _activeDoc.FilePath, cleaned, "ready");
        var (sent, reply) = await FeBridgeClient.TrySendAsync(msg, pipe);
        if (sent)
        {
            StatusText.Text = string.IsNullOrWhiteSpace(reply)
                ? $"Sent preflight-cleaned script to FlowEncode ({pipe})."
                : $"FlowEncode: {reply}";
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(cleaned);
            StatusText.Text = report.HasAnyIssue
                ? $"Preflight cleaned ({report.FormatSummary()}) — copied encode script to clipboard."
                : "Preflight OK — copied clean encode script to clipboard.";
        }
        else
        {
            StatusText.Text = $"Preflight: {report.FormatSummary()}";
        }
    }

    private async Task ApplyCliRequestAsync(CliRequest req)
    {
        if (_isClosing) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(req.FePipeName))
            {
                _fePipeName = req.FePipeName;
                SendToFeButton.IsVisible = true;
            }

            if (req.Theme is "dark" or "light" or "system")
            {
                ApplySettings(_settings with { Theme = req.Theme }, persist: false);
            }

            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            switch (req.Action)
            {
                case "open" or "preview" when !string.IsNullOrWhiteSpace(req.Path) && File.Exists(req.Path):
                    await OpenLocalPathAsync(req.Path);
                    if (req.Frame is { } openFrame) _previewWindow?.SeekToFrame(openFrame);
                    break;

                case "compare" when !string.IsNullOrWhiteSpace(req.Path) && !string.IsNullOrWhiteSpace(req.PathB):
                    var cmpList = req.Paths is { Count: >= 2 } ? req.Paths : [req.Path, req.PathB];
                    if (cmpList.Any(p => !File.Exists(p)))
                    {
                        StatusText.Text = L.T("对比文件不存在。", "Compare file not found.");
                        break;
                    }
                    var draft = ScriptPipeline.BuildMultiSourceDraft(cmpList);
                    var tabTitle = cmpList.Count == 2
                        ? $"Compare {Path.GetFileNameWithoutExtension(cmpList[0])} vs {Path.GetFileNameWithoutExtension(cmpList[1])}.vpy"
                        : $"Compare ({cmpList.Count} sources).vpy";
                    OpenOrCreateTab(tabTitle, draft, null);
                    await EvaluateAndRenderAsync(enableCompareWipe: true);
                    if (req.Frame is { } cmpFrame) _previewWindow?.SeekToFrame(cmpFrame);
                    break;

                case "goto" when req.Frame is { } gotoFrame:
                    _previewWindow?.SeekToFrame(gotoFrame);
                    break;

                case "focus" when req.Frame is { } focusFrame:
                    _previewWindow?.SeekToFrame(focusFrame);
                    break;
            }
        }
        catch (Exception ex)
        {
            ReportError("Bridge command failed", ex.Message);
        }
    }

    private async void OnRestartWorkerClicked(object? sender, RoutedEventArgs e)
    {
        _outputs = [];
        _previewWindow?.ResetForWorkerRestart();
        StatusText.Text = "Restarting isolated vsscope-worker...";
        await EnsureWorkerStartedAsync();
    }

    private void ReportError(string prefix, string message)
    {
        StatusText.Text = $"{prefix}: {message.Split('\n', 2)[0]}";
        AppendLog($"[{DateTime.Now:HH:mm:ss}] {prefix}: {message}");
        LogExpander.IsExpanded = true;
    }

    private void AppendLog(string line)
    {
        if (_logBuffer.Length > 32768)
        {
            _logBuffer.Remove(0, _logBuffer.Length - 16384);
        }
        _logBuffer.AppendLine(line);
        LogTextBox.Text = _logBuffer.ToString();
    }

    private async void OnCopyLogClicked(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not null && !string.IsNullOrEmpty(LogTextBox.Text))
        {
            await Clipboard.SetTextAsync(LogTextBox.Text);
        }
    }

    private void OnClearLogClicked(object? sender, RoutedEventArgs e)
    {
        _logBuffer.Clear();
        LogTextBox.Text = string.Empty;
    }

    private void OnLogDoubleTapped(object? sender, TappedEventArgs e)
    {
        var text = LogTextBox.Text;
        if (string.IsNullOrEmpty(text)) return;

        var caret = Math.Clamp(LogTextBox.CaretIndex, 0, text.Length);
        var lineStart = caret > 0 ? text.LastIndexOf('\n', caret - 1) + 1 : 0;
        var lineEnd = text.IndexOf('\n', caret);
        if (lineEnd < 0) lineEnd = text.Length;
        var clickedLine = text[lineStart..lineEnd];

        if ((ScriptPipeline.TryParseErrorLine(clickedLine, out var line)
                || ScriptPipeline.TryParseErrorLine(text, out line))
            && line >= 1
            && line <= ScriptEditor.Document.LineCount)
        {
            ScriptEditor.TextArea.Caret.Line = line;
            ScriptEditor.TextArea.Caret.Column = 1;
            ScriptEditor.ScrollToLine(line);
            ScriptEditor.Focus();
        }
    }
}
