using System.Text;
using System.Text.RegularExpressions;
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
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Windowing;
using VSScope.App.Resources;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class MainWindow : AppWindow
{

    private sealed record StickyPreviewTarget(
        ScriptDocument Document,
        string VariableName,
        int LineNumber,
        int OccurrenceIndex,
        bool IsCompare,
        string? CompareWithVariable = null,
        int CompareWithLineNumber = 0,
        int CompareWithOccurrenceIndex = -1);

    private static readonly IReadOnlySet<string> MediaExtensions = MediaFormatCatalog.AllVideoAndIndexExtensions;

    private static readonly IReadOnlySet<string> ImageExtensions = MediaFormatCatalog.ImageExtensions;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly WorkerClient _worker = new();
    private readonly SharedFrameBuffer _shm = new();
    private readonly InstanceBridgeServer _instanceBridge = new();
    private readonly LatestWinsScheduler<(ScriptDocument Doc, string Content, string Filename)> _diagScheduler;
    private readonly DispatcherTimer _diagDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly DispatcherTimer _pipelineDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _logFlushTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly DispatcherTimer _sessionSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _evalSlowHintTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly List<IDisposable> _tabStripSubscriptions = [];
    private readonly List<IDisposable> _pipelineSubscriptions = [];
    private readonly List<ScriptDocument> _documents = [];
    private readonly List<ScriptDocument> _closedTabs = [];
    private readonly Dictionary<ScriptDocument, AvaloniaEdit.Document.TextDocument> _tabDocuments = [];
    private readonly CliRequest? _initialRequest;
    private readonly object _workspaceSaveLock = new();
    private ThemeVariant? _lastHighlightedTheme;
    private bool _logDirty;

    private ScriptDocument _activeDoc;
    private ScriptDocument? _leftDoc;
    private ScriptDocument? _rightDoc;
    private bool _isSplitMode;
    private bool _wasSplitMode;
    private bool _isRightPaneActive;
    private bool _wordWrap = true;
    private bool? _wordWrapBeforeSplit;
    private bool _isEvaluating;
    private ScriptDocument? _evaluatingDoc;
    private bool _evalCancelledByUser;
    private bool _pendingReloadAfterEval;
    private IReadOnlyList<OutputDescriptor> _outputs = [];
    private IReadOnlyList<PipelineNode> _renderedNodes = [];
    private IReadOnlyList<PluginDescriptor> _pluginCatalog = [];
    private IReadOnlyList<ScriptDiagnostic> _latestDiagnostics = [];
    private ScriptDocument? _latestDiagnosticsDoc;
    private string? _latestDiagnosticsSnapshot;
    private CompletionWindow? _completionWindow;
    private PreviewWindow? _previewWindow;
    private readonly PythonIntellisenseService _pythonIntellisense = new();
    private CancellationTokenSource? _completionCts;
    private CancellationTokenSource? _hoverCts;

    private byte[]? _compositorLuid;
    private AppSettings _settings;
    private string? _cliThemeOverride;
    private string? _activeVsLibraryPath;
    private UpdateCheckResult? _latestUpdateResult;
    private CancellationTokenSource? _startupUpdateCts;
    private bool _workerExternalMemorySupported;
    private bool _suppressUiEvents = true;
    private bool _lastCompactInactiveTabs;
    private int _untitledCounter = 1;
    private bool _isClosing;
    private bool _hasOpened;
    private double _initialRequestedHeight;
    private double _chromeHeightInflation;
    private (double Width, double Height, int X, int Y)? _lastNormalGeometry;
    private bool _allowForceClose;
    private bool _checkingUnsavedClose;
    private bool _closingTabPrompt;
    private string? _fePipeName;
    private bool _feInstalledDetected;
    private bool _isSendingToFe;
    private ScriptDocument? _previewBoundDoc;
    private (ScriptDocument Doc, string MediaPath)? _quickCompareState;
    private StickyPreviewTarget? _stickyPreviewTarget;

    private AvaloniaEdit.TextEditor ActiveEditor => _isSplitMode && _isRightPaneActive ? SecondaryEditor : ScriptEditor;

    private ScriptDocument? TryGetPreviewBoundDoc() =>
        _previewBoundDoc is not null && _documents.Contains(_previewBoundDoc)
            ? _previewBoundDoc
            : null;

    private ScriptDocument GetPreviewTargetDoc() =>
        TryGetPreviewBoundDoc() ?? _activeDoc;

    private ScriptDocument? RequireBoundPreviewDocForMutation()
    {
        var doc = TryGetPreviewBoundDoc();
        if (doc is null)
        {
            StatusText.Text = L.T(
                "原预览脚本标签已关闭，请在目标标签按 F5 重新绑定预览后再写回脚本。",
                "Original preview tab was closed — press F5 on a tab to rebind preview before modifying script.");
        }
        return doc;
    }

    private AvaloniaEdit.Document.TextDocument GetOrCreateTextDocument(ScriptDocument doc)
    {
        if (!_tabDocuments.TryGetValue(doc, out var textDoc))
        {
            textDoc = new AvaloniaEdit.Document.TextDocument(doc.Content);
            _tabDocuments[doc] = textDoc;
        }
        return textDoc;
    }

    private async void RunSafe(Func<Task> action, string errorTitle)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (!_isClosing) ReportError(errorTitle, ex.Message);
        }
    }

    public MainWindow() : this(null) { }

    public MainWindow(CliRequest? initialRequest)
    {
        _initialRequest = initialRequest;
        _settings = AppSettingsStore.Load();
        L.SetLanguage(_settings.Language);
        _fePipeName = initialRequest?.FePipeName ?? Environment.GetEnvironmentVariable("VSSCOPE_FE_PIPE");
        InitializeComponent();
        ConfigureWindowChrome();
        _suppressUiEvents = false;
        RestoreEditorGeometry(_settings);
        ApplySettings(_settings, persist: false);
        ApplyLocalization();
        L.LanguageChanged += OnLanguageChanged;

        _diagScheduler = new LatestWinsScheduler<(ScriptDocument Doc, string Content, string Filename)>(
            ExecuteDiagnoseRequestAsync,
            _ => { });
        _diagDebounceTimer.Tick += (_, _) =>
        {
            _diagDebounceTimer.Stop();
            ScheduleDiagnostics();
        };
        _pipelineDebounceTimer.Tick += (_, _) =>
        {
            _pipelineDebounceTimer.Stop();
            RebuildPipelineNodes(force: false);
        };
        _logFlushTimer.Tick += (_, _) =>
        {
            _logFlushTimer.Stop();
            if (_logDirty && !_isClosing)
            {
                _logDirty = false;
                LogTextBox.Text = _activeDoc?.LogText ?? string.Empty;
            }
        };
        _sessionSaveTimer.Tick += (_, _) =>
        {
            _sessionSaveTimer.Stop();
            PersistWorkspaceSession(synchronous: false);
        };
        _evalSlowHintTimer.Tick += (_, _) =>
        {
            _evalSlowHintTimer.Stop();
            if (_isEvaluating && !_evalCancelledByUser && !_isClosing)
            {
                var title = (_evaluatingDoc ?? _activeDoc)?.DisplayTitle ?? "script.vpy";
                StatusText.Text = L.T(
                    $"正在执行 {title}（片源索引或重滤镜可能需要较长时间，可点击右上角“停止”中止）...",
                    $"Running {title} (source indexing or heavy filters may take a while — click Stop to abort)...");
            }
        };

        LeftPaneActiveBar.Bind(Border.BackgroundProperty, LeftPaneActiveBar.GetResourceObservable("AppAccentBrush"));
        RightPaneActiveBar.Bind(Border.BackgroundProperty, RightPaneActiveBar.GetResourceObservable("AppAccentBrush"));

        ConfigureEditorOptions(ScriptEditor);
        ConfigureEditorOptions(SecondaryEditor);

        ApplyEditorThemeHighlighting();
        ActualThemeVariantChanged += (_, _) =>
        {
            ApplyEditorThemeHighlighting(force: true);
            RebuildTabStrip();
            RebuildPipelineNodes(force: true);
        };

        _activeDoc = RestoreWorkspaceSessionOrCreateDefault();
        SyncEditorPanesFromState(scheduleSessionSave: false);

        ScriptEditor.TextChanged += (_, _) => OnPaneTextChanged(isRight: false);
        SecondaryEditor.TextChanged += (_, _) => OnPaneTextChanged(isRight: true);
        ScriptEditor.TextArea.GotFocus += (_, _) => SetActivePane(isRight: false);
        SecondaryEditor.TextArea.GotFocus += (_, _) => SetActivePane(isRight: true);
        ScriptEditor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_leftDoc is not null)
            {
                _leftDoc.CaretLine = ScriptEditor.TextArea.Caret.Line;
                _leftDoc.CaretColumn = ScriptEditor.TextArea.Caret.Column;
            }
            if (!_isSplitMode || !_isRightPaneActive)
            {
                UpdateCursorIndicator();
                UpdateSignatureHelp(ScriptEditor);
            }
        };
        SecondaryEditor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_rightDoc is not null)
            {
                _rightDoc.CaretLine = SecondaryEditor.TextArea.Caret.Line;
                _rightDoc.CaretColumn = SecondaryEditor.TextArea.Caret.Column;
            }
            if (_isSplitMode && _isRightPaneActive)
            {
                UpdateCursorIndicator();
                UpdateSignatureHelp(SecondaryEditor);
            }
        };
        ScriptEditor.TextArea.TextEntered += (_, ev) =>
        {
            if (ev.Text == ".") TriggerCompletion(ScriptEditor.TextArea);
        };
        SecondaryEditor.TextArea.TextEntered += (_, ev) =>
        {
            if (ev.Text == ".") TriggerCompletion(SecondaryEditor.TextArea);
        };
        WireEditorHover(ScriptEditor);
        WireEditorHover(SecondaryEditor);

        _worker.StderrReceived += line =>
        {
            if (IndexProgressParser.TryParse(line, out var pct, out _))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_isEvaluating || _evalCancelledByUser || _isClosing) return;
                    _evalSlowHintTimer.Stop();
                    EvalProgressBar.IsIndeterminate = false;
                    EvalProgressBar.Minimum = 0;
                    EvalProgressBar.Maximum = 100;
                    EvalProgressBar.Value = pct;
                    var title = (_evaluatingDoc ?? _activeDoc)?.DisplayTitle ?? "script.vpy";
                    StatusText.Text = L.T(
                        $"正在索引片源 ({pct}%) — {title}",
                        $"Indexing source ({pct}%) — {title}");
                });
                return;
            }
            Dispatcher.UIThread.Post(() => AppendLog($"{L.T("[引擎]", "[engine]")} {line}"));
        };

        // TextBox consumes PointerPressed(ClickCount==2) internally for word selection (often suppressing DoubleTapped),
        // so listen to PointerPressed with handledEventsToo: true after TextBox updates SelectionStart.
        LogTextBox.AddHandler(InputElement.PointerPressedEvent, OnLogPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);

        // Avalonia DragDrop events only route via Bubble (never Tunnel); handledEventsToo ensures file drops work even over AvaloniaEdit's TextArea.
        AddHandler(DragDrop.DragEnterEvent, OnFileDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnFileDropped, RoutingStrategies.Bubble, handledEventsToo: true);
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        PositionChanged += (_, _) => CaptureNormalGeometry();
        Resized += (_, _) => CaptureNormalGeometry();
        Activated += (_, _) => CheckExternalDiskChanges();
        _instanceBridge.RequestHandler = async req =>
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_isClosing) return;
                if (req.Action == "goto" && _previewWindow is not null)
                {
                    _previewWindow.RestoreFromMinimized();
                }
                else
                {
                    PlatformWindowHelper.RestoreAndBringToFront(this);
                }
            });
            Dispatcher.UIThread.Post(() => RunSafe(() => ApplyCliRequestAsync(req), L.T("外部调用失败", "External command failed")));
        };
        Opened += (_, _) => RunSafe(async () =>
        {
            _hasOpened = true;
            if (WindowState == WindowState.Normal && _initialRequestedHeight > 0 && double.IsFinite(Height))
            {
                // FluentAvalonia AppWindow (ExtendsContentIntoTitleBar) inflates Height by the Win32 caption bar (~29 DIP) on Show().
                var delta = Height - _initialRequestedHeight;
                if (delta is > 0 and <= 64)
                {
                    _chromeHeightInflation = delta;
                }
            }
            PlatformWindowHelper.ClampWindowToWorkingArea(
                this,
                chromeHeightAllowance: OperatingSystem.IsWindows() ? 8.0 : 40.0,
                clampPosition: WindowStartupLocation == WindowStartupLocation.Manual);
            UpdateResponsiveTitleBarLayout();
            CaptureNormalGeometry();
            ApplyEditorThemeHighlighting();
            _instanceBridge.Start();
            if (OperatingSystem.IsWindows())
            {
                _ = Task.Run(() =>
                {
                    var found = FeBridgeClient.TryDetectFlowEncodeExecutable() is not null;
                    if (!found) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_isClosing) return;
                        _feInstalledDetected = true;
                        SendToFeButton.IsVisible = true;
                        UpdateResponsiveTitleBarLayout();
                    });
                });
            }
            await EnsureWorkerStartedAsync();
            if (_initialRequest is not null)
            {
                await ApplyCliRequestAsync(_initialRequest);
            }
            if (_settings.AutoCheckUpdates)
            {
                _ = CheckForUpdatesInBackgroundAsync();
            }
        }, L.T("启动初始化失败", "Startup failed"));
        Closed += (_, _) =>
        {
            _isClosing = true;
            try { _startupUpdateCts?.Cancel(); } catch { }
            _startupUpdateCts?.Dispose();
            _startupUpdateCts = null;
            _evalSlowHintTimer.Stop();
            _sessionSaveTimer.Stop();
            _pipelineDebounceTimer.Stop();
            _logFlushTimer.Stop();
            PersistWorkspaceSession(synchronous: true);
            DisposeResourceSubscriptions(_tabStripSubscriptions);
            DisposeResourceSubscriptions(_pipelineSubscriptions);
            L.LanguageChanged -= OnLanguageChanged;
            SaveWindowGeometry();
            _completionWindow?.Close();
            _previewWindow?.Close();
            CancelAndDispose(ref _completionCts);
            CancelAndDispose(ref _hoverCts);
            _pythonIntellisense.Dispose();
            _diagDebounceTimer.Stop();
            _diagScheduler.Dispose();
            _shm.Dispose();
            _saveGate.Dispose();
            _ = _instanceBridge.DisposeAsync();
            _worker.ForceKill();
            _ = _worker.DisposeAsync();
        };
    }

    private static void ConfigureEditorOptions(AvaloniaEdit.TextEditor editor)
    {
        editor.Options.ConvertTabsToSpaces = true;
        editor.Options.IndentationSize = 4;
        editor.Options.HighlightCurrentLine = true;
        DragDrop.SetAllowDrop(editor.TextArea, true);

        // Replace AvaloniaEdit's harsh dotted vertical gutter line with generous breathing room.
        for (var i = editor.TextArea.LeftMargins.Count - 1; i >= 0; i--)
        {
            var m = editor.TextArea.LeftMargins[i];
            if (m is Avalonia.Controls.Shapes.Line)
            {
                editor.TextArea.LeftMargins.RemoveAt(i);
            }
            else if (m is AvaloniaEdit.Editing.LineNumberMargin lnm)
            {
                lnm.Margin = new Thickness(0, 0, 14, 0);
            }
        }
    }

    private ScriptDocument RestoreWorkspaceSessionOrCreateDefault()
    {
        var saved = string.Equals(_settings.StartupBehavior, "restore_session", StringComparison.OrdinalIgnoreCase)
            ? WorkspaceSessionStore.Load()
            : null;
        if (saved is { Tabs.Count: > 0 })
        {
            foreach (var t in saved.Tabs)
            {
                var content = t.Content;
                var savedContent = t.SavedContent;
                var isDirty = !string.Equals(content, savedContent, StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(t.FilePath))
                {
                    if (File.Exists(t.FilePath))
                    {
                        if (!isDirty)
                        {
                            try
                            {
                                var disk = File.ReadAllText(t.FilePath);
                                content = disk;
                                savedContent = disk;
                            }
                            catch { }
                        }
                    }
                    else if (!isDirty)
                    {
                        // Skip clean tabs whose backing file was deleted on disk.
                        continue;
                    }
                }
                var doc = new ScriptDocument(t.Title, content, t.FilePath, t.Id, savedContent)
                {
                    IsPinned = t.IsPinned,
                    ActiveOutputIndex = t.ActiveOutputIndex,
                    CurrentFrame = t.CurrentFrame,
                    CaretLine = Math.Max(1, t.CaretLine),
                    CaretColumn = Math.Max(1, t.CaretColumn)
                };
                _documents.Add(doc);
            }
        }

        if (_documents.Count == 0)
        {
            _documents.Add(new ScriptDocument("Untitled 1.vpy", string.Empty));
        }

        var maxUntitled = 1;
        foreach (var d in _documents)
        {
            var m = Regex.Match(d.Title, @"^Untitled (\d+)\.vpy$", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n > maxUntitled)
            {
                maxUntitled = n;
            }
        }
        _untitledCounter = maxUntitled;
        SortPinnedTabsFirst();

        var active = saved is not null
            ? _documents.FirstOrDefault(d => d.Id == saved.ActiveTabId) ?? _documents[0]
            : _documents[0];

        _leftDoc = saved?.LeftTabId is { } lid
            ? _documents.FirstOrDefault(d => d.Id == lid) ?? active
            : active;

        if (saved is { IsSplitMode: true } && _documents.Count >= 2)
        {
            var right = saved.RightTabId is { } rid
                ? _documents.FirstOrDefault(d => d.Id == rid && !ReferenceEquals(d, _leftDoc))
                : null;
            right ??= _documents.FirstOrDefault(d => !ReferenceEquals(d, _leftDoc));
            if (right is not null)
            {
                _rightDoc = right;
                _isSplitMode = true;
                _isRightPaneActive = string.Equals(saved.ActivePane, "right", StringComparison.OrdinalIgnoreCase);
                active = _isRightPaneActive ? _rightDoc : _leftDoc;
            }
        }

        return active;
    }

    private void ScheduleWorkspaceSessionSave()
    {
        if (_isClosing) return;
        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Start();
    }

    private static void DisposeResourceSubscriptions(List<IDisposable> list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            list[i].Dispose();
        }
        list.Clear();
    }

    private void PersistWorkspaceSession(bool synchronous = false)
    {
        try
        {
            var tabs = _documents.Select(static d => new PersistedWorkspaceTab(
                d.Id,
                d.Title,
                d.FilePath,
                d.Content,
                d.SavedContent,
                d.IsPinned,
                d.ActiveOutputIndex,
                d.CurrentFrame,
                d.CaretLine,
                d.CaretColumn)).ToArray();
            var activeId = _documents.Count > 0 && _activeDoc is not null ? _activeDoc.Id : Guid.Empty;
            var state = new WorkspaceSessionState(
                tabs,
                activeId,
                _isSplitMode,
                _leftDoc?.Id,
                _rightDoc?.Id,
                _isRightPaneActive ? "right" : "left");

            if (synchronous)
            {
                lock (_workspaceSaveLock)
                {
                    WorkspaceSessionStore.Save(state);
                }
            }
            else
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        lock (_workspaceSaveLock)
                        {
                            WorkspaceSessionStore.Save(state);
                        }
                    }
                    catch { }
                });
            }
        }
        catch { }
    }

    private void CheckExternalDiskChanges()
    {
        if (_isClosing) return;
        ScriptDocument?[] visible = _isSplitMode ? [_activeDoc, _leftDoc, _rightDoc] : [_activeDoc];
        var checks = visible
            .Where(static d => d is not null && !string.IsNullOrWhiteSpace(d.FilePath) && d.LastDiskWriteUtc is not null)
            .Distinct()
            .Select(static d => (Doc: d!, Path: d!.FilePath!, KnownUtc: d.LastDiskWriteUtc!.Value, NotifiedUtc: d.LastNotifiedDiskWriteUtc))
            .ToArray();
        if (checks.Length == 0) return;

        _ = Task.Run(() =>
        {
            foreach (var (doc, path, knownUtc, notifiedUtc) in checks)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var diskWrite = File.GetLastWriteTimeUtc(path);
                    if (Math.Abs((diskWrite - knownUtc).TotalMilliseconds) > 500 && notifiedUtc != diskWrite)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_isClosing || doc.LastNotifiedDiskWriteUtc == diskWrite) return;
                            doc.LastNotifiedDiskWriteUtc = diskWrite;
                            StatusText.Text = L.T(
                                $"检测到 {doc.DisplayTitle} 已在外部被修改 — 可通过“工具 → 从磁盘重新加载”同步最新内容。",
                                $"External change detected for {doc.DisplayTitle} — use Tools → Reload from Disk to sync.");
                        });
                        break;
                    }
                }
                catch { }
            }
        });
    }

    private void OnLanguageChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyLocalization();
            RebuildTabStrip();
            RebuildPipelineNodes(force: true);
            UpdateCursorIndicator();
            UpdatePreviewStateText();
            ScheduleDiagnostics();
        });
    }

    private void RestoreEditorGeometry(AppSettings s)
    {
        if (s.EditorWidth is >= 720 and <= 7680 && s.EditorHeight is >= 480 and <= 4320)
        {
            Width = s.EditorWidth.Value;
            Height = s.EditorHeight.Value;
        }
        if (s.EditorX is >= -3840 and <= 15360 && s.EditorY is >= -2160 and <= 8640)
        {
            var pt = new PixelPoint(s.EditorX.Value, s.EditorY.Value);
            var screens = Screens?.All;
            var visible = screens is null || screens.Count == 0 || screens.Any(sc =>
            {
                var wa = sc.WorkingArea;
                return pt.X + 120 > wa.X && pt.X < wa.Right - 80 && pt.Y + 40 > wa.Y && pt.Y < wa.Bottom - 80;
            });
            if (visible)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = pt;
            }
        }
        PlatformWindowHelper.ClampWindowToWorkingArea(
            this,
            chromeHeightAllowance: OperatingSystem.IsWindows() ? 32.0 : 40.0,
            clampPosition: WindowStartupLocation == WindowStartupLocation.Manual);
        _initialRequestedHeight = double.IsFinite(Height) ? Height : 760;
    }

    private void CaptureNormalGeometry()
    {
        if (!_hasOpened || _isClosing || WindowState != WindowState.Normal) return;
        var w = double.IsFinite(Width) && Width >= MinWidth ? Width : ClientSize.Width;
        var h = double.IsFinite(Height) && Height >= MinHeight ? Height : ClientSize.Height;
        if (w < MinWidth || h < MinHeight) return;
        _lastNormalGeometry = (w, h, Position.X, Position.Y);
    }

    private void SaveWindowGeometry()
    {
        if (_lastNormalGeometry is not { } g) return;
        try
        {
            var savedH = Math.Max(MinHeight, Math.Round(g.Height - _chromeHeightInflation));
            _settings = AppSettingsStore.Normalize(_settings with
            {
                EditorWidth = Math.Round(g.Width),
                EditorHeight = savedH,
                EditorX = g.X,
                EditorY = g.Y
            });
            AppSettingsStore.Save(_settings);
        }
        catch { }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // Capture live HWND position/size BEFORE the native window is destroyed (Closed resets Position to 0,0 on Win32).
        CaptureNormalGeometry();
        if (_allowForceClose) return;
        var dirtyDocs = _documents.Where(static d => d.IsDirty).ToList();
        if (dirtyDocs.Count == 0) return;

        e.Cancel = true;
        if (_checkingUnsavedClose) return;
        _checkingUnsavedClose = true;
        try
        {
            var discardedDocs = new List<ScriptDocument>();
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
                else if (dlg.Choice == SavePromptChoice.Discard)
                {
                    discardedDocs.Add(doc);
                }
            }
            // Revert explicitly discarded docs so PersistWorkspaceSession on Closed does not resurrect them.
            foreach (var doc in discardedDocs)
            {
                doc.Content = doc.SavedContent;
            }
            _allowForceClose = true;
            Close();
        }
        catch (Exception ex)
        {
            ReportError(L.T("关闭窗口时保存失败", "Failed while saving before close"), ex.Message);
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
        RestartWorkerSaveMenuItem.Header = L.T("重启预览引擎", "Restart Engine");

        ToolTip.SetTip(UndoButton, L.T("撤销 (Ctrl+Z)", "Undo (Ctrl+Z)"));
        ToolTip.SetTip(RedoButton, L.T("重做 (Ctrl+Y)", "Redo (Ctrl+Y)"));
        FindQuickBtnLabel.Text = L.T("查找", "Find");
        ToolTip.SetTip(FindQuickButton, L.T("查找文本 (Ctrl+F)", "Find text (Ctrl+F)"));

        InsertBtnLabel.Text = L.T("插入", "Insert");
        ToolTip.SetTip(InsertMenuButton, L.T("插入滤镜片段或脚本模板", "Insert filter snippet or script template"));
        ToolsBtnLabel.Text = L.T("工具", "Tools");
        ToolTip.SetTip(ToolsMenuButton, L.T("脚本工具、查找替换与压制预检", "Script tools, Find/Replace, and Preflight"));
        FindMenuItem.Header = L.T("查找...", "Find...");
        ReplaceMenuItem.Header = L.T("替换...", "Replace...");
        GoToLineMenuItem.Header = L.T("跳转到行...", "Go to Line...");
        ToggleWordWrapMenuItem.Header = _wordWrap
            ? L.T("✓ 自动换行", "✓ Word Wrap")
            : L.T("自动换行", "Word Wrap");
        ReloadFromDiskMenuItem.Header = L.T("从磁盘重新加载", "Reload from Disk");
        PreflightMenuItem.Header = L.T("压制前预检与清理", "Encode Preflight Check");
        RestartWorkerToolsMenuItem.Header = L.T("重启预览引擎", "Restart Engine");

        ToolTip.SetTip(SplitEditorToggle, L.T("切换双栏对比编辑 (Ctrl+\\)", "Toggle side-by-side split editor (Ctrl+\\)"));
        ToolTip.SetTip(CloseSplitBtn, L.T("关闭双栏分屏 (Ctrl+\\)", "Close split view (Ctrl+\\)"));
        ToolTip.SetTip(SettingsIconButton, L.T("设置 (Ctrl+,)", "Settings (Ctrl+,)"));
        EncodeBtnLabel.Text = L.T("压制", "Encode");
        ToolTip.SetTip(SendToFeButton, L.T("清理预览代码并发送到 FlowEncode (F9)", "Clean preview helpers and send script to FlowEncode (F9)"));
        PreviewBtnLabel.Text = L.T("预览", "Preview");
        CancelEvalBtnLabel.Text = L.T("停止", "Stop");
        ToolTip.SetTip(CancelEvalButton, L.T("中止当前脚本执行并重启预览引擎", "Abort script execution and restart preview engine"));
        ToolTip.SetTip(EvalPreviewButton, L.T("运行脚本并打开/刷新预览 (F5)", "Reload script and refresh preview (F5)"));
        ToolTip.SetTip(NewTabButton, L.T("新建标签页 (Ctrl+N)", "New Tab (Ctrl+N)"));
        ToolTip.SetTip(DiagnosticsBadgeButton, L.T("点击查看并跳转到第一条诊断", "Click to view and jump to first diagnostic"));

        NodesLabelText.Text = L.T("节点", "Nodes");
        NodePreviewBtnLabel.Text = L.T("光标节点", "Node");
        ToolTip.SetTip(PreviewNodeCursorBtn, L.T("预览光标所在行的滤镜节点 (Shift+F5)", "Preview filter node at cursor line (Shift+F5)"));

        FindLbl.Text = L.T("查找", "Find");
        FindTextBox.Watermark = L.T("搜索文本...", "Search text...");
        ToolTip.SetTip(FindMatchCaseCheck, L.T("区分大小写", "Match case"));
        ToolTip.SetTip(FindWholeWordCheck, L.T("全词匹配", "Match whole word"));
        ToolTip.SetTip(FindRegexCheck, L.T("正则表达式", "Use regular expression"));
        FindPrevBtn.Content = L.T("上一个", "Prev");
        FindNextBtn.Content = L.T("下一个", "Next");
        ReplaceLbl.Text = L.T("替换", "Replace");
        ReplaceTextBox.Watermark = L.T("替换为...", "Replace with...");
        ReplaceOneBtn.Content = L.T("替换", "Replace");
        ReplaceAllBtn.Content = L.T("全部替换", "Replace All");
        GoToLineLbl.Text = L.T("行号", "Line");
        GoToLineTextBox.Watermark = L.T("输入行号", "Line number");
        GoToLineBtn.Content = L.T("跳转", "Go");

        LogHeaderTitle.Text = L.T("日志与诊断", "Log & Diagnostics");
        LogToggleButton.Content = L.T("日志", "Log");
        ToolTip.SetTip(LogToggleButton, L.T("展开或收起日志面板", "Toggle Log & Diagnostics panel"));
        LogHintText.Text = L.T("双击含 'line N' 的行即可跳转到对应源码行", "Double-click a line with 'line N' to jump in editor");
        CopyLogBtn.Content = L.T("复制", "Copy");
        ClearLogBtn.Content = L.T("清空", "Clear");

        if (OpenSplitButton.Flyout is MenuFlyout openFlyout) PopulateOpenMenu(openFlyout);
        if (InsertMenuButton.Flyout is MenuFlyout insertFlyout) PopulateInsertMenu(insertFlyout);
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
                StatusText.Text = L.T("未找到预览引擎组件，请检查安装是否完整。", "Preview engine executable was not found. Please check your installation.");
                return;
            }

            var info = await _worker.StartAsync(
                path,
                preferredLuid: _compositorLuid,
                uiPid: (uint)Environment.ProcessId,
                cacheBudgetMb: _settings.CacheBudgetMb,
                vsScriptLibPath: _settings.VsScriptLibPath,
                pythonExecutablePath: _settings.PythonExecutablePath);

            _activeVsLibraryPath = info.VsLibraryPath;
            _pythonIntellisense.SetVapourSynthLibraryPath(
                !string.IsNullOrWhiteSpace(_settings.PythonExecutablePath)
                    ? _settings.PythonExecutablePath
                    : info.VsLibraryPath);
            _workerExternalMemorySupported = info.ExternalMemorySupported;
            StatusText.Text = L.T("就绪 — 按 F5 打开预览", "Ready — Press F5 to preview");
            await LoadPluginCatalogAsync();
        }
        catch (Exception ex)
        {
            ReportError(L.T("预览引擎启动失败", "Engine startup failed"), ex.Message);
        }
    }

    private PreviewWindow EnsurePreviewWindowOpen()
    {
        if (_previewWindow is null)
        {
            var win = new PreviewWindow(_worker, _shm, () => _workerExternalMemorySupported, _settings);
            win.SetLoadedPluginsProvider(() => _pluginCatalog.Select(static p => p.Namespace).ToHashSet(StringComparer.OrdinalIgnoreCase));
            win.ReloadRequested += () => RunSafe(() => ReloadActivePreviewAsync(), L.T("刷新预览失败", "Preview reload failed"));
            win.SettingsRequested += () => RunSafe(() => OpenSettingsDialogAsync(win), L.T("打开设置失败", "Settings dialog failed"));
            win.FocusEditorRequested += () =>
            {
                PlatformWindowHelper.RestoreAndBringToFront(this);
                ActiveEditor.Focus();
            };
            win.SnippetInsertRequested += snippet =>
            {
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                if (!ReferenceEquals(targetDoc, _activeDoc)) SwitchDocument(targetDoc);
                var clipVar = ScriptPipeline.FindNodeAtOrBeforeLine(targetDoc.Content, ActiveEditor.TextArea.Caret.Line)?.Name ?? "clip";
                var resolved = snippet.StartsWith("clip = ", StringComparison.Ordinal) && clipVar != "clip"
                    ? Regex.Replace(snippet, @"\bclip\b", clipVar)
                    : snippet;
                InsertSnippetIntoEditor(resolved);
            };
            win.SmartCropRequested += (outputIdx, crop, isAbsolute, clipW, clipH) => RunSafe(async () =>
            {
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                var res = SmartScriptEditor.ApplyCrop(targetDoc.Content, outputIdx, crop, isAbsolute, clipW, clipH);
                ApplySmartEditResult(targetDoc, res, res.UpdatedInPlace
                    ? L.T($"已智能合并至 '{res.ResolvedVariableName}' 的裁切参数。", $"Merged crop into '{res.ResolvedVariableName}'.")
                    : L.T($"已应用裁切 -> '{res.ResolvedVariableName}'。", $"Applied crop -> '{res.ResolvedVariableName}'."));
                _previewWindow?.ClearCommittedCropOverlay();
                if (_previewWindow is not null) await EvaluateAndRenderAsync(targetDoc: targetDoc);
            }, L.T("应用裁切失败", "Apply crop failed"));
            win.SmartRepairRequested += (outputIdx, report) => RunSafe(async () =>
            {
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                var hasEdgeFixer = _pluginCatalog.Any(p => string.Equals(p.Namespace, "edgefixer", StringComparison.OrdinalIgnoreCase));
                var hasFb = _pluginCatalog.Any(p => string.Equals(p.Namespace, "fb", StringComparison.OrdinalIgnoreCase));
                var desc = _outputs.FirstOrDefault(o => o.Index == outputIdx) ?? _outputs.FirstOrDefault();
                var mode = hasEdgeFixer
                    ? DirtyEdgeRepairMode.EdgeFixerContinuity
                    : (hasFb ? DirtyEdgeRepairMode.FillBorders : DirtyEdgeRepairMode.CropOnly);
                var res = RepairScriptBuilder.ApplyRepair(
                    targetDoc.Content,
                    outputIdx,
                    report,
                    mode,
                    subsamplingW: desc?.SubsamplingW ?? 1,
                    subsamplingH: desc?.SubsamplingH ?? 1);
                ApplySmartEditResult(targetDoc, res, L.T($"已应用脏边修复 -> '{res.ResolvedVariableName}'。", $"Applied dirty-edge repair -> '{res.ResolvedVariableName}'."));
                _previewWindow?.ClearCommittedCropOverlay();
                if (_previewWindow is not null) await EvaluateAndRenderAsync(targetDoc: targetDoc);
            }, L.T("应用脏边修复失败", "Apply repair failed"));
            win.SmartRepairWizardRequested += (outputIdx, opts) => RunSafe(async () =>
            {
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                var res = RepairScriptBuilder.ApplyWizard(targetDoc.Content, outputIdx, opts);
                ApplySmartEditResult(targetDoc, res, L.T($"已应用修复向导 -> '{res.ResolvedVariableName}'。", $"Applied Repair Wizard -> '{res.ResolvedVariableName}'."));
                if (opts.EdgeReport is { } er
                    && (!er.Crop.IsEmpty
                        || (opts.EdgeMode == DirtyEdgeRepairMode.CropOnly
                            && (er.DirtyLeft > 0 || er.DirtyRight > 0 || er.DirtyTop > 0 || er.DirtyBottom > 0))))
                {
                    _previewWindow?.ClearCommittedCropOverlay();
                }
                if (_previewWindow is not null) await EvaluateAndRenderAsync(targetDoc: targetDoc);
            }, L.T("应用修复向导失败", "Apply Repair Wizard failed"));
            win.InsertFrameNumberRequested += frameNum =>
            {
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                if (!ReferenceEquals(targetDoc, _activeDoc)) SwitchDocument(targetDoc);
                ActiveEditor.Document.Insert(ActiveEditor.CaretOffset, frameNum.ToString());
                StatusText.Text = L.T($"已插入帧号 {frameNum}。", $"Inserted frame number {frameNum}.");
            };
            win.SmartRangesRequested += (outputIdx, ranges) => RunSafe(async () =>
            {
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                var res = SmartScriptEditor.ApplyReplaceRanges(targetDoc.Content, outputIdx, ranges);
                ApplySmartEditResult(targetDoc, res, L.T($"已应用区间替换 ({ranges.Count} 段) -> '{res.ResolvedVariableName}'。", $"Applied replace_ranges ({ranges.Count} range(s)) -> '{res.ResolvedVariableName}'."));
                if (_previewWindow is not null) await EvaluateAndRenderAsync(targetDoc: targetDoc);
            }, L.T("应用区间替换失败", "Apply replace_ranges failed"));
            win.SmartAlignmentRequested += (outputIdx, offsetB, shiftX, shiftY) => RunSafe(async () =>
            {
                if (_quickCompareState is not null || _stickyPreviewTarget is not null)
                {
                    StatusText.Text = L.T(
                        "快速对比或节点对比模式下无法将对齐参数直接写回脚本。",
                        "Cannot write alignment to script during Quick Compare or Node Compare.");
                    return;
                }
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                var res = SmartScriptEditor.ApplyAlignment(targetDoc.Content, outputIdx, offsetB, shiftX, shiftY);
                ApplySmartEditResult(targetDoc, res, L.T($"已向输出 [{outputIdx}] 应用对齐 -> '{res.ResolvedVariableName}'。", $"Applied alignment to output [{outputIdx}] -> '{res.ResolvedVariableName}'."));
                if (_previewWindow is not null) await EvaluateAndRenderAsync(targetDoc: targetDoc);
            }, L.T("应用对齐失败", "Apply alignment failed"));
            win.SmartUpscaleAlignRequested += (outputIdx, targetW, targetH) => RunSafe(async () =>
            {
                if (_quickCompareState is not null || _stickyPreviewTarget is not null)
                {
                    StatusText.Text = L.T(
                        "快速对比或节点对比模式下无法将向上对齐写回脚本。",
                        "Cannot write upscale alignment to script during Quick Compare or Node Compare.");
                    return;
                }
                var targetDoc = RequireBoundPreviewDocForMutation();
                if (targetDoc is null) return;
                var res = SmartScriptEditor.ApplyUpscaleAlign(targetDoc.Content, outputIdx, targetW, targetH);
                ApplySmartEditResult(targetDoc, res, L.T($"已向输出 [{outputIdx}] 插入 EwaLanczosSharp 向上对齐 ({targetW}×{targetH}) -> '{res.ResolvedVariableName}'。", $"Inserted EwaLanczosSharp upscale alignment ({targetW}×{targetH}) on output [{outputIdx}] -> '{res.ResolvedVariableName}'."));
                if (_previewWindow is not null) await EvaluateAndRenderAsync(targetDoc: targetDoc);
            }, L.T("插入向上对齐失败", "Apply upscale alignment failed"));
            win.NamingOptionsChanged += opts =>
            {
                ApplySettings(_settings with
                {
                    ComparisonNameTemplate = opts.Template,
                    ComparisonNamePattern = opts.Pattern,
                    ComparisonNameParams = opts.Parameters
                }, persist: true);
            };
            win.ExportOptionsChanged += (bitDepth, chromaKernel, errorDiffusion) =>
            {
                ApplySettings(_settings with
                {
                    ExportPngBitDepth = bitDepth,
                    ExportChromaKernel = chromaKernel,
                    ExportErrorDiffusionDither = errorDiffusion
                }, persist: true);
            };
            win.FilesDropRequested += paths => RunSafe(() => HandlePreviewFilesDroppedAsync(paths), L.T("打开拖放文件失败", "Failed to open dropped files"));
            win.ReturnToBoundScriptRequested += () => RunSafe(async () =>
            {
                _quickCompareState = null;
                var doc = TryGetPreviewBoundDoc() ?? _activeDoc;
                await EvaluateAndRenderAsync(enableCompareWipe: false, targetDoc: doc);
                _previewWindow?.SetQuickCompareState(false, null);
                StatusText.Text = L.T($"已返回绑定脚本：{doc.DisplayTitle}", $"Returned to bound script: {doc.DisplayTitle}");
            }, L.T("返回绑定脚本失败", "Failed to return to bound script"));
            win.ErrorReported += ReportError;
            win.CurrentFrameChanged += frame =>
            {
                if (TryGetPreviewBoundDoc() is { } bound) bound.CurrentFrame = frame;
            };
            win.ActiveOutputChanged += idx =>
            {
                if (_quickCompareState is not null || _stickyPreviewTarget is not null) return;
                if (TryGetPreviewBoundDoc() is { } bound) bound.ActiveOutputIndex = idx;
            };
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
                    _quickCompareState = null;
                    UpdatePreviewStateText();
                    if (!_isClosing)
                    {
                        PlatformWindowHelper.RestoreAndBringToFront(this);
                        ActiveEditor.Focus();
                    }
                }
            };
            _previewWindow = win;
            win.Show();
            UpdatePreviewStateText();
        }
        else
        {
            _previewWindow.RestoreFromMinimized();
        }
        return _previewWindow;
    }

    private static string ResolveSessionKey(ScriptDocument doc)
    {
        if (!string.IsNullOrWhiteSpace(doc.FilePath))
        {
            return doc.FilePath;
        }
        var mediaPath = ScriptPipeline.ExtractPrimarySourceMediaPath(doc.Content, null, containerOnly: false);
        if (!string.IsNullOrWhiteSpace(mediaPath))
        {
            return $"media:{mediaPath}";
        }
        return $"tab:{doc.Id}";
    }

    private void UpdatePreviewStateText()
    {
        if (_previewWindow is null)
        {
            PreviewStateText.Text = L.T("预览：已关闭", "Preview: Closed");
            PreviewStateText.Cursor = Cursor.Default;
            ToolTip.SetTip(PreviewStateText, L.T("按 F5 或点击右上角“预览”打开预览窗口", "Press F5 or click Preview to open the preview window"));
            return;
        }
        PreviewStateText.Cursor = HandCursor;
        ToolTip.SetTip(PreviewStateText, L.T("点击聚焦预览窗口 (F6)", "Click to focus preview window (F6)"));
        if (_previewBoundDoc is null)
        {
            PreviewStateText.Text = L.T("预览：已脱离（按 F5 同步当前标签）", "Preview: Detached (F5 to sync)");
            return;
        }
        if (!ReferenceEquals(_previewBoundDoc, _activeDoc))
        {
            PreviewStateText.Text = L.T(
                $"预览：{_previewBoundDoc.DisplayTitle}（按 F5 同步当前标签）",
                $"Preview: {_previewBoundDoc.DisplayTitle} (F5 to sync)");
            return;
        }
        if (_stickyPreviewTarget is { } sticky && ReferenceEquals(sticky.Document, _activeDoc))
        {
            PreviewStateText.Text = sticky.IsCompare
                ? (sticky.CompareWithVariable is { } other
                    ? L.T($"预览：节点对比 {other} vs {sticky.VariableName}（F5 恢复完整）", $"Preview: Compare {other} vs {sticky.VariableName} (F5 full)")
                    : L.T($"预览：节点对比 {sticky.VariableName}（F5 恢复完整）", $"Preview: Compare {sticky.VariableName} (F5 full)"))
                : L.T($"预览：节点 {sticky.VariableName}（F5 恢复完整）", $"Preview: Node {sticky.VariableName} (F5 full)");
            return;
        }
        PreviewStateText.Text = L.T($"预览：已打开 ({_outputs.Count} 路输出)", $"Preview: Open ({_outputs.Count} out)");
    }

    private void OnPreviewStateTextPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_previewWindow is not null && e.GetCurrentPoint(PreviewStateText).Properties.IsLeftButtonPressed)
        {
            RunSafe(OpenOrFocusPreviewWindowAsync, L.T("聚焦预览窗口失败", "Failed to focus preview window"));
        }
    }

    private void UpdateUndoRedoState()
    {
        UndoButton.IsEnabled = ActiveEditor.CanUndo;
        RedoButton.IsEnabled = ActiveEditor.CanRedo;
    }

    private void SetActivePane(bool isRight)
    {
        if (!_isSplitMode) isRight = false;
        var target = isRight ? _rightDoc : _leftDoc;
        if (target is null) return;
        var changed = _isRightPaneActive != isRight || !ReferenceEquals(_activeDoc, target);
        _isRightPaneActive = isRight;
        _activeDoc = target;
        UpdatePaneHeaders();
        UpdateCursorIndicator();
        UpdateUndoRedoState();
        if (changed)
        {
            ClearDiagnosticsState();
            DocumentPathText.Text = _activeDoc.FilePath ?? _activeDoc.Title;
            Title = _activeDoc.IsDirty ? $"*{_activeDoc.DisplayTitle} — VSScope" : $"{_activeDoc.DisplayTitle} — VSScope";
            _logDirty = false;
            _logFlushTimer.Stop();
            LogTextBox.Text = _activeDoc.LogText;
            RebuildTabStrip();
            RebuildPipelineNodes(force: true);
            UpdatePreviewStateText();
            ScheduleDiagnostics();
            ScheduleWorkspaceSessionSave();
        }
    }

    private void LoadActiveDocumentIntoEditors() => SyncEditorPanesFromState();

    private void SyncEditorPanesFromState(bool scheduleSessionSave = true)
    {
        _suppressUiEvents = true;
        try
        {
            _leftDoc ??= _activeDoc;
            if (_isSplitMode)
            {
                if (_rightDoc is null || !_documents.Contains(_rightDoc) || ReferenceEquals(_rightDoc, _leftDoc))
                {
                    _rightDoc = _documents.FirstOrDefault(d => !ReferenceEquals(d, _leftDoc));
                }
                if (_rightDoc is null)
                {
                    _isSplitMode = false;
                    _isRightPaneActive = false;
                }
            }

            if (!_isSplitMode)
            {
                _leftDoc = _activeDoc;
                _isRightPaneActive = false;
            }
            else
            {
                _activeDoc = _isRightPaneActive && _rightDoc is not null ? _rightDoc : _leftDoc;
            }

            SplitEditorToggle.IsChecked = _isSplitMode;
            if (_isSplitMode && !_wasSplitMode)
            {
                _wordWrapBeforeSplit = _wordWrap;
                if (!_wordWrap)
                {
                    ApplyWordWrapState(enabled: true);
                }
                EditorSplitGrid.ColumnDefinitions[0].MinWidth = 220;
                EditorSplitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                EditorSplitGrid.ColumnDefinitions[1].Width = new GridLength(4);
                EditorSplitGrid.ColumnDefinitions[2].MinWidth = 220;
                EditorSplitGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            }
            else if (!_isSplitMode && _wasSplitMode)
            {
                if (_wordWrapBeforeSplit is { } prevWrap)
                {
                    _wordWrapBeforeSplit = null;
                    if (_wordWrap != prevWrap)
                    {
                        ApplyWordWrapState(enabled: prevWrap);
                    }
                }
                EditorSplitGrid.ColumnDefinitions[0].MinWidth = 0;
                EditorSplitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                EditorSplitGrid.ColumnDefinitions[1].Width = new GridLength(0);
                EditorSplitGrid.ColumnDefinitions[2].MinWidth = 0;
                EditorSplitGrid.ColumnDefinitions[2].Width = new GridLength(0);
            }
            else if (!_isSplitMode)
            {
                EditorSplitGrid.ColumnDefinitions[0].MinWidth = 0;
                EditorSplitGrid.ColumnDefinitions[1].Width = new GridLength(0);
                EditorSplitGrid.ColumnDefinitions[2].MinWidth = 0;
                EditorSplitGrid.ColumnDefinitions[2].Width = new GridLength(0);
            }
            _wasSplitMode = _isSplitMode;
            EditorInnerSplitter.IsVisible = _isSplitMode;
            LeftPaneHeader.IsVisible = _isSplitMode;
            RightPaneContainer.IsVisible = _isSplitMode;

            var leftTextDoc = GetOrCreateTextDocument(_leftDoc);
            if (!ReferenceEquals(ScriptEditor.Document, leftTextDoc))
            {
                ScriptEditor.Document = leftTextDoc;
                RestoreCaret(ScriptEditor, _leftDoc);
            }

            if (_isSplitMode && _rightDoc is not null)
            {
                var rightTextDoc = GetOrCreateTextDocument(_rightDoc);
                if (!ReferenceEquals(SecondaryEditor.Document, rightTextDoc))
                {
                    SecondaryEditor.Document = rightTextDoc;
                    RestoreCaret(SecondaryEditor, _rightDoc);
                }
            }

            DocumentPathText.Text = _activeDoc.FilePath ?? _activeDoc.Title;
            Title = _activeDoc.IsDirty ? $"*{_activeDoc.DisplayTitle} — VSScope" : $"{_activeDoc.DisplayTitle} — VSScope";
            _logDirty = false;
            _logFlushTimer.Stop();
            LogTextBox.Text = _activeDoc.LogText;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        ClearDiagnosticsState();
        UpdatePaneHeaders();
        RebuildTabStrip();
        RebuildPipelineNodes(force: true);
        UpdateCursorIndicator();
        UpdateUndoRedoState();
        UpdatePreviewStateText();
        ScheduleDiagnostics();
        if (scheduleSessionSave) ScheduleWorkspaceSessionSave();
    }

    private static void RestoreCaret(AvaloniaEdit.TextEditor editor, ScriptDocument doc)
    {
        var line = Math.Clamp(doc.CaretLine, 1, Math.Max(1, editor.Document.LineCount));
        editor.TextArea.Caret.Line = line;
        editor.TextArea.Caret.Column = Math.Max(1, doc.CaretColumn);
        editor.ScrollToLine(line);
    }

    private void UpdatePaneHeaders()
    {
        if (!_isSplitMode) return;
        LeftPaneActiveBar.IsVisible = !_isRightPaneActive;
        RightPaneActiveBar.IsVisible = _isRightPaneActive;
        LeftPaneTitleText.Text = _leftDoc is null ? string.Empty : (_leftDoc.IsDirty ? $"*{_leftDoc.DisplayTitle}" : _leftDoc.DisplayTitle);
        RightPaneTitleText.Text = _rightDoc is null ? string.Empty : (_rightDoc.IsDirty ? $"*{_rightDoc.DisplayTitle}" : _rightDoc.DisplayTitle);

        _suppressUiEvents = true;
        try
        {
            PopulatePaneCombo(LeftPaneTabCombo, _leftDoc);
            PopulatePaneCombo(RightPaneTabCombo, _rightDoc);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void PopulatePaneCombo(ComboBox combo, ScriptDocument? selected)
    {
        combo.Items.Clear();
        var selIdx = -1;
        for (var i = 0; i < _documents.Count; i++)
        {
            var d = _documents[i];
            combo.Items.Add(new ComboBoxItem { Content = d.IsDirty ? $"*{d.DisplayTitle}" : d.DisplayTitle, Tag = d });
            if (ReferenceEquals(d, selected)) selIdx = i;
        }
        combo.SelectedIndex = selIdx;
    }

    private void OnLeftPaneTabComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || LeftPaneTabCombo.SelectedItem is not ComboBoxItem { Tag: ScriptDocument picked }) return;
        if (ReferenceEquals(picked, _rightDoc))
        {
            (_leftDoc, _rightDoc) = (_rightDoc, _leftDoc);
        }
        else
        {
            _leftDoc = picked;
        }
        _isRightPaneActive = false;
        _activeDoc = _leftDoc!;
        // Defer ComboBox repopulation until after SelectionChanged finishes so Avalonia never clears active popup items mid-event.
        Dispatcher.UIThread.Post(() => SyncEditorPanesFromState());
    }

    private void OnRightPaneTabComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || RightPaneTabCombo.SelectedItem is not ComboBoxItem { Tag: ScriptDocument picked }) return;
        if (ReferenceEquals(picked, _leftDoc))
        {
            (_leftDoc, _rightDoc) = (_rightDoc, _leftDoc);
        }
        else
        {
            _rightDoc = picked;
        }
        _isRightPaneActive = true;
        _activeDoc = _rightDoc!;
        Dispatcher.UIThread.Post(() => SyncEditorPanesFromState());
    }

    private void OnCloseSplitClicked(object? sender, RoutedEventArgs e) => ExitSplitMode();

    private void ExitSplitMode()
    {
        if (!_isSplitMode) return;
        _isSplitMode = false;
        _isRightPaneActive = false;
        _leftDoc = _activeDoc;
        _rightDoc = null;
        SyncEditorPanesFromState();
        ScriptEditor.Focus();
    }

    private void OpenDocumentInRightPane(ScriptDocument doc)
    {
        if (ReferenceEquals(doc, _leftDoc) && _documents.Count < 2)
        {
            _untitledCounter++;
            var fresh = new ScriptDocument($"Untitled {_untitledCounter}.vpy", string.Empty);
            _documents.Add(fresh);
            _rightDoc = fresh;
        }
        else if (ReferenceEquals(doc, _leftDoc))
        {
            _rightDoc = _documents.First(d => !ReferenceEquals(d, _leftDoc));
        }
        else
        {
            _leftDoc ??= _activeDoc;
            _rightDoc = doc;
        }
        _isSplitMode = true;
        _isRightPaneActive = true;
        _activeDoc = _rightDoc;
        SyncEditorPanesFromState();
        SecondaryEditor.Focus();
    }

    private void OnPaneTextChanged(bool isRight)
    {
        if (_suppressUiEvents) return;
        var doc = isRight ? _rightDoc : _leftDoc;
        var editor = isRight ? SecondaryEditor : ScriptEditor;
        if (doc is null) return;

        var wasDirty = doc.IsDirty;
        var text = editor.Text ?? string.Empty;
        doc.Content = text;
        var dirty = doc.IsDirty;
        if (dirty != wasDirty)
        {
            if (ReferenceEquals(doc, _activeDoc))
            {
                Title = dirty ? $"*{doc.DisplayTitle} — VSScope" : $"{doc.DisplayTitle} — VSScope";
            }
            UpdatePaneHeaders();
            RebuildTabStrip();
        }
        if (ReferenceEquals(doc, _activeDoc))
        {
            UpdateUndoRedoState();
            UpdateCursorIndicator();
            UpdateSignatureHelp(editor, text);
            _pipelineDebounceTimer.Stop();
            _pipelineDebounceTimer.Start();
            _diagDebounceTimer.Stop();
            _diagDebounceTimer.Start();
        }
        ScheduleWorkspaceSessionSave();
    }

    private void UpdateCursorIndicator()
    {
        var editor = ActiveEditor;
        var loc = editor.TextArea.Caret.Location;
        var lines = editor.Document?.LineCount ?? 0;
        var chars = editor.Document?.TextLength ?? 0;
        CursorPosText.Text = L.T(
            $"行 {loc.Line}, 列 {loc.Column} · {lines} 行 · {chars} 字符",
            $"Ln {loc.Line}, Col {loc.Column} · {lines} lines · {chars} chars");
    }

    private void UpdateSignatureHelp(AvaloniaEdit.TextEditor editor, string? precomputedText = null)
    {
        if (!_settings.ShowSignatureHelp || _pluginCatalog.Count == 0)
        {
            SignatureHelpBorder.IsVisible = false;
            return;
        }
        // Never churn signature help visibility while user is dragging / holding a text selection.
        if (editor.SelectionLength > 0)
        {
            return;
        }
        var sig = CompletionHelper.QuerySignatureHelp(precomputedText ?? editor.Text ?? string.Empty, editor.CaretOffset, _pluginCatalog);
        if (sig is null)
        {
            SignatureHelpBorder.IsVisible = false;
            return;
        }

        var fnHead = $"{sig.FullName}(";
        var prefix = fnHead;
        var active = string.Empty;
        var suffix = ")";
        if (sig.Parameters.Count > 0)
        {
            var idx = Math.Clamp(sig.ActiveParameterIndex, 0, sig.Parameters.Count - 1);
            if (idx > 0)
            {
                var before = sig.Parameters.Take(idx).ToList();
                var fullPrefix = fnHead + string.Join(", ", before) + ", ";
                const int maxPrefixChars = 72;
                if (fullPrefix.Length <= maxPrefixChars)
                {
                    prefix = fullPrefix;
                }
                else
                {
                    var kept = new List<string>();
                    var budget = Math.Max(16, maxPrefixChars - fnHead.Length - 6);
                    var used = 0;
                    for (var k = before.Count - 1; k >= 0; k--)
                    {
                        var addLen = before[k].Length + (kept.Count > 0 ? 2 : 0);
                        if (kept.Count > 0 && used + addLen > budget) break;
                        kept.Add(before[k]);
                        used += addLen;
                    }
                    kept.Reverse();
                    prefix = kept.Count < before.Count
                        ? $"{fnHead}..., {string.Join(", ", kept)}, "
                        : fullPrefix;
                }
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

        SignaturePrefixRun.Text = prefix;
        SignatureActiveParamRun.Text = active;
        SignatureSuffixRun.Text = suffix;
        SignatureHelpBorder.IsVisible = true;
    }

    private void SortPinnedTabsFirst()
    {
        var pinned = _documents.Where(static d => d.IsPinned).ToList();
        var regular = _documents.Where(static d => !d.IsPinned).ToList();
        _documents.Clear();
        _documents.AddRange(pinned);
        _documents.AddRange(regular);
    }

    private void RebuildTabStrip()
    {
        DisposeResourceSubscriptions(_tabStripSubscriptions);
        TabStripPanel.Children.Clear();
        var (pinnedWidth, regularWidth) = ComputeChromeTabWidths();
        _lastCompactInactiveTabs = regularWidth < 104.0;
        Button? activeTabBtn = null;

        for (var i = 0; i < _documents.Count; i++)
        {
            var doc = _documents[i];
            var isSelected = ReferenceEquals(doc, _activeDoc);
            var isLeft = _isSplitMode && ReferenceEquals(doc, _leftDoc);
            var isRight = _isSplitMode && ReferenceEquals(doc, _rightDoc);
            var isCompanion = (isLeft || isRight) && !isSelected;

            if (i > 0)
            {
                var prevSelected = ReferenceEquals(_documents[i - 1], _activeDoc);
                var divider = new Border
                {
                    Width = 1,
                    Height = 14,
                    Margin = new Thickness(1, 0),
                    Opacity = isSelected || prevSelected ? 0.0 : 0.65,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    IsHitTestVisible = false
                };
                _tabStripSubscriptions.Add(divider.Bind(Border.BackgroundProperty, this.GetResourceObservable("CardBorderBrush")));
                TabStripPanel.Children.Add(divider);
            }

            var tabWidth = doc.IsPinned ? pinnedWidth : regularWidth;
            var showClose = !doc.IsPinned && (isSelected || tabWidth >= 104.0);

            var prefixPanel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            if (isLeft || isRight)
            {
                var splitTag = new TextBlock
                {
                    Text = isLeft ? "L" : "R",
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                _tabStripSubscriptions.Add(splitTag.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(isSelected ? "AppAccentBrush" : "SubtleTextBrush")));
                prefixPanel.Children.Add(splitTag);
            }
            if (doc.IsPinned)
            {
                var pinIcon = new FluentAvalonia.UI.Controls.SymbolIcon
                {
                    Symbol = FluentAvalonia.UI.Controls.Symbol.Pin,
                    FontSize = 11,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                _tabStripSubscriptions.Add(pinIcon.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, this.GetResourceObservable("SubtleTextBrush")));
                prefixPanel.Children.Add(pinIcon);
            }
            if (doc.IsDirty)
            {
                var dirtyDot = new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                _tabStripSubscriptions.Add(dirtyDot.Bind(Border.BackgroundProperty, this.GetResourceObservable("AppWarningBrush")));
                prefixPanel.Children.Add(dirtyDot);
            }

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 5,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            if (prefixPanel.Children.Count > 0)
            {
                Grid.SetColumn(prefixPanel, 0);
                headerGrid.Children.Add(prefixPanel);
            }

            var titleBlock = new TextBlock
            {
                Text = doc.DisplayTitle,
                FontSize = 12,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            _tabStripSubscriptions.Add(titleBlock.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(isSelected ? "TextFillColorPrimaryBrush" : "SubtleTextBrush")));
            Grid.SetColumn(titleBlock, 1);
            headerGrid.Children.Add(titleBlock);

            if (showClose)
            {
                var closeIcon = new PathIcon
                {
                    Data = this.FindResource("IconDismiss") as StreamGeometry,
                    Width = 8.5,
                    Height = 8.5
                };
                var closeBtn = new Button
                {
                    Content = closeIcon,
                    Width = 18,
                    Height = 18,
                    MinWidth = 18,
                    MinHeight = 18,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(5),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                closeBtn.Classes.Add("subtle");
                closeBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    RunSafe(() => CloseDocumentAsync(doc), L.T("关闭标签页失败", "Failed to close tab"));
                };
                Grid.SetColumn(closeBtn, 2);
                headerGrid.Children.Add(closeBtn);
            }

            var capturedDoc = doc;
            var tabContent = new Grid { RowDefinitions = new RowDefinitions("*,2") };
            Grid.SetRow(headerGrid, 0);
            tabContent.Children.Add(headerGrid);
            if (isSelected)
            {
                var indicator = new Border
                {
                    Height = 2,
                    CornerRadius = new CornerRadius(1),
                    Margin = new Thickness(12, 0, 12, 0)
                };
                _tabStripSubscriptions.Add(indicator.Bind(Border.BackgroundProperty, this.GetResourceObservable("AppAccentBrush")));
                Grid.SetRow(indicator, 1);
                tabContent.Children.Add(indicator);
            }

            var tabBtn = new Button
            {
                Tag = doc.IsPinned ? "pinned" : "regular",
                Content = tabContent,
                Width = tabWidth,
                Height = 30,
                MinHeight = 30,
                Padding = new Thickness(10, 2, showClose ? 5 : 10, 0),
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
                CornerRadius = new CornerRadius(7),
                BorderThickness = isSelected || isCompanion ? new Thickness(1) : new Thickness(0),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent
            };
            if (isSelected || isCompanion)
            {
                _tabStripSubscriptions.Add(tabBtn.Bind(Button.BorderBrushProperty, this.GetResourceObservable(isSelected ? "BorderControlBrush" : "BorderSubtleBrush")));
                _tabStripSubscriptions.Add(tabBtn.Bind(Button.BackgroundProperty, this.GetResourceObservable(isSelected ? "CardBrush" : "CardAltBrush")));
            }
            tabBtn.Click += (_, _) => SwitchDocument(capturedDoc);
            tabBtn.DoubleTapped += (_, ev) =>
            {
                ev.Handled = true;
                if (!capturedDoc.IsPinned)
                {
                    RunSafe(() => CloseDocumentAsync(capturedDoc), L.T("关闭标签页失败", "Failed to close tab"));
                }
            };
            tabBtn.PointerPressed += (_, ev) =>
            {
                if (ev.GetCurrentPoint(tabBtn).Properties.IsMiddleButtonPressed && !capturedDoc.IsPinned)
                {
                    ev.Handled = true;
                    RunSafe(() => CloseDocumentAsync(capturedDoc), L.T("关闭标签页失败", "Failed to close tab"));
                }
            };
            if (isSelected) activeTabBtn = tabBtn;

            var tabFlyout = new MenuFlyout();
            var splitItem = new MenuItem
            {
                Header = _isSplitMode && ReferenceEquals(capturedDoc, _rightDoc)
                    ? L.T("退出双栏分屏", "Exit Side-by-Side Split")
                    : L.T("在右侧分屏打开", "Open Side-by-Side (Right Pane)")
            };
            splitItem.Click += (_, _) =>
            {
                if (_isSplitMode && ReferenceEquals(capturedDoc, _rightDoc)) ExitSplitMode();
                else OpenDocumentInRightPane(capturedDoc);
            };
            var pinItem = new MenuItem { Header = capturedDoc.IsPinned ? L.T("取消置顶", "Unpin Tab") : L.T("置顶标签页", "Pin Tab") };
            pinItem.Click += (_, _) =>
            {
                capturedDoc.IsPinned = !capturedDoc.IsPinned;
                SortPinnedTabsFirst();
                RebuildTabStrip();
                ScheduleWorkspaceSessionSave();
            };
            var closeItem = new MenuItem { Header = L.T("关闭标签页 (Ctrl+W)", "Close Tab (Ctrl+W)"), IsEnabled = !capturedDoc.IsPinned };
            closeItem.Click += (_, _) => RunSafe(() => CloseDocumentAsync(capturedDoc), L.T("关闭标签页失败", "Failed to close tab"));
            var closeOthersItem = new MenuItem { Header = L.T("关闭其他未置顶标签", "Close Other Tabs"), IsEnabled = _documents.Count > 1 };
            closeOthersItem.Click += (_, _) => RunSafe(() => CloseOtherDocumentsAsync(capturedDoc), L.T("关闭标签页失败", "Failed to close tabs"));
            tabFlyout.Items.Add(splitItem);
            tabFlyout.Items.Add(pinItem);
            tabFlyout.Items.Add(closeItem);
            tabFlyout.Items.Add(closeOthersItem);
            if (_closedTabs.Count > 0)
            {
                var reopenItem = new MenuItem { Header = L.T("重新打开关闭的标签页 (Ctrl+Shift+T)", "Reopen Closed Tab (Ctrl+Shift+T)") };
                reopenItem.Click += (_, _) => ReopenLastClosedTab();
                tabFlyout.Items.Add(reopenItem);
            }
            if (!string.IsNullOrWhiteSpace(capturedDoc.FilePath))
            {
                tabFlyout.Items.Add(new Separator());
                var copyPathItem = new MenuItem { Header = L.T("复制完整路径", "Copy File Path") };
                copyPathItem.Click += (_, _) => RunSafe(async () =>
                {
                    if (Clipboard is not null) await Clipboard.SetTextAsync(capturedDoc.FilePath);
                }, L.T("复制路径失败", "Failed to copy path"));
                var revealItem = new MenuItem { Header = L.T("打开所在文件夹", "Open Containing Folder") };
                revealItem.Click += (_, _) => RevealInFolder(capturedDoc.FilePath);
                tabFlyout.Items.Add(copyPathItem);
                tabFlyout.Items.Add(revealItem);
            }
            tabBtn.ContextFlyout = tabFlyout;
            var tipHeader = capturedDoc.FilePath ?? capturedDoc.DisplayTitle;
            ToolTip.SetTip(tabBtn, $"{tipHeader}\n{L.T("双击或中键关闭 · 右键分屏或置顶", "Double-click or middle-click to close · Right-click for split/pin")}");
            TabStripPanel.Children.Add(tabBtn);
        }

        if (activeTabBtn is not null)
        {
            var target = activeTabBtn;
            Dispatcher.UIThread.Post(() => target.BringIntoView(), DispatcherPriority.Loaded);
        }
    }

    private (double PinnedWidth, double RegularWidth) ComputeChromeTabWidths()
    {
        var winChrome = OperatingSystem.IsWindows();
        var reserved = winChrome ? 330.0 : 184.0;
        var w = Bounds.Width > 0 ? Bounds.Width : Width;
        var avail = Math.Max(160.0, w - reserved);

        var pinnedCount = _documents.Count(static d => d.IsPinned);
        var regularCount = _documents.Count - pinnedCount;
        var sepWidth = Math.Max(0, _documents.Count - 1) * 3.0;
        var usable = Math.Max(80.0, avail - sepWidth);

        const double maxPinned = 112.0;
        const double minPinned = 58.0;
        const double maxRegular = 196.0;
        const double minRegular = 84.0;

        if (regularCount == 0)
        {
            var pw = pinnedCount > 0 ? Math.Clamp(usable / pinnedCount, minPinned, maxPinned) : maxPinned;
            return (pw, maxRegular);
        }

        var pinnedDesired = pinnedCount * maxPinned;
        double pinnedW = maxPinned;
        if (pinnedCount > 0 && usable - pinnedDesired < regularCount * minRegular)
        {
            pinnedW = Math.Clamp((usable - regularCount * minRegular) / pinnedCount, minPinned, maxPinned);
        }
        var regAvail = Math.Max(0.0, usable - pinnedCount * pinnedW);
        var regW = Math.Clamp(regAvail / regularCount, minRegular, maxRegular);
        return (pinnedW, regW);
    }

    private void OnTabStripPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (TabStripScroll.Extent.Width <= TabStripScroll.Viewport.Width + 1) return;
        var delta = (Math.Abs(e.Delta.X) > 0.01 ? e.Delta.X : e.Delta.Y) * -64.0;
        var nextX = Math.Clamp(TabStripScroll.Offset.X + delta, 0, Math.Max(0, TabStripScroll.Extent.Width - TabStripScroll.Viewport.Width));
        TabStripScroll.Offset = new Vector(nextX, TabStripScroll.Offset.Y);
        e.Handled = true;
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
        DisposeResourceSubscriptions(_pipelineSubscriptions);
        PipelineNodesPanel.Children.Clear();
        PipelineStripBorder.IsVisible = nodes.Count > 0;

        var monoFont = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;

        var activeNodes = nodes.Where(static n => !n.IsBypassed).ToList();
        var sourceNode = activeNodes.FirstOrDefault();

        for (var i = 0; i < nodes.Count; i++)
        {
            if (i > 0)
            {
                var sep = new PathIcon
                {
                    Data = this.FindResource("IconChevronRight") as StreamGeometry,
                    Width = 9,
                    Height = 9,
                    Opacity = 0.55,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(1, 0)
                };
                _pipelineSubscriptions.Add(sep.Bind(PathIcon.ForegroundProperty, this.GetResourceObservable("MutedTextBrush")));
                PipelineNodesPanel.Children.Add(sep);
            }

            var captured = nodes[i];
            var activeIdx = captured.IsBypassed ? -1 : activeNodes.IndexOf(captured);
            var chipInner = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            if (captured.IsOutputTarget && !captured.IsBypassed)
            {
                var dot = new Border
                {
                    Width = 5,
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                _pipelineSubscriptions.Add(dot.Bind(Border.BackgroundProperty, this.GetResourceObservable("AppAccentBrush")));
                chipInner.Children.Add(dot);
            }
            var labelBlock = new TextBlock
            {
                Text = captured.Name,
                FontSize = 11.5,
                FontFamily = monoFont,
                FontWeight = captured.IsOutputTarget ? FontWeight.SemiBold : FontWeight.Normal,
                Opacity = captured.IsBypassed ? 0.45 : 1.0,
                TextDecorations = captured.IsBypassed ? TextDecorations.Strikethrough : null
            };
            if (captured.IsOutputTarget && !captured.IsBypassed)
            {
                _pipelineSubscriptions.Add(labelBlock.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("AppAccentBrush")));
            }
            chipInner.Children.Add(labelBlock);

            var chip = new Button { Content = chipInner };
            chip.Classes.Add("chip");
            if (captured.IsOutputTarget && !captured.IsBypassed)
            {
                _pipelineSubscriptions.Add(chip.Bind(Button.BorderBrushProperty, this.GetResourceObservable("AppAccentBorderBrush")));
            }
            ToolTip.SetTip(chip, captured.IsBypassed
                ? L.T(
                    $"第 {captured.LineNumber} 行（已旁路禁用）· {captured.Summary}\n左键：跳转行 · 右键：恢复启用或查看选项",
                    $"Line {captured.LineNumber} (Bypassed) · {captured.Summary}\nClick: jump to line · Right-click: re-enable or actions")
                : L.T(
                    $"第 {captured.LineNumber} 行 · {captured.Summary}\n左键：跳转行 · 中键：预览此节点 · 右键：A/B 对比、旁路、设为主输出等",
                    $"Line {captured.LineNumber} · {captured.Summary}\nClick: jump · Middle-click: preview · Right-click: A/B compare, bypass, set output"));
            chip.Click += (_, _) => JumpToEditorLine(captured.LineNumber);
            chip.PointerPressed += (_, ev) =>
            {
                if (!captured.IsBypassed && ev.GetCurrentPoint(chip).Properties.IsMiddleButtonPressed)
                {
                    ev.Handled = true;
                    RunSafe(() => EvaluateNodeAsync(captured), L.T("预览节点失败", "Node preview failed"));
                }
            };

            // Lazy-populate the context flyout on Opening to avoid O(N^2) MenuItem allocations on every node rebuild.
            var flyout = new MenuFlyout();
            var capturedActiveNodes = activeNodes;
            var capturedSourceNode = sourceNode;
            var capturedActiveIdx = activeIdx;
            flyout.Opening += (_, _) => PopulatePipelineNodeFlyout(flyout, captured, capturedActiveNodes, capturedSourceNode, capturedActiveIdx);
            chip.ContextFlyout = flyout;
            PipelineNodesPanel.Children.Add(chip);
        }
    }

    private void PopulatePipelineNodeFlyout(
        MenuFlyout flyout,
        PipelineNode captured,
        List<PipelineNode> activeNodes,
        PipelineNode? sourceNode,
        int activeIdx)
    {
        flyout.Items.Clear();

        var previewItem = new MenuItem
        {
            Header = L.T($"预览节点 '{captured.Name}'", $"Preview '{captured.Name}'"),
            Icon = new FluentAvalonia.UI.Controls.SymbolIcon { Symbol = FluentAvalonia.UI.Controls.Symbol.Play, FontSize = 13 },
            IsEnabled = !captured.IsBypassed
        };
        previewItem.Click += (_, _) => RunSafe(() => EvaluateNodeAsync(captured), L.T("预览节点失败", "Node preview failed"));
        flyout.Items.Add(previewItem);

        var comparePrevItem = new MenuItem
        {
            Header = L.T($"与上一节点前后 A/B 对比（卷帘）", $"Compare vs Previous (Wipe)"),
            Icon = new FluentAvalonia.UI.Controls.SymbolIcon { Symbol = FluentAvalonia.UI.Controls.Symbol.TwoPage, FontSize = 13 },
            IsEnabled = activeIdx > 0
        };
        comparePrevItem.Click += (_, _) => RunSafe(() => CompareNodeWithPreviousAsync(captured), L.T("对比节点失败", "Node comparison failed"));
        flyout.Items.Add(comparePrevItem);

        if (sourceNode is not null && activeIdx >= 2)
        {
            var srcCaptured = sourceNode;
            var compareSourceItem = new MenuItem
            {
                Header = L.T($"与源节点 '{srcCaptured.Name}' A/B 对比（卷帘）", $"Compare vs Source '{srcCaptured.Name}' (Wipe)"),
                Icon = new FluentAvalonia.UI.Controls.SymbolIcon { Symbol = FluentAvalonia.UI.Controls.Symbol.Switch, FontSize = 13 }
            };
            compareSourceItem.Click += (_, _) => RunSafe(() => CompareTwoNodesAsync(srcCaptured, captured), L.T("对比节点失败", "Node comparison failed"));
            flyout.Items.Add(compareSourceItem);
        }

        if (!captured.IsBypassed && activeNodes.Count >= 2)
        {
            var compareWithMenu = new MenuItem
            {
                Header = L.T("与指定节点 A/B 对比", "Compare With Node...")
            };
            foreach (var other in activeNodes)
            {
                if (other == captured) continue;
                var otherCaptured = other;
                var otherItem = new MenuItem
                {
                    Header = L.T($"{otherCaptured.Name} (第 {otherCaptured.LineNumber} 行)  vs  {captured.Name}", $"{otherCaptured.Name} (L{otherCaptured.LineNumber})  vs  {captured.Name}")
                };
                otherItem.Click += (_, _) => RunSafe(() => CompareTwoNodesAsync(otherCaptured, captured), L.T("对比节点失败", "Node comparison failed"));
                compareWithMenu.Items.Add(otherItem);
            }
            if (compareWithMenu.Items.Count > 0)
            {
                flyout.Items.Add(compareWithMenu);
            }
        }

        flyout.Items.Add(new Separator());

        var scriptAbItem = new MenuItem
        {
            Header = SmartScriptEditor.IsBeforeAfterCompareEnabled(_activeDoc.Content)
                ? L.T("关闭脚本内前后 A/B 对比", "Disable Script Before/After Compare")
                : L.T($"开启脚本内前后 A/B 对比 ({captured.Name})", $"Enable Script Before/After Compare ({captured.Name})"),
            IsEnabled = !captured.IsBypassed && activeNodes.Count >= 2
        };
        scriptAbItem.Click += (_, _) => RunSafe(async () =>
        {
            var res = SmartScriptEditor.ToggleBeforeAfterCompare(_activeDoc.Content, captured.LineNumber);
            var enabled = SmartScriptEditor.IsBeforeAfterCompareEnabled(res.UpdatedScript);
            ApplySmartEditResult(res, enabled
                ? L.T($"已开启滤镜前后对比 ({res.ResolvedVariableName})。", $"Enabled Before/After Compare ({res.ResolvedVariableName}).")
                : L.T("已恢复原始脚本输出。", "Restored original script outputs."));
            await EvaluateAndRenderAsync(enableCompareWipe: enabled);
        }, L.T("切换脚本前后对比失败", "Failed to toggle before/after compare"));
        flyout.Items.Add(scriptAbItem);

        var bypassItem = new MenuItem
        {
            Header = captured.IsBypassed
                ? L.T($"恢复启用节点 '{captured.Name}'", $"Re-enable Node '{captured.Name}'")
                : L.T($"旁路节点 '{captured.Name}'", $"Bypass Node '{captured.Name}'"),
            Icon = new FluentAvalonia.UI.Controls.SymbolIcon
            {
                Symbol = captured.IsBypassed ? FluentAvalonia.UI.Controls.Symbol.Accept : FluentAvalonia.UI.Controls.Symbol.Cancel,
                FontSize = 13
            },
            IsEnabled = captured.IsBypassed || activeIdx > 0
        };
        bypassItem.Click += (_, _) => RunSafe(async () =>
        {
            var wasBypassed = captured.IsBypassed;
            var res = SmartScriptEditor.ToggleBypassNode(_activeDoc.Content, captured);
            ApplySmartEditResult(res, wasBypassed
                ? L.T($"已恢复启用节点 '{captured.Name}'。", $"Re-enabled node '{captured.Name}'.")
                : L.T($"已旁路节点 '{captured.Name}'。", $"Bypassed node '{captured.Name}'."));
            if (_previewWindow is not null) await EvaluateAndRenderAsync();
        }, L.T("切换节点旁路状态失败", "Failed to toggle node bypass"));
        flyout.Items.Add(bypassItem);

        var setOutputItem = new MenuItem
        {
            Header = L.T("设为主输出 (set_output(0))", "Set as Primary Output (set_output(0))"),
            Icon = new FluentAvalonia.UI.Controls.SymbolIcon { Symbol = FluentAvalonia.UI.Controls.Symbol.Pin, FontSize = 13 },
            IsEnabled = !captured.IsBypassed && !captured.IsOutputTarget
        };
        setOutputItem.Click += (_, _) => RunSafe(async () =>
        {
            var res = SmartScriptEditor.SetNodeAsPrimaryOutput(_activeDoc.Content, captured);
            ApplySmartEditResult(res, L.T($"已将 '{captured.Name}' 设为主输出 (0)。", $"Set '{captured.Name}' as primary output (0)."));
            if (_previewWindow is not null) await EvaluateAndRenderAsync();
        }, L.T("设置主输出失败", "Failed to set primary output"));
        flyout.Items.Add(setOutputItem);

        flyout.Items.Add(new Separator());

        var copyNameItem = new MenuItem
        {
            Header = L.T($"复制变量名 '{captured.Name}'", $"Copy Variable '{captured.Name}'"),
            Icon = new FluentAvalonia.UI.Controls.SymbolIcon { Symbol = FluentAvalonia.UI.Controls.Symbol.Copy, FontSize = 13 }
        };
        copyNameItem.Click += (_, _) => RunSafe(async () =>
        {
            if (Clipboard is not null)
            {
                await Clipboard.SetTextAsync(captured.Name);
                StatusText.Text = L.T($"已复制变量名 '{captured.Name}'。", $"Copied variable '{captured.Name}'.");
            }
        }, L.T("复制变量名失败", "Failed to copy variable name"));
        flyout.Items.Add(copyNameItem);

        var jumpItem = new MenuItem { Header = L.T($"跳转到第 {captured.LineNumber} 行", $"Jump to Line {captured.LineNumber}") };
        jumpItem.Click += (_, _) => JumpToEditorLine(captured.LineNumber);
        flyout.Items.Add(jumpItem);
    }

    private void SwitchDocument(ScriptDocument doc)
    {
        _completionWindow?.Close();
        if (_isSplitMode)
        {
            if (ReferenceEquals(doc, _leftDoc))
            {
                SetActivePane(isRight: false);
                ScriptEditor.Focus();
                return;
            }
            if (ReferenceEquals(doc, _rightDoc))
            {
                SetActivePane(isRight: true);
                SecondaryEditor.Focus();
                return;
            }
            if (_isRightPaneActive)
            {
                _rightDoc = doc;
            }
            else
            {
                _leftDoc = doc;
            }
            _activeDoc = doc;
            SyncEditorPanesFromState();
            return;
        }

        if (ReferenceEquals(doc, _activeDoc)) return;
        _activeDoc = doc;
        _leftDoc = doc;
        SyncEditorPanesFromState();
    }

    private async Task<bool> CloseDocumentAsync(ScriptDocument doc)
    {
        if (_isClosing || _allowForceClose || _closingTabPrompt || doc.IsPinned) return false;
        var discarded = false;
        if (doc.IsDirty)
        {
            _closingTabPrompt = true;
            try
            {
                SwitchDocument(doc);
                var dlg = new ConfirmSaveDialog(doc.DisplayTitle);
                await dlg.ShowDialog(this);
                if (dlg.Choice == SavePromptChoice.Cancel) return false;
                if (dlg.Choice == SavePromptChoice.Save && !await SaveDocumentAsync(doc, forceSaveAs: false)) return false;
                if (dlg.Choice == SavePromptChoice.Discard) discarded = true;
            }
            finally
            {
                _closingTabPrompt = false;
            }
        }

        var idx = _documents.IndexOf(doc);
        if (idx < 0) return false;
        if (_isEvaluating && ReferenceEquals(_evaluatingDoc, doc))
        {
            AbortActiveEvaluation(L.T(
                $"已关闭 {doc.DisplayTitle} 并中止其脚本执行。",
                $"Closed {doc.DisplayTitle} and aborted script execution."));
        }
        if (ReferenceEquals(_stickyPreviewTarget?.Document, doc)) _stickyPreviewTarget = null;
        if (ReferenceEquals(_quickCompareState?.Doc, doc)) _quickCompareState = null;
        if (ReferenceEquals(_previewBoundDoc, doc)) _previewBoundDoc = null;
        if (doc.FilePath is null) ScriptSessionStore.RemoveKey($"tab:{doc.Id}");
        _tabDocuments.Remove(doc);
        _documents.RemoveAt(idx);

        // Chrome-like tab behavior: closing the last remaining tab closes the application cleanly.
        if (_documents.Count == 0)
        {
            _leftDoc = null;
            _rightDoc = null;
            _isSplitMode = false;
            _isRightPaneActive = false;
            _allowForceClose = true;
            Close();
            return true;
        }

        var restoredContent = discarded ? doc.SavedContent : doc.Content;
        if (!string.IsNullOrWhiteSpace(doc.FilePath) || !string.IsNullOrWhiteSpace(restoredContent))
        {
            var closedCopy = new ScriptDocument(doc.Title, restoredContent, doc.FilePath, doc.Id, doc.SavedContent)
            {
                ActiveOutputIndex = doc.ActiveOutputIndex,
                CurrentFrame = doc.CurrentFrame,
                CaretLine = doc.CaretLine,
                CaretColumn = doc.CaretColumn
            };
            _closedTabs.Add(closedCopy);
            if (_closedTabs.Count > 20)
            {
                _closedTabs.RemoveAt(0);
            }
        }

        if (_isSplitMode)
        {
            if (ReferenceEquals(_leftDoc, doc))
            {
                _leftDoc = _documents.FirstOrDefault(d => !ReferenceEquals(d, _rightDoc)) ?? _documents[0];
            }
            if (ReferenceEquals(_rightDoc, doc))
            {
                _rightDoc = _documents.FirstOrDefault(d => !ReferenceEquals(d, _leftDoc));
            }
            if (_rightDoc is null || ReferenceEquals(_leftDoc, _rightDoc))
            {
                _isSplitMode = false;
                _isRightPaneActive = false;
            }
            _activeDoc = _isSplitMode && _isRightPaneActive && _rightDoc is not null ? _rightDoc : (_leftDoc ?? _documents[0]);
            SyncEditorPanesFromState();
        }
        else if (ReferenceEquals(_activeDoc, doc))
        {
            _activeDoc = _documents[Math.Clamp(idx - 1, 0, _documents.Count - 1)];
            _leftDoc = _activeDoc;
            SyncEditorPanesFromState();
        }
        else
        {
            RebuildTabStrip();
            ScheduleWorkspaceSessionSave();
        }
        return true;
    }

    private void ReopenLastClosedTab()
    {
        if (_isClosing || _closedTabs.Count == 0) return;
        var last = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);

        if (!string.IsNullOrWhiteSpace(last.FilePath))
        {
            var existing = _documents.FirstOrDefault(d => string.Equals(d.FilePath, last.FilePath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                SwitchDocument(existing);
                return;
            }
            if (File.Exists(last.FilePath))
            {
                try
                {
                    var disk = File.ReadAllText(last.FilePath);
                    last = new ScriptDocument(Path.GetFileName(last.FilePath), disk, last.FilePath)
                    {
                        LastDiskWriteUtc = File.GetLastWriteTimeUtc(last.FilePath),
                        ActiveOutputIndex = last.ActiveOutputIndex,
                        CurrentFrame = last.CurrentFrame,
                        CaretLine = last.CaretLine,
                        CaretColumn = last.CaretColumn
                    };
                }
                catch { }
            }
        }

        _documents.Add(last);
        SortPinnedTabsFirst();
        SwitchDocument(last);
        StatusText.Text = L.T($"已重新打开标签页：{last.DisplayTitle}", $"Reopened tab: {last.DisplayTitle}");
    }

    private async Task CloseOtherDocumentsAsync(ScriptDocument keep)
    {
        foreach (var doc in _documents.Where(d => !ReferenceEquals(d, keep) && !d.IsPinned).ToList())
        {
            if (!await CloseDocumentAsync(doc)) break;
        }
    }

    private void PersistRecentFile(string path) => PersistRecentFiles([path]);

    private void PersistRecentFiles(IEnumerable<string> paths)
    {
        var updated = _settings;
        foreach (var p in paths)
        {
            updated = AppSettingsStore.AddRecentFile(updated, p);
        }
        _settings = updated;
        var snapshot = _settings;
        _ = Task.Run(() => { try { AppSettingsStore.Save(snapshot); } catch { } });
        if (OpenSplitButton.Flyout is MenuFlyout openFlyout) PopulateOpenMenu(openFlyout);
    }

    private void PopulateOpenMenu(MenuFlyout flyout)
    {
        flyout.Items.Clear();

        var openFileItem = new MenuItem { Header = L.T("打开文件... (Ctrl+O)", "Open File... (Ctrl+O)") };
        openFileItem.Click += OnOpenClicked;
        flyout.Items.Add(openFileItem);

        // Do not call synchronous File.Exists on UI thread (offline UNC/network shares can freeze for seconds).
        var recents = (_settings.RecentFiles ?? []).Where(static p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (recents.Count > 0)
        {
            flyout.Items.Add(new Separator());
            foreach (var path in recents)
            {
                var captured = path;
                var item = new MenuItem { Header = Path.GetFileName(captured) };
                ToolTip.SetTip(item, captured);
                item.Click += (_, _) => RunSafe(() => OpenLocalPathAsync(captured, autoEvaluateScript: false), L.T("打开最近文件失败", "Failed to open recent file"));
                flyout.Items.Add(item);
            }
            flyout.Items.Add(new Separator());
            var clearItem = new MenuItem { Header = L.T("清空最近文件", "Clear Recent Files") };
            clearItem.Click += (_, _) =>
            {
                _settings = _settings with { RecentFiles = [] };
                try { AppSettingsStore.Save(_settings); } catch { }
                PopulateOpenMenu(flyout);
            };
            flyout.Items.Add(clearItem);
        }
    }

    private bool OpenOrCreateTab(string title, string content, string? filePath, bool replaceActiveBlank = true)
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
        if (replaceActiveBlank
            && _activeDoc is { IsPinned: false, FilePath: null, IsDirty: false } blank
            && string.IsNullOrWhiteSpace(blank.Content))
        {
            var blankIdx = _documents.IndexOf(blank);
            if (blankIdx >= 0)
            {
                _tabDocuments.Remove(blank);
                _documents[blankIdx] = doc;
                if (ReferenceEquals(_leftDoc, blank)) _leftDoc = doc;
                if (ReferenceEquals(_rightDoc, blank)) _rightDoc = doc;
                _activeDoc = doc;
                SyncEditorPanesFromState();
                return true;
            }
        }
        _documents.Add(doc);
        SwitchDocument(doc);
        return true;
    }

    private void OnNewTabClicked(object? sender, RoutedEventArgs e)
    {
        _untitledCounter++;
        OpenOrCreateTab($"Untitled {_untitledCounter}.vpy", string.Empty, null, replaceActiveBlank: false);
    }

    private void OnOpenClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("打开 VapourSynth 脚本、视频或图片", "Open VapourSynth Script, Video, or Image"),
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("VapourSynth 脚本", "VapourSynth Scripts")) { Patterns = ["*.vpy", "*.py"] },
                new FilePickerFileType(L.T("视频 / 蓝光播放列表", "Video / Blu-ray Playlist")) { Patterns = MediaFormatCatalog.VideoPickerPatterns },
                new FilePickerFileType(L.T("图像文件", "Image Files")) { Patterns = MediaFormatCatalog.ImagePickerPatterns },
                FilePickerFileTypes.All
            ]
        });

        var paths = files.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
        if (paths.Count > 0) await OpenLocalPathsAsync(paths);
    }, L.T("打开文件失败", "Failed to open file"));

    private async Task OpenLocalPathsAsync(IReadOnlyList<string> paths, bool autoEvaluateScripts = false)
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
            PersistRecentFiles(mediaOrImages);
            var draft = ScriptPipeline.BuildMultiSourceDraft(mediaOrImages);
            OpenOrCreateTab($"Compare ({mediaOrImages.Count} sources).vpy", draft, null);
            await EvaluateAndRenderAsync(enableCompareWipe: true);
            return;
        }

        for (var i = 0; i < existing.Count; i++)
        {
            var isLast = i == existing.Count - 1;
            await OpenLocalPathAsync(existing[i], autoEvaluateScript: autoEvaluateScripts && isLast, autoEvaluateMedia: autoEvaluateScripts && isLast);
        }
    }

    private async Task OpenLocalPathAsync(string path, bool autoEvaluateScript = false, bool autoEvaluateMedia = false, uint? initialFrameOverride = null)
    {
        if (!File.Exists(path))
        {
            StatusText.Text = L.T($"文件不存在：{path}", $"File not found: {path}");
            return;
        }
        PersistRecentFile(path);
        var ext = Path.GetExtension(path);
        if (MediaExtensions.Contains(ext) || ImageExtensions.Contains(ext))
        {
            var loadedNs = _pluginCatalog.Count > 0
                ? new HashSet<string>(_pluginCatalog.Select(static p => p.Namespace), StringComparer.Ordinal)
                : null;
            var draft = string.Equals(ext, ".mpls", StringComparison.OrdinalIgnoreCase)
                ? await Task.Run(() => RepairScriptBuilder.BuildMplsSourceDraft(path, loadedNs))
                : ScriptPipeline.BuildDraftForMediaFile(path, loadedNs);
            OpenOrCreateTab($"{Path.GetFileNameWithoutExtension(path)}.vpy", draft, null);
            if (initialFrameOverride is { } mediaFrame) _activeDoc.CurrentFrame = mediaFrame;
            if (autoEvaluateMedia)
            {
                await EvaluateAndRenderAsync();
            }
            else
            {
                StatusText.Text = L.T(
                    $"已为 {Path.GetFileName(path)} 生成基础加载脚本（按 F5 或点击“预览”运行）。",
                    $"Generated starter script for {Path.GetFileName(path)} (press F5 or click Preview to run).");
            }
            return;
        }

        var text = await File.ReadAllTextAsync(path);
        var created = OpenOrCreateTab(Path.GetFileName(path), text, path);
        if (created && ScriptSessionStore.Load(path) is { } savedSession)
        {
            _activeDoc.CurrentFrame = savedSession.LastFrame;
            _activeDoc.ActiveOutputIndex = savedSession.ActiveOutputIndex;
        }
        if (initialFrameOverride is { } overrideFrame)
        {
            _activeDoc.CurrentFrame = overrideFrame;
        }
        StatusText.Text = L.T($"已打开 {Path.GetFileName(path)}（按 F5 或点击“预览”运行）。", $"Opened {Path.GetFileName(path)} (press F5 or click Preview to run).");
        if (autoEvaluateScript) await EvaluateAndRenderAsync();
    }

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnFileDropped(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        var paths = files.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
        if (paths.Count == 0) return;
        e.Handled = true;
        RunSafe(() => OpenLocalPathsAsync(paths, autoEvaluateScripts: false), L.T("打开拖放文件失败", "Failed to open dropped files"));
    }

    private void OnSaveClicked(object? sender, RoutedEventArgs e) => RunSafe(() => SaveDocumentAsync(_activeDoc, forceSaveAs: false), L.T("保存脚本失败", "Failed to save script"));
    private void OnSaveAsClicked(object? sender, RoutedEventArgs e) => RunSafe(() => SaveDocumentAsync(_activeDoc, forceSaveAs: true), L.T("另存脚本失败", "Failed to save script"));

    private async Task<bool> SaveDocumentAsync(ScriptDocument doc, bool forceSaveAs)
    {
        var oldSessionKey = ResolveSessionKey(doc);
        await _saveGate.WaitAsync();
        var shouldReloadPreview = false;
        try
        {
            var targetPath = forceSaveAs ? null : doc.FilePath;
            if (!forceSaveAs && !string.IsNullOrWhiteSpace(targetPath) && doc.HasExternalDiskChange())
            {
                var warn = ConfirmSaveDialog.CreateExternalOverwritePrompt(doc.DisplayTitle);
                await warn.ShowDialog(this);
                if (warn.Choice != SavePromptChoice.Save) return false;
            }
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = L.T("保存 VapourSynth 脚本", "Save VapourSynth Script"),
                    SuggestedFileName = doc.DisplayTitle,
                    DefaultExtension = "vpy",
                    FileTypeChoices = [new FilePickerFileType(L.T("VapourSynth 脚本", "VapourSynth Script")) { Patterns = ["*.vpy", "*.py"] }]
                });
                targetPath = picked?.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(targetPath)) return false;
            }

            await File.WriteAllTextAsync(targetPath, doc.Content);
            doc.MarkSaved(targetPath);
            PersistRecentFile(targetPath);
            if (!string.Equals(oldSessionKey, targetPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                ScriptSessionStore.MigrateKey(oldSessionKey, targetPath);
                if (ReferenceEquals(doc, _previewBoundDoc))
                {
                    _previewWindow?.UpdateSessionKey(targetPath);
                }
            }
            if (ReferenceEquals(doc, _activeDoc))
            {
                // Preserve caret, scroll position, and Undo stack when saving the active document.
                DocumentPathText.Text = _activeDoc.FilePath ?? _activeDoc.Title;
                Title = $"{_activeDoc.DisplayTitle} — VSScope";
                UpdatePreviewStateText();
                UpdateUndoRedoState();
            }
            UpdatePaneHeaders();
            RebuildTabStrip();
            ScheduleWorkspaceSessionSave();
            StatusText.Text = L.T($"已保存 {targetPath}", $"Saved {targetPath}");
            shouldReloadPreview = _settings.AutoReloadPreviewOnSave
                && _previewWindow is not null
                && ReferenceEquals(doc, TryGetPreviewBoundDoc());
        }
        finally
        {
            _saveGate.Release();
        }

        if (shouldReloadPreview)
        {
            await ReloadActivePreviewAsync();
        }
        return true;
    }

    private void OnSplitEditorToggled(object? sender, RoutedEventArgs e)
    {
        var split = SplitEditorToggle.IsChecked == true;
        if (!split)
        {
            ExitSplitMode();
            return;
        }

        _leftDoc = _activeDoc;
        var companion = _documents.FirstOrDefault(d => !ReferenceEquals(d, _leftDoc));
        if (companion is null)
        {
            _untitledCounter++;
            companion = new ScriptDocument($"Untitled {_untitledCounter}.vpy", string.Empty);
            _documents.Add(companion);
        }
        _rightDoc = companion;
        _isSplitMode = true;
        _isRightPaneActive = false;
        SyncEditorPanesFromState();
    }

    private void OnUndoClicked(object? sender, RoutedEventArgs e) => ActiveEditor.Undo();
    private void OnRedoClicked(object? sender, RoutedEventArgs e) => ActiveEditor.Redo();

    private void ConfigureWindowChrome()
    {
        PlatformWindowHelper.ConfigureWindowSurface(this, clampToScreenOnOpen: false);
        SizeChanged += (_, _) => UpdateResponsiveTitleBarLayout();
        ScalingChanged += (_, _) => UpdateResponsiveTitleBarLayout();
        if (OperatingSystem.IsWindows())
        {
            TitleBar.ExtendsContentIntoTitleBar = true;
            TitleBar.TitleBarHitTestType = TitleBarHitTestType.Complex;
            TitleBar.Height = 38;
            Opened += (_, _) => UpdateResponsiveTitleBarLayout();
            PropertyChanged += (_, ev) =>
            {
                if (ev.Property == WindowStateProperty) UpdateResponsiveTitleBarLayout();
            };
        }
        else
        {
            TitleBarAppIcon.IsVisible = false;
            TitleBarCaptionSpacer.Width = 0;
            Opened += (_, _) => UpdateResponsiveTitleBarLayout();
        }
    }

    private void UpdateResponsiveTitleBarLayout()
    {
        var winChrome = OperatingSystem.IsWindows() && WindowState != WindowState.FullScreen;
        TitleBarCaptionSpacer.Width = winChrome ? 138 : 0;
        var reserved = winChrome ? 330.0 : 184.0;
        var w = Bounds.Width > 0 ? Bounds.Width : (double.IsFinite(Width) ? Width : 1120.0);
        TabStripScroll.MaxWidth = Math.Max(160.0, w - reserved);

        // Responsive Command Bar & Status Bar (prevents overlap at MinWidth=720 & high DPI)
        var rightHeavy = SendToFeButton.IsVisible || CancelEvalButton.IsVisible;
        var ultraTight = w < 785 && SendToFeButton.IsVisible && CancelEvalButton.IsVisible;
        FindQuickBtnLabel.IsVisible = w >= (rightHeavy ? 860 : 780);
        OpenBtnLabel.IsVisible = !ultraTight;
        SaveBtnLabel.IsVisible = !ultraTight;
        DocumentPathText.MaxWidth = w < 900 ? 150.0 : 360.0;

        var (pinnedW, regularW) = ComputeChromeTabWidths();
        var compactInactive = regularW < 104.0;
        if (compactInactive != _lastCompactInactiveTabs)
        {
            RebuildTabStrip();
            return;
        }
        foreach (var child in TabStripPanel.Children)
        {
            if (child is Button { Tag: string kind } btn)
            {
                btn.Width = kind == "pinned" ? pinnedW : regularW;
            }
        }
    }

    private void SetLogDrawerVisible(bool visible)
    {
        LogDrawerBorder.IsVisible = visible;
        LogToggleButton.IsChecked = visible;
    }

    private void OnLogToggleClicked(object? sender, RoutedEventArgs e) =>
        SetLogDrawerVisible(LogToggleButton.IsChecked == true);

    private void OnCloseLogDrawerClicked(object? sender, RoutedEventArgs e) =>
        SetLogDrawerVisible(false);

    private void OnSettingsClicked(object? sender, RoutedEventArgs e) => RunSafe(() => OpenSettingsDialogAsync(this), L.T("打开设置失败", "Failed to open settings"));

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            _startupUpdateCts?.Dispose();
            _startupUpdateCts = new CancellationTokenSource();
            var ct = _startupUpdateCts.Token;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var checker = new UpdateChecker();
            var res = await checker.CheckForUpdatesAsync(ct: ct);
            _latestUpdateResult = res;
            if (res.HasUpdate && !_isClosing)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosing) return;
                    StatusText.Text = L.T(
                        $"发现新版本 VSScope v{res.LatestVersion}（可在「设置 → 关于与更新」查看并下载）",
                        $"VSScope v{res.LatestVersion} is available (open Settings → About & Updates)");
                });
            }
        }
        catch
        {
            // Silent on startup network/rate-limit/cancel failures
        }
    }

    private async Task OpenSettingsDialogAsync(Window owner)
    {
        var dlg = new SettingsWindow(
            _settings,
            _activeVsLibraryPath,
            generateStubCallback: () => _pluginCatalog.Count > 0 ? VapourSynthStubGenerator.WriteStubFile(_pluginCatalog) : null,
            feConnected: !string.IsNullOrWhiteSpace(_fePipeName),
            cachedUpdateResult: _latestUpdateResult);
        await dlg.ShowDialog(owner);
        if (dlg.LatestUpdateResult is not null)
        {
            _latestUpdateResult = dlg.LatestUpdateResult;
        }
        if (dlg.SavedSettings is { } updated)
        {
            var needRestart = updated.CacheBudgetMb != _settings.CacheBudgetMb
                || !string.Equals(updated.VsScriptLibPath, _settings.VsScriptLibPath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(updated.PythonExecutablePath, _settings.PythonExecutablePath, StringComparison.OrdinalIgnoreCase);
            _cliThemeOverride = null;
            ApplySettings(updated, persist: true);
            if (needRestart)
            {
                StatusText.Text = L.T("设置已保存，正在重启预览引擎以应用新配置...", "Settings saved — restarting engine to apply changes...");
                await RestartWorkerCoreAsync();
            }
            else
            {
                StatusText.Text = L.T("设置已保存。", "Settings saved.");
            }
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

        ApplyEffectiveTheme(_cliThemeOverride ?? _settings.Theme);
        ScriptEditor.FontSize = _settings.EditorFontSize;
        SecondaryEditor.FontSize = _settings.EditorFontSize;
        ScriptEditor.ShowLineNumbers = _settings.ShowLineNumbers;
        SecondaryEditor.ShowLineNumbers = _settings.ShowLineNumbers;
        if (_isSplitMode && _wordWrapBeforeSplit is not null)
        {
            _wordWrapBeforeSplit = _settings.WordWrap;
        }
        else
        {
            ApplyWordWrapState(_settings.WordWrap);
        }
        DiagnosticsBadgeButton.IsVisible = _settings.AutoDiagnostics;
        if (!_settings.ShowSignatureHelp)
        {
            SignatureHelpBorder.IsVisible = false;
        }
        else
        {
            UpdateSignatureHelp(ActiveEditor);
        }
        SendToFeButton.IsVisible = OperatingSystem.IsWindows() && (_settings.ShowSendToFe || !string.IsNullOrWhiteSpace(_fePipeName) || _feInstalledDetected);
        UpdateResponsiveTitleBarLayout();
        PreflightMenuItem.IsVisible = OperatingSystem.IsWindows();
        ApplyEditorThemeHighlighting();
        _previewWindow?.ApplySettings(_settings);
        if (_settings.AutoDiagnostics) ScheduleDiagnostics();
    }

    private static void ApplyEffectiveTheme(string theme)
    {
        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = theme switch
            {
                "dark" => ThemeVariant.Dark,
                "light" => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
        }
    }

    private void ApplyEditorThemeHighlighting(bool force = false)
    {
        var variant = ActualThemeVariant;
        if (!force && Equals(_lastHighlightedTheme, variant) && ScriptEditor.SyntaxHighlighting is not null)
        {
            return;
        }
        _lastHighlightedTheme = variant;
        var isDark = variant == ThemeVariant.Dark;
        var def = PythonHighlighting.GetDefinition(isDark);
        IBrush? Resolve(string key) =>
            this.TryFindResource(key, variant, out var r) && r is IBrush b ? b :
            (Application.Current is not null && Application.Current.TryFindResource(key, variant, out var r2) && r2 is IBrush b2 ? b2 : null);

        var fg = Resolve("EditorForegroundBrush");
        var lineNumFg = Resolve("EditorLineNumberBrush");
        var curLineBg = Resolve("EditorCurrentLineBrush");
        var selBg = Resolve("EditorSelectionBrush");

        foreach (var ed in new[] { ScriptEditor, SecondaryEditor })
        {
            ed.SyntaxHighlighting = def;
            if (fg is not null) ed.Foreground = fg;
            if (lineNumFg is not null) ed.LineNumbersForeground = lineNumFg;
            if (curLineBg is not null) ed.TextArea.TextView.CurrentLineBackground = curLineBg;
            ed.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
            if (selBg is not null) ed.TextArea.SelectionBrush = selBg;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (e.Key == Key.F5 && shift)
        {
            e.Handled = true;
            RunSafe(PreviewNodeAtCursorAsync, L.T("预览节点失败", "Node preview failed"));
            return;
        }
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            RunSafe(() => EvaluateAndRenderAsync(), L.T("脚本执行失败", "Script execution failed"));
            return;
        }
        if (e.Key == Key.F6)
        {
            e.Handled = true;
            RunSafe(OpenOrFocusPreviewWindowAsync, L.T("打开预览窗口失败", "Failed to open preview window"));
            return;
        }
        if (e.Key == Key.F9 && OperatingSystem.IsWindows())
        {
            e.Handled = true;
            RunSafe(SendOrExportCleanScriptAsync, L.T("发送压制脚本失败", "Send to encode failed"));
            return;
        }
        if (ctrl && e.Key == Key.S)
        {
            e.Handled = true;
            RunSafe(() => SaveDocumentAsync(_activeDoc, forceSaveAs: shift), L.T("保存脚本失败", "Failed to save script"));
            return;
        }
        if (ctrl && e.Key == Key.W)
        {
            e.Handled = true;
            RunSafe(() => CloseDocumentAsync(_activeDoc), L.T("关闭标签页失败", "Failed to close tab"));
            return;
        }
        if (ctrl && shift && e.Key == Key.T)
        {
            e.Handled = true;
            ReopenLastClosedTab();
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
        if (e.Key == Key.F12 && !ctrl && !shift && !alt && (ScriptEditor.TextArea.IsFocused || SecondaryEditor.TextArea.IsFocused))
        {
            e.Handled = true;
            RunSafe(GotoDefinitionAtCaretAsync, L.T("跳转定义失败", "Go to definition failed"));
            return;
        }
        if (ctrl && e.Key is Key.OemQuestion or Key.Divide && (ScriptEditor.TextArea.IsFocused || SecondaryEditor.TextArea.IsFocused))
        {
            e.Handled = true;
            ToggleCommentSelection(ActiveEditor);
            return;
        }
        if (alt && !ctrl && e.Key == Key.Z)
        {
            e.Handled = true;
            ToggleWordWrap();
            return;
        }
        if (ctrl && e.Key is Key.OemPlus or Key.Add)
        {
            e.Handled = true;
            AdjustEditorFontSize(1);
            return;
        }
        if (ctrl && e.Key is Key.OemMinus or Key.Subtract)
        {
            e.Handled = true;
            AdjustEditorFontSize(-1);
            return;
        }
        if (ctrl && e.Key is Key.D0 or Key.NumPad0)
        {
            e.Handled = true;
            ApplySettings(_settings with { EditorFontSize = 13 }, persist: true);
            return;
        }
        if (ctrl && e.Key == Key.OemComma)
        {
            e.Handled = true;
            RunSafe(() => OpenSettingsDialogAsync(this), L.T("打开设置失败", "Failed to open settings"));
            return;
        }
        if (ctrl && e.Key is Key.OemPipe or Key.OemBackslash)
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

    private void AdjustEditorFontSize(double delta)
    {
        var next = Math.Clamp(_settings.EditorFontSize + delta, 9.0, 24.0);
        ApplySettings(_settings with { EditorFontSize = next }, persist: true);
        StatusText.Text = L.T($"编辑器字号：{next:0} pt", $"Editor font size: {next:0} pt");
    }

    private void ApplyWordWrapState(bool enabled)
    {
        _wordWrap = enabled;
        ScriptEditor.WordWrap = _wordWrap;
        SecondaryEditor.WordWrap = _wordWrap;
        ToggleWordWrapMenuItem.Header = _wordWrap
            ? L.T("✓ 自动换行", "✓ Word Wrap")
            : L.T("自动换行", "Word Wrap");
    }

    private void ToggleWordWrap()
    {
        var next = !_wordWrap;
        if (_isSplitMode)
        {
            _wordWrapBeforeSplit = null;
        }
        ApplySettings(_settings with { WordWrap = next }, persist: true);
        StatusText.Text = _wordWrap ? L.T("已开启自动换行。", "Word wrap enabled.") : L.T("已关闭自动换行。", "Word wrap disabled.");
    }

    private static void ToggleCommentSelection(AvaloniaEdit.TextEditor editor)
    {
        var doc = editor.Document;
        if (doc is null || doc.LineCount == 0) return;

        var startOffset = editor.SelectionStart;
        var endOffset = editor.SelectionLength > 0 ? startOffset + editor.SelectionLength : startOffset;
        var startLine = doc.GetLineByOffset(Math.Clamp(startOffset, 0, doc.TextLength)).LineNumber;
        var endLineObj = doc.GetLineByOffset(Math.Clamp(endOffset, 0, doc.TextLength));
        var endLine = editor.SelectionLength > 0 && endOffset == endLineObj.Offset && endLineObj.LineNumber > startLine
            ? endLineObj.LineNumber - 1
            : endLineObj.LineNumber;

        var allCommented = true;
        for (var ln = startLine; ln <= endLine; ln++)
        {
            var lineText = doc.GetText(doc.GetLineByNumber(ln));
            if (string.IsNullOrWhiteSpace(lineText)) continue;
            if (!lineText.TrimStart().StartsWith('#'))
            {
                allCommented = false;
                break;
            }
        }

        doc.BeginUpdate();
        try
        {
            for (var ln = startLine; ln <= endLine; ln++)
            {
                var lineSeg = doc.GetLineByNumber(ln);
                var lineText = doc.GetText(lineSeg);
                if (string.IsNullOrWhiteSpace(lineText)) continue;
                var leadSpaces = lineText.Length - lineText.TrimStart().Length;
                if (allCommented)
                {
                    var removeLen = leadSpaces + 1 < lineText.Length && lineText[leadSpaces + 1] == ' ' ? 2 : 1;
                    doc.Remove(lineSeg.Offset + leadSpaces, removeLen);
                }
                else
                {
                    doc.Insert(lineSeg.Offset + leadSpaces, "# ");
                }
            }
        }
        finally
        {
            doc.EndUpdate();
        }
    }

    private async Task OpenOrFocusPreviewWindowAsync()
    {
        if (_previewWindow is not null)
        {
            _previewWindow.RestoreFromMinimized();
            return;
        }
        if (_outputs.Count == 0)
        {
            await EvaluateAndRenderAsync();
            return;
        }
        var win = EnsurePreviewWindowOpen();
        var doc = GetPreviewTargetDoc();
        _previewBoundDoc = doc;
        win.UpdateOutputs(
            _outputs,
            doc.ActiveOutputIndex,
            doc.CurrentFrame,
            doc.DisplayTitle,
            sessionScriptPath: ResolveSessionKey(doc),
            sourceMediaPath: ScriptPipeline.ExtractPrimarySourceMediaPath(doc.Content, doc.FilePath));
        UpdatePreviewStateText();
    }

    private void OnEvalClicked(object? sender, RoutedEventArgs e) => RunSafe(() => EvaluateAndRenderAsync(), L.T("脚本执行失败", "Script execution failed"));
    private void OnPreviewNodeAtCursorClicked(object? sender, RoutedEventArgs e) => RunSafe(PreviewNodeAtCursorAsync, L.T("预览节点失败", "Node preview failed"));

    private async Task PreviewNodeAtCursorAsync()
    {
        var line = ActiveEditor.TextArea.Caret.Line;
        var node = ScriptPipeline.FindNodeAtOrBeforeLine(_activeDoc.Content, line);
        if (node is null)
        {
            StatusText.Text = L.T($"第 {line} 行及之前未找到视频片段变量赋值。", $"No clip assignment found at or before line {line}.");
            return;
        }
        await EvaluateNodeAsync(node);
    }

    private static int CountVariableOccurrencesBefore(string script, PipelineNode node)
    {
        var nodes = ScriptPipeline.ExtractNodes(script).Where(static n => !n.IsBypassed);
        return nodes.Count(n => string.Equals(n.Name, node.Name, StringComparison.Ordinal) && n.LineNumber < node.LineNumber);
    }

    private static PipelineNode? ResolveStickyNode(string script, StickyPreviewTarget sticky)
    {
        var nodes = ScriptPipeline.ExtractNodes(script).Where(static n => !n.IsBypassed).ToList();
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
        var targetDoc = GetPreviewTargetDoc();
        if (_quickCompareState is { } qc && ReferenceEquals(qc.Doc, targetDoc) && File.Exists(qc.MediaPath))
        {
            var quickScript = ScriptPipeline.BuildScriptVsFileCompareScript(
                targetDoc.Content,
                targetDoc.ActiveOutputIndex,
                qc.MediaPath);
            var name = Path.GetFileName(qc.MediaPath);
            await EvaluateScriptContentAsync(
                quickScript,
                L.T($"快速对比: {targetDoc.DisplayTitle} ↔ {name}", $"Quick Compare: {targetDoc.DisplayTitle} ↔ {name}"),
                enableCompareWipe: true,
                targetDoc: targetDoc);
            _previewWindow?.SetQuickCompareState(true, name);
            return;
        }
        if (_stickyPreviewTarget is { } sticky && ReferenceEquals(sticky.Document, targetDoc))
        {
            var resolved = ResolveStickyNode(targetDoc.Content, sticky);
            if (resolved is not null)
            {
                if (sticky.IsCompare)
                {
                    NodeCompareResult? cmp;
                    if (sticky.CompareWithVariable is { } otherVar)
                    {
                        var otherSticky = new StickyPreviewTarget(sticky.Document, otherVar, sticky.CompareWithLineNumber, sticky.CompareWithOccurrenceIndex, IsCompare: false);
                        var resolvedOther = ResolveStickyNode(targetDoc.Content, otherSticky);
                        cmp = resolvedOther is not null
                            ? SmartScriptEditor.BuildTwoNodesCompareScript(targetDoc.Content, resolvedOther, resolved)
                            : SmartScriptEditor.BuildNodeCompareScript(targetDoc.Content, resolved);
                    }
                    else
                    {
                        cmp = SmartScriptEditor.BuildNodeCompareScript(targetDoc.Content, resolved);
                    }
                    if (cmp is not null)
                    {
                        _stickyPreviewTarget = sticky with { LineNumber = resolved.LineNumber };
                        await EvaluateScriptContentAsync(cmp.Script, L.T($"对比: {cmp.BeforeVariable} → {cmp.AfterVariable}", $"Compare: {cmp.BeforeVariable} → {cmp.AfterVariable}"), enableCompareWipe: true, targetDoc: targetDoc);
                        return;
                    }
                }
                else
                {
                    _stickyPreviewTarget = sticky with { LineNumber = resolved.LineNumber };
                    var wrapped = ScriptPipeline.BuildNodePreviewScript(targetDoc.Content, resolved);
                    await EvaluateScriptContentAsync(wrapped, L.T($"节点: {resolved.Name} @ 第 {resolved.LineNumber} 行", $"Node: {resolved.Name} @ L{resolved.LineNumber}"), targetDoc: targetDoc);
                    return;
                }
            }
            _stickyPreviewTarget = null;
        }
        await EvaluateAndRenderAsync(targetDoc: targetDoc);
    }

    private async Task EvaluateNodeAsync(PipelineNode node)
    {
        var occ = CountVariableOccurrencesBefore(_activeDoc.Content, node);
        _stickyPreviewTarget = new StickyPreviewTarget(_activeDoc, node.Name, node.LineNumber, occ, IsCompare: false);
        var wrapped = ScriptPipeline.BuildNodePreviewScript(_activeDoc.Content, node);
        await EvaluateScriptContentAsync(wrapped, L.T($"节点: {node.Name} @ 第 {node.LineNumber} 行", $"Node: {node.Name} @ L{node.LineNumber}"));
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
        await EvaluateScriptContentAsync(cmp.Script, L.T($"对比: {cmp.BeforeVariable} → {cmp.AfterVariable}", $"Compare: {cmp.BeforeVariable} → {cmp.AfterVariable}"), enableCompareWipe: true);
    }

    private async Task CompareTwoNodesAsync(PipelineNode nodeA, PipelineNode nodeB)
    {
        var cmp = SmartScriptEditor.BuildTwoNodesCompareScript(_activeDoc.Content, nodeA, nodeB);
        if (cmp is null)
        {
            StatusText.Text = L.T($"无法构建 '{nodeA.Name}' 与 '{nodeB.Name}' 的对比脚本。", $"Could not build comparison script for '{nodeA.Name}' vs '{nodeB.Name}'.");
            return;
        }
        var occA = CountVariableOccurrencesBefore(_activeDoc.Content, nodeA);
        var occB = CountVariableOccurrencesBefore(_activeDoc.Content, nodeB);
        _stickyPreviewTarget = new StickyPreviewTarget(_activeDoc, nodeB.Name, nodeB.LineNumber, occB, IsCompare: true, nodeA.Name, nodeA.LineNumber, occA);
        await EvaluateScriptContentAsync(cmp.Script, L.T($"对比: {cmp.BeforeVariable} → {cmp.AfterVariable}", $"Compare: {cmp.BeforeVariable} → {cmp.AfterVariable}"), enableCompareWipe: true);
    }

    private void JumpToEditorLine(int lineNumber, int column = 1)
    {
        var editor = ActiveEditor;
        var clamped = Math.Clamp(lineNumber, 1, Math.Max(1, editor.Document.LineCount));
        editor.TextArea.Caret.Line = clamped;
        editor.TextArea.Caret.Column = Math.Max(1, column);
        editor.ScrollToLine(clamped);
        editor.Focus();
    }

    private void ApplySmartEditResult(SmartScriptEditResult result, string statusMessage) =>
        ApplySmartEditResult(_activeDoc, result, statusMessage);

    private void ApplySmartEditResult(ScriptDocument targetDoc, SmartScriptEditResult result, string statusMessage)
    {
        var textDoc = GetOrCreateTextDocument(targetDoc);
        if (!string.Equals(textDoc.Text, result.UpdatedScript, StringComparison.Ordinal))
        {
            textDoc.Replace(0, textDoc.TextLength, result.UpdatedScript);
        }
        if (ReferenceEquals(targetDoc, _activeDoc))
        {
            JumpToEditorLine(result.TargetLineNumber);
        }
        else
        {
            targetDoc.Content = result.UpdatedScript;
            UpdatePaneHeaders();
            RebuildTabStrip();
            ScheduleWorkspaceSessionSave();
        }
        StatusText.Text = statusMessage;
    }

    private void PopulateInsertMenu(MenuFlyout flyout)
    {
        flyout.Items.Clear();
        var lib = UserLibraryStore.Load();

        var loadedNs = _pluginCatalog.Select(static p => p.Namespace).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in UserLibraryStore.BuiltInSnippets.GroupBy(static s => s.Category ?? "General"))
        {
            var catHeader = group.Key switch
            {
                "Source" => L.T("源滤镜 (Source)", "Source Loaders"),
                "Geometry" => L.T("裁切 / 缩放 / 位深", "Crop / Resize / Bit-Depth"),
                "Denoise & Deband" => L.T("降噪与去色带", "Denoise & Deband"),
                "AA / IVTC / Mask" => L.T("抗锯齿 / 反交错 / IVTC / 遮罩", "AA / Deinterlace / IVTC / Mask"),
                "Color & Utility" => L.T("色彩属性与常用工具", "Color Props & Utilities"),
                _ => group.Key
            };
            var catMenu = new MenuItem { Header = catHeader };
            foreach (var snippet in group)
            {
                var captured = snippet;
                var displayName = !string.IsNullOrWhiteSpace(captured.NameZh)
                    ? L.T(captured.NameZh!, captured.Name)
                    : captured.Name;
                var missing = UserLibraryStore.GetMissingPlugins(captured, loadedNs);
                var header = missing.Count > 0
                    ? $"{displayName}  ⚠ ({L.T("缺少", "missing")}: {string.Join(", ", missing)})"
                    : displayName;
                var item = new MenuItem { Header = header };
                var guideTip = L.IsZh ? (captured.GuideZh ?? captured.GuideEn) : (captured.GuideEn ?? captured.GuideZh);
                if (missing.Count > 0)
                {
                    var warn = L.T($"当前 VapourSynth 环境未检测到插件：{string.Join(", ", missing)}", $"Missing VapourSynth plugin(s): {string.Join(", ", missing)}");
                    ToolTip.SetTip(item, string.IsNullOrWhiteSpace(guideTip) ? warn : $"{guideTip}\n⚠ {warn}");
                }
                else if (!string.IsNullOrWhiteSpace(guideTip))
                {
                    ToolTip.SetTip(item, guideTip);
                }
                item.Click += (_, _) => ApplySnippetToActiveScript(captured);
                catMenu.Items.Add(item);
            }
            flyout.Items.Add(catMenu);
        }

        if (lib.Snippets.Count > 0)
        {
            flyout.Items.Add(new Separator());
            foreach (var snippet in lib.Snippets.Take(12))
            {
                var captured = snippet;
                var item = new MenuItem { Header = captured.IsPinned ? $"★ {captured.Name}" : captured.Name };
                ToolTip.SetTip(item, captured.Code);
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
        manageItem.Click += (_, _) => RunSafe(OpenUserLibraryDialogAsync, L.T("打开片段库失败", "Failed to open library"));
        flyout.Items.Add(manageItem);
    }

    private void ApplySnippetToActiveScript(UserSnippet snippet)
    {
        var caretLine = ActiveEditor.TextArea.Caret.Line;
        var res = UserLibraryStore.ApplySnippet(_activeDoc.Content, snippet, insertAtLineNumber: caretLine, isChinese: L.IsZh, includeGuideComment: false);
        var displayName = L.IsZh && !string.IsNullOrWhiteSpace(snippet.NameZh) ? snippet.NameZh : snippet.Name;
        var isSourceSnippet = string.Equals(snippet.Category, "Source", StringComparison.OrdinalIgnoreCase)
            || SmartScriptEditor.IsSourceLoaderTemplate(snippet.Code);
        var msg = res.UpdatedInPlace && isSourceSnippet
            ? L.T($"已将源滤镜切换为 '{displayName}' → '{res.ResolvedVariableName}'。", $"Switched source loader to '{displayName}' → '{res.ResolvedVariableName}'.")
            : L.T($"已插入片段 '{displayName}' → '{res.ResolvedVariableName}'。", $"Inserted snippet '{displayName}' → '{res.ResolvedVariableName}'.");
        ApplySmartEditResult(res, msg);
    }

    private async Task OpenUserLibraryDialogAsync()
    {
        var dlg = new UserLibraryWindow(_activeDoc.Content);
        await dlg.ShowDialog(this);
        if (InsertMenuButton.Flyout is MenuFlyout insertFlyout) PopulateInsertMenu(insertFlyout);
        if (dlg.SnippetToInsert is { } snippet)
        {
            ApplySnippetToActiveScript(snippet);
        }
        else if (dlg.TemplateToOpen is { } tpl)
        {
            OpenOrCreateTab($"{tpl.Name}.vpy", tpl.Content, null);
            StatusText.Text = L.T($"已打开模板 '{tpl.Name}'。", $"Opened template '{tpl.Name}'.");
        }
    }

    private void OnToolsMenuOpening(object? sender, EventArgs e)
    {
        var text = _activeDoc.Content;
        ToggleSmartSamplingMenuItem.Header = SmartScriptEditor.IsSmartSamplingEnabled(text)
            ? L.T("✓ 分段抽样预览 (已开启)", "✓ Interval Sample Preview (Active)")
            : L.T("分段抽样预览 (SelectRangeEvery)", "Interval Sample Preview (SelectRangeEvery)");
        ToggleAbCompareMenuItem.Header = SmartScriptEditor.IsBeforeAfterCompareEnabled(text)
            ? L.T("✓ 滤镜前后对比 (已开启)", "✓ Before / After Compare (Active)")
            : L.T("滤镜前后对比 (光标所在行)", "Before / After Compare (Cursor)");
        ToggleFrameInfoMenuItem.Header = SmartScriptEditor.IsFrameInfoEnabled(text)
            ? L.T("✓ 帧信息叠加 FrameInfo (已开启)", "✓ FrameInfo Overlay (Active)")
            : L.T("帧信息叠加 (FrameInfo)", "FrameInfo Overlay");
        AnalyzeRepairsQuickMenuItem.Header = L.T("黑边与脏边快速分析", "Quick Edge & Border Scan");
        AnalyzeRepairsDeepMenuItem.Header = L.T("黑边与脏边深度扫描 (36 帧)", "Deep Edge & Border Scan (36f)");
        CheckBluraySeamsMenuItem.Header = L.T("蓝光 MPLS 接缝检查...", "Inspect Blu-ray MPLS Seams...");
        GotoDefinitionMenuItem.Header = L.T("跳转到定义", "Go to Definition");
        ToggleWordWrapMenuItem.Header = _wordWrap
            ? L.T("✓ 自动换行", "✓ Word Wrap")
            : L.T("自动换行", "Word Wrap");
        ReloadFromDiskMenuItem.IsEnabled = !string.IsNullOrWhiteSpace(_activeDoc.FilePath) && File.Exists(_activeDoc.FilePath);
    }

    private void OnToggleWordWrapClicked(object? sender, RoutedEventArgs e) => ToggleWordWrap();

    private void OnReloadFromDiskClicked(object? sender, RoutedEventArgs e) => RunSafe(ReloadActiveDocumentFromDiskAsync, L.T("从磁盘重新加载失败", "Reload from disk failed"));

    private async Task ReloadActiveDocumentFromDiskAsync()
    {
        var doc = _activeDoc;
        if (string.IsNullOrWhiteSpace(doc.FilePath) || !File.Exists(doc.FilePath))
        {
            StatusText.Text = L.T("当前标签页尚未保存到磁盘。", "Active tab has not been saved to disk.");
            return;
        }
        if (doc.IsDirty)
        {
            var dlg = ConfirmSaveDialog.CreateDiscardReloadPrompt(doc.DisplayTitle);
            await dlg.ShowDialog(this);
            if (dlg.Choice != SavePromptChoice.Discard) return;
        }
        var diskText = await File.ReadAllTextAsync(doc.FilePath);
        var textDoc = GetOrCreateTextDocument(doc);
        _suppressUiEvents = true;
        try
        {
            textDoc.Replace(0, textDoc.TextLength, diskText);
            doc.Content = diskText;
            doc.MarkSaved(doc.FilePath);
            Title = $"{doc.DisplayTitle} — VSScope";
        }
        finally
        {
            _suppressUiEvents = false;
        }
        UpdatePaneHeaders();
        RebuildTabStrip();
        RebuildPipelineNodes(force: true);
        ScheduleDiagnostics();
        ScheduleWorkspaceSessionSave();
        StatusText.Text = L.T($"已从磁盘重新加载 {doc.DisplayTitle}。", $"Reloaded {doc.DisplayTitle} from disk.");
    }

    private void OnToggleSmartSamplingClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var res = SmartScriptEditor.ToggleSmartSampling(_activeDoc.Content);
        var enabled = SmartScriptEditor.IsSmartSamplingEnabled(res.UpdatedScript);
        ApplySmartEditResult(res, enabled
            ? L.T("已开启分段抽样预览 (SelectRangeEvery)。", "Enabled Interval Sample Preview (SelectRangeEvery).")
            : L.T("已关闭分段抽样预览。", "Disabled Interval Sample Preview."));
        if (_previewWindow is not null) await EvaluateAndRenderAsync();
    }, L.T("切换分段抽样失败", "Failed to toggle interval sampling"));

    private void OnToggleAbCompareClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var res = SmartScriptEditor.ToggleBeforeAfterCompare(_activeDoc.Content, ActiveEditor.TextArea.Caret.Line);
        var enabled = SmartScriptEditor.IsBeforeAfterCompareEnabled(res.UpdatedScript);
        ApplySmartEditResult(res, enabled
            ? L.T($"已开启滤镜前后对比 ({res.ResolvedVariableName})。", $"Enabled Before/After Compare ({res.ResolvedVariableName}).")
            : L.T("已恢复原始脚本输出。", "Restored original script outputs."));
        if (_previewWindow is not null) await EvaluateAndRenderAsync(enableCompareWipe: enabled);
    }, L.T("切换滤镜对比失败", "Failed to toggle before/after compare"));

    private void OnToggleFrameInfoClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var res = SmartScriptEditor.ToggleFrameInfo(_activeDoc.Content);
        var enabled = SmartScriptEditor.IsFrameInfoEnabled(res.UpdatedScript);
        ApplySmartEditResult(res, enabled
            ? L.T("已开启帧信息叠加 (FrameInfo)。", "Enabled FrameInfo overlay.")
            : L.T("已关闭帧信息叠加 (FrameInfo)。", "Disabled FrameInfo overlay."));
        if (_previewWindow is not null) await EvaluateAndRenderAsync();
    }, L.T("切换 FrameInfo 失败", "Failed to toggle FrameInfo"));

    private void OnAnalyzeRepairsQuickClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => RunEditorRepairScanAsync(deep: false), L.T("脏边分析失败", "Edge scan failed"));

    private void OnAnalyzeRepairsDeepClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => RunEditorRepairScanAsync(deep: true), L.T("脏边深度扫描失败", "Deep edge scan failed"));

    private async Task RunEditorRepairScanAsync(bool deep)
    {
        if (_previewWindow is null || !ReferenceEquals(_previewBoundDoc, _activeDoc) || _outputs.Count == 0)
        {
            await EvaluateAndRenderAsync();
        }
        if (_previewWindow is null || _outputs.Count == 0) return;
        _previewWindow.RestoreFromMinimized();
        await _previewWindow.RunDirtyEdgeScanAsync(sampleCount: deep ? 36u : 12u, maxEdgeLines: deep ? 6u : 4u);
    }

    private void OnCheckBluraySeamsClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("选择蓝光播放列表 (.mpls)", "Select Blu-ray Playlist (.mpls)"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("蓝光播放列表", "Blu-ray Playlist")) { Patterns = ["*.mpls"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var activeOut = _outputs.FirstOrDefault();
        var fps = activeOut is { FpsNum: > 0, FpsDen: > 0 } ? (double)activeOut.FpsNum / activeOut.FpsDen : 24000.0 / 1001.0;
        uint? numFrames = activeOut is { NumFrames: > 0 } ? activeOut.NumFrames : null;

        var report = BlurayPlaylistParser.ParseSeamsFromFile(path, fps, numFrames);
        var name = Path.GetFileName(path);
        AppendLog(L.T(
            $"[MPLS] {name}: 共 {report.PlayItemCount} 个 PlayItem，总时长 {TimeSpan.FromSeconds(report.TotalSeconds):hh\\:mm\\:ss\\.fff}，检测到 {report.Seams.Count} 处接缝。",
            $"[MPLS] {name}: {report.PlayItemCount} PlayItems, duration {TimeSpan.FromSeconds(report.TotalSeconds):hh\\:mm\\:ss\\.fff}, {report.Seams.Count} seam(s)."));
        foreach (var seam in report.Seams)
        {
            AppendLog(L.T(
                $"  - PlayItem #{seam.PlayItemIndex}: 第 {seam.FrameNumber} 帧 ({seam.ClipName} @ {TimeSpan.FromSeconds(seam.TimeSeconds):hh\\:mm\\:ss\\.fff})",
                $"  - PlayItem #{seam.PlayItemIndex}: frame #{seam.FrameNumber} ({seam.ClipName} @ {TimeSpan.FromSeconds(seam.TimeSeconds):hh\\:mm\\:ss\\.fff})"));
        }
        SetLogDrawerVisible(true);

        if (report.Seams.Count > 0 && _previewWindow is not null)
        {
            _previewWindow.ApplyBluraySeamMarkers(name, report);
            _previewWindow.RestoreFromMinimized();
        }
        StatusText.Text = report.Seams.Count > 0
            ? L.T($"[MPLS] {name} 检测到 {report.Seams.Count} 处 M2TS 接缝（首处 #{report.Seams[0].FrameNumber}）。", $"[MPLS] {name}: found {report.Seams.Count} M2TS seam(s) (first at #{report.Seams[0].FrameNumber}).")
            : L.T($"[MPLS] {name} 为单分段播放列表，无拼接接缝。", $"[MPLS] {name}: single PlayItem, no seams.");
    }, L.T("蓝光 MPLS 接缝检查失败", "Blu-ray MPLS seam inspection failed"));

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
        var selected = ActiveEditor.SelectedText;
        if (!string.IsNullOrEmpty(selected) && !selected.Contains('\n'))
        {
            FindTextBox.Text = selected;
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
        GoToLineTextBox.Text = ActiveEditor.TextArea.Caret.Line.ToString();
        GoToLineTextBox.Focus();
        GoToLineTextBox.SelectAll();
    }

    private void HideFindBar()
    {
        FindBarBorder.IsVisible = false;
        FindStatusText.Text = string.Empty;
        ActiveEditor.Focus();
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

    private Regex? TryBuildSearchRegex(string query)
    {
        var pattern = FindRegexCheck.IsChecked == true ? query : Regex.Escape(query);
        if (FindWholeWordCheck.IsChecked == true) pattern = $@"\b(?:{pattern})\b";
        var opts = FindMatchCaseCheck.IsChecked == true ? RegexOptions.None : RegexOptions.IgnoreCase;
        try
        {
            return new Regex(pattern, opts, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException)
        {
            FindStatusText.Text = L.T("无效正则", "Invalid regex");
            return null;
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

        var regex = TryBuildSearchRegex(query);
        if (regex is null) return false;

        var editor = ActiveEditor;
        var text = editor.Document.Text;
        MatchCollection matches;
        try
        {
            matches = regex.Matches(text);
            if (matches.Count == 0)
            {
                FindStatusText.Text = L.T("无匹配", "No matches");
                return false;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            FindStatusText.Text = L.T("正则匹配超时", "Regex timed out");
            return false;
        }

        Match? picked = null;
        if (backwards)
        {
            for (var i = matches.Count - 1; i >= 0; i--)
            {
                if (matches[i].Index < editor.SelectionStart)
                {
                    picked = matches[i];
                    break;
                }
            }
            picked ??= matches[^1];
        }
        else
        {
            var after = editor.SelectionStart + Math.Max(1, editor.SelectionLength);
            for (var i = 0; i < matches.Count; i++)
            {
                if (matches[i].Index >= after)
                {
                    picked = matches[i];
                    break;
                }
            }
            picked ??= matches[0];
        }

        editor.Select(picked.Index, picked.Length);
        var loc = editor.Document.GetLocation(picked.Index);
        editor.ScrollToLine(loc.Line);
        FindStatusText.Text = L.T($"第 {loc.Line} 行 ({matches.Count})", $"Ln {loc.Line} ({matches.Count})");
        return true;
    }

    private void ReplaceCurrentOrNext()
    {
        var query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query)) return;
        var regex = TryBuildSearchRegex(query);
        if (regex is null) return;
        var replacement = ReplaceTextBox.Text ?? string.Empty;
        var editor = ActiveEditor;

        if (editor.SelectionLength > 0)
        {
            try
            {
                var start = editor.SelectionStart;
                var len = editor.SelectionLength;
                // Match against full document text so \b, ^, $, and lookarounds evaluate accurately.
                var m = regex.Match(editor.Document.Text, start);
                if (m.Success && m.Index == start && m.Length == len)
                {
                    var replaced = FindRegexCheck.IsChecked == true ? m.Result(replacement) : replacement;
                    editor.Document.Replace(start, len, replaced);
                    editor.Select(start, replaced.Length);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                FindStatusText.Text = L.T("正则匹配超时", "Regex timed out");
                return;
            }
        }
        FindNext(backwards: false);
    }

    private void OnReplaceAllClicked(object? sender, RoutedEventArgs e)
    {
        var query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query)) return;
        var regex = TryBuildSearchRegex(query);
        if (regex is null) return;
        var replacement = ReplaceTextBox.Text ?? string.Empty;
        var editor = ActiveEditor;
        var text = editor.Document.Text;
        try
        {
            var matches = regex.Matches(text);
            if (matches.Count == 0)
            {
                FindStatusText.Text = L.T("无匹配", "No matches");
                return;
            }

            var updated = FindRegexCheck.IsChecked == true
                ? regex.Replace(text, replacement)
                : regex.Replace(text, _ => replacement);
            editor.Document.Replace(0, editor.Document.TextLength, updated);
            FindStatusText.Text = L.T($"已替换 {matches.Count} 处", $"Replaced {matches.Count}");
        }
        catch (RegexMatchTimeoutException)
        {
            FindStatusText.Text = L.T("正则匹配超时", "Regex timed out");
        }
    }

    private async Task HandlePreviewFilesDroppedAsync(IReadOnlyList<string> paths)
    {
        var existing = paths.Where(File.Exists).ToList();
        if (existing.Count == 0) return;

        // Dropping a single .txt OGM chapter file onto PreviewWindow imports chapters directly.
        if (existing.Count == 1
            && _previewWindow is not null
            && string.Equals(Path.GetExtension(existing[0]), ".txt", StringComparison.OrdinalIgnoreCase))
        {
            if (await _previewWindow.TryImportOgmChaptersFileAsync(existing[0]))
            {
                return;
            }
        }

        // Dropping 1 script (.vpy/.py) + 1 video/image onto PreviewWindow opens the script and starts Quick Compare.
        if (existing.Count == 2)
        {
            static bool IsScriptFile(string p) => Path.GetExtension(p).ToLowerInvariant() is ".vpy" or ".py";
            static bool IsDirectMediaOrImg(string p) =>
                !string.Equals(Path.GetExtension(p), ".mpls", StringComparison.OrdinalIgnoreCase)
                && (MediaExtensions.Contains(Path.GetExtension(p)) || ImageExtensions.Contains(Path.GetExtension(p)));
            string? scriptFile = null;
            string? mediaFile = null;
            if (IsScriptFile(existing[0]) && IsDirectMediaOrImg(existing[1])) { scriptFile = existing[0]; mediaFile = existing[1]; }
            else if (IsScriptFile(existing[1]) && IsDirectMediaOrImg(existing[0])) { scriptFile = existing[1]; mediaFile = existing[0]; }
            if (scriptFile is not null && mediaFile is not null)
            {
                await OpenLocalPathAsync(scriptFile, autoEvaluateScript: false, autoEvaluateMedia: false);
                PersistRecentFile(mediaFile);
                var doc = _activeDoc;
                var quickScript = ScriptPipeline.BuildScriptVsFileCompareScript(doc.Content, doc.ActiveOutputIndex, mediaFile);
                _stickyPreviewTarget = null;
                _quickCompareState = (doc, mediaFile);
                var name = Path.GetFileName(mediaFile);
                await EvaluateScriptContentAsync(
                    quickScript,
                    L.T($"快速对比: {doc.DisplayTitle} ↔ {name}", $"Quick Compare: {doc.DisplayTitle} ↔ {name}"),
                    enableCompareWipe: true,
                    targetDoc: doc);
                _previewWindow?.SetQuickCompareState(true, name);
                return;
            }
        }

        // Dropping a single video/image onto an active PreviewWindow launches non-destructive Quick Compare
        // against the bound editor script (without modifying or creating any editor tab).
        if (existing.Count == 1
            && _outputs.Count > 0
            && _previewBoundDoc is { } boundDoc)
        {
            var single = existing[0];
            var ext = Path.GetExtension(single);
            if (!string.Equals(ext, ".mpls", StringComparison.OrdinalIgnoreCase)
                && (MediaExtensions.Contains(ext) || ImageExtensions.Contains(ext)))
            {
                PersistRecentFile(single);
                var quickScript = ScriptPipeline.BuildScriptVsFileCompareScript(
                    boundDoc.Content,
                    boundDoc.ActiveOutputIndex,
                    single);
                _stickyPreviewTarget = null;
                _quickCompareState = (boundDoc, single);
                var name = Path.GetFileName(single);
                await EvaluateScriptContentAsync(
                    quickScript,
                    L.T($"快速对比: {boundDoc.DisplayTitle} ↔ {name}", $"Quick Compare: {boundDoc.DisplayTitle} ↔ {name}"),
                    enableCompareWipe: true,
                    targetDoc: boundDoc);
                _previewWindow?.SetQuickCompareState(true, name);
                return;
            }
        }

        _quickCompareState = null;
        _previewWindow?.SetQuickCompareState(false, null);
        await OpenLocalPathsAsync(existing, autoEvaluateScripts: true);
    }

    private Task EvaluateAndRenderAsync(bool enableCompareWipe = false, ScriptDocument? targetDoc = null)
    {
        var doc = targetDoc ?? _activeDoc;
        _stickyPreviewTarget = null;
        _quickCompareState = null;
        _previewWindow?.SetQuickCompareState(false, null);
        var autoWipe = enableCompareWipe || SmartScriptEditor.IsBeforeAfterCompareEnabled(doc.Content);
        return EvaluateScriptContentAsync(doc.Content, null, autoWipe, doc);
    }

    private void AbortActiveEvaluation(string? reasonStatus = null)
    {
        if (!_isEvaluating) return;
        _evalCancelledByUser = true;
        _pendingReloadAfterEval = false;
        _evalSlowHintTimer.Stop();
        StatusText.Text = reasonStatus ?? L.T("正在中止脚本执行...", "Aborting script execution...");
        _worker.ForceKill();
    }

    private void OnCancelEvalClicked(object? sender, RoutedEventArgs e) => AbortActiveEvaluation();

    private async Task EvaluateScriptContentAsync(string scriptContent, string? bannerLabel, bool enableCompareWipe = false, ScriptDocument? targetDoc = null)
    {
        if (_isEvaluating)
        {
            _pendingReloadAfterEval = true;
            return;
        }
        var doc = targetDoc ?? _activeDoc;
        _isEvaluating = true;
        _evaluatingDoc = doc;
        _evalCancelledByUser = false;
        _pendingReloadAfterEval = false;
        EvalProgressBar.IsIndeterminate = true;
        EvalProgressBar.Value = 0;
        EvalProgressBar.IsVisible = true;
        CancelEvalButton.IsVisible = true;
        UpdateResponsiveTitleBarLayout();
        EvalPreviewButton.IsEnabled = false;
        PreviewNodeCursorBtn.IsEnabled = false;
        SendToFeButton.IsEnabled = false;
        StatusText.Text = L.T($"正在执行 {doc.DisplayTitle}...", $"Running {doc.DisplayTitle}...");
        _evalSlowHintTimer.Stop();
        _evalSlowHintTimer.Start();
        try
        {
            if (!_worker.IsRunning) await EnsureWorkerStartedAsync();
            if (!_worker.IsRunning) return;

            var scriptPath = doc.FilePath ?? doc.Title;
            var workDir = doc.FilePath is not null ? Path.GetDirectoryName(doc.FilePath) : Path.GetTempPath();
            var eval = await _worker.EvalScriptAsync(scriptContent, scriptPath, workDir);
            if (_evalCancelledByUser || _isClosing || !_documents.Contains(doc)) return;
            _outputs = eval.Outputs;
            if (eval.Outputs.Count == 0)
            {
                StatusText.Text = L.T("脚本执行完成，但未设置任何视频输出（缺少 set_output()）。", "Script produced no video output (missing set_output()).");
                UpdatePreviewStateText();
                return;
            }

            var preview = EnsurePreviewWindowOpen();
            _previewBoundDoc = doc;
            preview.UpdateOutputs(
                eval.Outputs,
                doc.ActiveOutputIndex,
                doc.CurrentFrame,
                bannerLabel ?? doc.DisplayTitle,
                enableCompareWipe,
                sessionScriptPath: ResolveSessionKey(doc),
                preserveSessionBinding: _stickyPreviewTarget is not null,
                sourceMediaPath: ScriptPipeline.ExtractPrimarySourceMediaPath(doc.Content, doc.FilePath));
            UpdatePreviewStateText();

            var label = bannerLabel ?? $"[{eval.Outputs[0].Index}] {eval.Outputs[0].Name}";
            StatusText.Text = L.T(
                $"已加载 {eval.Outputs.Count} 路输出 ({eval.EvalMs:F2} ms) · {label}",
                $"Loaded {eval.Outputs.Count} output(s) in {eval.EvalMs:F2} ms · {label}");
        }
        catch (Exception ex)
        {
            if (_evalCancelledByUser)
            {
                StatusText.Text = L.T("已中止脚本执行，可重新按 F5 预览。", "Script execution aborted — press F5 to preview again.");
            }
            else
            {
                ReportError(L.T("脚本执行错误", "Script evaluation error"), ex.Message);
            }
        }
        finally
        {
            _evalSlowHintTimer.Stop();
            _isEvaluating = false;
            _evaluatingDoc = null;
            _evalCancelledByUser = false;
            EvalProgressBar.IsVisible = false;
            EvalProgressBar.IsIndeterminate = true;
            EvalProgressBar.Value = 0;
            CancelEvalButton.IsVisible = false;
            UpdateResponsiveTitleBarLayout();
            EvalPreviewButton.IsEnabled = true;
            PreviewNodeCursorBtn.IsEnabled = true;
            SendToFeButton.IsEnabled = true;
            if (_pendingReloadAfterEval && !_isClosing && _previewWindow is not null)
            {
                _pendingReloadAfterEval = false;
                Dispatcher.UIThread.Post(() => RunSafe(ReloadActivePreviewAsync, L.T("刷新预览失败", "Preview reload failed")));
            }
        }
    }

    private void InsertSnippetIntoEditor(string snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return;
        var editor = ActiveEditor;
        var doc = editor.Document;
        var offset = editor.CaretOffset;
        var prefix = offset > 0 && doc.GetCharAt(offset - 1) != '\n' ? Environment.NewLine : string.Empty;
        doc.Insert(offset, prefix + snippet + Environment.NewLine);
        StatusText.Text = L.T($"已插入：{snippet.Split('\n')[0]}", $"Inserted: {snippet.Split('\n')[0]}");
    }

    private async Task LoadPluginCatalogAsync()
    {
        if (!_worker.IsRunning || _isClosing) return;
        try
        {
            var res = await _worker.IntrospectPluginsAsync();
            if (_isClosing) return;
            _pluginCatalog = res.Plugins;
            if (InsertMenuButton.Flyout is MenuFlyout insertFlyout) PopulateInsertMenu(insertFlyout);
            ScheduleDiagnostics();
        }
        catch (Exception ex)
        {
            AppendLog($"{L.T("[插件]", "[plugins]")} {ex.Message}");
        }
    }

    private void OnGotoDefinitionClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(GotoDefinitionAtCaretAsync, L.T("跳转定义失败", "Go to definition failed"));

    private async Task GotoDefinitionAtCaretAsync()
    {
        var editor = ActiveEditor;
        var text = editor.Document.Text;
        var offset = editor.CaretOffset;
        var scriptPath = _activeDoc.FilePath;

        var loc = await _pythonIntellisense.GotoDefinitionAsync(text, offset, scriptPath);
        if (_isClosing) return;
        if (loc is null)
        {
            StatusText.Text = L.T("未找到当前符号的定义位置。", "No definition found for symbol at cursor.");
            return;
        }

        if (loc.IsCurrentBuffer)
        {
            JumpToEditorLine(loc.Line);
            StatusText.Text = L.T($"已跳转至 '{loc.Name}' 定义（第 {loc.Line} 行）。", $"Jumped to '{loc.Name}' definition (line {loc.Line}).");
            return;
        }

        if (!string.IsNullOrWhiteSpace(loc.FilePath) && File.Exists(loc.FilePath))
        {
            var content = await File.ReadAllTextAsync(loc.FilePath);
            if (_isClosing) return;
            OpenOrCreateTab(Path.GetFileName(loc.FilePath), content, loc.FilePath);
            JumpToEditorLine(loc.Line);
            StatusText.Text = L.T(
                $"已打开 {Path.GetFileName(loc.FilePath)}:{loc.Line} ({loc.Name})",
                $"Opened {Path.GetFileName(loc.FilePath)}:{loc.Line} ({loc.Name})");
        }
    }

    private static void CancelAndDispose(ref CancellationTokenSource? field)
    {
        var prev = Interlocked.Exchange(ref field, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private void WireEditorHover(AvaloniaEdit.TextEditor editor)
    {
        editor.PointerHover += (_, ev) =>
        {
            if (_isClosing) return;
            var pos = editor.GetPositionFromPoint(ev.GetPosition(editor));
            if (pos is null) return;
            var doc = editor.Document;
            if (pos.Value.Line < 1 || pos.Value.Line > doc.LineCount) return;
            var offset = doc.GetOffset(pos.Value.Location);
            var text = doc.Text;
            var scriptPath = ReferenceEquals(editor, SecondaryEditor) ? _rightDoc?.FilePath : _leftDoc?.FilePath ?? _activeDoc.FilePath;

            var vsHover = CompletionHelper.QueryVsApiHover(text, offset, _pluginCatalog);
            if (vsHover is not null)
            {
                ShowEditorHoverTooltip(editor, vsHover);
                return;
            }

            CancelAndDispose(ref _hoverCts);
            var cts = new CancellationTokenSource();
            _hoverCts = cts;
            _ = Task.Run(async () =>
            {
                var pyHover = await _pythonIntellisense.HoverAsync(text, offset, scriptPath, cts.Token).ConfigureAwait(false);
                if (pyHover is null || cts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosing || cts.IsCancellationRequested) return;
                    ShowEditorHoverTooltip(editor, pyHover);
                });
            });
        };
        editor.PointerHoverStopped += (_, _) =>
        {
            CancelAndDispose(ref _hoverCts);
            ToolTip.SetIsOpen(editor.TextArea, false);
            ToolTip.SetTip(editor.TextArea, null);
        };
    }

    private static void ShowEditorHoverTooltip(AvaloniaEdit.TextEditor editor, PythonHoverInfo info)
    {
        var header = !string.IsNullOrWhiteSpace(info.Signature) ? info.Signature : info.Title;
        var tipText = !string.IsNullOrWhiteSpace(info.Docstring)
            ? $"{header}\n\n{info.Docstring}"
            : header;
        ToolTip.SetTip(editor.TextArea, tipText);
        ToolTip.SetIsOpen(editor.TextArea, true);
    }

    private void TriggerCompletion(AvaloniaEdit.Editing.TextArea textArea)
    {
        var docText = textArea.Document.Text;
        var caretOffset = textArea.Caret.Offset;
        if (_pluginCatalog.Count > 0)
        {
            var query = CompletionHelper.Query(docText, caretOffset, _pluginCatalog);
            if (query.Items.Count > 0)
            {
                ShowCompletionWindow(textArea, query);
                return;
            }
        }

        // Fall back asynchronously to third-party Python package introspection (Jedi / importlib+inspect)
        CancelAndDispose(ref _completionCts);
        var cts = new CancellationTokenSource();
        _completionCts = cts;
        var scriptPath = ReferenceEquals(textArea, SecondaryEditor.TextArea) ? _rightDoc?.FilePath : _leftDoc?.FilePath ?? _activeDoc.FilePath;
        _ = Task.Run(async () =>
        {
            var pyQuery = await _pythonIntellisense.CompleteAsync(docText, caretOffset, scriptPath, cts.Token).ConfigureAwait(false);
            if (pyQuery.Items.Count == 0 || cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || cts.IsCancellationRequested) return;
                if (textArea.Caret.Offset != caretOffset || !string.Equals(textArea.Document.Text, docText, StringComparison.Ordinal)) return;
                ShowCompletionWindow(textArea, pyQuery);
            });
        });
    }

    private void ShowCompletionWindow(AvaloniaEdit.Editing.TextArea textArea, CompletionQueryResult query)
    {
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

    private void ClearDiagnosticsState()
    {
        _latestDiagnostics = [];
        _latestDiagnosticsDoc = null;
        _latestDiagnosticsSnapshot = null;
        DiagnosticsBadgeButton.ContextFlyout = null;
        DiagnosticsBadgeButton.Content = L.T("✓ 就绪", "✓ Ready");
        DiagnosticsBadgeButton.Bind(Button.ForegroundProperty, DiagnosticsBadgeButton.GetResourceObservable("SubtleTextBrush"));
        ToolTip.SetTip(DiagnosticsBadgeButton, null);
    }

    private void ScheduleDiagnostics()
    {
        if (!_settings.AutoDiagnostics || !_worker.IsRunning || _isClosing) return;
        var doc = _activeDoc;
        _diagScheduler.Schedule((doc, doc.Content, doc.FilePath ?? doc.Title));
    }

    private async Task ExecuteDiagnoseRequestAsync((ScriptDocument Doc, string Content, string Filename) req, CancellationToken ct)
    {
        if (!_worker.IsRunning) return;
        var targetDoc = req.Doc;
        var res = await _worker.DiagnoseScriptAsync(req.Content, req.Filename, ct).ConfigureAwait(false);
        if (_isClosing) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_activeDoc, targetDoc) || !string.Equals(_activeDoc.Content, req.Content, StringComparison.Ordinal))
            {
                return;
            }
            _latestDiagnostics = res.Diagnostics;
            _latestDiagnosticsDoc = targetDoc;
            _latestDiagnosticsSnapshot = req.Content;
            var errs = res.Diagnostics.Count(d => d.Severity == "error");
            var warns = res.Diagnostics.Count(d => d.Severity == "warning");
            if (errs > 0)
            {
                DiagnosticsBadgeButton.Content = L.T($"✕ {errs} 错误 ({res.ElapsedMs:F1} ms)", $"✕ {errs} err ({res.ElapsedMs:F1} ms)");
                DiagnosticsBadgeButton.Bind(Button.ForegroundProperty, DiagnosticsBadgeButton.GetResourceObservable("AppErrorBrush"));
                ToolTip.SetTip(DiagnosticsBadgeButton, $"L{res.Diagnostics[0].Line}: {res.Diagnostics[0].Message}");
            }
            else if (warns > 0)
            {
                DiagnosticsBadgeButton.Content = L.T($"⚠ {warns} 警告 ({res.ElapsedMs:F1} ms)", $"⚠ {warns} warn ({res.ElapsedMs:F1} ms)");
                DiagnosticsBadgeButton.Bind(Button.ForegroundProperty, DiagnosticsBadgeButton.GetResourceObservable("AppWarningBrush"));
                ToolTip.SetTip(DiagnosticsBadgeButton, $"L{res.Diagnostics[0].Line}: {res.Diagnostics[0].Message}");
            }
            else
            {
                DiagnosticsBadgeButton.Content = L.T($"✓ 正常 ({res.ElapsedMs:F1} ms)", $"✓ OK ({res.ElapsedMs:F1} ms)");
                DiagnosticsBadgeButton.Bind(Button.ForegroundProperty, DiagnosticsBadgeButton.GetResourceObservable("SubtleTextBrush"));
                ToolTip.SetTip(DiagnosticsBadgeButton, L.T("无语法或 VapourSynth 插件警告", "No syntax or VapourSynth plugin warnings"));
            }
            RebuildDiagnosticsQuickFixMenu();
        });
    }

    private void RebuildDiagnosticsQuickFixMenu()
    {
        var fixable = _latestDiagnostics.Where(static d => !string.IsNullOrWhiteSpace(d.QuickFixReplacement)).ToList();
        if (fixable.Count == 0)
        {
            DiagnosticsBadgeButton.ContextFlyout = null;
            return;
        }
        var flyout = new MenuFlyout();
        foreach (var diag in fixable.Take(8))
        {
            var captured = diag;
            var item = new MenuItem
            {
                Header = $"L{captured.Line}: {captured.QuickFixLabel ?? captured.QuickFixReplacement} ({captured.Message})"
            };
            item.Click += (_, _) => ApplyDiagnosticQuickFix(captured);
            flyout.Items.Add(item);
        }
        DiagnosticsBadgeButton.ContextFlyout = flyout;
    }

    private void ApplyDiagnosticQuickFix(ScriptDiagnostic diag)
    {
        if (string.IsNullOrEmpty(diag.QuickFixReplacement)) return;
        if (!ReferenceEquals(_activeDoc, _latestDiagnosticsDoc)) return;
        var editor = ActiveEditor;
        var doc = editor.Document;
        if (doc is null || !string.Equals(doc.Text, _latestDiagnosticsSnapshot, StringComparison.Ordinal))
        {
            StatusText.Text = L.T("脚本内容已变更，正在重新诊断，完成后再应用快速修复。", "Script changed since diagnostics ran — re-running diagnostics before Quick-Fix.");
            ScheduleDiagnostics();
            return;
        }
        if (diag.Line < 1 || diag.Line > doc.LineCount) return;

        var lineSeg = doc.GetLineByNumber((int)diag.Line);
        var startCol = Math.Clamp((int)diag.Column - 1, 0, lineSeg.Length);
        var endCol = Math.Clamp((int)diag.EndColumn - 1, startCol, lineSeg.Length);
        var offset = lineSeg.Offset + startCol;
        var len = Math.Max(0, endCol - startCol);
        doc.Replace(offset, len, diag.QuickFixReplacement);
        _latestDiagnostics = [];
        _latestDiagnosticsSnapshot = null;
        DiagnosticsBadgeButton.ContextFlyout = null;
        JumpToEditorLine((int)diag.Line, (int)diag.Column);
        StatusText.Text = L.T(
            $"已应用快速修复 (L{diag.Line})：{diag.QuickFixLabel ?? diag.QuickFixReplacement}",
            $"Applied Quick-Fix (L{diag.Line}): {diag.QuickFixLabel ?? diag.QuickFixReplacement}");
    }

    private void OnDiagnosticsBadgeClicked(object? sender, RoutedEventArgs e)
    {
        if (_latestDiagnostics.Count == 0 || !ReferenceEquals(_activeDoc, _latestDiagnosticsDoc))
        {
            StatusText.Text = L.T("没有语法或 VapourSynth 插件诊断项。", "No syntax or VapourSynth plugin diagnostics.");
            return;
        }
        foreach (var d in _latestDiagnostics)
        {
            var fixHint = !string.IsNullOrWhiteSpace(d.QuickFixLabel)
                ? L.T($"  [快速修复: {d.QuickFixLabel} — 右键点击诊断徽章]", $"  [Quick-Fix: {d.QuickFixLabel} — right-click badge]")
                : string.Empty;
            AppendLog($"[{d.Severity.ToUpperInvariant()}] line {d.Line}, col {d.Column}: {d.Message}{fixHint}");
        }
        SetLogDrawerVisible(true);

        var first = _latestDiagnostics[0];
        JumpToEditorLine((int)first.Line, (int)first.Column);
    }

    private void OnSendToFeClicked(object? sender, RoutedEventArgs e) => RunSafe(SendOrExportCleanScriptAsync, L.T("发送压制脚本失败", "Send to encode failed"));

    private async Task SendOrExportCleanScriptAsync()
    {
        if (!OperatingSystem.IsWindows() || _isSendingToFe) return;
        if (string.IsNullOrWhiteSpace(_activeDoc.Content))
        {
            StatusText.Text = L.T("脚本为空。", "Script is empty.");
            return;
        }

        _isSendingToFe = true;
        try
        {
            var report = SmartScriptEditor.AnalyzeEncodePreflight(_activeDoc.Content);
            var scriptToSend = _activeDoc.Content;
            var autoFixed = false;

            if (report.HasAnyIssue)
            {
                AppendLog($"{L.T("[预检]", "[Preflight]")} {report.FormatSummary(L.IsZh)}");
                var dlg = new PreflightDialog(report);
                await dlg.ShowDialog(this);
                if (dlg.Choice == PreflightChoice.Cancel)
                {
                    StatusText.Text = L.T("已取消发送压制。", "Encode send cancelled.");
                    return;
                }
                if (dlg.Choice == PreflightChoice.AutoFixAndContinue)
                {
                    scriptToSend = SmartScriptEditor.AutoFixForEncode(_activeDoc.Content);
                    if (!string.Equals(_activeDoc.Content, scriptToSend, StringComparison.Ordinal))
                    {
                        var textDoc = GetOrCreateTextDocument(_activeDoc);
                        textDoc.Replace(0, textDoc.TextLength, scriptToSend);
                    }
                    autoFixed = true;
                }
            }

            var pipe = !string.IsNullOrWhiteSpace(_fePipeName) ? _fePipeName : _settings.FePipeName;
            var msg = new FeBridgeMessage("encode_script", _activeDoc.FilePath, scriptToSend, "ready");
            // Grant FlowEncode OS foreground activation permission BEFORE sending so it can restore & focus its window.
            PlatformWindowHelper.AllowAnyForegroundActivation();
            var (sent, reply) = await FeBridgeClient.TrySendAsync(msg, pipe);
            if (sent)
            {
                PlatformWindowHelper.TryRestoreAndFocusExternalProcess("FlowEncode");
                StatusText.Text = string.IsNullOrWhiteSpace(reply)
                    ? L.T("已将脚本发送至 FlowEncode。", "Sent script to FlowEncode.")
                    : $"FlowEncode: {reply}";
                return;
            }

            // If the FlowEncode IPC pipe is unavailable, fall back to launching FlowEncode with the script path directly.
            var feExe = FeBridgeClient.TryDetectFlowEncodeExecutable();
            if (!string.IsNullOrWhiteSpace(feExe))
            {
                var handoffPath = FeBridgeClient.ResolveOrStageScriptPathForLaunch(_activeDoc.FilePath, scriptToSend);
                if (!string.IsNullOrWhiteSpace(handoffPath))
                {
                    _feInstalledDetected = true;
                    SendToFeButton.IsVisible = true;
                    UpdateResponsiveTitleBarLayout();
                    if (FeBridgeClient.TryLaunchWithScript(feExe, handoffPath, PlatformWindowHelper.AllowAnyForegroundActivation))
                    {
                        // Restore and focus an existing minimized/backgrounded FlowEncode window after handoff.
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(350).ConfigureAwait(false);
                            PlatformWindowHelper.TryRestoreAndFocusExternalProcess("FlowEncode");
                        });
                        StatusText.Text = L.T(
                            $"已唤起 FlowEncode 并加载 {Path.GetFileName(handoffPath)} 进入压制页面。",
                            $"Launched FlowEncode with {Path.GetFileName(handoffPath)} into encoding page.");
                        return;
                    }
                }
            }

            if (Clipboard is not null)
            {
                await Clipboard.SetTextAsync(scriptToSend);
                StatusText.Text = autoFixed
                    ? L.T("预检已自动修复并更新编辑器 — 已将清理后的压制脚本复制到剪贴板。", "Preflight auto-fixed in editor — copied clean encode script to clipboard.")
                    : L.T("预检通过 — 已复制压制脚本到剪贴板。", "Preflight OK — copied encode script to clipboard.");
            }
            else
            {
                StatusText.Text = L.T($"预检：{report.FormatSummary(L.IsZh)}", $"Preflight: {report.FormatSummary(L.IsZh)}");
            }
        }
        finally
        {
            _isSendingToFe = false;
        }
    }

    private async Task ApplyCliRequestAsync(CliRequest req)
    {
        if (_isClosing) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(req.FePipeName) && OperatingSystem.IsWindows())
            {
                _fePipeName = req.FePipeName;
                SendToFeButton.IsVisible = true;
                UpdateResponsiveTitleBarLayout();
            }

            if (req.Theme is "dark" or "light" or "system")
            {
                _cliThemeOverride = req.Theme;
                ApplyEffectiveTheme(req.Theme);
                ApplyEditorThemeHighlighting();
            }

            if (req.Action == "goto" && _previewWindow is not null)
            {
                _previewWindow.RestoreFromMinimized();
            }
            else
            {
                PlatformWindowHelper.RestoreAndBringToFront(this);
            }

            switch (req.Action)
            {
                case "open" or "preview" when !string.IsNullOrWhiteSpace(req.Path):
                    if (!File.Exists(req.Path))
                    {
                        StatusText.Text = L.T($"文件不存在：{req.Path}", $"File not found: {req.Path}");
                        break;
                    }
                    var autoPreview = req.Action == "preview" || req.Frame is not null;
                    await OpenLocalPathAsync(req.Path, autoEvaluateScript: autoPreview, autoEvaluateMedia: autoPreview, initialFrameOverride: req.Frame);
                    if (!autoPreview)
                    {
                        PlatformWindowHelper.RestoreAndBringToFront(this);
                        ActiveEditor.Focus();
                    }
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
                    if (req.Frame is { } cmpFrame) _activeDoc.CurrentFrame = cmpFrame;
                    await EvaluateAndRenderAsync(enableCompareWipe: true);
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
            ReportError(L.T("外部调用失败", "External command failed"), ex.Message);
        }
    }

    private void OnRestartWorkerClicked(object? sender, RoutedEventArgs e) => RunSafe(RestartWorkerCoreAsync, L.T("重启预览引擎失败", "Failed to restart engine"));

    private async Task RestartWorkerCoreAsync()
    {
        _outputs = [];
        _pluginCatalog = [];
        _activeVsLibraryPath = null;
        _stickyPreviewTarget = null;
        _quickCompareState = null;
        _previewWindow?.SetQuickCompareState(false, null);
        _previewWindow?.ResetForWorkerRestart();
        UpdatePreviewStateText();
        StatusText.Text = L.T("正在重启预览引擎...", "Restarting preview engine...");
        await EnsureWorkerStartedAsync();
        if (_worker.IsRunning && !_isClosing && _previewWindow is not null && TryGetPreviewBoundDoc() is not null)
        {
            await ReloadActivePreviewAsync();
        }
    }

    private void ReportError(string prefix, string message)
    {
        StatusText.Text = $"{prefix}: {message.Split('\n', 2)[0]}";
        AppendLog($"[{DateTime.Now:HH:mm:ss}] {prefix}: {message}");
        SetLogDrawerVisible(true);
    }

    private void AppendLog(string line)
    {
        _activeDoc?.AppendLog(line);
        _logDirty = true;
        if (!_logFlushTimer.IsEnabled)
        {
            _logFlushTimer.Start();
        }
    }

    private void OnCopyLogClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (Clipboard is not null && !string.IsNullOrEmpty(LogTextBox.Text))
        {
            await Clipboard.SetTextAsync(LogTextBox.Text);
        }
    }, L.T("复制日志失败", "Failed to copy log"));

    private void OnClearLogClicked(object? sender, RoutedEventArgs e)
    {
        _activeDoc?.ClearLog();
        _logDirty = false;
        _logFlushTimer.Stop();
        LogTextBox.Text = string.Empty;
    }

    private void OnLogPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount < 2 || !e.GetCurrentPoint(LogTextBox).Properties.IsLeftButtonPressed) return;

        var text = LogTextBox.Text;
        if (string.IsNullOrEmpty(text)) return;

        var pos = Math.Clamp(LogTextBox.SelectionStart, 0, Math.Max(0, text.Length - 1));
        if (text[pos] is '\r' or '\n' && pos > 0) pos--;
        var lineStart = pos > 0 ? text.LastIndexOf('\n', pos) + 1 : 0;
        var lineEnd = text.IndexOf('\n', pos);
        if (lineEnd < 0) lineEnd = text.Length;
        var clickedLine = text[lineStart..lineEnd].TrimEnd('\r');

        if ((ScriptPipeline.TryParseErrorLine(clickedLine, out var line)
                || ScriptPipeline.TryParseErrorLine(text, out line))
            && line >= 1)
        {
            Dispatcher.UIThread.Post(() =>
            {
                JumpToEditorLine(line);
                StatusText.Text = L.T($"已跳转到第 {line} 行。", $"Jumped to line {line}.");
            }, DispatcherPriority.Background);
        }
    }
}
