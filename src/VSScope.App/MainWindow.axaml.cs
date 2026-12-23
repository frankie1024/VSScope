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

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m2ts", ".ts", ".mov", ".avi", ".webm", ".y4m", ".flv", ".wmv", ".mpg", ".mpeg"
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
    private string? _fePipeName;

    public MainWindow() : this(null) { }

    public MainWindow(CliRequest? initialRequest)
    {
        _initialRequest = initialRequest;
        _settings = AppSettingsStore.Load();
        _fePipeName = initialRequest?.FePipeName ?? Environment.GetEnvironmentVariable("VSSCOPE_FE_PIPE");
        InitializeComponent();
        _suppressUiEvents = false;
        ApplySettings(_settings, persist: false);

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
        ScriptEditor.TextArea.Caret.PositionChanged += (_, _) => UpdateCursorIndicator();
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
            _completionWindow?.Close();
            _previewWindow?.Close();
            _diagDebounceTimer.Stop();
            _diagScheduler.Dispose();
            _shm.Dispose();
            await _instanceBridge.DisposeAsync();
            await _worker.DisposeAsync();
        };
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
            win.ReloadRequested += async () => await EvaluateAndRenderAsync();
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
            win.SmartCropRequested += async (outputIdx, crop) =>
            {
                var res = SmartScriptEditor.ApplyCrop(_activeDoc.Content, outputIdx, crop);
                ApplySmartEditResult(res, res.UpdatedInPlace ? $"Updated crop on '{res.ResolvedVariableName}'." : $"Applied crop -> '{res.ResolvedVariableName}'.");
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
            win.FileDropRequested += async path => await OpenLocalPathAsync(path);
            win.ErrorReported += ReportError;
            win.CurrentFrameChanged += frame => _activeDoc.CurrentFrame = frame;
            win.ActiveOutputChanged += idx => _activeDoc.ActiveOutputIndex = idx;
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_previewWindow, win))
                {
                    _previewWindow = null;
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
        PreviewStateText.Text = _previewWindow is not null
            ? $"Preview: Open ({_outputs.Count} out)"
            : "Preview: Closed";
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
        RebuildPipelineNodes(force: false);
        _diagDebounceTimer.Stop();
        _diagDebounceTimer.Start();
    }

    private void UpdateCursorIndicator()
    {
        var loc = ScriptEditor.TextArea.Caret.Location;
        CursorPosText.Text = $"Ln {loc.Line}, Col {loc.Column}";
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
                closeBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    CloseDocument(doc);
                };
                header.Children.Add(closeBtn);
            }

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
            tabBtn.Click += (_, _) => SwitchDocument(doc);
            tabBtn.DoubleTapped += (_, _) =>
            {
                doc.IsPinned = !doc.IsPinned;
                RebuildTabStrip();
            };
            ToolTip.SetTip(tabBtn, doc.FilePath ?? "Double-click to pin/unpin tab");
            TabStripPanel.Children.Add(tabBtn);
        }
    }

    private void RebuildPipelineNodes(bool force)
    {
        var nodes = ScriptPipeline.ExtractNodes(_activeDoc.Content);
        if (!force && nodes.SequenceEqual(_renderedNodes)) return;
        _renderedNodes = nodes;
        PipelineNodesPanel.Children.Clear();
        PipelineStripBorder.IsVisible = nodes.Count > 0;

        foreach (var node in nodes)
        {
            var captured = node;
            var chip = new Button
            {
                Content = new TextBlock
                {
                    Text = $"{node.Name} (L{node.LineNumber})",
                    FontSize = 11.5,
                    FontFamily = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default
                }
            };
            chip.Classes.Add("chip");
            ToolTip.SetTip(chip, "Click: jump to line · Right-click: preview or compare with previous");
            chip.Click += (_, _) => JumpToEditorLine(captured.LineNumber);

            var ctx = new ContextMenu();
            var previewItem = new MenuItem { Header = $"Preview '{captured.Name}'" };
            previewItem.Click += async (_, _) => await EvaluateNodeAsync(captured);
            var compareItem = new MenuItem { Header = $"Compare '{captured.Name}' vs Previous (Wipe)" };
            compareItem.Click += async (_, _) => await CompareNodeWithPreviousAsync(captured);
            var jumpItem = new MenuItem { Header = $"Jump to Line {captured.LineNumber}" };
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

    private void CloseDocument(ScriptDocument doc)
    {
        if (_documents.Count <= 1 || doc.IsPinned) return;
        var idx = _documents.IndexOf(doc);
        if (idx < 0) return;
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
    }

    private void OpenOrCreateTab(string title, string content, string? filePath)
    {
        if (filePath is not null)
        {
            var existing = _documents.FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                SwitchDocument(existing);
                return;
            }
        }
        var doc = new ScriptDocument(title, content, filePath);
        _documents.Add(doc);
        SwitchDocument(doc);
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
            Title = "Open VapourSynth Script or Media",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("VapourSynth Scripts") { Patterns = ["*.vpy", "*.py"] },
                new FilePickerFileType("Video Files") { Patterns = ["*.mkv", "*.mp4", "*.m2ts", "*.ts", "*.mov", "*.avi", "*.webm", "*.y4m"] },
                FilePickerFileTypes.All
            ]
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) await OpenLocalPathAsync(path);
    }

    private async Task OpenLocalPathAsync(string path)
    {
        if (!File.Exists(path)) return;
        var ext = Path.GetExtension(path);
        if (MediaExtensions.Contains(ext))
        {
            var draft = ScriptPipeline.BuildDraftForMediaFile(path);
            OpenOrCreateTab($"{Path.GetFileNameWithoutExtension(path)}.vpy", draft, null);
            await EvaluateAndRenderAsync();
            return;
        }

        var text = await File.ReadAllTextAsync(path);
        OpenOrCreateTab(Path.GetFileName(path), text, path);
        await EvaluateAndRenderAsync();
    }

    private async void OnFileDropped(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is { } localPath)
            {
                await OpenLocalPathAsync(localPath);
                break;
            }
        }
    }

    private async void OnSaveClicked(object? sender, RoutedEventArgs e) => await SaveActiveDocumentAsync(forceSaveAs: false);
    private async void OnSaveAsClicked(object? sender, RoutedEventArgs e) => await SaveActiveDocumentAsync(forceSaveAs: true);

    private async Task SaveActiveDocumentAsync(bool forceSaveAs)
    {
        var targetPath = forceSaveAs ? null : _activeDoc.FilePath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save VapourSynth Script",
                SuggestedFileName = _activeDoc.DisplayTitle,
                DefaultExtension = "vpy",
                FileTypeChoices = [new FilePickerFileType("VapourSynth Script") { Patterns = ["*.vpy", "*.py"] }]
            });
            targetPath = picked?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(targetPath)) return;
        }

        await File.WriteAllTextAsync(targetPath, _activeDoc.Content);
        _activeDoc.MarkSaved(targetPath);
        LoadActiveDocumentIntoEditors();
        StatusText.Text = $"Saved {targetPath}";
        if (_settings.AutoReloadPreviewOnSave && _previewWindow is not null)
        {
            await EvaluateAndRenderAsync();
        }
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
            await SaveActiveDocumentAsync(forceSaveAs: shift);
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

    private async Task EvaluateNodeAsync(PipelineNode node)
    {
        var wrapped = ScriptPipeline.BuildNodePreviewScript(_activeDoc.Content, node);
        await EvaluateScriptContentAsync(wrapped, $"Node: {node.Name} @ L{node.LineNumber}");
    }

    private async Task CompareNodeWithPreviousAsync(PipelineNode node)
    {
        var cmp = SmartScriptEditor.BuildNodeCompareScript(_activeDoc.Content, node);
        if (cmp is null)
        {
            StatusText.Text = $"No earlier clip variable before '{node.Name}' to compare.";
            return;
        }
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

        var builtInMenu = new MenuItem { Header = "Built-in Filter Snippets" };
        foreach (var snippet in UserLibraryStore.BuiltInSnippets)
        {
            var captured = snippet;
            var item = new MenuItem { Header = captured.Name };
            item.Click += (_, _) => ApplySnippetToActiveScript(captured);
            builtInMenu.Items.Add(item);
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
            var tplMenu = new MenuItem { Header = "Script Templates" };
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
        var manageItem = new MenuItem { Header = "Manage Snippet & Template Library..." };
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
            ? "✓ Smart Sampling (Active)"
            : "Smart Sampling (SelectRangeEvery)";
        ToggleAbCompareMenuItem.Header = SmartScriptEditor.IsBeforeAfterCompareEnabled(text)
            ? "✓ Before / After Compare (Active)"
            : "Before / After Compare (Cursor)";
        ToggleFrameInfoMenuItem.Header = SmartScriptEditor.IsFrameInfoEnabled(text)
            ? "✓ FrameInfo Overlay (Active)"
            : "FrameInfo Overlay (Managed)";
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

    private Task EvaluateAndRenderAsync(bool enableCompareWipe = false) =>
        EvaluateScriptContentAsync(_activeDoc.Content, null, enableCompareWipe);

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
            preview.UpdateOutputs(
                eval.Outputs,
                _activeDoc.ActiveOutputIndex,
                _activeDoc.CurrentFrame,
                bannerLabel ?? _activeDoc.DisplayTitle,
                enableCompareWipe);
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
                    if (!File.Exists(req.Path) || !File.Exists(req.PathB))
                    {
                        StatusText.Text = "Compare file not found.";
                        break;
                    }
                    var draft = ScriptPipeline.BuildCompareDraft(req.Path, req.PathB);
                    var tabTitle = $"Compare {Path.GetFileNameWithoutExtension(req.Path)} vs {Path.GetFileNameWithoutExtension(req.PathB)}.vpy";
                    OpenOrCreateTab(tabTitle, draft, null);
                    await EvaluateAndRenderAsync(enableCompareWipe: true);
                    if (req.Frame is { } cmpFrame) _previewWindow?.SeekToFrame(cmpFrame);
                    break;

                case "goto" when req.Frame is { } gotoFrame:
                    _previewWindow?.SeekToFrame(gotoFrame);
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
