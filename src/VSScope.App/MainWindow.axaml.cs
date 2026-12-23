using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit.CodeCompletion;
using VSScope.App.Resources;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class MainWindow : Window
{
    private readonly record struct FrameRenderRequest(
        OutputDescriptor Output,
        uint FrameNumber,
        RenderViewParams View,
        bool IncludeAllProps,
        CompareRenderSpec? Compare = null);

    private readonly record struct CompareRenderSpec(
        bool SlotAPinned,
        int OutputA,
        uint FrameA,
        RenderViewParams ViewA,
        OutputDescriptor OutputB,
        uint FrameB,
        RenderViewParams ViewB,
        CompareParams Params,
        uint ExpectedWidth,
        uint ExpectedHeight,
        string LabelA,
        string LabelB);

    private readonly record struct PipetteRequest(int OutputIndex, uint FrameNumber, uint X, uint Y);
    private readonly record struct LoupeRequest(uint X, uint Y);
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
    private readonly LatestWinsScheduler<FrameRenderRequest> _renderScheduler;
    private readonly LatestWinsScheduler<PipetteRequest> _pipetteScheduler;
    private readonly LatestWinsScheduler<LoupeRequest> _loupeScheduler;
    private readonly LatestWinsScheduler<(string Content, string Filename)> _diagScheduler;
    private readonly DispatcherTimer _diagDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly DispatcherTimer _playbackTimer = new();
    private readonly DispatcherTimer _blinkTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<ScriptDocument> _documents = [];
    private readonly StringBuilder _logBuffer = new();
    private readonly ComparisonBasket _basket = new();
    private readonly List<SceneRange> _sceneRanges = [];
    private readonly List<ChapterEntry> _chapters = [];
    private readonly InstanceBridgeServer _instanceBridge = new();
    private readonly CliRequest? _initialRequest;
    private readonly List<PluginFunctionItem> _allPluginFunctions = [];
    private IReadOnlyList<PluginDescriptor> _pluginCatalog = [];
    private IReadOnlyList<ScriptDiagnostic> _latestDiagnostics = [];
    private CompletionWindow? _completionWindow;
    private MonitorWindow? _monitorWindow;
    private uint? _pendingSceneIn;
    private string? _fePipeName;

    private ScriptDocument _activeDoc;
    private IReadOnlyList<OutputDescriptor> _outputs = [];
    private IReadOnlyList<PipelineNode> _renderedNodes = [];
    private OutputDescriptor? _activeOutput;
    private uint _currentFrame;
    private bool _workerSupportsZeroCopy;
    private bool _suppressUiEvents = true;
    private bool _isPlaying;
    private bool _activeDocWasDirty;
    private int _untitledCounter = 1;
    private bool _isClosing;

    private string _compareMode = "single";
    private bool _hasPinnedSnapshot;
    private uint _pinnedWidth;
    private uint _pinnedHeight;
    private string _pinnedLabel = "Pinned A";
    private double _wipeSplitRatio = 0.5;
    private bool _draggingWipe;
    private bool _blinkShowB;
    private float _compareShiftX;
    private float _compareShiftY;

    public MainWindow() : this(null) { }

    public MainWindow(CliRequest? initialRequest)
    {
        _initialRequest = initialRequest;
        _fePipeName = initialRequest?.FePipeName ?? Environment.GetEnvironmentVariable("VSSCOPE_FE_PIPE");
        InitializeComponent();
        _suppressUiEvents = false;
        SendToFeButton.IsVisible = !string.IsNullOrWhiteSpace(_fePipeName);

        _renderScheduler = new LatestWinsScheduler<FrameRenderRequest>(
            ExecuteRenderRequestAsync,
            ex => Dispatcher.UIThread.Post(() => ReportError("Render error", ex.Message)));
        _pipetteScheduler = new LatestWinsScheduler<PipetteRequest>(
            ExecutePipetteRequestAsync,
            _ => { });
        _loupeScheduler = new LatestWinsScheduler<LoupeRequest>(
            ExecuteLoupeRequestAsync,
            _ => { });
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
        PreviewHost.ZoomChanged += OnViewportZoomChanged;
        PreviewHost.PixelHovered += OnViewportPixelHovered;
        PreviewHost.DisplayRectChanged += rect =>
        {
            UpdateWipeHandlePosition(rect);
            UpdateCropOverlayVisual(rect);
        };

        _worker.StderrReceived += line => Dispatcher.UIThread.Post(() => AppendLog($"[worker] {line}"));
        _playbackTimer.Tick += OnPlaybackTick;
        _blinkTimer.Tick += (_, _) =>
        {
            _blinkShowB = !_blinkShowB;
            BlinkToggleSlotButton.Content = _blinkShowB ? "Show: B" : "Show: A";
            ScheduleActiveFrameRender();
        };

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
            _monitorWindow?.Close();
            _playbackTimer.Stop();
            _blinkTimer.Stop();
            _diagDebounceTimer.Stop();
            _renderScheduler.Dispose();
            _pipetteScheduler.Dispose();
            _loupeScheduler.Dispose();
            _diagScheduler.Dispose();
            LoupeView.Dispose();
            PreviewHost.Dispose();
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
            await PreviewHost.InitializeGpuInteropAsync();

            var path = LocateWorkerExecutable();
            if (path is null)
            {
                RuntimeBadge.Text = "Worker binary missing (run cargo build --release)";
                return;
            }

            var info = await _worker.StartAsync(
                path,
                preferredLuid: PreviewHost.CompositorLuid,
                uiPid: (uint)Environment.ProcessId);

            _workerSupportsZeroCopy = PreviewHost.SupportsZeroCopy && info.ExternalMemorySupported;
            var transport = _workerSupportsZeroCopy ? "Zero-Copy GPU" : "SHM Fallback";
            RuntimeBadge.Text = $"{info.VsVersion} · {info.GpuName ?? "CPU"} · {transport}";
            StatusText.Text = "Worker ready.";
            await LoadPluginCatalogAsync();
        }
        catch (Exception ex)
        {
            RuntimeBadge.Text = "Worker startup failed";
            ReportError("Worker startup failed", ex.Message);
        }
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
                Padding = new Thickness(8, 3),
                BorderThickness = new Thickness(1),
                BorderBrush = isSelected
                    ? this.FindResource("CompareSlotABrush") as IBrush
                    : this.FindResource("CardBorderBrush") as IBrush,
                Background = isSelected
                    ? this.FindResource("CardBrush") as IBrush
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
        if (!force && nodes.SequenceEqual(_renderedNodes))
        {
            return;
        }
        _renderedNodes = nodes;
        PipelineNodesPanel.Children.Clear();
        PipelineStripBorder.IsVisible = nodes.Count > 0;

        foreach (var node in nodes)
        {
            var chip = new Button
            {
                Content = $"{node.Name} (L{node.LineNumber})",
                Padding = new Thickness(7, 2),
                FontSize = 11.5,
                FontFamily = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default
            };
            chip.Click += async (_, _) => await EvaluateNodeAsync(node);
            PipelineNodesPanel.Children.Add(chip);
        }
    }

    private void SwitchDocument(ScriptDocument doc)
    {
        if (ReferenceEquals(doc, _activeDoc)) return;
        _completionWindow?.Close();
        _activeDoc.CurrentFrame = _currentFrame;
        _activeDoc = doc;
        _currentFrame = doc.CurrentFrame;
        _compareShiftX = 0;
        _compareShiftY = 0;
        CompareResetShiftButton.IsVisible = false;
        WorstFramesListPanel.Children.Clear();
        WorstFramesScroll.IsVisible = false;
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
        if (path is not null)
        {
            await OpenLocalPathAsync(path);
        }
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
    }

    private void OnSplitEditorToggled(object? sender, RoutedEventArgs e)
    {
        var split = SplitEditorToggle.IsChecked == true;
        EditorSplitGrid.ColumnDefinitions[1].Width = split ? new GridLength(4) : new GridLength(0);
        EditorSplitGrid.ColumnDefinitions[2].Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        EditorInnerSplitter.IsVisible = split;
        SecondaryEditor.IsVisible = split;
        if (split)
        {
            SecondaryEditor.Document = ScriptEditor.Document;
        }
    }

    private void OnPreviewOnlyToggled(object? sender, RoutedEventArgs e)
    {
        var previewOnly = PreviewOnlyToggle.IsChecked == true;
        EditorPaneBorder.IsVisible = !previewOnly;
        WorkbenchSplitter.IsVisible = !previewOnly;
        WorkbenchGrid.ColumnDefinitions[0].Width = previewOnly ? new GridLength(0) : new GridLength(5, GridUnitType.Star);
        WorkbenchGrid.ColumnDefinitions[1].Width = previewOnly ? new GridLength(0) : new GridLength(6);
    }

    private void OnThemeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || Application.Current is null) return;
        var tag = (ThemeComboBox?.SelectedItem as ComboBoxItem)?.Tag as string;
        Application.Current.RequestedThemeVariant = tag switch
        {
            "dark" => ThemeVariant.Dark,
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
        ApplyEditorThemeHighlighting();
    }

    private void ApplyEditorThemeHighlighting()
    {
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        var def = PythonHighlighting.GetDefinition(isDark);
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
            PreviewOnlyToggle.IsChecked = !(PreviewOnlyToggle.IsChecked == true);
            OnPreviewOnlyToggled(null, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            ToggleMonitorWindow();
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
        if (ctrl && e.Key == Key.OemBackslash)
        {
            e.Handled = true;
            SplitEditorToggle.IsChecked = !(SplitEditorToggle.IsChecked == true);
            OnSplitEditorToggled(null, new RoutedEventArgs());
            return;
        }

        // Preview navigation hotkeys apply only when text editor or input boxes do not hold keyboard focus.
        if (ScriptEditor.TextArea.IsFocused
            || SecondaryEditor.TextArea.IsFocused
            || FrameNumberBox.IsKeyboardFocusWithin
            || StepSizeBox.IsKeyboardFocusWithin
            || e.Source is TextBox)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                e.Handled = true;
                TogglePlayback();
                break;
            case Key.Left:
                e.Handled = true;
                StepFrame(-(int)GetStepSize());
                break;
            case Key.Right:
                e.Handled = true;
                StepFrame((int)GetStepSize());
                break;
            case Key.Home:
                e.Handled = true;
                SeekToFrame(0);
                break;
            case Key.End when _activeOutput is { NumFrames: > 0 }:
                e.Handled = true;
                SeekToFrame(_activeOutput.NumFrames - 1);
                break;
            case Key.S when !ctrl:
                e.Handled = true;
                await ExportCurrentFramePngAsync();
                break;
            case Key.B when !ctrl:
                e.Handled = true;
                BookmarkCurrentFrame();
                break;
            case Key.OemOpenBrackets when !ctrl:
                e.Handled = true;
                JumpToPreviousChapter();
                break;
            case Key.OemCloseBrackets when !ctrl:
                e.Handled = true;
                JumpToNextChapter();
                break;
            case >= Key.D0 and <= Key.D9 when !ctrl:
                var targetIdx = e.Key - Key.D0;
                if (SelectOutputByIndex(targetIdx)) e.Handled = true;
                break;
        }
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
        await EvaluateScriptContentAsync(wrapped, $"Node preview: {node.Name} @ L{node.LineNumber}");
    }

    private Task EvaluateAndRenderAsync() => EvaluateScriptContentAsync(_activeDoc.Content, null);

    private async Task EvaluateScriptContentAsync(string scriptContent, string? bannerLabel)
    {
        StopPlayback();
        try
        {
            if (!_worker.IsRunning)
            {
                await EnsureWorkerStartedAsync();
            }

            var scriptPath = _activeDoc.FilePath ?? _activeDoc.Title;
            var workDir = _activeDoc.FilePath is not null ? Path.GetDirectoryName(_activeDoc.FilePath) : null;
            var eval = await _worker.EvalScriptAsync(scriptContent, scriptPath, workDir);
            if (eval.Outputs.Count == 0)
            {
                _outputs = [];
                _activeOutput = null;
                StatusText.Text = "Script evaluated with 0 video outputs.";
                return;
            }

            var prevIndex = _activeOutput?.Index ?? _activeDoc.ActiveOutputIndex;
            _outputs = eval.Outputs;
            _activeOutput = _outputs.FirstOrDefault(o => o.Index == prevIndex) ?? _outputs[0];

            PopulateOutputSelector();
            ConfigureTimelineBounds(_activeOutput);

            var label = bannerLabel ?? $"[{_activeOutput.Index}] {_activeOutput.Name}";
            StatusText.Text = $"Evaluated {_outputs.Count} output(s) in {eval.EvalMs:F2} ms · {label}";
            ScheduleActiveFrameRender();
        }
        catch (Exception ex)
        {
            ReportError("Script error (editor preserved)", ex.Message);
        }
    }

    private void PopulateOutputSelector()
    {
        _suppressUiEvents = true;
        try
        {
            OutputSelectorComboBox.Items.Clear();
            var selectedIdx = 0;
            for (var i = 0; i < _outputs.Count; i++)
            {
                var o = _outputs[i];
                OutputSelectorComboBox.Items.Add(new ComboBoxItem
                {
                    Content = $"[{o.Index}] {o.Name}",
                    Tag = o.Index
                });
                if (_activeOutput is not null && o.Index == _activeOutput.Index)
                {
                    selectedIdx = i;
                }
            }
            OutputSelectorComboBox.SelectedIndex = selectedIdx;

            var prevA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
            var prevB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
            CompareOutputAComboBox.Items.Clear();
            CompareOutputBComboBox.Items.Clear();

            if (_hasPinnedSnapshot)
            {
                CompareOutputAComboBox.Items.Add(new ComboBoxItem { Content = $"📌 {_pinnedLabel}", Tag = "pinned" });
            }
            foreach (var o in _outputs)
            {
                CompareOutputAComboBox.Items.Add(new ComboBoxItem { Content = $"[{o.Index}] {o.Name}", Tag = o.Index });
                CompareOutputBComboBox.Items.Add(new ComboBoxItem { Content = $"[{o.Index}] {o.Name}", Tag = o.Index });
            }

            SelectComboByTag(CompareOutputAComboBox, prevA, fallbackIndex: 0);
            var defaultBIdx = _outputs.Count > 1 ? 1 : 0;
            SelectComboByTag(CompareOutputBComboBox, prevB, fallbackIndex: defaultBIdx);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private static void SelectComboByTag(ComboBox box, object? tag, int fallbackIndex)
    {
        if (box.Items.Count == 0) return;
        if (tag is not null)
        {
            for (var i = 0; i < box.Items.Count; i++)
            {
                if (box.Items[i] is ComboBoxItem item && Equals(item.Tag, tag))
                {
                    box.SelectedIndex = i;
                    return;
                }
            }
        }
        box.SelectedIndex = Math.Clamp(fallbackIndex, 0, box.Items.Count - 1);
    }

    private void ConfigureTimelineBounds(OutputDescriptor output)
    {
        var maxFrame = output.NumFrames > 0 ? output.NumFrames - 1 : 0u;
        _currentFrame = Math.Min(_currentFrame, maxFrame);

        _suppressUiEvents = true;
        try
        {
            FrameSlider.Maximum = maxFrame;
            FrameSlider.Value = _currentFrame;
            FrameNumberBox.Maximum = maxFrame;
            FrameNumberBox.Value = _currentFrame;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        var sar = VideoMetrics.ComputeSarRatio(output.InitialColor.SarNum, output.InitialColor.SarDen);
        PreviewHost.SetSar(SarToggleButton.IsChecked == true, sar);
        UpdateChapterUi();
    }

    private bool SelectOutputByIndex(int outputIndex)
    {
        var found = _outputs.FirstOrDefault(o => o.Index == outputIndex);
        if (found is null) return false;
        _activeOutput = found;
        _activeDoc.ActiveOutputIndex = found.Index;
        PopulateOutputSelector();
        ConfigureTimelineBounds(found);
        ScheduleActiveFrameRender();
        return true;
    }

    private void OnOutputSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (OutputSelectorComboBox.SelectedItem is ComboBoxItem { Tag: int idx })
        {
            SelectOutputByIndex(idx);
        }
    }

    private void OnFrameNumberChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents || e.NewValue is null) return;
        SeekToFrame((uint)Math.Max(0, (long)e.NewValue.Value));
    }

    private void OnFrameSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SeekToFrame((uint)Math.Max(0, (long)Math.Round(e.NewValue)));
    }

    private void SeekToFrame(uint frame)
    {
        if (_activeOutput is null) return;
        var maxFrame = _activeOutput.NumFrames > 0 ? _activeOutput.NumFrames - 1 : 0u;
        var clamped = Math.Min(frame, maxFrame);
        if (clamped == _currentFrame && _activeOutput is not null)
        {
            SyncFrameControls(clamped);
            return;
        }

        _currentFrame = clamped;
        _activeDoc.CurrentFrame = clamped;
        SyncFrameControls(clamped);
        UpdateChapterTrackOnly();
        ScheduleActiveFrameRender();
    }

    private void SyncFrameControls(uint frame)
    {
        _suppressUiEvents = true;
        try
        {
            FrameSlider.Value = frame;
            FrameNumberBox.Value = frame;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private uint GetStepSize() => StepSizeBox.Value is { } v && v >= 1 ? (uint)v : 1u;

    private void StepFrame(int delta)
    {
        if (_activeOutput is null || _activeOutput.NumFrames == 0) return;
        var next = Math.Clamp((long)_currentFrame + delta, 0, _activeOutput.NumFrames - 1);
        SeekToFrame((uint)next);
    }

    private void OnFirstFrameClicked(object? sender, RoutedEventArgs e) => SeekToFrame(0);
    private void OnStepBackClicked(object? sender, RoutedEventArgs e) => StepFrame(-(int)GetStepSize());
    private void OnStepForwardClicked(object? sender, RoutedEventArgs e) => StepFrame((int)GetStepSize());
    private void OnLastFrameClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is { NumFrames: > 0 }) SeekToFrame(_activeOutput.NumFrames - 1);
    }

    private void OnChapterSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (ChapterComboBox.SelectedItem is ComboBoxItem { Tag: uint frame })
        {
            SeekToFrame(frame);
        }
    }

    private void OnPrevChapterClicked(object? sender, RoutedEventArgs e) => JumpToPreviousChapter();
    private void OnNextChapterClicked(object? sender, RoutedEventArgs e) => JumpToNextChapter();

    private void JumpToPreviousChapter()
    {
        if (ChapterHelper.FindPrevious(_chapters, _currentFrame) is { } ch)
        {
            SeekToFrame(ch.FrameNumber);
        }
    }

    private void JumpToNextChapter()
    {
        if (ChapterHelper.FindNext(_chapters, _currentFrame) is { } ch)
        {
            SeekToFrame(ch.FrameNumber);
        }
    }

    private void OnAddChapterClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        ChapterHelper.Upsert(_chapters, _currentFrame);
        UpdateChapterUi();
        StatusText.Text = $"Added chapter at frame #{_currentFrame} ({_chapters.Count} total).";
    }

    private void OnRemoveChapterClicked(object? sender, RoutedEventArgs e)
    {
        var removed = _chapters.RemoveAll(c => c.FrameNumber == _currentFrame);
        if (removed == 0 && ChapterComboBox.SelectedItem is ComboBoxItem { Tag: uint selFrame })
        {
            removed = _chapters.RemoveAll(c => c.FrameNumber == selFrame);
        }
        if (removed > 0)
        {
            UpdateChapterUi();
            StatusText.Text = $"Removed chapter ({_chapters.Count} remaining).";
        }
    }

    private async void OnImportChaptersClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import OGM Chapters",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("OGM Chapter File") { Patterns = ["*.txt"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var text = await File.ReadAllTextAsync(path);
            var fpsNum = _activeOutput?.FpsNum ?? 24000;
            var fpsDen = _activeOutput?.FpsDen ?? 1001;
            var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : uint.MaxValue;
            var parsed = ChapterHelper.ParseOgmChapters(text, fpsNum, fpsDen, maxFrame);

            _chapters.Clear();
            _chapters.AddRange(parsed);
            UpdateChapterUi();
            StatusText.Text = $"Imported {_chapters.Count} chapter(s) from {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            ReportError("Import chapters failed", ex.Message);
        }
    }

    private async void OnExportChaptersClicked(object? sender, RoutedEventArgs e)
    {
        if (_chapters.Count == 0)
        {
            StatusText.Text = "No chapters to export.";
            return;
        }
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export OGM Chapters",
            SuggestedFileName = "chapters.txt",
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType("OGM Chapter File") { Patterns = ["*.txt"] }]
        });
        var path = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var fpsNum = _activeOutput?.FpsNum ?? 24000;
            var fpsDen = _activeOutput?.FpsDen ?? 1001;
            var ogm = ChapterHelper.ExportOgmChapters(_chapters, fpsNum, fpsDen);
            await File.WriteAllTextAsync(path, ogm);
            StatusText.Text = $"Exported {_chapters.Count} chapter(s) to {path}.";
        }
        catch (Exception ex)
        {
            ReportError("Export chapters failed", ex.Message);
        }
    }

    private void UpdateChapterUi()
    {
        var fpsNum = _activeOutput?.FpsNum ?? 24000;
        var fpsDen = _activeOutput?.FpsDen ?? 1001;
        var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : 0u;

        _suppressUiEvents = true;
        try
        {
            ChapterComboBox.Items.Clear();
            var activeIdx = -1;
            for (var i = 0; i < _chapters.Count; i++)
            {
                var ch = _chapters[i];
                var tc = VideoMetrics.FormatTimecode(ch.FrameNumber, fpsNum, fpsDen);
                ChapterComboBox.Items.Add(new ComboBoxItem
                {
                    Content = $"{ch.Name} · #{ch.FrameNumber} ({tc})",
                    Tag = ch.FrameNumber
                });
                if (ch.FrameNumber <= _currentFrame)
                {
                    activeIdx = i;
                }
            }
            ChapterComboBox.SelectedIndex = activeIdx;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        ChapterStatusText.Text = _chapters.Count == 1 ? "1 chapter" : $"{_chapters.Count} chapters";
        ChapterTrack.UpdateState(_chapters, maxFrame, _currentFrame);
    }

    private void UpdateChapterTrackOnly()
    {
        var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : 0u;
        ChapterTrack.UpdateState(_chapters, maxFrame, _currentFrame);
        if (_chapters.Count == 0) return;

        var activeIdx = -1;
        for (var i = 0; i < _chapters.Count; i++)
        {
            if (_chapters[i].FrameNumber <= _currentFrame)
            {
                activeIdx = i;
            }
        }
        if (ChapterComboBox.SelectedIndex != activeIdx)
        {
            _suppressUiEvents = true;
            try { ChapterComboBox.SelectedIndex = activeIdx; }
            finally { _suppressUiEvents = false; }
        }
    }

    private void OnPlayPauseClicked(object? sender, RoutedEventArgs e) => TogglePlayback();

    private void TogglePlayback()
    {
        if (_isPlaying)
        {
            StopPlayback();
            return;
        }
        if (_activeOutput is null || _activeOutput.NumFrames <= 1) return;

        var fps = _activeOutput.FpsNum > 0 && _activeOutput.FpsDen > 0
            ? (double)_activeOutput.FpsNum / _activeOutput.FpsDen
            : 24.0;
        _playbackTimer.Interval = TimeSpan.FromSeconds(1.0 / Math.Clamp(fps, 1.0, 120.0));
        _isPlaying = true;
        PlayPauseButton.Content = "Pause";
        _playbackTimer.Start();
    }

    private void StopPlayback()
    {
        _isPlaying = false;
        _playbackTimer.Stop();
        PlayPauseButton.Content = "Play";
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (_activeOutput is null || _activeOutput.NumFrames <= 1)
        {
            StopPlayback();
            return;
        }
        var next = _currentFrame + 1;
        if (next >= _activeOutput.NumFrames) next = 0;
        SeekToFrame(next);
    }

    private void OnZoomModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var tag = (ZoomModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (tag == "fit")
        {
            PreviewHost.SetZoom(fit: true, factor: 1.0);
        }
        else if (double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out var factor))
        {
            PreviewHost.SetZoom(fit: false, factor: factor);
        }
    }

    private void OnViewportZoomChanged(bool fit, double factor)
    {
        ZoomStatusText.Text = fit ? "Zoom: Fit" : $"Zoom: {factor * 100.0:0.#}% (1:1 px)";
        _suppressUiEvents = true;
        try
        {
            if (fit)
            {
                ZoomModeComboBox.SelectedIndex = 0;
            }
            else if (Math.Abs(factor - 1.0) < 0.001)
            {
                ZoomModeComboBox.SelectedIndex = 1;
            }
            else if (Math.Abs(factor - 2.0) < 0.001)
            {
                ZoomModeComboBox.SelectedIndex = 2;
            }
            else if (Math.Abs(factor - 4.0) < 0.001)
            {
                ZoomModeComboBox.SelectedIndex = 3;
            }
            else if (Math.Abs(factor - 0.5) < 0.001)
            {
                ZoomModeComboBox.SelectedIndex = 4;
            }
            else
            {
                ZoomModeComboBox.SelectedIndex = -1;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnSarToggled(object? sender, RoutedEventArgs e)
    {
        var sar = _activeOutput is not null
            ? VideoMetrics.ComputeSarRatio(_activeOutput.InitialColor.SarNum, _activeOutput.InitialColor.SarDen)
            : 1.0;
        PreviewHost.SetSar(SarToggleButton.IsChecked == true, sar);
    }

    private void OnPipetteToggled(object? sender, RoutedEventArgs e)
    {
        if (PipetteToggleButton.IsChecked != true)
        {
            PipetteHudBorder.IsVisible = false;
        }
    }

    private void OnLoupeToggled(object? sender, RoutedEventArgs e)
    {
        if (LoupeToggleButton.IsChecked != true)
        {
            LoupeHudBorder.IsVisible = false;
        }
    }

    private void OnCropToggled(object? sender, RoutedEventArgs e)
    {
        var active = CropToggleButton.IsChecked == true;
        CropBarBorder.IsVisible = active;
        CropOverlay.IsVisible = active;
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private CropRect CurrentCropRect() => new(
        (uint)Math.Max(0, (long)(CropLeftBox.Value ?? 0)),
        (uint)Math.Max(0, (long)(CropRightBox.Value ?? 0)),
        (uint)Math.Max(0, (long)(CropTopBox.Value ?? 0)),
        (uint)Math.Max(0, (long)(CropBottomBox.Value ?? 0)));

    private void OnCropValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private void UpdateCropOverlayVisual(Rect displayRect)
    {
        if (_activeOutput is null) return;
        var crop = CurrentCropRect();
        var check = CropHelper.Validate(crop, _activeOutput.Width, _activeOutput.Height, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        CropStatusText.Text = check.IsValid
            ? (check.Warning is null
                ? $"{check.ResultWidth}×{check.ResultHeight} (mod{check.ModX}/mod{check.ModY} OK)"
                : $"{check.ResultWidth}×{check.ResultHeight} · ⚠ {check.Warning}")
            : $"⚠ {check.Warning}";
        CropOverlay.UpdateState(displayRect, _activeOutput.Width, _activeOutput.Height, crop);
    }

    private async void OnCropAutoDetectClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        CropAutoDetectButton.IsEnabled = false;
        try
        {
            StatusText.Text = "Detecting black borders...";
            var detected = await _worker.AutoCropAsync(_activeOutput.Index, sampleCount: 12);
            if (_isClosing) return;
            SetCropBoxes(detected.Crop);
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
            StatusText.Text = $"Auto-crop ({detected.SampledFrames} frames in {detected.ElapsedMs:F1} ms): L={detected.Crop.Left} R={detected.Crop.Right} T={detected.Crop.Top} B={detected.Crop.Bottom}";
        }
        catch (Exception ex)
        {
            ReportError("Auto-crop failed", ex.Message);
        }
        finally
        {
            CropAutoDetectButton.IsEnabled = true;
        }
    }

    private void OnCropAlignClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        var aligned = CropHelper.AlignToSubsampling(
            CurrentCropRect(), _activeOutput.Width, _activeOutput.Height, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        SetCropBoxes(aligned);
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private void OnCropResetClicked(object? sender, RoutedEventArgs e)
    {
        SetCropBoxes(new CropRect(0, 0, 0, 0));
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private void SetCropBoxes(CropRect crop)
    {
        _suppressUiEvents = true;
        try
        {
            CropLeftBox.Value = crop.Left;
            CropRightBox.Value = crop.Right;
            CropTopBox.Value = crop.Top;
            CropBottomBox.Value = crop.Bottom;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnInsertCropClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        var crop = CurrentCropRect();
        var check = CropHelper.Validate(crop, _activeOutput.Width, _activeOutput.Height, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        if (!check.IsValid || crop.IsEmpty)
        {
            StatusText.Text = crop.IsEmpty ? "Crop is 0 on all sides." : (check.Warning ?? "Invalid crop.");
            return;
        }
        var clipVar = ScriptPipeline.FindNodeAtOrBeforeLine(_activeDoc.Content, ScriptEditor.TextArea.Caret.Line)?.Name ?? "clip";
        InsertSnippetIntoEditor(CropHelper.BuildStdCropSnippet(clipVar, crop));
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

    private void OnInspectorTabClicked(object? sender, RoutedEventArgs e)
    {
        var isProps = ReferenceEquals(sender, TabPropsButton);
        var isBasket = ReferenceEquals(sender, TabBasketButton);
        var isScenes = ReferenceEquals(sender, TabScenesButton);
        var isPlugins = ReferenceEquals(sender, TabPluginsButton);
        TabPropsButton.IsChecked = isProps;
        TabBasketButton.IsChecked = isBasket;
        TabScenesButton.IsChecked = isScenes;
        TabPluginsButton.IsChecked = isPlugins;
        InspectorPropsPanel.IsVisible = isProps;
        InspectorBasketPanel.IsVisible = isBasket;
        InspectorScenesPanel.IsVisible = isScenes;
        InspectorPluginsPanel.IsVisible = isPlugins;
        if (isProps && PropsToggleButton.IsChecked == true) ScheduleActiveFrameRender();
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
        if (string.IsNullOrEmpty(query))
        {
            PluginFunctionsList.ItemsSource = _allPluginFunctions.Take(250).ToArray();
            return;
        }

        var filtered = _allPluginFunctions
            .Where(item => item.Display.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(250)
            .ToArray();
        PluginFunctionsList.ItemsSource = filtered;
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
        var window = new CompletionWindow(textArea);
        window.StartOffset = query.ReplaceStartOffset;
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
        if (!_worker.IsRunning || _isClosing) return;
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
        var cleaned = ScriptCleanupHelper.CleanForEncode(_activeDoc.Content);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            StatusText.Text = "Script is empty.";
            return;
        }

        var pipe = string.IsNullOrWhiteSpace(_fePipeName) ? FeBridgeClient.DefaultPipeName : _fePipeName;
        var msg = new FeBridgeMessage("encode_script", _activeDoc.FilePath, cleaned, "ready");
        var (sent, reply) = await FeBridgeClient.TrySendAsync(msg, pipe);
        if (sent)
        {
            StatusText.Text = string.IsNullOrWhiteSpace(reply)
                ? $"Sent cleaned script to FlowEncode ({pipe})."
                : $"FlowEncode: {reply}";
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(cleaned);
            StatusText.Text = "FlowEncode bridge not connected — cleaned encode script copied to clipboard.";
        }
        else
        {
            StatusText.Text = "FlowEncode bridge not connected.";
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
                _suppressUiEvents = true;
                try
                {
                    ThemeComboBox.SelectedIndex = req.Theme switch { "dark" => 1, "light" => 2, _ => 0 };
                }
                finally
                {
                    _suppressUiEvents = false;
                }
                OnThemeChanged(null, new SelectionChangedEventArgs(SelectingItemsControl.SelectionChangedEvent, Array.Empty<object>(), Array.Empty<object>()));
            }

            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            switch (req.Action)
            {
                case "open" or "preview" when !string.IsNullOrWhiteSpace(req.Path) && File.Exists(req.Path):
                    await OpenLocalPathAsync(req.Path);
                    if (req.Frame is { } openFrame) SeekToFrame(openFrame);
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
                    await EvaluateAndRenderAsync();
                    if (_outputs.Count >= 2)
                    {
                        _suppressUiEvents = true;
                        try
                        {
                            _compareMode = "wipe";
                            CompareModeComboBox.SelectedIndex = 1;
                            SelectComboByTag(CompareOutputAComboBox, _outputs[0].Index, 0);
                            SelectComboByTag(CompareOutputBComboBox, _outputs[1].Index, 1);
                        }
                        finally
                        {
                            _suppressUiEvents = false;
                        }
                        UpdateCompareUiVisibility();
                        if (req.Frame is { } cmpFrame) SeekToFrame(cmpFrame);
                        else ScheduleActiveFrameRender();
                    }
                    break;

                case "goto" when req.Frame is { } gotoFrame:
                    SeekToFrame(gotoFrame);
                    break;
            }
        }
        catch (Exception ex)
        {
            ReportError("Bridge command failed", ex.Message);
        }
    }

    private void OnBasketAddClicked(object? sender, RoutedEventArgs e) => BookmarkCurrentFrame();

    private void BookmarkCurrentFrame()
    {
        if (_activeOutput is null) return;
        var tc = VideoMetrics.FormatTimecode(_currentFrame, _activeOutput.FpsNum, _activeOutput.FpsDen);
        if (_basket.Add(_currentFrame, tc))
        {
            RebuildBasketList();
            BasketStatusText.Text = $"Bookmarked frame #{_currentFrame} ({_basket.Items.Count} total).";
            StatusText.Text = BasketStatusText.Text;
        }
    }

    private void OnBasketClearClicked(object? sender, RoutedEventArgs e)
    {
        _basket.Clear();
        RebuildBasketList();
        BasketStatusText.Text = "Basket cleared.";
    }

    private void OnClearWorstFramesClicked(object? sender, RoutedEventArgs e)
    {
        WorstFramesListPanel.Children.Clear();
        WorstFramesScroll.IsVisible = false;
    }

    private async void OnScanWorstFramesClicked(object? sender, RoutedEventArgs e)
    {
        if (!_worker.IsRunning || _outputs.Count < 2)
        {
            BasketStatusText.Text = "Need at least 2 outputs to scan worst frames (A vs B).";
            return;
        }
        var outAIdx = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is int ia ? ia : _outputs[0].Index;
        var outBIdx = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : _outputs[1].Index;
        if (outAIdx == outBIdx)
        {
            outAIdx = _outputs[0].Index;
            outBIdx = _outputs[1].Index;
        }
        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;

        ScanWorstButton.IsEnabled = false;
        try
        {
            BasketStatusText.Text = $"Scanning [{outAIdx}] vs [{outBIdx}]...";
            var res = await _worker.ScanWorstFramesAsync(outAIdx, outBIdx, offsetB, sampleCount: 60, topK: 10);
            if (_isClosing) return;

            WorstFramesListPanel.Children.Clear();
            foreach (var entry in res.Worst)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
                var jumpBtn = new Button
                {
                    Content = $"#{entry.FrameA} · {entry.PsnrDb:F2}dB · MAE {entry.Mae:F2}",
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    Padding = new Thickness(6, 2),
                    FontFamily = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default,
                    FontSize = 11
                };
                var frameNum = entry.FrameA;
                jumpBtn.Click += (_, _) => SeekToFrame(frameNum);
                var addBtn = new Button { Content = "+", Padding = new Thickness(6, 2) };
                ToolTip.SetTip(addBtn, "Add frame to Basket");
                addBtn.Click += (_, _) =>
                {
                    var fpsNum = _activeOutput?.FpsNum ?? 24000;
                    var fpsDen = _activeOutput?.FpsDen ?? 1001;
                    if (_basket.Add(frameNum, VideoMetrics.FormatTimecode(frameNum, fpsNum, fpsDen)))
                    {
                        RebuildBasketList();
                    }
                };
                Grid.SetColumn(addBtn, 1);
                row.Children.Add(jumpBtn);
                row.Children.Add(addBtn);
                WorstFramesListPanel.Children.Add(row);
            }
            WorstFramesScroll.IsVisible = res.Worst.Count > 0;
            BasketStatusText.Text = $"Scanned {res.SampledFrames} frames in {res.ElapsedMs:F1} ms · Avg {res.AvgPsnrDb:F2} dB";
            StatusText.Text = BasketStatusText.Text;
        }
        catch (Exception ex)
        {
            ReportError("Worst-frame scan failed", ex.Message);
        }
        finally
        {
            ScanWorstButton.IsEnabled = true;
        }
    }

    private void RebuildBasketList()
    {
        BasketListPanel.Children.Clear();
        foreach (var item in _basket.Items)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
            var jumpBtn = new Button
            {
                Content = item.Label,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Thickness(6, 3),
                FontFamily = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default,
                FontSize = 11.5
            };
            jumpBtn.Click += (_, _) => SeekToFrame(item.FrameNumber);
            var delBtn = new Button { Content = "×", Padding = new Thickness(6, 2) };
            delBtn.Click += (_, _) =>
            {
                _basket.Remove(item.FrameNumber);
                RebuildBasketList();
            };
            Grid.SetColumn(delBtn, 1);
            row.Children.Add(jumpBtn);
            row.Children.Add(delBtn);
            BasketListPanel.Children.Add(row);
        }
    }

    private async void OnSavePngClicked(object? sender, RoutedEventArgs e) => await ExportCurrentFramePngAsync();

    private void OnMonitorWindowClicked(object? sender, RoutedEventArgs e) => ToggleMonitorWindow();

    private void ToggleMonitorWindow()
    {
        if (_monitorWindow is not null)
        {
            _monitorWindow.Close();
            return;
        }
        var mon = new MonitorWindow();
        mon.MonitorKeyPressed += ev => OnWindowKeyDown(mon, ev);
        mon.Closed += (_, _) =>
        {
            if (ReferenceEquals(_monitorWindow, mon)) _monitorWindow = null;
        };
        _monitorWindow = mon;
        mon.Show();
        ScheduleActiveFrameRender();
    }

    private async Task ExportCurrentFramePngAsync()
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var suggested = $"{SanitizeFileName(_activeOutput.Name)}_f{_currentFrame:000000}.png";
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Reference PNG (zimg)",
            SuggestedFileName = suggested,
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG Image") { Patterns = ["*.png"] }]
        });
        var path = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
            var res = await _worker.ExportPngAsync(_activeOutput.Index, _currentFrame, path, crop);
            StatusText.Text = $"Exported zimg reference PNG ({res.Width}×{res.Height}) in {res.ElapsedMs:F1} ms -> {res.Path}";
        }
        catch (Exception ex)
        {
            ReportError("PNG export failed", ex.Message);
        }
    }

    private async void OnExportBasketClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null || !_worker.IsRunning || _basket.Items.Count == 0)
        {
            BasketStatusText.Text = "Add at least one frame to the basket first.";
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder for Basket PNG Export",
            AllowMultiple = false
        });
        var dir = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(dir)) return;

        try
        {
            CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
            var exported = 0;
            foreach (var item in _basket.Items)
            {
                foreach (var output in _outputs)
                {
                    if (output.NumFrames == 0) continue;
                    var frameNum = Math.Min(item.FrameNumber, output.NumFrames - 1);
                    var outputCrop = crop is not null
                        && crop.Left + crop.Right < output.Width
                        && crop.Top + crop.Bottom < output.Height
                        ? crop
                        : null;
                    var fileName = $"f{frameNum:000000}_{output.Index}_{SanitizeFileName(output.Name)}.png";
                    await _worker.ExportPngAsync(output.Index, frameNum, Path.Combine(dir, fileName), outputCrop);
                    exported++;
                }
            }
            BasketStatusText.Text = $"Exported {exported} deterministic PNG(s) to {dir}";
            StatusText.Text = BasketStatusText.Text;
        }
        catch (Exception ex)
        {
            ReportError("Basket export failed", ex.Message);
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(invalid.Contains(ch) || char.IsWhiteSpace(ch) ? '_' : ch);
        }
        return sb.Length > 0 ? sb.ToString() : "output";
    }

    private void OnSceneMarkInClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        _pendingSceneIn = _currentFrame;
        PendingSceneInText.Text = $"In: #{_currentFrame} (seek and click Mark Out)";
        PendingSceneInText.IsVisible = true;
    }

    private void OnSceneMarkOutClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        var start = _pendingSceneIn ?? _currentFrame;
        _pendingSceneIn = null;
        PendingSceneInText.IsVisible = false;
        _sceneRanges.Add(SceneRangeHelper.Normalize(start, _currentFrame));
        _sceneRanges.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        RebuildSceneRangesList();
    }

    private void OnSceneClearClicked(object? sender, RoutedEventArgs e)
    {
        _pendingSceneIn = null;
        PendingSceneInText.IsVisible = false;
        _sceneRanges.Clear();
        RebuildSceneRangesList();
    }

    private void RebuildSceneRangesList()
    {
        SceneRangesListPanel.Children.Clear();
        foreach (var range in _sceneRanges.ToArray())
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
            var jumpBtn = new Button
            {
                Content = range.Label,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Thickness(6, 3),
                FontFamily = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default,
                FontSize = 11.5
            };
            jumpBtn.Click += (_, _) => SeekToFrame(range.StartFrame);
            var delBtn = new Button { Content = "×", Padding = new Thickness(6, 2) };
            delBtn.Click += (_, _) =>
            {
                _sceneRanges.Remove(range);
                RebuildSceneRangesList();
            };
            Grid.SetColumn(delBtn, 1);
            row.Children.Add(jumpBtn);
            row.Children.Add(delBtn);
            SceneRangesListPanel.Children.Add(row);
        }
    }

    private void OnInsertReplaceRangesClicked(object? sender, RoutedEventArgs e)
    {
        var clipVar = ScriptPipeline.FindNodeAtOrBeforeLine(_activeDoc.Content, ScriptEditor.TextArea.Caret.Line)?.Name ?? "clip";
        InsertSnippetIntoEditor(SceneRangeHelper.BuildReplaceRangesSnippet(_sceneRanges, clipVar, "flt"));
    }

    private async void OnCopyReplaceRangesClicked(object? sender, RoutedEventArgs e) =>
        await CopySnippetAsync(SceneRangeHelper.BuildReplaceRangesSnippet(_sceneRanges));

    private async void OnCopyZonesClicked(object? sender, RoutedEventArgs e) =>
        await CopySnippetAsync(SceneRangeHelper.BuildEncoderZones(_sceneRanges));

    private async void OnCopyAv1anZonesClicked(object? sender, RoutedEventArgs e) =>
        await CopySnippetAsync(SceneRangeHelper.BuildAv1anZones(_sceneRanges));

    private async Task CopySnippetAsync(string text)
    {
        if (Clipboard is null || string.IsNullOrWhiteSpace(text)) return;
        await Clipboard.SetTextAsync(text);
        StatusText.Text = "Copied to clipboard.";
    }

    private void OnPropsToggled(object? sender, RoutedEventArgs e)
    {
        var show = PropsToggleButton.IsChecked == true;
        InspectorBorder.IsVisible = show;
        PreviewContentGrid.ColumnDefinitions[1].Width = show ? new GridLength(304) : new GridLength(0);
        if (show) ScheduleActiveFrameRender();
    }

    private void OnViewOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateNitsVisibility();
        ScheduleActiveFrameRender();
    }

    private void OnViewOptionClicked(object? sender, RoutedEventArgs e) => ScheduleActiveFrameRender();

    private void OnTargetNitsChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || TargetNitsText is null) return;
        TargetNitsText.Text = $"{Math.Round(e.NewValue):0} nit";
        ScheduleActiveFrameRender();
    }

    private void OnResetWysiwygClicked(object? sender, RoutedEventArgs e)
    {
        _suppressUiEvents = true;
        try
        {
            ToneMapComboBox.SelectedIndex = 0;
            PlaneComboBox.SelectedIndex = 0;
            FilterComboBox.SelectedIndex = 0;
            FieldsToggleButton.IsChecked = false;
            UpdateNitsVisibility();
        }
        finally
        {
            _suppressUiEvents = false;
        }
        ScheduleActiveFrameRender();
    }

    private void UpdateNitsVisibility()
    {
        if (NitsPanel is null) return;
        var mode = (ToneMapComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "passthrough";
        NitsPanel.IsVisible = mode is "bt2390" or "mobius" or "reinhard" or "clip";
    }

    private RenderViewParams CurrentViewParams()
    {
        var toneMap = (ToneMapComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "passthrough";
        var plane = (PlaneComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "color";
        var filter = (FilterComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        var kernel = (ChromaKernelComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "bicubic";
        var nits = (float)(TargetNitsSlider?.Value ?? 203.0);
        var fields = FieldsToggleButton?.IsChecked == true;
        return new RenderViewParams(
            ChromaKernel: kernel,
            ToneMapMode: toneMap,
            TargetPeakNits: nits,
            PlaneMode: plane,
            DisplayFilter: filter,
            SeparateFields: fields);
    }

    private async void OnPinSnapshotClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        try
        {
            var view = CurrentViewParams();
            var pinned = await _worker.PinSnapshotAsync(_activeOutput.Index, _currentFrame, view);
            _hasPinnedSnapshot = true;
            _pinnedWidth = pinned.Width;
            _pinnedHeight = pinned.Height;
            _pinnedLabel = $"{_activeOutput.Name} #{_currentFrame}";
            PopulateOutputSelector();
            _suppressUiEvents = true;
            try
            {
                SelectComboByTag(CompareOutputAComboBox, "pinned", 0);
                if (_compareMode == "single")
                {
                    _compareMode = "wipe";
                    CompareModeComboBox.SelectedIndex = 1;
                }
            }
            finally
            {
                _suppressUiEvents = false;
            }
            UpdateCompareUiVisibility();
            StatusText.Text = $"Pinned VRAM snapshot ({pinned.Width}×{pinned.Height}) as Slot A.";
            ScheduleActiveFrameRender();
        }
        catch (Exception ex)
        {
            ReportError("Pin snapshot failed", ex.Message);
        }
    }

    private void OnCompareModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _compareMode = (CompareModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "single";
        if (_compareMode != "blink")
        {
            _blinkTimer.Stop();
            BlinkAutoToggle.IsChecked = false;
        }
        UpdateCompareUiVisibility();
        ScheduleActiveFrameRender();
    }

    private void OnCompareOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ScheduleActiveFrameRender();
    }

    private void OnCompareOffsetChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ScheduleActiveFrameRender();
    }

    private async void OnCompareAlignClicked(object? sender, RoutedEventArgs e)
    {
        if (!_worker.IsRunning || _outputs.Count < 2)
        {
            StatusText.Text = "Need 2 live outputs (A and B) to run spatiotemporal alignment.";
            return;
        }
        if ((CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outAIdx
            || (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outBIdx)
        {
            StatusText.Text = "Select two live outputs (not pinned snapshot) to align.";
            return;
        }

        CompareAlignButton.IsEnabled = false;
        try
        {
            StatusText.Text = "Estimating temporal offset and subpixel shift...";
            var res = await _worker.AlignClipsAsync(outAIdx, outBIdx, _currentFrame, maxTemporalOffset: 12, maxSpatialShift: 8);
            if (_isClosing) return;

            _suppressUiEvents = true;
            try
            {
                CompareOffsetBBox.Value = res.FrameOffsetB;
            }
            finally
            {
                _suppressUiEvents = false;
            }
            _compareShiftX = res.ShiftX;
            _compareShiftY = res.ShiftY;
            var hasShift = Math.Abs(_compareShiftX) > 0.01f || Math.Abs(_compareShiftY) > 0.01f;
            CompareResetShiftButton.IsVisible = hasShift;
            CompareResetShiftButton.Content = $"Shift ({_compareShiftX:+0.##;-0.##;0},{_compareShiftY:+0.##;-0.##;0}) ×";
            StatusText.Text = $"Aligned in {res.ElapsedMs:F1} ms · ΔB={res.FrameOffsetB}, shift=({_compareShiftX:F2}, {_compareShiftY:F2}) · MAE {res.MaeBefore:F2} → {res.MaeAfter:F2}";
            ScheduleActiveFrameRender();
        }
        catch (Exception ex)
        {
            ReportError("Clip alignment failed", ex.Message);
        }
        finally
        {
            CompareAlignButton.IsEnabled = true;
        }
    }

    private void OnCompareResetShiftClicked(object? sender, RoutedEventArgs e)
    {
        _compareShiftX = 0;
        _compareShiftY = 0;
        CompareResetShiftButton.IsVisible = false;
        ScheduleActiveFrameRender();
    }

    private void OnSwapCompareClicked(object? sender, RoutedEventArgs e)
    {
        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var tagB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
        if (tagA is not int idxA || tagB is not int idxB) return;

        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(CompareOutputAComboBox, idxB, 0);
            SelectComboByTag(CompareOutputBComboBox, idxA, 0);
        }
        finally
        {
            _suppressUiEvents = false;
        }
        ScheduleActiveFrameRender();
    }

    private void OnWipeCenterClicked(object? sender, RoutedEventArgs e)
    {
        _wipeSplitRatio = 0.5;
        WipePercentText.Text = "50%";
        UpdateWipeHandlePosition(PreviewHost.CurrentDisplayRect);
        ScheduleActiveFrameRender();
    }

    private void OnWipeHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(WipeDividerHandle).Properties.IsLeftButtonPressed) return;
        _draggingWipe = true;
        e.Pointer.Capture(WipeDividerHandle);
        e.Handled = true;
    }

    private void OnWipeHandleMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingWipe) return;
        var rect = PreviewHost.CurrentDisplayRect;
        if (rect.Width <= 1) return;
        var pt = e.GetPosition(PreviewHost);
        _wipeSplitRatio = Math.Clamp((pt.X - rect.X) / rect.Width, 0.0, 1.0);
        WipePercentText.Text = $"{Math.Round(_wipeSplitRatio * 100.0):0}%";
        UpdateWipeHandlePosition(rect);
        ScheduleActiveFrameRender();
        e.Handled = true;
    }

    private void OnWipeHandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_draggingWipe) return;
        _draggingWipe = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnBlinkManualFlipClicked(object? sender, RoutedEventArgs e)
    {
        _blinkShowB = !_blinkShowB;
        BlinkToggleSlotButton.Content = _blinkShowB ? "Show: B" : "Show: A";
        ScheduleActiveFrameRender();
    }

    private void OnBlinkAutoToggled(object? sender, RoutedEventArgs e)
    {
        if (BlinkAutoToggle.IsChecked == true)
        {
            _blinkTimer.Start();
        }
        else
        {
            _blinkTimer.Stop();
        }
    }

    private void UpdateCompareUiVisibility()
    {
        var comparing = _compareMode != "single";
        CompareBarBorder.IsVisible = comparing;
        CompareOverlayLayer.IsVisible = comparing;
        WipeControlsPanel.IsVisible = _compareMode == "wipe";
        WipeDividerHandle.IsVisible = _compareMode == "wipe";
        DiffControlsPanel.IsVisible = _compareMode == "difference";
        BlinkControlsPanel.IsVisible = _compareMode == "blink";
        UpdateWipeHandlePosition(PreviewHost.CurrentDisplayRect);
    }

    private void UpdateWipeHandlePosition(Rect displayRect)
    {
        if (_compareMode != "wipe" || displayRect.Width <= 0) return;
        var x = displayRect.X + displayRect.Width * _wipeSplitRatio - WipeDividerHandle.Width * 0.5;
        WipeDividerHandle.Margin = new Thickness(x, 0, 0, 0);
    }

    private void ScheduleActiveFrameRender()
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var baseView = CurrentViewParams();

        if (_compareMode == "single")
        {
            _renderScheduler.Schedule(new FrameRenderRequest(
                _activeOutput,
                _currentFrame,
                baseView,
                PropsToggleButton.IsChecked == true));
            return;
        }

        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var slotAPinned = Equals(tagA, "pinned") && _hasPinnedSnapshot;
        var outAIdx = tagA is int ia ? ia : _activeOutput.Index;
        var outA = _outputs.FirstOrDefault(o => o.Index == outAIdx) ?? _activeOutput;

        var tagB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var outBIdx = tagB is int ib ? ib : _activeOutput.Index;
        var outB = _outputs.FirstOrDefault(o => o.Index == outBIdx) ?? _activeOutput;

        var frameA = outA.NumFrames > 0 ? Math.Min(_currentFrame, outA.NumFrames - 1) : 0u;
        var offsetB = CompareOffsetBBox.Value is { } ob ? (long)ob : 0L;
        var rawFrameB = Math.Clamp((long)_currentFrame + offsetB, 0, Math.Max(0, (long)outB.NumFrames - 1));
        var frameB = (uint)rawFrameB;

        var slotAHdr = (CompareSlotAHdrComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "inherit";
        var viewA = slotAHdr == "inherit" ? baseView : baseView with { ToneMapMode = slotAHdr };
        var viewB = Math.Abs(_compareShiftX) > 0.001f || Math.Abs(_compareShiftY) > 0.001f
            ? baseView with { SubpixelOffsetX = _compareShiftX, SubpixelOffsetY = _compareShiftY }
            : baseView;

        var diffStyle = (DiffStyleComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "absolute";
        var diffGain = float.TryParse((DiffGainComboBox.SelectedItem as ComboBoxItem)?.Tag as string, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 4.0f;

        var cmpParams = new CompareParams(
            Mode: _compareMode,
            SplitRatio: (float)_wipeSplitRatio,
            DiffStyle: diffStyle,
            DiffGain: diffGain,
            BlinkShowB: _blinkShowB);

        var aW = slotAPinned ? _pinnedWidth : outA.Width;
        var aH = slotAPinned ? _pinnedHeight : outA.Height;
        var maxW = Math.Max(aW, outB.Width);
        var expectedW = _compareMode == "side_by_side" ? maxW * 2 : maxW;
        var expectedH = Math.Max(aH, outB.Height);

        var labelA = slotAPinned ? $"A: 📌 {_pinnedLabel}" : $"A: [{outA.Index}] {outA.Name} #{frameA}";
        var labelB = $"B: [{outB.Index}] {outB.Name} #{frameB}";

        _renderScheduler.Schedule(new FrameRenderRequest(
            outB,
            frameB,
            viewB,
            IncludeAllProps: false,
            Compare: new CompareRenderSpec(
                slotAPinned, outA.Index, frameA, viewA,
                outB, frameB, viewB, cmpParams,
                expectedW, expectedH, labelA, labelB)));
    }

    private async Task ExecuteRenderRequestAsync(FrameRenderRequest req, CancellationToken ct)
    {
        var output = req.Output;
        if (!_worker.IsRunning) return;

        SharedFrameBuffer? shmArg = null;
        if (!_workerSupportsZeroCopy)
        {
            var needW = req.Compare?.ExpectedWidth ?? output.Width;
            var needH = req.Compare?.ExpectedHeight ?? output.Height;
            var requiredBytes = checked((int)Math.Max(needW, 1u) * (int)Math.Max(needH, 1u) * 4);
            _shm.EnsureCapacity(requiredBytes);
            shmArg = _shm;
        }

        FrameRenderResult rendered;
        if (req.Compare is { } cmp)
        {
            rendered = await _worker.RenderCompareAsync(
                cmp.SlotAPinned,
                cmp.OutputA,
                cmp.FrameA,
                cmp.ViewA,
                cmp.OutputB.Index,
                cmp.FrameB,
                cmp.ViewB,
                cmp.Params,
                useExternalSurface: _workerSupportsZeroCopy,
                shm: shmArg,
                ct: ct).ConfigureAwait(false);
        }
        else
        {
            rendered = await _worker.RenderFrameAsync(
                output.Index,
                req.FrameNumber,
                req.View,
                useExternalSurface: _workerSupportsZeroCopy,
                shm: shmArg,
                includeAllProps: req.IncludeAllProps,
                ct: ct).ConfigureAwait(false);
        }

        if (_isClosing) return;

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_isClosing) return;
            if (req.Compare is null && !ReferenceEquals(_activeOutput, output)) return;
            var w = (int)rendered.Width;
            var h = (int)rendered.Height;

            if (rendered.ExternalSurface is { } ext)
            {
                await PreviewHost.PresentExternalSurfaceAsync(ext);
                ViewportPlaceholder.IsVisible = false;
                if (_monitorWindow is { IsVisible: true } mon && !_isClosing)
                {
                    var sar = VideoMetrics.ComputeSarRatio(rendered.Color.SarNum, rendered.Color.SarDen);
                    var hud = $"#{rendered.FrameNumber} · {VideoMetrics.FormatTimecode(rendered.FrameNumber, output.FpsNum, output.FpsDen)} · {rendered.Width}×{rendered.Height} · {PreviewHost.ActiveTransportLabel}";
                    await mon.PresentExternalAsync(ext, SarToggleButton.IsChecked == true, sar, hud);
                }
            }
            else if (rendered.ShmBytesWritten == w * h * 4)
            {
                PreviewHost.PresentShmFrame(_shm, w, h);
                ViewportPlaceholder.IsVisible = false;
                if (_monitorWindow is { IsVisible: true } mon && !_isClosing)
                {
                    var sar = VideoMetrics.ComputeSarRatio(rendered.Color.SarNum, rendered.Color.SarDen);
                    var hud = $"#{rendered.FrameNumber} · {VideoMetrics.FormatTimecode(rendered.FrameNumber, output.FpsNum, output.FpsDen)} · {rendered.Width}×{rendered.Height} · SHM";
                    mon.PresentShm(_shm, w, h, SarToggleButton.IsChecked == true, sar, hud);
                }
            }

            if (req.Compare is { } c)
            {
                CompareBadgeAText.Text = c.LabelA;
                CompareBadgeBText.Text = c.LabelB;
                UpdateWipeHandlePosition(PreviewHost.CurrentDisplayRect);
            }
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
            UpdatePreviewMetrics(output, rendered, req.View);
        });
    }

    private void UpdatePreviewMetrics(OutputDescriptor output, FrameRenderResult rendered, RenderViewParams view)
    {
        var sar = VideoMetrics.ComputeSarRatio(rendered.Color.SarNum, rendered.Color.SarDen);
        PreviewHost.SetSar(SarToggleButton.IsChecked == true, sar);

        var isRgb = output.FormatName.StartsWith("RGB", StringComparison.OrdinalIgnoreCase);
        var colorSummary = VideoMetrics.FormatColorSummary(rendered.Color, rendered.Width, rendered.Height, isRgb);
        var pict = rendered.Color.PictType is { Length: > 0 } p ? $" · {p}" : string.Empty;

        ColorMetricsText.Text = colorSummary;
        FrameProgressText.Text = $"{rendered.FrameNumber} / {(output.NumFrames > 0 ? output.NumFrames - 1 : 0)}{pict}";
        TimecodeText.Text = VideoMetrics.FormatTimecode(rendered.FrameNumber, output.FpsNum, output.FpsDen);
        ResolutionText.Text = $"{rendered.Width}×{rendered.Height}";
        FormatText.Text = $"{output.FormatName} ({output.BitsPerSample}b)";
        FpsText.Text = VideoMetrics.FormatFps(output.FpsNum, output.FpsDen);
        LatencyText.Text = $"{PreviewHost.ActiveTransportLabel} · GPU {rendered.GpuRenderMs:F2} ms / {rendered.TotalMs:F2} ms";

        // Surface explicit badge whenever any non-WYSIWYG diagnostic/tone-map/DV-P5 mode is active.
        var badges = new List<string>(5);
        if (view.ToneMapMode != "passthrough") badges.Add($"HDR:{view.ToneMapMode.ToUpperInvariant()}({view.TargetPeakNits:0}nit)");
        if (view.PlaneMode != "color") badges.Add($"Plane:{view.PlaneMode}");
        if (view.DisplayFilter != "none") badges.Add($"Filter:{view.DisplayFilter}");
        if (view.SeparateFields) badges.Add("SeparateFields");
        if (VideoMetrics.IsDolbyVisionProfile5Likely(rendered.Color)) badges.Add("DV Profile 5 (IPTPQc2)");

        DiagnosticBadgeBorder.IsVisible = badges.Count > 0;
        DiagnosticBadgeText.Text = string.Join(" · ", badges);

        if (PropsToggleButton.IsChecked == true)
        {
            InspectorColorSummary.Text = colorSummary;
            FramePropsList.ItemsSource = rendered.Properties.Select(p => $"{p.Key} = {p.Value}").ToArray();
        }
    }

    private void OnViewportPixelHovered(uint? x, uint? y)
    {
        var wantPipette = PipetteToggleButton.IsChecked == true;
        var wantLoupe = LoupeToggleButton.IsChecked == true;
        if (_activeOutput is null || x is null || y is null)
        {
            PipetteHudBorder.IsVisible = false;
            LoupeHudBorder.IsVisible = false;
            return;
        }

        if (wantLoupe)
        {
            _loupeScheduler.Schedule(new LoupeRequest(x.Value, y.Value));
        }
        else
        {
            LoupeHudBorder.IsVisible = false;
        }

        if (!wantPipette)
        {
            PipetteHudBorder.IsVisible = false;
            return;
        }

        if (_compareMode == "single")
        {
            _pipetteScheduler.Schedule(new PipetteRequest(_activeOutput.Index, _currentFrame, x.Value, y.Value));
            return;
        }

        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var tagB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var outA = tagA is int ia ? _outputs.FirstOrDefault(o => o.Index == ia) : null;
        var outB = tagB is int ib ? _outputs.FirstOrDefault(o => o.Index == ib) : _activeOutput;
        var target = outB ?? _activeOutput;
        var px = x.Value;
        var py = y.Value;

        if (_compareMode == "side_by_side" && outA is not null && outB is not null)
        {
            var halfW = Math.Max(outA.Width, outB.Width);
            if (px < halfW)
            {
                target = outA;
                px = Math.Min(px, Math.Max(1u, outA.Width) - 1);
            }
            else
            {
                target = outB;
                px = Math.Min(px - halfW, Math.Max(1u, outB.Width) - 1);
            }
        }
        else if (_compareMode == "wipe" && outA is not null && outB is not null)
        {
            var maxW = Math.Max(outA.Width, outB.Width);
            if (px < (uint)Math.Round(_wipeSplitRatio * maxW))
            {
                target = outA;
            }
        }

        var frame = target.NumFrames > 0 ? Math.Min(_currentFrame, target.NumFrames - 1) : 0u;
        _pipetteScheduler.Schedule(new PipetteRequest(target.Index, frame, px, py));
    }

    private async Task ExecutePipetteRequestAsync(PipetteRequest req, CancellationToken ct)
    {
        if (!_worker.IsRunning) return;
        var sample = await _worker.SamplePixelAsync(req.OutputIndex, req.FrameNumber, req.X, req.Y, ct).ConfigureAwait(false);
        if (_isClosing) return;

        var parts = sample.Planes.Select(p => sample.IsFloat
            ? $"{p.Name}:{p.Raw:F4}"
            : $"{p.Name}:{p.Raw:0} ({p.Normalized:F4})");
        var text = $"({sample.X}, {sample.Y}) {sample.ColorFamily} {sample.BitsPerSample}b · {string.Join("  ", parts)}";
        if (sample.Alpha is { } a)
        {
            text += $"  A:{a.Raw:0}";
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (PipetteToggleButton.IsChecked == true)
            {
                PipetteHudText.Text = text;
                PipetteHudBorder.IsVisible = true;
            }
        });
    }

    private async Task ExecuteLoupeRequestAsync(LoupeRequest req, CancellationToken ct)
    {
        if (!_worker.IsRunning) return;
        var patch = await _worker.SamplePatchAsync(req.X, req.Y, radius: 7, ct).ConfigureAwait(false);
        if (_isClosing) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (LoupeToggleButton.IsChecked == true)
            {
                LoupeView.UpdatePatch((int)patch.Width, (int)patch.Height, patch.Rgba);
                LoupeCoordText.Text = $"Loupe ({req.X}, {req.Y})";
                LoupeHudBorder.IsVisible = true;
            }
        });
    }

    private async void OnRestartWorkerClicked(object? sender, RoutedEventArgs e)
    {
        StopPlayback();
        _blinkTimer.Stop();
        _renderScheduler.ClearPending();
        _pipetteScheduler.ClearPending();
        _loupeScheduler.ClearPending();
        LoupeHudBorder.IsVisible = false;
        PipetteHudBorder.IsVisible = false;
        _activeOutput = null;
        _hasPinnedSnapshot = false;
        _compareShiftX = 0;
        _compareShiftY = 0;
        CompareResetShiftButton.IsVisible = false;
        WorstFramesListPanel.Children.Clear();
        WorstFramesScroll.IsVisible = false;
        PreviewHost.ResetSurface();
        _monitorWindow?.ResetSurface();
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
