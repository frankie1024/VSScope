using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class PreviewWindow : Window
{
    private readonly record struct FrameRenderRequest(
        OutputDescriptor Output,
        uint FrameNumber,
        RenderViewParams View,
        bool IncludeAllProps,
        CompareRenderSpec? Compare = null,
        bool IncludeHistogram = false);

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

    private readonly record struct PipetteRequest(
        bool CompareDual,
        int OutputA,
        uint FrameA,
        uint Ax,
        uint Ay,
        bool HasSlotA,
        bool SlotAPinned,
        int OutputB,
        uint FrameB,
        uint Bx,
        uint By,
        bool HasSlotB,
        uint ViewportX,
        uint ViewportY,
        bool IsLocked,
        string CompareMode,
        string SizeAlign);

    private readonly record struct LoupeRequest(
        uint X,
        uint Y,
        int Zoom,
        bool DualCompare,
        string CompareMode,
        string SizeAlign,
        bool SlotAPinned,
        bool IsPinned);

    private readonly WorkerClient _worker;
    private readonly SharedFrameBuffer _shm;
    private readonly Func<bool> _workerSupportsZeroCopy;
    private readonly LatestWinsScheduler<FrameRenderRequest> _renderScheduler;
    private readonly LatestWinsScheduler<PipetteRequest> _pipetteScheduler;
    private readonly LatestWinsScheduler<LoupeRequest> _loupeScheduler;
    private readonly DispatcherTimer _playbackTimer = new();
    private readonly Stopwatch _playbackClock = new();
    private readonly DispatcherTimer _blinkTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _sessionSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly ComparisonBasket _basket = new();
    private readonly List<SceneRange> _sceneRanges = [];
    private readonly List<ChapterEntry> _chapters = [];
    private readonly PreviewStepSize _stepSize = new();

    private IReadOnlyList<OutputDescriptor> _outputs = [];
    private OutputDescriptor? _activeOutput;
    private uint _currentFrame;
    private uint _playbackAnchorFrame;
    private double _playbackSpeed = 1.0;
    private bool _playbackDropFrames = true;
    private uint _lastRenderedWidth;
    private uint _lastRenderedHeight;
    private int _gridSize;
    private string? _sessionScriptPath;
    private uint? _pendingSceneIn;
    private SceneRange? _editingSceneRange;
    private bool _showHistogram;
    private FrameHistogramData? _lastHistogram;
    private bool _suppressUiEvents = true;
    private bool _isPlaying;
    private int _playbackFramePending;
    private bool _isClosing;
    private bool _hasOpened;
    private (double Width, double Height, int X, int Y)? _lastNormalGeometry;
    private bool _isFullscreen = true;
    private int _deckState; // 0 = Full console, 1 = Compact timeline, 2 = Pure direct frame
    private WindowState _restoreWindowState = WindowState.Maximized;
    private volatile bool _interopInitialized;
    private Task? _interopInitTask;
    private bool _hasScheduledRender;
    private int _lastDeckBreakpoint = -1;
    private int _forcedDeckMinMode;
    private double _forcedDeckTriggerWidth;
    private bool _deckOverflowCheckPending;
    private RenderViewParams? _lastRenderedView;
    private CompareRenderSpec? _lastRenderedCompare;
    private FrameColorProps? _lastRenderedColorProps;
    private FrameColorProps? _lastRenderedColorPropsA;
    private uint _lastRenderedFrameNumber;
    private bool _tabHoldActive;
    private string? _tabHoldPrevMode;
    private bool _tabHoldPrevBlinkB;
    private bool _zHoldTempLoupe;
    private bool _zKeyHeld;
    private bool _hdrSuggestDismissed;
    private bool _cropIsAbsolute;
    private CropRect _canonicalCrop = new(0, 0, 0, 0);
    private bool _isQuickCompareActive;
    private string? _quickCompareFileName;
    private bool _basketTimeSync;
    private int? _basketPrimaryOutputIndex;
    private double _basketPrimaryFps = 24.0;
    private Func<IReadOnlySet<string>>? _loadedPluginsProvider;

    private int _loupeZoom = 8;
    private bool _loupeDualMode = true;
    private (uint X, uint Y)? _pinnedLoupePixel;
    private Point _lastViewportPointerPos;
    private Point _pinnedLoupeAnchorPos;
    private (uint X, uint Y)? _lockedPipettePixel;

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
    private string _ditherMode = "ordered";
    private string _outputSyncMode = "frame";
    private bool _silentSnapshot;
    private string _snapshotTemplate = SnapshotPathHelper.DefaultTemplate;
    private string _exportPngBitDepth = "auto";
    private string _exportChromaKernel = "bicubic";
    private bool _exportErrorDiffusionDither = true;
    private readonly Dictionary<int, uint> _outputLastFrames = [];
    private string _documentTitle = "script.vpy";
    private ComparisonNamingOptions _namingOptions = new(ComparisonNamingRule.DefaultTemplate);
    private string? _lastSlowPicsUrl;
    private string _alphaMode = "none";
    private DirtyEdgeReport? _lastDirtyEdgeReport;
    private IReadOnlyList<FramePropertyEntry> _lastPropsB = [];
    private IReadOnlyList<FramePropertyEntry> _lastPropsA = [];
    private int? _lastRenderedOutputIndex;
    private int? _lastRenderedTransfer;
    private double _lastRenderedSar = 1.0;
    private int? _lastRenderedSlotAOutputIndex;
    private int? _lastRenderedSlotATransfer;
    private string _activePlaneFamily = "yuv";
    private uint? _renamingChapterFrame;
    private CancellationTokenSource? _opCts;
    private CancellationTokenSource? _embeddedChapterCts;
    private string? _lastEmbeddedChapterMedia;

    public event Action? ReloadRequested;
    public event Action? FocusEditorRequested;
    public event Action? SettingsRequested;
    public event Action? ReturnToBoundScriptRequested;
    public event Action<string>? SnippetInsertRequested;
    public event Action<uint>? InsertFrameNumberRequested;
    public event Action<int, CropRect, bool, uint, uint>? SmartCropRequested;
    public event Action<int, DirtyEdgeReport>? SmartRepairRequested;
    public event Action<int, RepairWizardOptions>? SmartRepairWizardRequested;
    public event Action<int, IReadOnlyList<SceneRange>>? SmartRangesRequested;
    public event Action<int, int, float, float>? SmartAlignmentRequested;
    public event Action<int, uint, uint>? SmartUpscaleAlignRequested;
    public event Action<ComparisonNamingOptions>? NamingOptionsChanged;
    public event Action<string, string, bool>? ExportOptionsChanged;
    public event Action<IReadOnlyList<string>>? FilesDropRequested;
    public event Action<string, string>? ErrorReported;
    public event Action<uint>? CurrentFrameChanged;
    public event Action<int>? ActiveOutputChanged;
    public event Action<double, double, int, int>? GeometryChanged;

    public uint CurrentFrame => _currentFrame;

    public PreviewWindow() : this(new WorkerClient(), new SharedFrameBuffer(), () => false, new AppSettings()) { }

    public PreviewWindow(WorkerClient worker, SharedFrameBuffer shm, Func<bool> workerSupportsZeroCopy, AppSettings initialSettings)
    {
        _worker = worker;
        _shm = shm;
        _workerSupportsZeroCopy = workerSupportsZeroCopy;

        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this, clampToScreenOnOpen: false);
        RestorePreviewGeometry(initialSettings);
        _suppressUiEvents = false;
        ApplySettings(initialSettings);
        ApplyLocalization();
        StatusText.Text = L.T("就绪", "Ready");
        L.LanguageChanged += OnLanguageChanged;
        SizeChanged += (_, _) =>
        {
            UpdateResponsiveDeckLayout();
            UpdateInspectorColumnBounds();
            UpdateResponsiveViewportHuds();
        };
        ScalingChanged += (_, _) =>
        {
            _forcedDeckMinMode = 0;
            _forcedDeckTriggerWidth = 0;
            UpdateResponsiveDeckLayout(force: true);
            UpdateZoomButtonText();
        };
        ViewportCardBorder.SizeChanged += (_, _) => UpdateResponsiveViewportHuds();

        _renderScheduler = new LatestWinsScheduler<FrameRenderRequest>(
            ExecuteRenderRequestAsync,
            ex => Dispatcher.UIThread.Post(() => ReportError(L.T("渲染错误", "Render error"), ex.Message)));
        _pipetteScheduler = new LatestWinsScheduler<PipetteRequest>(
            ExecutePipetteRequestAsync,
            _ => { });
        _loupeScheduler = new LatestWinsScheduler<LoupeRequest>(
            ExecuteLoupeRequestAsync,
            _ => { });

        PreviewHost.ZoomChanged += OnViewportZoomChanged;
        PreviewHost.PixelHovered += OnViewportPixelHovered;
        PreviewHost.PixelClicked += OnViewportPixelClicked;
        PreviewHost.ToolUnlockRequested += OnViewportToolUnlockRequested;
        PreviewHost.PointerPositionMoved += OnViewportPointerMoved;
        PreviewHost.LoupeZoomWheelDelta += OnLoupeZoomWheelDelta;
        PreviewHost.DisplayRectChanged += rect =>
        {
            if (_compareMode == "wipe") UpdateWipeHandlePosition(rect);
            if (CropOverlay.IsVisible) UpdateCropOverlayVisual(rect);
            if (_gridSize > 0 || GridOverlay.IsVisible) UpdateGridOverlayVisual(rect);
            UpdateSplitPlanesOverlayVisual(rect);
            if (_lockedPipettePixel.HasValue || PipetteReticle.IsVisible) UpdatePipetteReticleVisual(rect);
            UpdateZoomButtonText();
        };
        TimelineTrackGrid.AddHandler(InputElement.PointerPressedEvent, OnTimelineTrackPointerPressed, RoutingStrategies.Tunnel);
        _sessionSaveTimer.Tick += (_, _) =>
        {
            _sessionSaveTimer.Stop();
            PersistCurrentSession();
        };
        CropOverlay.CropDragged += crop =>
        {
            SetCropBoxes(crop);
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
            SchedulePersistCurrentSession();
        };

        _playbackTimer.Tick += OnPlaybackTick;
        _blinkTimer.Tick += (_, _) =>
        {
            _blinkShowB = !_blinkShowB;
            BlinkToggleSlotButton.Content = _blinkShowB ? L.T("显示: B", "Show: B") : L.T("显示: A", "Show: A");
            ScheduleActiveFrameRender();
        };

        // Avalonia DragDrop events only route via Bubble (never Tunnel).
        AddHandler(DragDrop.DragEnterEvent, OnFileDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnFileDropped, RoutingStrategies.Bubble, handledEventsToo: true);
        KeyDown += OnWindowKeyDown;
        KeyUp += OnWindowKeyUp;
        AddHandler(InputElement.KeyDownEvent, OnPreviewInputEnterKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(Button.ClickEvent, OnPreviewControlButtonClicked, RoutingStrategies.Bubble, handledEventsToo: true);
        WirePreviewFocusReturnHandlers();
        Activated += (_, _) => UpdateWindowImeState();
        Deactivated += (_, _) => CancelHoldStates();
        TextBox[] imeTextBoxes = [PropsSearchBox, ChapterRenameBox, SceneLabelBox, SceneRenameBox];
        foreach (var tb in imeTextBoxes)
        {
            tb.GotFocus += (_, _) => UpdateWindowImeState();
            tb.LostFocus += (_, _) => Dispatcher.UIThread.Post(UpdateWindowImeState, DispatcherPriority.Input);
        }
        PropertyChanged += (_, ev) =>
        {
            if (ev.Property == WindowStateProperty && WindowState != WindowState.Minimized)
            {
                _isFullscreen = WindowState == WindowState.FullScreen;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosing) return;
                    if (WindowState == WindowState.Normal && _hasOpened)
                    {
                        PlatformWindowHelper.ClampWindowToWorkingArea(this, chromeHeightAllowance: 40.0, clampPosition: true);
                    }
                    UpdateResponsiveDeckLayout(force: true);
                    UpdateInspectorColumnBounds();
                    UpdateResponsiveViewportHuds();
                }, DispatcherPriority.Loaded);
            }
        };
        PositionChanged += (_, _) => CaptureNormalGeometry();
        Resized += (_, _) => CaptureNormalGeometry();
        Closing += (_, _) => CaptureNormalGeometry();
        Opened += (_, _) => RunSafe(async () =>
        {
            _hasOpened = true;
            ApplyFullscreenPresentation(true, recordRestoreState: false);
            UpdateWindowImeState();
            CaptureNormalGeometry();
            UpdateResponsiveDeckLayout(force: true);
            UpdateResponsiveViewportHuds();
            PreviewHost.Focus();
            var hadZeroCopy = PreviewHost.SupportsZeroCopy;
            await EnsureGpuInteropReadyAsync();
            var upgradedToZeroCopy = !hadZeroCopy && PreviewHost.SupportsZeroCopy;
            if (_activeOutput is not null && (!_hasScheduledRender || upgradedToZeroCopy))
            {
                ScheduleActiveFrameRender();
            }
        }, L.T("预览初始化失败", "Preview initialization failed"));
        Closed += (_, _) =>
        {
            _isClosing = true;
            _sessionSaveTimer.Stop();
            PersistCurrentSession();
            L.LanguageChanged -= OnLanguageChanged;
            if (_lastNormalGeometry is { } g)
            {
                GeometryChanged?.Invoke(g.Width, g.Height, g.X, g.Y);
            }
            if (_opCts is { } cts)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
                _opCts = null;
            }
            CancelEmbeddedChapterProbe();
            _playbackTimer.Stop();
            _blinkTimer.Stop();
            _renderScheduler.Dispose();
            _pipetteScheduler.Dispose();
            _loupeScheduler.Dispose();
            LoupeView.Dispose();
            PreviewHost.Dispose();
        };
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

    private void CaptureNormalGeometry()
    {
        if (!_hasOpened || _isClosing || _isFullscreen || WindowState != WindowState.Normal) return;
        var w = double.IsFinite(Width) && Width >= MinWidth ? Width : ClientSize.Width;
        var h = double.IsFinite(Height) && Height >= MinHeight ? Height : ClientSize.Height;
        if (w < MinWidth || h < MinHeight) return;
        _lastNormalGeometry = (w, h, Position.X, Position.Y);
    }

    private void RestorePreviewGeometry(AppSettings s)
    {
        if (s.PreviewWidth is >= 800 and <= 7680) Width = s.PreviewWidth.Value;
        if (s.PreviewHeight is >= 520 and <= 4320) Height = s.PreviewHeight.Value;
        if (s.PreviewX is { } px && s.PreviewY is { } py && px > -3840 && px < 15360 && py > -2160 && py < 8640)
        {
            var pt = new PixelPoint(px, py);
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
        PlatformWindowHelper.ClampWindowToWorkingArea(this, chromeHeightAllowance: 40.0, clampPosition: WindowStartupLocation == WindowStartupLocation.Manual);
    }

    private CancellationTokenSource BeginOperation()
    {
        if (_opCts is { } prev)
        {
            try { prev.Cancel(); } catch { }
        }
        var cts = new CancellationTokenSource();
        _opCts = cts;
        CancelOpButton.IsVisible = true;
        return cts;
    }

    private void EndOperation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_opCts, cts))
        {
            _opCts = null;
            CancelOpButton.IsVisible = false;
        }
        cts.Dispose();
    }

    private void OnCancelOpClicked(object? sender, RoutedEventArgs e)
    {
        if (_opCts is { } cts)
        {
            try { cts.Cancel(); } catch { }
            StatusText.Text = L.T("正在取消操作...", "Cancelling operation...");
        }
    }

    private void OnLanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_isClosing) return;
        ApplyLocalization();
        UpdatePreviewWindowTitle();
        PopulateOutputSelector();
        RefreshPropsDisplay();
        RebuildSceneRangesList();
        UpdateCompareShiftResetButton();
        RefreshDiagnosticBadgeFromLastState();
        UpdatePureRestoreLabel();
        if (_showHistogram) UpdateHistogramHud(_lastHistogram);
        UpdateSplitPlanesOverlayVisual(PreviewHost.CurrentDisplayRect);
        _forcedDeckMinMode = 0;
        _forcedDeckTriggerWidth = 0;
        UpdateResponsiveDeckLayout(force: true);
    });

    private void UpdatePreviewWindowTitle()
    {
        if (_activeOutput is null)
        {
            Title = L.T("预览 — VSScope", "Preview — VSScope");
            return;
        }
        var label = !string.IsNullOrWhiteSpace(_documentTitle)
            ? _documentTitle
            : $"[{_activeOutput.Index}] {_activeOutput.Name}";
        Title = L.T($"{label} — VSScope 预览", $"{label} — VSScope Preview");
    }

    private void UpdateCompareShiftResetButton()
    {
        var hasShift = Math.Abs(_compareShiftX) > 0.01f || Math.Abs(_compareShiftY) > 0.01f;
        CompareResetShiftButton.IsVisible = hasShift;
        CompareResetShiftButton.Content = hasShift
            ? L.T($"位移 ({_compareShiftX:+0.##;-0.##;0},{_compareShiftY:+0.##;-0.##;0}) ×",
                  $"Shift ({_compareShiftX:+0.##;-0.##;0},{_compareShiftY:+0.##;-0.##;0}) ×")
            : L.T("重置位移", "Reset Shift");
    }

    private void ApplyLocalization()
    {
        UpdatePreviewWindowTitle();
        ViewportPlaceholder.Text = L.T("按 F5 运行脚本，或直接拖入视频 / .vpy 文件", "Press F5 to run script or drop a video / .vpy file");
        AlphaOffBtn.Content = L.T("关闭", "Off");
        AlphaCheckerBtn.Content = L.T("棋盘格", "Checker");
        AlphaTintBtn.Content = L.T("遮罩着色", "Mask Tint");
        AlphaPlaneBtn.Content = L.T("Alpha 平面", "Alpha Plane");
        ResetWysiwygBannerBtn.Content = L.T("还原原始画面", "Reset View");
        HdrEnableBt2390Btn.Content = L.T("启用 BT.2390 色调映射", "Enable BT.2390 Tone Mapping");
        PipetteInspectorHeader.Text = L.T("像素探针", "Pixel Inspector");
        PipetteUnlockBtn.Content = L.T("解锁", "Unlock");
        PipetteCopyDetailBtn.Content = L.T("复制", "Copy");
        FocusEditorBtn.Content = L.T("编辑器", "Editor");
        ShortcutsBtn.Content = L.T("快捷键", "Shortcuts");
        SettingsBtn.Content = L.T("设置", "Settings");
        ExitPreviewLabel.Text = L.T("关闭", "Close");
        ToolTip.SetTip(ShortcutsBtn, L.T("快捷键速查 (F1)", "Keyboard shortcuts (F1)"));
        ToolTip.SetTip(ExitPreviewBtn, L.T("关闭预览窗口 (Esc)", "Close preview window (Esc)"));

        UpdateInspectorTabTitles();
        PropsSearchBox.Watermark = L.T("筛选帧属性...", "Filter props...");
        PropsOnlyDiffsToggle.Content = L.T("仅差异", "Diffs");
        ToolTip.SetTip(PropsOnlyDiffsToggle, L.T("仅显示 Slot A 与 Slot B 存在差异的帧属性", "Show only property differences between Slot A and Slot B"));
        PropsCopyBtn.Content = L.T("复制", "Copy");
        ToolTip.SetTip(PropsCopyBtn, L.T("复制当前可见的帧属性", "Copy visible frame properties"));

        BasketAddBtn.Content = L.T("+ 收藏帧 (B)", "+ Bookmark (B)");
        SmartSampleButton.Content = L.T("智能抽帧...", "Smart Sample...");
        ToolTip.SetTip(SmartSampleButton, L.T("按常规/暗场/亮场自动抽取代表帧到对比篮", "Sample Normal/Dark/Light frames into Basket"));
        BasketClearBtn.Content = L.T("清空", "Clear");
        WorstScanHeaderText.Text = L.T("最差帧扫描 (A vs B)", "Worst-Frame Scan (A vs B)");
        WorstSample30Item.Content = L.T("30 帧", "30f");
        WorstSample60Item.Content = L.T("60 帧", "60f");
        WorstSample120Item.Content = L.T("120 帧", "120f");
        WorstSample240Item.Content = L.T("240 帧", "240f");
        LblSkipOp.Text = L.T("片头%", "Intro%");
        LblSkipEd.Text = L.T("片尾%", "Outro%");
        ScanWorstButton.Content = L.T("开始扫描", "Scan Worst");
        PickCompareVideoForWorstBtn.Content = L.T("选择外部视频进行对比...", "Pick Video to Compare...");
        ToolTip.SetTip(WorstSampleCountComboBox, L.T("全片均匀采样帧数", "Number of evenly spaced frames to sample"));
        ToolTip.SetTip(ScanWorstButton, L.T("按 PSNR / SSIM (A vs B) 或 CAMBI (单路色带) 定位最差帧", "Locate worst frames by PSNR / SSIM (A vs B) or CAMBI (banding)"));
        ToolTip.SetTip(ClearWorstFramesBtn, L.T("清空最差帧扫描列表", "Clear worst-frame scan list"));
        ExportBasketButton.Content = L.T("导出 / slow.pics...", "Export / slow.pics...");
        QuickPngsBtn.Content = L.T("批量 PNG", "PNGs");
        ToolTip.SetTip(QuickPngsBtn, L.T("按当前命名规则快速批量导出 PNG", "Quick export PNG pack using current naming rule"));
        CopySlowPicsUrlButton.Content = L.T("复制链接", "Copy URL");
        OpenSlowPicsUrlButton.Content = L.T("打开 slow.pics", "Open slow.pics");

        SceneMarkInBtn.Content = L.T("起点 In (I)", "Mark In (I)");
        SceneMarkOutBtn.Content = L.T("终点 Out (O)", "Mark Out (O)");
        SceneClearBtn.Content = L.T("清空", "Clear");
        SceneLabelBox.Watermark = L.T("区间标签（可选，如 OP / Deband）...", "Optional label (e.g. OP, Deband)...");
        SceneRenameSaveBtn.Content = L.T("保存", "Save");
        SceneImportBtn.Content = L.T("导入区间...", "Import...");
        ToolTip.SetTip(SceneImportBtn, L.T("支持 qpfile / keyframes / 区间列表 / Zones / OGM 章节", "Supports qpfile / keyframes / range lists / Zones / OGM chapters"));
        ScenePasteImportBtn.Content = L.T("粘贴导入", "Paste Import");
        ToolTip.SetTip(ScenePasteImportBtn, L.T("从剪贴板解析 qpfile / keyframes / replace_ranges / Zones", "Parse qpfile / keyframes / replace_ranges / Zones from clipboard"));
        InsertRangesBtn.Content = L.T("写入脚本", "Apply to Script");
        CopyRangesBtn.Content = L.T("复制区间", "Copy Ranges");
        CopyQpfileBtn.Content = L.T("复制 qpfile", "Copy qpfile");
        ExportQpfileBtn.Content = L.T("保存 qpfile...", "Save qpfile...");
        CopyZonesBtn.Content = L.T("复制 x264/x265 Zones", "Copy x264/x265 Zones");
        CopyAv1anZonesBtn.Content = L.T("复制 Av1an Zones", "Copy Av1an Zones");

        CropRelItem.Content = L.T("相对", "Relative");
        CropAbsItem.Content = L.T("绝对", "Absolute");
        CropMaskBracketsBtn.Content = L.T("外角标", "Brackets");
        CropMaskGrayBtn.Content = L.T("灰底", "Gray");
        CropMaskBlackBtn.Content = L.T("黑底", "Black");
        CropMaskHiddenBtn.Content = L.T("隐藏", "Hide");
        ToolTip.SetTip(CropMaskBracketsBtn, L.T("外角标 + 暗化遮罩（0px 遮挡保留区边缘，Shift+拖动可 1px 微调）", "Outer brackets + dim mask (0px edge occlusion, Shift+drag for 1px)"));
        ToolTip.SetTip(CropMaskGrayBtn, L.T("纯灰实裁无框线（检查 1px 残留黑边）", "Solid neutral gray matte, no guides (spots 1px black borders)"));
        ToolTip.SetTip(CropMaskBlackBtn, L.T("纯黑实裁无框线（检查 1px 亮脏边）", "Solid black matte, no guides (spots 1px bright dirty edges)"));
        ToolTip.SetTip(CropMaskHiddenBtn, L.T("临时隐藏所有裁切遮罩与外角标", "Temporarily hide all crop masks and guides"));
        CropAutoDetectButton.Content = L.T("检测黑边", "Auto Detect");
        CropScanEdgesButton.Content = L.T("扫描脏边", "Scan Edges");
        CropApplyRepairButton.Content = L.T("应用修复", "Apply Repair");
        CropMoreDropDown.Content = L.T("更多", "More");
        CropRepairWizardMenuItem.Header = L.T("修复向导...", "Repair Wizard...");
        CropAlignMenuItem.Header = L.T("对齐色度模数", "Align to Subsampling Mod");
        CropCopyMenuItem.Header = L.T("复制代码", "Copy Code");
        CropResetMenuItem.Header = L.T("重置裁切", "Reset Crop");
        ToolTip.SetTip(CloseCropBarBtn, L.T("关闭裁切栏 (Esc)", "Close crop bar (Esc)"));
        ToolTip.SetTip(WorstSkipIntroBox, L.T("跳过片头百分比 (%)", "Skip intro percentage (%)"));
        ToolTip.SetTip(WorstSkipOutroBox, L.T("跳过片尾百分比 (%)", "Skip outro percentage (%)"));
        UpdateCropModeLabels();
        UpdateCropInsertButtonLabel();

        CompareSlotAHdrInheritItem.Content = L.T("A: 跟随", "A: Same");
        CompareSlotAHdrRawItem.Content = L.T("A: 直通", "A: Passthrough");
        ToolTip.SetTip(CompareSlotAHdrComboBox, L.T("Slot A 独立 HDR 色调映射", "Independent Slot A HDR Tone Mapping"));
        ToolTip.SetTip(SwapCompareBtn, L.T("交换 Slot A ↔ Slot B (X)", "Swap Slot A ↔ Slot B (X)"));
        LblAlignHeader.Text = L.T("帧偏移与空间对齐 (Slot B)", "Temporal & Spatial Alignment (Slot B)");
        CompareDeltaBLabel.Text = L.T("帧偏移 ΔB", "Offset ΔB");
        LblSubpixel.Text = L.T("亚像素", "Subpixel");
        LblSizeAlign.Text = L.T("尺寸对齐", "Size Fit");
        CompareAlignUniformItem.Content = L.T("等比适应", "Fit Aspect");
        CompareAlignCenterItem.Content = L.T("1:1 居中", "1:1 Center");
        ToolTip.SetTip(CompareSizeAlignComboBox, L.T("不同分辨率/宽高比对齐方式", "Resolution mismatch alignment mode"));
        CompareUpscaleAlignButton.Content = L.T("向上对齐 (EwaLanczosSharp)", "Upscale Align (EwaLanczosSharp)");
        ToolTip.SetTip(CompareUpscaleAlignButton, L.T("将较低分辨率那一路通过 EwaLanczosSharp 向上对齐至高分辨率并写回脚本（避免下采样丢失细节）", "Insert EwaLanczosSharp upscale on the lower-resolution output in script to align without downscaling"));
        CompareAlignButton.Content = L.T("自动对齐", "Auto Align");
        ToolTip.SetTip(CompareAlignButton, L.T("自动检测时间偏移 ΔB 与亚像素位移", "Auto-detect temporal ΔB and subpixel spatial shift"));
        CompareApplyShiftButton.Content = L.T("写入脚本", "Apply to Script");
        ToolTip.SetTip(CompareApplyShiftButton, L.T("将时间偏移 ΔB 与亚像素位移写入 Slot B 脚本", "Write detected temporal ΔB and subpixel shift into Slot B in editor"));
        CompareCopyShiftButton.Content = L.T("复制代码", "Copy Code");
        ToolTip.SetTip(CompareCopyShiftButton, L.T("复制时间偏移 ΔB 与亚像素位移代码片段", "Copy temporal ΔB and subpixel alignment snippet"));
        ToolTip.SetTip(CompareResetShiftButton, L.T("重置空间对齐位移", "Reset spatial alignment shift"));
        UpdateCompareShiftResetButton();
        ToolTip.SetTip(CloseCompareBarBtn, L.T("退出对比模式 (Esc)", "Exit compare mode (Esc)"));
        WipeCenterBtn.Content = L.T("居中", "Center");
        DiffAbsItem.Content = L.T("绝对差值", "Absolute");
        DiffSignedItem.Content = L.T("有符号差", "Signed");
        DiffHeatItem.Content = L.T("热力图", "Heatmap");
        DiffGainBoostItem.Content = L.T("增强 (γ0.35)", "Boost (γ0.35)");
        BlinkToggleSlotButton.Content = _blinkShowB ? L.T("显示: B", "Show: B") : L.T("显示: A", "Show: A");
        BlinkAutoToggle.Content = L.T("自动闪烁", "Auto Blink");
        ToolTip.SetTip(BlinkIntervalComboBox, L.T("自动闪烁间隔", "Auto blink interval"));
        ReturnBoundScriptBtn.Content = L.T("返回绑定脚本", "Return to Script");
        ToolTip.SetTip(ReturnBoundScriptBtn, L.T("退出快速对比并返回当前绑定脚本", "Exit Quick Compare and return to the bound script"));

        UpdateStepUnitButtonText();
        ToolTip.SetTip(FrameNumberBox, L.T("当前帧号，输入并回车跳转 (Ctrl+G)", "Current frame, type to seek (Ctrl+G)"));
        ToolTip.SetTip(StepSizeBox, L.T("方向键步进大小", "Arrow key step size"));
        ZoomFitMenuItem.Content = L.T("适应窗口 (Ctrl+0)", "Fit (Ctrl+0)");
        Zoom100MenuItem.Content = L.T("100% 物理 1:1 (Ctrl+1)", "100% Native 1:1 (Ctrl+1)");
        ApplyCustomZoomBtn.Content = L.T("应用", "Set");
        ToolTip.SetTip(CustomZoomBox, L.T("自定义缩放百分比 (12%–3200%，回车应用)", "Custom zoom percentage (12%–3200%, Enter to apply)"));
        CancelOpButton.Content = L.T("取消", "Cancel");

        ToolTip.SetTip(FocusEditorBtn, L.T("回到脚本编辑器 (F6)", "Focus script editor (F6)"));
        ToolTip.SetTip(ReloadScriptBtn, L.T("重新加载脚本并刷新预览 (F5)", "Reload script and refresh preview (F5)"));
        ToolTip.SetTip(SaveExportSplitBtn, L.T("保存无损 PNG (S) / 导出选项", "Save lossless PNG (S) / Export options"));
        MenuSavePngItem.Header = L.T("保存无损 PNG", "Save Lossless PNG");
        MenuSaveCompositePngItem.Header = L.T("保存当前视图 PNG (含滤镜/对比)", "Save Current View PNG (with Filters / Compare)");
        MenuSaveAllOutputsPngItem.Header = L.T("保存当前帧全部输出 PNG...", "Save All Outputs PNG (Current Frame)...");
        MenuCopyImgItem.Header = L.T("复制当前帧图像 (PNG)", "Copy Frame Image (PNG)");
        MenuInsertFrameItem.Header = L.T("插入当前帧号到编辑器", "Insert Frame # into Editor");
        MenuBookmarkItem.Header = L.T("收藏当前帧到对比篮", "Bookmark Frame to Basket");
        MenuPinSnapshotItem.Header = L.T("固定当前帧为对比 A", "Pin Current Frame as A");

        ToolTip.SetTip(LoupeToggleButton, L.T("像素放大镜 (按住 Z / Shift+Z)", "Pixel magnifier loupe (Hold Z / Shift+Z)"));
        ToolTip.SetTip(PipetteToggleButton, L.T("原生位深像素探针", "Native bit-depth pixel inspector"));
        ToolTip.SetTip(CropToggleButton, L.T("裁切与脏边检测", "Crop & dirty-edge inspection"));
        ToolTip.SetTip(PinSnapshotButton, L.T("固定当前帧为对比 A", "Pin current frame as Slot A"));
        ToolTip.SetTip(PropsToggleButton, L.T("切换右侧面板 (对比篮 / 区间 / 帧属性)", "Toggle Inspector (Basket / Scenes / Props)"));
        ToolTip.SetTip(FrameInfoHudToggleButton, L.T("临时帧信息叠加（不修改脚本）", "Temporary FrameInfo HUD overlay (does not edit script)"));
        ToolTip.SetTip(FullscreenBtn, L.T("切换全屏 / 窗口模式 (F11)", "Toggle Fullscreen / Windowed (F11)"));
        ToolTip.SetTip(CollapseDeckBtn, L.T("收起控制台 (H)", "Collapse control bar (H)"));
        ToolTip.SetTip(CompactExpandBtn, L.T("展开完整控制台 (H)", "Expand control bar (H)"));
        ToolTip.SetTip(SettingsBtn, L.T("设置 (Ctrl+,)", "Settings (Ctrl+,)"));

        ChapterComboBox.PlaceholderText = L.T("暂无章节", "No chapters");
        ToolTip.SetTip(ChaptersDropDownBtn, L.T("章节 ([ / ])、I 帧与场景切点跳转", "Chapters ([ / ]), I-frames & scene cuts"));
        ToolTip.SetTip(AddChapterBtn, L.T("在当前帧添加章节", "Add chapter at current frame"));
        ChapterPrevBtn.Content = L.T("上一章节 ([)", "Prev Chapter ([)");
        ChapterNextBtn.Content = L.T("下一章节 (])", "Next Chapter (])");
        ChapterPrevKfBtn.Content = L.T("上一 I 帧 (Shift+←)", "Prev I-Frame (Shift+←)");
        ChapterNextKfBtn.Content = L.T("下一 I 帧 (Shift+→)", "Next I-Frame (Shift+→)");
        ChapterPrevSceneBtn.Content = L.T("上场景切点 (Alt+←)", "Prev Scene Cut (Alt+←)");
        ChapterNextSceneBtn.Content = L.T("下场景切点 (Alt+→)", "Next Scene Cut (Alt+→)");
        ChapterImportBtn.Content = L.T("导入 OGM...", "Import OGM...");
        ChapterExportBtn.Content = L.T("导出 OGM...", "Export OGM...");
        ChapterRenameBtn.Content = L.T("重命名章节", "Rename");
        ChapterDeleteBtn.Content = L.T("删除章节", "Remove");
        UpdateChaptersButtonLabel();

        ToolTip.SetTip(FirstFrameBtn, L.T("首帧 (Home)", "First frame (Home)"));
        ToolTip.SetTip(StepBackBtn, L.T("后退步进 (←)", "Step back (Left)"));
        ToolTip.SetTip(PlayPauseButton, L.T("播放 / 暂停 (Space)", "Play / Pause (Space)"));
        ToolTip.SetTip(StepForwardBtn, L.T("前进步进 (→)", "Step forward (Right)"));
        ToolTip.SetTip(LastFrameBtn, L.T("尾帧 (End)", "Last frame (End)"));
        ToolTip.SetTip(PlaybackSpeedDropDown, L.T("播放倍速与实时丢帧", "Playback speed & frame drop"));
        UpdatePlaybackDropFramesMenuText();

        SegCompareSingle.Content = L.T("单路", "Single");
        SegCompareWipe.Content = L.T("卷帘", "Wipe");
        SegCompareSbs.Content = L.T("并排", "SBS");
        SegCompareDiff.Content = L.T("差异", "Diff");
        SegCompareBlink.Content = L.T("闪烁", "Blink");
        SetCompareMode(_compareMode);

        ViewMenuLabel.Text = L.T("视图", "View");
        ToolTip.SetTip(ViewMenuDropDown, L.T("HDR 色调映射、平面视图、诊断滤镜、色度升采样核与 SAR", "HDR Tone Mapping, Planes, Diagnostic Filters, Chroma & SAR"));
        LblViewHeader.Text = L.T("视图与诊断", "View & Diagnostics");
        LblHdrMode.Text = L.T("HDR 模式", "HDR Mode");
        HdrRawItem.Content = L.T("直通（不映射）", "Passthrough (No Tone Map)");
        HdrClipItem.Content = "Clip";
        HdrNitMapItem.Content = L.T("亮度热力图 (Nits)", "Luminance Heatmap (Nits)");
        LblTargetPeak.Text = L.T("目标峰值", "Target Peak");
        LblPlane.Text = L.T("平面视图", "Plane");
        PlaneColorItem.Content = L.T("彩色", "Color");
        UpdatePlaneLabels(_activePlaneFamily);
        PlaneSplitItem.Content = L.T("分平面同屏 (2×2)", "Split Planes (2×2)");
        PlaneAlphaItem.Content = L.T("Alpha 通道", "Alpha");
        LblFilter.Text = L.T("诊断滤镜", "Filter");
        FilterOffItem.Content = L.T("关闭", "Off");
        FilterLegalItem.Content = L.T("有限范围越界告警", "Limited (TV) Range Alert");
        FilterShadowBoostItem.Content = L.T("暗部提亮", "Shadow Boost");
        FilterSolarItem.Content = "Solarize";
        FilterEdgeHighlightItem.Content = L.T("边缘高亮", "Edge Highlight");
        LblFilterGain.Text = L.T("滤镜增益", "Filter Gain");
        LblGridOverlay.Text = L.T("网格叠加", "Grid Overlay");
        GridOffItem.Content = L.T("关闭", "Off");
        Grid16Item.Content = L.T("16×16（宏块）", "16×16 (Macroblock)");
        Grid64Item.Content = "64×64 (CTU)";
        LblChroma.Text = L.T("色度升采样", "Chroma");
        PreviewChromaPointItem.Content = "Point";
        PreviewChromaBilinearItem.Content = "Bilinear";
        SarToggleButton.Content = L.T("应用 SAR 显示宽高比", "Apply SAR display aspect ratio");
        FieldsToggleButton.Content = L.T("分场显示 (SeparateFields)", "Separate Fields");
        HistogramToggleButton.Content = L.T("直方图叠加", "Histogram overlay");
        HistogramHeaderText.Text = L.T("直方图", "Histogram");
        HistogramLogBtn.Content = L.T("对数", "Log");
        ToolTip.SetTip(HistogramPlanesBtn, L.T("切换单亮度 / 全平面曲线", "Toggle Luma / All-Planes curves"));
        ToolTip.SetTip(HistogramLogBtn, L.T("切换线性 / 对数纵轴", "Toggle Linear / Log vertical scale"));
        ResetWysiwygFlyoutBtn.Content = L.T("还原原始画面", "Reset View");

        LblRenameChapter.Text = L.T("重命名章节", "Rename Chapter");
        SaveRenameChapterBtn.Content = L.T("保存", "Save");
        CancelRenameChapterBtn.Content = L.T("取消", "Cancel");

        UpdateCompareAlignBadge();
        UpdateZoomButtonText();
        UpdateChapterButtonsEnabled();
        UpdateCompareUiVisibility();
        RefreshDiagnosticBadgeFromLastState();
        UpdatePureRestoreLabel();
    }

    public void ApplySettings(AppSettings settings)
    {
        _ditherMode = settings.DitherMode;
        _outputSyncMode = settings.OutputSyncMode;
        _silentSnapshot = settings.SilentSnapshot;
        _snapshotTemplate = settings.SnapshotTemplate;
        _exportPngBitDepth = settings.ExportPngBitDepth;
        _exportChromaKernel = settings.ExportChromaKernel;
        _exportErrorDiffusionDither = settings.ExportErrorDiffusionDither;
        PreviewHost.SetDisplayScalingMode(settings.DisplayScalingMode);
        _namingOptions = new ComparisonNamingOptions(
            settings.ComparisonNameTemplate,
            settings.ComparisonNamePattern,
            settings.ComparisonNameParams);
        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(ChromaKernelComboBox, settings.ChromaKernel, fallbackIndex: 2);
            TargetNitsSlider.Value = settings.DefaultTargetPeakNits;
            TargetNitsText.Text = $"{Math.Round(settings.DefaultTargetPeakNits):0} nit";
        }
        finally
        {
            _suppressUiEvents = false;
        }
        UpdateContextualControls();
        ScheduleActiveFrameRender();
    }

    public Task EnsureGpuInteropReadyAsync()
    {
        if (_interopInitialized) return Task.CompletedTask;
        return _interopInitTask ??= EnsureGpuInteropReadyCoreAsync();
    }

    private async Task EnsureGpuInteropReadyCoreAsync()
    {
        try
        {
            var ready = await PreviewHost.InitializeGpuInteropAsync();
            if (ready)
            {
                _interopInitialized = true;
            }
            else
            {
                _interopInitTask = null;
            }
        }
        catch
        {
            _interopInitTask = null;
            throw;
        }
    }

    public void SetLoadedPluginsProvider(Func<IReadOnlySet<string>> provider) => _loadedPluginsProvider = provider;

    public void SetQuickCompareState(bool active, string? fileName)
    {
        _isQuickCompareActive = active;
        _quickCompareFileName = active ? fileName : null;
        ReturnBoundScriptBtn.IsVisible = active;
        UpdateApplyShiftVisibility();
        if (active && !string.IsNullOrWhiteSpace(fileName))
        {
            StatusText.Text = L.T(
                $"快速对比模式：当前脚本 ↔ {fileName}（点击“返回绑定脚本”退出）",
                $"Quick Compare: Bound script ↔ {fileName} (click 'Return to Script' to exit)");
        }
    }

    private void OnReturnBoundScriptClicked(object? sender, RoutedEventArgs e)
    {
        SetQuickCompareState(false, null);
        ReturnToBoundScriptRequested?.Invoke();
    }

    public void UpdateOutputs(
        IReadOnlyList<OutputDescriptor> outputs,
        int preferredOutputIndex,
        uint preferredFrame,
        string? titleHint,
        bool enableCompareWipe = false,
        string? sessionScriptPath = null,
        bool preserveSessionBinding = false,
        string? sourceMediaPath = null)
    {
        StopPlayback();
        CancelHoldStates();
        _hdrSuggestDismissed = false;
        HdrSuggestBannerBorder.IsVisible = false;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sessionChanged = false;
        if (!preserveSessionBinding)
        {
            if (string.IsNullOrWhiteSpace(sessionScriptPath))
            {
                if (_sessionScriptPath is not null)
                {
                    PersistCurrentSession();
                    _sessionScriptPath = null;
                }
            }
            else if (!string.Equals(_sessionScriptPath, sessionScriptPath, cmp))
            {
                PersistCurrentSession();
                _sessionScriptPath = sessionScriptPath;
                sessionChanged = true;
            }
        }

        _outputs = outputs;
        if (outputs.Count == 0)
        {
            _activeOutput = null;
            _lastRenderedOutputIndex = null;
            _lastRenderedTransfer = null;
            _lastRenderedSar = 1.0;
            _lastRenderedSlotAOutputIndex = null;
            _lastRenderedSlotATransfer = null;
            _lastRenderedColorProps = null;
            _lastRenderedColorPropsA = null;
            _lastHistogram = null;
            UpdateHistogramHud(null);
            UpdateContextualControls();
            UpdateFrameInfoHud();
            StatusText.Text = L.T("脚本执行完成，但未设置任何视频输出（缺少 set_output()）。", "Script produced no video output (missing set_output()).");
            return;
        }

        _activeOutput = outputs.FirstOrDefault(o => o.Index == preferredOutputIndex) ?? outputs[0];
        _lastRenderedWidth = _activeOutput.Width;
        _lastRenderedHeight = _activeOutput.Height;
        // Leave _lastRenderedOutputIndex null until the first real frame returns live FrameColorProps.
        _lastRenderedOutputIndex = null;
        _lastRenderedTransfer = null;
        _lastRenderedSar = 1.0;
        _lastRenderedSlotAOutputIndex = null;
        _lastRenderedSlotATransfer = null;
        _lastRenderedColorProps = null;
        _lastRenderedColorPropsA = null;
        _currentFrame = preferredFrame;
        if (sessionChanged && _sessionScriptPath is not null)
        {
            _lastEmbeddedChapterMedia = null;
            _outputLastFrames.Clear();
            _basketTimeSync = false;
            _basketPrimaryOutputIndex = null;
            _lockedPipettePixel = null;
            _pinnedLoupePixel = null;
            PipetteUnlockBtn.IsVisible = false;
            UpdatePipetteReticleVisual(PreviewHost.CurrentDisplayRect);
            RestoreSessionForScript(_sessionScriptPath);
        }
        else
        {
            SetCropBoxes(_canonicalCrop);
            ClampToolCoordinates(_activeOutput.Width, _activeOutput.Height);
        }
        _documentTitle = string.IsNullOrWhiteSpace(titleHint) ? _activeOutput.Name : titleHint;
        _lastDirtyEdgeReport = null;
        CropApplyRepairButton.IsVisible = false;
        AlphaBannerBorder.IsVisible = _activeOutput.HasAlpha;
        if (!_activeOutput.HasAlpha)
        {
            SetAlphaMode("none");
            if (Equals((PlaneComboBox.SelectedItem as ComboBoxItem)?.Tag, "alpha"))
            {
                _suppressUiEvents = true;
                try { PlaneComboBox.SelectedIndex = 0; }
                finally { _suppressUiEvents = false; }
            }
        }
        UpdatePreviewWindowTitle();

        PopulateOutputSelector();
        ConfigureTimelineBounds(_activeOutput);

        if (enableCompareWipe && outputs.Count >= 2)
        {
            _suppressUiEvents = true;
            try
            {
                if (_compareMode == "single")
                {
                    SetCompareMode("wipe");
                }
                var curA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
                if (!Equals(curA, "pinned"))
                {
                    SelectComboByTag(CompareOutputAComboBox, outputs[0].Index, 0);
                }
                SelectComboByTag(CompareOutputBComboBox, outputs[1].Index, 1);
            }
            finally
            {
                _suppressUiEvents = false;
            }
            UpdateCompareUiVisibility();
        }
        else if (outputs.Count < 2 && _compareMode != "single" && !_hasPinnedSnapshot)
        {
            SetCompareMode("single");
            _blinkTimer.Stop();
            BlinkAutoToggle.IsChecked = false;
            UpdateCompareUiVisibility();
        }
        else
        {
            UpdateCompareUiVisibility();
        }

        StatusText.Text = L.T(
            $"[{_activeOutput.Index}] {_activeOutput.Name}（共 {outputs.Count} 路输出）",
            $"[{_activeOutput.Index}] {_activeOutput.Name} ({outputs.Count} output{(outputs.Count == 1 ? "" : "s")})");
        if (!string.IsNullOrWhiteSpace(sourceMediaPath)
            && _chapters.Count == 0
            && !string.Equals(_lastEmbeddedChapterMedia, sourceMediaPath, cmp))
        {
            _lastEmbeddedChapterMedia = sourceMediaPath;
            StartEmbeddedChapterProbe(sourceMediaPath, _activeOutput, _sessionScriptPath);
        }
        ScheduleActiveFrameRender();
    }

    private void CancelEmbeddedChapterProbe()
    {
        var prev = Interlocked.Exchange(ref _embeddedChapterCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private void StartEmbeddedChapterProbe(string mediaPath, OutputDescriptor output, string? expectedSessionPath)
    {
        CancelEmbeddedChapterProbe();
        var cts = new CancellationTokenSource();
        _embeddedChapterCts = cts;
        var fpsNum = output.FpsNum > 0 ? output.FpsNum : 24000;
        var fpsDen = output.FpsDen > 0 ? output.FpsDen : 1001;
        var maxFrame = output.NumFrames > 0 ? output.NumFrames - 1 : uint.MaxValue;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        _ = Task.Run(async () =>
        {
            var chapters = await ChapterHelper.TryExtractEmbeddedChaptersAsync(mediaPath, fpsNum, fpsDen, maxFrame, cts.Token).ConfigureAwait(false);
            if (chapters.Count == 0 || cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || cts.IsCancellationRequested) return;
                if (!string.Equals(_sessionScriptPath, expectedSessionPath, cmp) || _chapters.Count > 0) return;
                _chapters.AddRange(chapters);
                UpdateChapterUi();
                StatusText.Text = L.T(
                    $"已自动读取 {Path.GetFileName(mediaPath)} 的 {chapters.Count} 个内嵌章节。",
                    $"Auto-loaded {chapters.Count} embedded chapter(s) from {Path.GetFileName(mediaPath)}.");
            });
        });
    }

    public void ResetForWorkerRestart()
    {
        StopPlayback();
        CancelHoldStates();
        _blinkTimer.Stop();
        _renderScheduler.ClearPending();
        _pipetteScheduler.ClearPending();
        _loupeScheduler.ClearPending();
        LoupeHudBorder.IsVisible = false;
        PipetteHudBorder.IsVisible = false;
        PipetteInspectorBorder.IsVisible = false;
        _lockedPipettePixel = null;
        _pinnedLoupePixel = null;
        UpdatePipetteReticleVisual(PreviewHost.CurrentDisplayRect);
        HdrSuggestBannerBorder.IsVisible = false;
        _activeOutput = null;
        _hasPinnedSnapshot = false;
        _lastRenderedOutputIndex = null;
        _lastRenderedTransfer = null;
        _lastRenderedSar = 1.0;
        _compareShiftX = 0;
        _compareShiftY = 0;
        SyncCompareShiftBoxes();
        CompareResetShiftButton.IsVisible = false;
        WorstFramesListPanel.Children.Clear();
        WorstFramesScroll.IsVisible = false;
        UpdateContextualControls();
        PreviewHost.ResetSurface();
        ViewportPlaceholder.IsVisible = true;
        StatusText.Text = L.T("正在重启预览引擎...", "Preview engine restarting...");
    }

    public void SeekToFrame(uint frame) => SeekToFrameCore(frame, fromPlayback: false);

    private void SeekToFrameCore(uint frame, bool fromPlayback)
    {
        if (_activeOutput is null) return;
        var maxFrame = _activeOutput.NumFrames > 0 ? _activeOutput.NumFrames - 1 : 0u;
        var clamped = Math.Min(frame, maxFrame);
        if (!fromPlayback && _isPlaying)
        {
            _playbackAnchorFrame = clamped;
            _playbackClock.Restart();
        }
        if (clamped == _currentFrame)
        {
            SyncFrameControls(clamped);
            return;
        }

        _currentFrame = clamped;
        CurrentFrameChanged?.Invoke(clamped);
        SyncFrameControls(clamped);
        UpdateChapterTrackOnly();
        ScheduleActiveFrameRender();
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
        FilesDropRequested?.Invoke(paths);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (e.Key == Key.F1)
        {
            e.Handled = true;
            RunSafe(ShowShortcutsDialogAsync, L.T("打开快捷键窗口失败", "Failed to open shortcuts dialog"));
            return;
        }
        if (e.Key == Key.F5 || (ctrl && e.Key == Key.R))
        {
            e.Handled = true;
            ReloadRequested?.Invoke();
            return;
        }
        if (e.Key == Key.F6)
        {
            e.Handled = true;
            FocusEditorRequested?.Invoke();
            return;
        }
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            ToggleFullscreen();
            return;
        }
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HandleEscapeKey();
            return;
        }
        if (ctrl && e.Key == Key.OemComma)
        {
            e.Handled = true;
            SettingsRequested?.Invoke();
            return;
        }
        if (ctrl && e.Key == Key.G)
        {
            e.Handled = true;
            if (_deckState == 2) ApplyDeckState(1);
            FrameNumberBox.Focus();
            if (FrameNumberBox.FindDescendantOfType<TextBox>() is { } frameInput)
            {
                frameInput.Focus();
                frameInput.SelectAll();
            }
            return;
        }
        if (ctrl && e.Key == Key.S)
        {
            e.Handled = true;
            RunSafe(() => ExportCurrentFramePngAsync(allowSilent: false), L.T("导出 PNG 失败", "PNG export failed"));
            return;
        }
        if (ctrl && e.Key == Key.C && e.Source is not TextBox)
        {
            e.Handled = true;
            RunSafe(CopyCurrentFrameImageToClipboardAsync, L.T("复制当前帧失败", "Copy frame failed"));
            return;
        }
        if (ctrl && e.Key is Key.D0 or Key.NumPad0 && e.Source is not TextBox)
        {
            e.Handled = true;
            PreviewHost.SetZoom(fit: true, factor: 1.0);
            return;
        }
        if (ctrl && e.Key is Key.D1 or Key.NumPad1 && e.Source is not TextBox)
        {
            e.Handled = true;
            PreviewHost.SetZoom(fit: false, factor: 1.0);
            return;
        }

        if (IsEditableTextFocused() || e.Source is TextBox)
        {
            return;
        }

        var noMods = !ctrl && !alt && !shift;
        switch (e.Key)
        {
            case Key.Space when noMods:
                e.Handled = true;
                TogglePlayback();
                break;
            case Key.Left when shift && !ctrl && !alt:
                e.Handled = true;
                RunSafe(() => JumpToMarkerAsync(-1, "keyframe"), L.T("关键帧跳转失败", "Keyframe jump failed"));
                break;
            case Key.Right when shift && !ctrl && !alt:
                e.Handled = true;
                RunSafe(() => JumpToMarkerAsync(1, "keyframe"), L.T("关键帧跳转失败", "Keyframe jump failed"));
                break;
            case Key.Left when alt && !ctrl && !shift:
                e.Handled = true;
                RunSafe(() => JumpToMarkerAsync(-1, "scene"), L.T("场景切点跳转失败", "Scene cut jump failed"));
                break;
            case Key.Right when alt && !ctrl && !shift:
                e.Handled = true;
                RunSafe(() => JumpToMarkerAsync(1, "scene"), L.T("场景切点跳转失败", "Scene cut jump failed"));
                break;
            case Key.Left or Key.Up when noMods:
                e.Handled = true;
                StepFrame(-(int)GetStepSize());
                break;
            case Key.Right or Key.Down when noMods:
                e.Handled = true;
                StepFrame((int)GetStepSize());
                break;
            case Key.Home when noMods:
                e.Handled = true;
                SeekToFrame(0);
                break;
            case Key.End when noMods && _activeOutput is { NumFrames: > 0 }:
                e.Handled = true;
                SeekToFrame(_activeOutput.NumFrames - 1);
                break;
            case Key.OemPlus or Key.Add when !alt:
                e.Handled = true;
                PreviewHost.ZoomBy(1.25);
                break;
            case Key.OemMinus or Key.Subtract when !alt:
                e.Handled = true;
                PreviewHost.ZoomBy(1.0 / 1.25);
                break;
            case Key.S when noMods:
                e.Handled = true;
                RunSafe(() => ExportCurrentFramePngAsync(allowSilent: true), L.T("导出 PNG 失败", "PNG export failed"));
                break;
            case Key.B when noMods:
                e.Handled = true;
                ToggleBookmarkCurrentFrame();
                break;
            case Key.I when noMods:
                e.Handled = true;
                OnSceneMarkInClicked(null, new RoutedEventArgs());
                StatusText.Text = L.T($"已标记区间起点 In: #{_currentFrame}", $"Marked Scene In: #{_currentFrame}");
                break;
            case Key.O when noMods:
                e.Handled = true;
                OnSceneMarkOutClicked(null, new RoutedEventArgs());
                StatusText.Text = L.T($"已标记区间终点 Out: #{_currentFrame}（共 {_sceneRanges.Count} 段）", $"Marked Scene Out: #{_currentFrame} ({_sceneRanges.Count} range(s))");
                break;
            case Key.C when !ctrl && !alt:
                e.Handled = true;
                CycleCompareMode(reverse: shift);
                break;
            case Key.X when noMods && _compareMode != "single":
                e.Handled = true;
                OnSwapCompareClicked(null, new RoutedEventArgs());
                break;
            case Key.Tab when noMods:
                if (_compareMode != "single" || _outputs.Count >= 2 || _hasPinnedSnapshot)
                {
                    e.Handled = true;
                    BeginTabHoldFlip();
                }
                break;
            case Key.OemComma when alt && !ctrl && !shift && _compareMode != "single":
                e.Handled = true;
                NudgeCompareOffsetB(-1);
                break;
            case Key.OemPeriod when alt && !ctrl && !shift && _compareMode != "single":
                e.Handled = true;
                NudgeCompareOffsetB(1);
                break;
            case Key.F when alt && !ctrl && !shift:
                e.Handled = true;
                OnResetWysiwygClicked(null, new RoutedEventArgs());
                break;
            case Key.F when !ctrl && !alt:
                e.Handled = true;
                CycleDisplayFilter(reverse: shift);
                break;
            case Key.A when !ctrl && !alt && AlphaBannerBorder.IsVisible:
                e.Handled = true;
                CycleAlphaMode(reverse: shift);
                break;
            case Key.Z when shift && !ctrl && !alt:
                e.Handled = true;
                _zHoldTempLoupe = false;
                LoupeToggleButton.IsChecked = !(LoupeToggleButton.IsChecked == true);
                OnLoupeToggled(null, new RoutedEventArgs());
                break;
            case Key.Z when noMods:
                e.Handled = true;
                _zKeyHeld = true;
                SyncToolPointerInterception();
                if (!_zHoldTempLoupe && LoupeToggleButton.IsChecked != true)
                {
                    _zHoldTempLoupe = true;
                    LoupeToggleButton.IsChecked = true;
                    OnLoupeToggled(null, new RoutedEventArgs());
                }
                break;
            case Key.M when noMods && LoupeToggleButton.IsChecked == true:
                e.Handled = true;
                _loupeDualMode = !_loupeDualMode;
                StatusText.Text = _loupeDualMode
                    ? L.T("放大镜：对比模式下显示双画面 A|B", "Loupe: Dual A|B mode in compare")
                    : L.T("放大镜：单画面视图", "Loupe: Single view mode");
                RefreshActiveLoupe();
                break;
            case Key.H when noMods:
                e.Handled = true;
                ApplyDeckState((_deckState + 1) % 3);
                break;
            case Key.OemOpenBrackets when noMods:
                e.Handled = true;
                if (LoupeToggleButton.IsChecked == true || _zKeyHeld)
                {
                    OnLoupeZoomWheelDelta(-1);
                }
                else
                {
                    JumpToPreviousChapter();
                }
                break;
            case Key.OemCloseBrackets when noMods:
                e.Handled = true;
                if (LoupeToggleButton.IsChecked == true || _zKeyHeld)
                {
                    OnLoupeZoomWheelDelta(1);
                }
                else
                {
                    JumpToNextChapter();
                }
                break;
            case >= Key.D0 and <= Key.D9 when !ctrl && !alt:
            case >= Key.NumPad0 and <= Key.NumPad9 when !ctrl && !alt:
                var digit = e.Key >= Key.NumPad0 ? e.Key - Key.NumPad0 : e.Key - Key.D0;
                if (_compareMode == "single" && !shift)
                {
                    if (SelectOutputByIndex(digit)) e.Handled = true;
                }
                else if (_compareMode != "single")
                {
                    if (SelectCompareSlotByOutputIndex(slotB: shift, digit)) e.Handled = true;
                }
                break;
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && _tabHoldActive)
        {
            e.Handled = true;
            EndTabHoldFlip();
        }
        else if (e.Key == Key.Z)
        {
            _zKeyHeld = false;
            if (_zHoldTempLoupe)
            {
                e.Handled = true;
                _zHoldTempLoupe = false;
                LoupeToggleButton.IsChecked = false;
                OnLoupeToggled(null, new RoutedEventArgs());
            }
            SyncToolPointerInterception();
        }
    }

    private void CancelHoldStates()
    {
        if (_tabHoldActive) EndTabHoldFlip();
        _zKeyHeld = false;
        if (_zHoldTempLoupe)
        {
            _zHoldTempLoupe = false;
            LoupeToggleButton.IsChecked = false;
            OnLoupeToggled(null, new RoutedEventArgs());
        }
        SyncToolPointerInterception();
    }

    private void HandleEscapeKey()
    {
        if (_opCts is { } activeOp)
        {
            try { activeOp.Cancel(); } catch { }
            StatusText.Text = L.T("正在取消操作...", "Cancelling operation...");
            return;
        }
        if (_deckState == 2)
        {
            ApplyDeckState(0);
            return;
        }
        if (ChapterRenamePanel.IsVisible)
        {
            CancelChapterRename();
            return;
        }
        if (SceneRenameRow.IsVisible)
        {
            OnSceneRenameCancelClicked(null, new RoutedEventArgs());
            RequestPreviewFocus();
            return;
        }
        if (IsEditableTextFocused())
        {
            RequestPreviewFocus();
            return;
        }
        if (_lockedPipettePixel.HasValue)
        {
            UnlockPipette();
            return;
        }
        if (PipetteToggleButton.IsChecked == true)
        {
            PipetteToggleButton.IsChecked = false;
            OnPipetteToggled(null, new RoutedEventArgs());
            return;
        }
        if (_pinnedLoupePixel.HasValue)
        {
            UnpinLoupe();
            return;
        }
        if (LoupeToggleButton.IsChecked == true)
        {
            _zHoldTempLoupe = false;
            LoupeToggleButton.IsChecked = false;
            OnLoupeToggled(null, new RoutedEventArgs());
            return;
        }
        if (CropToggleButton.IsChecked == true)
        {
            CropToggleButton.IsChecked = false;
            OnCropToggled(null, new RoutedEventArgs());
            return;
        }
        if (_isQuickCompareActive)
        {
            CancelHoldStates();
            OnReturnBoundScriptClicked(null, new RoutedEventArgs());
            return;
        }
        if (_compareMode != "single")
        {
            CancelHoldStates();
            SetCompareMode("single");
            _blinkTimer.Stop();
            BlinkAutoToggle.IsChecked = false;
            UpdateCompareUiVisibility();
            ScheduleActiveFrameRender();
            return;
        }
        Close();
    }

    private void CycleCompareMode(bool reverse)
    {
        if (_outputs.Count < 2 && !_hasPinnedSnapshot)
        {
            StatusText.Text = L.T("需要至少 2 路输出或先固定快照才能开启对比模式。", "Need at least 2 outputs or a pinned snapshot to enter compare mode.");
            return;
        }
        string[] modes = ["single", "wipe", "side_by_side", "difference", "blink"];
        var cur = Array.IndexOf(modes, _compareMode);
        if (cur < 0) cur = 0;
        var next = (cur + (reverse ? -1 : 1) + modes.Length) % modes.Length;
        SetCompareMode(modes[next]);
        if (_compareMode != "blink")
        {
            _blinkTimer.Stop();
            BlinkAutoToggle.IsChecked = false;
        }
        UpdateCompareUiVisibility();
        ScheduleActiveFrameRender();
    }

    private void BeginTabHoldFlip()
    {
        if (_tabHoldActive) return;
        if (_compareMode == "single" && _outputs.Count < 2 && !_hasPinnedSnapshot) return;

        _tabHoldActive = true;
        _tabHoldPrevMode = _compareMode;
        _tabHoldPrevBlinkB = _blinkShowB;
        _blinkTimer.Stop();
        WipeDividerHandle.IsVisible = false;

        if (_compareMode == "single")
        {
            var curIdx = _activeOutput?.Index ?? 0;
            var curBTag = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
            var alt = curBTag is int bi && bi != curIdx && _outputs.Any(o => o.Index == bi)
                ? bi
                : _outputs.FirstOrDefault(o => o.Index != curIdx)?.Index;
            _suppressUiEvents = true;
            try
            {
                if (_hasPinnedSnapshot && alt is null)
                {
                    SelectComboByTag(CompareOutputAComboBox, "pinned", 0);
                    SelectComboByTag(CompareOutputBComboBox, curIdx, 0);
                    _blinkShowB = false;
                }
                else if (alt is { } altIdx)
                {
                    SelectComboByTag(CompareOutputAComboBox, curIdx, 0);
                    SelectComboByTag(CompareOutputBComboBox, altIdx, 0);
                    _blinkShowB = true;
                }
                else
                {
                    _blinkShowB = true;
                }
            }
            finally
            {
                _suppressUiEvents = false;
            }
            _compareMode = "blink";
        }
        else
        {
            _compareMode = "blink";
            _blinkShowB = _tabHoldPrevMode == "blink" ? !_tabHoldPrevBlinkB : true;
        }
        ScheduleActiveFrameRender();
    }

    private void EndTabHoldFlip()
    {
        if (!_tabHoldActive) return;
        _tabHoldActive = false;
        _compareMode = _tabHoldPrevMode ?? "wipe";
        _blinkShowB = _tabHoldPrevBlinkB;
        _tabHoldPrevMode = null;
        WipeDividerHandle.IsVisible = _compareMode == "wipe";
        if (_compareMode == "blink" && BlinkAutoToggle.IsChecked == true) _blinkTimer.Start();
        ScheduleActiveFrameRender();
    }

    private void NudgeCompareOffsetB(int delta)
    {
        var cur = CompareOffsetBBox.Value is { } v ? (int)v : 0;
        CompareOffsetBBox.Value = Math.Clamp(cur + delta, -10000, 10000);
    }

    private void CycleDisplayFilter(bool reverse)
    {
        // Display inspection cycle: Original -> Plane 0 -> Plane 1 -> Plane 2 -> Split Planes -> ShadowBoost -> Solarize -> EdgeHighlight -> LimitedRangeAlert
        var isGray = !Plane1Item.IsVisible;
        (string Plane, string Filter)[] cycle = isGray
            ?
            [
                ("color", "none"),
                ("plane0", "none"),
                ("color", "shadow_boost"),
                ("color", "solar"),
                ("color", "edge_highlight"),
                ("color", "legal_range_alert")
            ]
            :
            [
                ("color", "none"),
                ("plane0", "none"),
                ("plane1", "none"),
                ("plane2", "none"),
                ("split_planes", "none"),
                ("color", "shadow_boost"),
                ("color", "solar"),
                ("color", "edge_highlight"),
                ("color", "legal_range_alert")
            ];

        var curPlane = (PlaneComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "color";
        var curFilter = (FilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        var curIdx = Array.FindIndex(cycle, m =>
            string.Equals(m.Plane, curPlane, StringComparison.Ordinal)
            && string.Equals(m.Filter, curFilter, StringComparison.Ordinal));
        if (curIdx < 0) curIdx = 0;

        var next = cycle[(curIdx + (reverse ? -1 : 1) + cycle.Length) % cycle.Length];
        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(PlaneComboBox, next.Plane, fallbackIndex: 0);
            SelectComboByTag(FilterComboBox, next.Filter, fallbackIndex: 0);
            UpdateFilterGainVisibility();
        }
        finally
        {
            _suppressUiEvents = false;
        }
        UpdateContextualControls();
        ScheduleActiveFrameRender();
    }

    private void CycleAlphaMode(bool reverse)
    {
        string[] modes = ["none", "checkerboard", "mask_tint", "alpha_plane"];
        var cur = Array.IndexOf(modes, _alphaMode);
        if (cur < 0) cur = 0;
        var next = (cur + (reverse ? -1 : 1) + modes.Length) % modes.Length;
        SetAlphaMode(modes[next]);
        ScheduleActiveFrameRender();
    }

    private bool SelectCompareSlotByOutputIndex(bool slotB, int outputIndex)
    {
        if (_outputs.All(o => o.Index != outputIndex)) return false;
        var combo = slotB ? CompareOutputBComboBox : CompareOutputAComboBox;
        SelectComboByTag(combo, outputIndex, 0);
        return true;
    }

    public void RestoreFromMinimized()
    {
        PlatformWindowHelper.RestoreAndBringToFront(this);
        if (_isFullscreen && WindowState != WindowState.FullScreen)
        {
            ApplyFullscreenPresentation(true, recordRestoreState: false);
        }
        UpdateWindowImeState();
    }

    private void OnToggleFullscreenClicked(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen() => ApplyFullscreenPresentation(!_isFullscreen, recordRestoreState: true);

    private void UpdateWindowImeState()
    {
        var allowIme = PropsSearchBox.IsKeyboardFocusWithin
            || ChapterRenameBox.IsKeyboardFocusWithin
            || SceneLabelBox.IsKeyboardFocusWithin
            || SceneRenameBox.IsKeyboardFocusWithin;
        PlatformWindowHelper.SetImeEnabled(this, allowIme);
    }

    private bool IsEditableTextFocused() =>
        FrameNumberBox.IsKeyboardFocusWithin
        || StepSizeBox.IsKeyboardFocusWithin
        || CompareOffsetBBox.IsKeyboardFocusWithin
        || CompareShiftXBox.IsKeyboardFocusWithin
        || CompareShiftYBox.IsKeyboardFocusWithin
        || WorstSkipIntroBox.IsKeyboardFocusWithin
        || WorstSkipOutroBox.IsKeyboardFocusWithin
        || CropLeftBox.IsKeyboardFocusWithin
        || CropRightBox.IsKeyboardFocusWithin
        || CropTopBox.IsKeyboardFocusWithin
        || CropBottomBox.IsKeyboardFocusWithin
        || ChapterRenameBox.IsKeyboardFocusWithin
        || SceneLabelBox.IsKeyboardFocusWithin
        || SceneRenameBox.IsKeyboardFocusWithin
        || PropsSearchBox.IsKeyboardFocusWithin
        || PipetteDetailBox.IsKeyboardFocusWithin
        || CustomZoomBox.IsKeyboardFocusWithin;

    private bool IsAnyFlyoutOpen() =>
        CropMoreDropDown.Flyout?.IsOpen == true
        || CompareAlignPopoverBtn.Flyout?.IsOpen == true
        || PlaybackSpeedDropDown.Flyout?.IsOpen == true
        || ChaptersDropDownBtn.Flyout?.IsOpen == true
        || ViewMenuDropDown.Flyout?.IsOpen == true
        || ZoomDropDownButton.Flyout?.IsOpen == true
        || SaveExportSplitBtn.Flyout?.IsOpen == true;

    private void RequestPreviewFocus()
    {
        if (_isClosing || !IsActive) return;
        PreviewHost.Focus();
        UpdateWindowImeState();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isClosing && IsActive && !ChapterRenamePanel.IsVisible && !SceneRenameRow.IsVisible && !IsAnyFlyoutOpen())
            {
                PreviewHost.Focus();
                UpdateWindowImeState();
            }
        }, DispatcherPriority.Input);
    }

    private void WirePreviewFocusReturnHandlers()
    {
        // Return focus to the preview canvas when any toolbar flyout/menu closes so keyboard shortcuts stay active.
        Avalonia.Controls.Primitives.FlyoutBase?[] flyouts =
        [
            CropMoreDropDown.Flyout,
            CompareAlignPopoverBtn.Flyout,
            PlaybackSpeedDropDown.Flyout,
            ChaptersDropDownBtn.Flyout,
            ViewMenuDropDown.Flyout,
            ZoomDropDownButton.Flyout,
            SaveExportSplitBtn.Flyout
        ];
        foreach (var flyout in flyouts)
        {
            if (flyout is not null)
            {
                flyout.Closed += (_, _) =>
                {
                    if (!ChapterRenamePanel.IsVisible && !SceneRenameRow.IsVisible)
                    {
                        RequestPreviewFocus();
                    }
                };
            }
        }

        // Return focus immediately after choosing from any inline ComboBox on the console / compare / crop bars.
        ComboBox[] inlineCombos =
        [
            OutputSelectorComboBox,
            CompareOutputAComboBox,
            CompareOutputBComboBox,
            CompareSlotAHdrComboBox,
            DiffStyleComboBox,
            DiffGainComboBox,
            BlinkIntervalComboBox,
            CropModeComboBox,
            WorstMetricComboBox,
            WorstSampleCountComboBox
        ];
        foreach (var combo in inlineCombos)
        {
            combo.DropDownClosed += (_, _) => RequestPreviewFocus();
        }

        // Return focus after timeline scrubbing so Space / Left / Right keep controlling playback & step size.
        FrameSlider.AddHandler(InputElement.PointerReleasedEvent, (_, _) => RequestPreviewFocus(), RoutingStrategies.Bubble, handledEventsToo: true);
        FrameSlider.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => RequestPreviewFocus(), RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnPreviewInputEnterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || IsAnyFlyoutOpen()) return;
        if (PropsSearchBox.IsKeyboardFocusWithin || SceneLabelBox.IsKeyboardFocusWithin)
        {
            RequestPreviewFocus();
            return;
        }
        if (e.Source is Visual src && (src is NumericUpDown || src.FindAncestorOfType<NumericUpDown>() is not null))
        {
            RequestPreviewFocus();
        }
    }

    private void OnPreviewControlButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (_isClosing || !IsActive || ChapterRenamePanel.IsVisible || SceneRenameRow.IsVisible || IsAnyFlyoutOpen()) return;
        if (e.Source is not Control ctrl) return;
        if (ctrl is DropDownButton or SplitButton || ctrl.FindAncestorOfType<SplitButton>() is not null) return;
        if (ReferenceEquals(ctrl, FocusEditorBtn)
            || ReferenceEquals(ctrl, SettingsBtn)
            || ReferenceEquals(ctrl, ShortcutsBtn)
            || ReferenceEquals(ctrl, ExitPreviewBtn)
            || ReferenceEquals(ctrl, ExportBasketButton)
            || ReferenceEquals(ctrl, SmartSampleButton)
            || ReferenceEquals(ctrl, ChapterRenameBtn)
            || ReferenceEquals(ctrl, ChapterImportBtn)
            || ReferenceEquals(ctrl, ChapterExportBtn)
            || ReferenceEquals(ctrl, PickCompareVideoForWorstBtn))
        {
            return;
        }
        if (ctrl.FindAncestorOfType<NumericUpDown>() is not null) return;
        if (IsEditableTextFocused()) return;
        RequestPreviewFocus();
    }

    private void ApplyFullscreenPresentation(bool fullscreen, bool recordRestoreState)
    {
        _isFullscreen = fullscreen;
        if (_isFullscreen)
        {
            if (recordRestoreState && WindowState is not WindowState.FullScreen and not WindowState.Minimized)
            {
                _restoreWindowState = WindowState;
            }
            RootGrid.Margin = new Thickness(0);
            RootGrid.RowSpacing = 0;
            WindowState = WindowState.FullScreen;
        }
        else
        {
            RootGrid.Margin = new Thickness(0);
            RootGrid.RowSpacing = 0;
            WindowState = _restoreWindowState == WindowState.FullScreen ? WindowState.Maximized : _restoreWindowState;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing) return;
                if (WindowState == WindowState.Normal)
                {
                    PlatformWindowHelper.ClampWindowToWorkingArea(this, chromeHeightAllowance: 40.0, clampPosition: true);
                }
                UpdateResponsiveDeckLayout(force: true);
            }, DispatcherPriority.Loaded);
        }
        UpdateWindowImeState();
    }

    private void ApplyDeckState(int state)
    {
        _deckState = Math.Clamp(state, 0, 2);
        ControlCardBorder.IsVisible = _deckState != 2;
        PrimaryDeckBorder.IsVisible = _deckState == 0;
        TelemetryBorder.IsVisible = _deckState == 0;
        CompactPlayBtn.IsVisible = _deckState == 1;
        CompactExpandBtn.IsVisible = _deckState == 1;
        PureModeRestoreBtn.IsVisible = _deckState == 2;
        CropBarBorder.IsVisible = _deckState == 0 && CropToggleButton.IsChecked == true;
        CompareBarBorder.IsVisible = _deckState == 0 && _compareMode != "single";
        UpdatePureRestoreLabel();
    }

    private void UpdatePureRestoreLabel()
    {
        if (_deckState != 2) return;
        PureModeRestoreBtn.Content = L.T($"#{_currentFrame} · H 展开控制台", $"#{_currentFrame} · H Show Controls");
    }

    private void UpdateResponsiveDeckLayout(bool force = false)
    {
        var w = Bounds.Width > 0 ? Bounds.Width : (double.IsFinite(Width) ? Width : 1360.0);
        if (_forcedDeckMinMode > 0 && w > _forcedDeckTriggerWidth + 32.0)
        {
            _forcedDeckMinMode = 0;
            _forcedDeckTriggerWidth = 0;
        }

        // Telemetry strip adaptation: keep right-side utility buttons always visible at any window width
        ColorMetricsText.IsVisible = w >= 980;
        ColorMetricsText.MaxWidth = w < 1180 ? 180 : 320;

        // Mode 0: Spacious single-row (>= 1560 DIPs)
        // Mode 1: Compact single-row (1340..1559 DIPs)
        // Mode 2: Balanced two-row (< 1340 DIPs — eliminates Blink/tool overlap on 1080p@150% & medium windows)
        // Mode 3: Ultra-narrow two-row (< 960 DIPs or forced by extreme OS text scaling — hides First/Last in Row 0)
        var baseMode = w < 960 ? 3 : (w < 1340 ? 2 : (w < 1560 ? 1 : 0));
        var effectiveKey = Math.Max(baseMode, _forcedDeckMinMode);
        if (!force && effectiveKey == _lastDeckBreakpoint) return;
        _lastDeckBreakpoint = effectiveKey;

        var twoRow = effectiveKey >= 2;
        var compactSingle = effectiveKey == 1;
        var ultraNarrow = effectiveKey >= 3;

        PrimaryDeckBorder.Padding = effectiveKey == 0 ? new Thickness(10, 6) : new Thickness(8, 5);
        PrimaryDeckGrid.RowSpacing = twoRow ? 5 : 0;
        PrimaryDeckGrid.ColumnSpacing = effectiveKey == 0 ? 8 : 6;

        if (twoRow)
        {
            Grid.SetRow(DeckLeftZone, 0);
            Grid.SetColumn(DeckLeftZone, 0);
            Grid.SetColumnSpan(DeckLeftZone, 1);

            Grid.SetRow(DeckCenterZone, 0);
            Grid.SetColumn(DeckCenterZone, 1);
            Grid.SetColumnSpan(DeckCenterZone, 2);
            DeckCenterZone.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;

            Grid.SetRow(DeckRightZone, 1);
            Grid.SetColumn(DeckRightZone, 0);
            Grid.SetColumnSpan(DeckRightZone, 3);
            DeckRightZone.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            DeckRightZone.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            DeckToolsTrack.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetRow(DeckLeftZone, 0);
            Grid.SetColumn(DeckLeftZone, 0);
            Grid.SetColumnSpan(DeckLeftZone, 1);

            Grid.SetRow(DeckCenterZone, 0);
            Grid.SetColumn(DeckCenterZone, 1);
            Grid.SetColumnSpan(DeckCenterZone, 1);
            DeckCenterZone.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;

            Grid.SetRow(DeckRightZone, 0);
            Grid.SetColumn(DeckRightZone, 2);
            Grid.SetColumnSpan(DeckRightZone, 1);
            DeckRightZone.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            DeckRightZone.ColumnDefinitions[1].Width = GridLength.Auto;
            DeckToolsTrack.Margin = new Thickness(0, 0, compactSingle ? 4 : 6, 0);
        }

        var zoneSpacing = compactSingle || ultraNarrow ? 4.0 : 6.0;
        DeckLeftZone.Spacing = zoneSpacing;
        DeckCenterZone.Spacing = zoneSpacing;
        DeckUtilityGroup.Spacing = zoneSpacing;
        DeckStepGroup.Spacing = compactSingle || ultraNarrow ? 2.0 : 3.0;

        FirstFrameBtn.IsVisible = effectiveKey == 0 || (twoRow && !ultraNarrow);
        LastFrameBtn.IsVisible = effectiveKey == 0 || (twoRow && !ultraNarrow);

        OutputSelectorComboBox.Width = effectiveKey == 0 ? 156 : (compactSingle ? 118 : (ultraNarrow ? 104 : 140));
        StepSizeBox.Width = compactSingle || ultraNarrow ? 46 : 50;
        StepUnitToggleBtn.Width = compactSingle || ultraNarrow ? 26 : 28;

        ChaptersDropDownBtn.MinWidth = compactSingle || ultraNarrow ? 58 : 68;
        ChaptersDropDownBtn.MaxWidth = compactSingle ? 88 : (ultraNarrow ? 84 : 112);
        ChaptersDropDownBtn.Padding = compactSingle || ultraNarrow ? new Thickness(6, 0) : new Thickness(8, 0);

        ViewMenuDropDown.MinWidth = compactSingle ? 62 : 68;
        ViewMenuDropDown.Padding = compactSingle ? new Thickness(7, 0) : new Thickness(9, 0);

        ZoomDropDownButton.MinWidth = compactSingle ? 96 : 104;
        ZoomDropDownButton.Padding = compactSingle ? new Thickness(7, 0) : new Thickness(9, 0);

        var toolW = effectiveKey == 0 ? 34.0 : (compactSingle || ultraNarrow ? 30.0 : 32.0);
        LoupeToggleButton.Width = toolW;
        PipetteToggleButton.Width = toolW;
        CropToggleButton.Width = toolW;
        PropsToggleButton.Width = toolW;
        FrameInfoHudToggleButton.Width = toolW;
        ReloadScriptBtn.Width = toolW;
        FullscreenBtn.Width = toolW;
        CollapseDeckBtn.Width = toolW;
        PinSnapshotButton.Width = toolW;

        var segPad = effectiveKey == 0 ? new Thickness(9, 2) : (compactSingle || ultraNarrow ? new Thickness(6, 2) : new Thickness(8, 2));
        var segMinW = effectiveKey == 0 ? 46.0 : (compactSingle || ultraNarrow ? 38.0 : 44.0);
        SegCompareSingle.Padding = segPad; SegCompareSingle.MinWidth = segMinW;
        SegCompareWipe.Padding = segPad; SegCompareWipe.MinWidth = segMinW;
        SegCompareSbs.Padding = segPad; SegCompareSbs.MinWidth = segMinW;
        SegCompareDiff.Padding = segPad; SegCompareDiff.MinWidth = segMinW;
        SegCompareBlink.Padding = segPad; SegCompareBlink.MinWidth = segMinW;

        // Real-measurement safety net: verify unconstrained child widths so OS text scaling or wider system fonts
        // can never cause silent overlap even when Grid * column clamps DeckCenterZone.DesiredSize.
        if (effectiveKey < 3)
        {
            ScheduleDeckOverflowCheck();
        }
    }

    private void ScheduleDeckOverflowCheck()
    {
        if (_deckOverflowCheckPending || _isClosing) return;
        _deckOverflowCheckPending = true;
        Dispatcher.UIThread.Post(VerifySingleRowDeckFits, DispatcherPriority.Loaded);
    }

    private static double MeasureHorizontalStackNaturalWidth(StackPanel panel)
    {
        var total = 0.0;
        var visibleCount = 0;
        foreach (var child in panel.Children)
        {
            if (!child.IsVisible) continue;
            total += child.DesiredSize.Width;
            visibleCount++;
        }
        if (visibleCount > 1)
        {
            total += panel.Spacing * (visibleCount - 1);
        }
        return total;
    }

    private void VerifySingleRowDeckFits()
    {
        _deckOverflowCheckPending = false;
        if (_isClosing || !PrimaryDeckBorder.IsVisible || _lastDeckBreakpoint >= 3) return;
        var avail = PrimaryDeckBorder.Bounds.Width
            - PrimaryDeckBorder.Padding.Left
            - PrimaryDeckBorder.Padding.Right;
        if (avail <= 0) return;

        var leftW = MeasureHorizontalStackNaturalWidth(DeckLeftZone);
        var centerW = MeasureHorizontalStackNaturalWidth(DeckCenterZone);

        double needed;
        if (_lastDeckBreakpoint < 2)
        {
            var rightW = (DeckToolsTrack.IsVisible ? DeckToolsTrack.DesiredSize.Width + DeckToolsTrack.Margin.Left + DeckToolsTrack.Margin.Right : 0.0)
                + MeasureHorizontalStackNaturalWidth(DeckUtilityGroup);
            needed = leftW + centerW + rightW + PrimaryDeckGrid.ColumnSpacing * 2.0;
        }
        else
        {
            // Mode 2 (two-row): check Row 0 (Left + Center) against available width under extreme OS text scale.
            needed = leftW + centerW + PrimaryDeckGrid.ColumnSpacing;
        }

        if (needed + 16.0 > avail && _forcedDeckMinMode < 3)
        {
            var curW = Bounds.Width > 0 ? Bounds.Width : (double.IsFinite(Width) ? Width : 1360.0);
            _forcedDeckTriggerWidth = Math.Max(_forcedDeckTriggerWidth, curW);
            _forcedDeckMinMode = Math.Min(3, Math.Max(_forcedDeckMinMode, _lastDeckBreakpoint) + 1);
            UpdateResponsiveDeckLayout(force: true);
        }
    }

    private void OnHorizontalBarPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.Extent.Width <= sv.Viewport.Width + 1) return;
        var delta = (Math.Abs(e.Delta.X) > 0.01 ? e.Delta.X : e.Delta.Y) * -64.0;
        var nextX = Math.Clamp(sv.Offset.X + delta, 0, Math.Max(0, sv.Extent.Width - sv.Viewport.Width));
        sv.Offset = new Vector(nextX, sv.Offset.Y);
        e.Handled = true;
    }

    private void UpdateInspectorColumnBounds()
    {
        var show = PropsToggleButton.IsChecked == true && InspectorBorder.IsVisible;
        if (!show) return;
        var w = Bounds.Width > 0 ? Bounds.Width : (double.IsFinite(Width) ? Width : 1360.0);
        var maxInsp = Math.Max(260.0, Math.Min(520.0, w * 0.48));
        PreviewContentGrid.ColumnDefinitions[0].MinWidth = Math.Min(320.0, Math.Max(200.0, w - 264.0));
        PreviewContentGrid.ColumnDefinitions[2].MinWidth = Math.Min(280.0, maxInsp);
        PreviewContentGrid.ColumnDefinitions[2].MaxWidth = maxInsp;
        var col2 = PreviewContentGrid.ColumnDefinitions[2];
        if (col2.Width.IsAbsolute && col2.Width.Value > maxInsp)
        {
            col2.Width = new GridLength(maxInsp);
        }
    }

    private void UpdateResponsiveViewportHuds()
    {
        var vw = ViewportCardBorder.Bounds.Width;
        if (vw <= 0) return;

        var hasTopCornerHud = CompareOverlayLayer.IsVisible || SingleFrameInfoHudBorder.IsVisible;
        var narrowCornerAvoid = hasTopCornerHud && vw < 900.0;
        TopBannersPanel.Margin = new Thickness(12, narrowCornerAvoid ? 54 : 10, 12, 0);

        CompareBadgeAText.MaxWidth = Math.Clamp(vw * 0.36, 140.0, 340.0);
        CompareBadgeBText.MaxWidth = Math.Clamp(vw * 0.36, 140.0, 340.0);
        SingleFrameInfoHudText.MaxWidth = Math.Clamp(vw * 0.65, 200.0, 480.0);

        var centerAvail = hasTopCornerHud && !narrowCornerAvoid ? Math.Max(200.0, vw - 520.0) : Math.Max(180.0, vw - 160.0);
        DiagnosticBadgeText.MaxWidth = Math.Clamp(centerAvail, 160.0, 560.0);
        HdrSuggestText.MaxWidth = Math.Clamp(centerAvail - 80.0, 150.0, 400.0);
        PipetteHudText.MaxWidth = Math.Clamp(vw * 0.55, 180.0, 480.0);

        var histW = Math.Clamp(vw - 44.0, 160.0, 264.0);
        HistogramView.Width = histW;
        HistogramStatsText.MaxWidth = histW;

        if (_pinnedLoupePixel.HasValue && LoupeHudBorder.IsVisible)
        {
            PositionFloatingLoupe(_pinnedLoupeAnchorPos);
        }
    }

    private void OnCollapseDeckClicked(object? sender, RoutedEventArgs e) => ApplyDeckState(1);
    private void OnExpandDeckClicked(object? sender, RoutedEventArgs e) => ApplyDeckState(0);
    private void OnRestoreDeckFromPureClicked(object? sender, RoutedEventArgs e) => ApplyDeckState(0);

    private void OnCropMaskStyleClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        var style = tag switch
        {
            "matte_gray" => Controls.CropMaskStyle.SolidGrayMatte,
            "matte_black" => Controls.CropMaskStyle.SolidBlackMatte,
            "hidden" => Controls.CropMaskStyle.Hidden,
            _ => Controls.CropMaskStyle.OuterBrackets
        };
        CropOverlay.SetMaskStyle(style);
        CropMaskBracketsBtn.IsChecked = style == Controls.CropMaskStyle.OuterBrackets;
        CropMaskGrayBtn.IsChecked = style == Controls.CropMaskStyle.SolidGrayMatte;
        CropMaskBlackBtn.IsChecked = style == Controls.CropMaskStyle.SolidBlackMatte;
        CropMaskHiddenBtn.IsChecked = style == Controls.CropMaskStyle.Hidden;
    }

    private void OnCloseCropBarClicked(object? sender, RoutedEventArgs e)
    {
        CropToggleButton.IsChecked = false;
        OnCropToggled(null, new RoutedEventArgs());
    }

    private void OnCloseCompareBarClicked(object? sender, RoutedEventArgs e)
    {
        SetCompareMode("single");
        _blinkTimer.Stop();
        BlinkAutoToggle.IsChecked = false;
        UpdateCompareUiVisibility();
        ScheduleActiveFrameRender();
    }

    private void OnDeltaBMinusClicked(object? sender, RoutedEventArgs e) => NudgeCompareOffsetB(-1);
    private void OnDeltaBPlusClicked(object? sender, RoutedEventArgs e) => NudgeCompareOffsetB(1);

    private void OnWorstScanSectionToggled(object? sender, RoutedEventArgs e)
    {
        var open = !WorstScanBodyPanel.IsVisible;
        WorstScanBodyPanel.IsVisible = open;
        WorstScanChevron.Text = open ? "▾" : "▸";
    }

    private void UpdateInspectorTabTitles()
    {
        TabPropsButton.Content = L.T("帧属性", "Props");
        TabBasketButton.Content = _basket.Items.Count > 0
            ? L.T($"对比篮 ({_basket.Items.Count})", $"Basket ({_basket.Items.Count})")
            : L.T("对比篮", "Basket");
        TabScenesButton.Content = _sceneRanges.Count > 0
            ? L.T($"区间 ({_sceneRanges.Count})", $"Scenes ({_sceneRanges.Count})")
            : L.T("区间", "Scenes");
    }

    private void UpdateChaptersButtonLabel()
    {
        if (_chapters.Count == 0)
        {
            ChaptersDropDownLabel.Text = L.T("章节", "Chapters");
        }
        else
        {
            var active = _chapters.LastOrDefault(c => c.FrameNumber <= _currentFrame);
            ChaptersDropDownLabel.Text = active is not null
                ? active.Name
                : L.T($"章节 ({_chapters.Count})", $"Chapters ({_chapters.Count})");
        }
        if (_lastDeckBreakpoint < 3) ScheduleDeckOverflowCheck();
    }

    private void OnExitPreviewClicked(object? sender, RoutedEventArgs e) => Close();
    private void OnShowShortcutsClicked(object? sender, RoutedEventArgs e) => RunSafe(ShowShortcutsDialogAsync, L.T("打开快捷键窗口失败", "Failed to open shortcuts dialog"));
    private async Task ShowShortcutsDialogAsync()
    {
        var dlg = new ShortcutsWindow();
        await dlg.ShowDialog(this);
    }
    private void OnFocusEditorClicked(object? sender, RoutedEventArgs e) => FocusEditorRequested?.Invoke();
    private void OnReloadRequestedClicked(object? sender, RoutedEventArgs e) => ReloadRequested?.Invoke();
    private void OnSettingsClicked(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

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
                OutputSelectorComboBox.Items.Add(new ComboBoxItem { Content = $"[{o.Index}] {o.Name}", Tag = o.Index });
                if (_activeOutput is not null && o.Index == _activeOutput.Index) selectedIdx = i;
            }
            OutputSelectorComboBox.SelectedIndex = selectedIdx;

            var prevA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
            var prevB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
            CompareOutputAComboBox.Items.Clear();
            CompareOutputBComboBox.Items.Clear();

            if (_hasPinnedSnapshot)
            {
                CompareOutputAComboBox.Items.Add(new ComboBoxItem { Content = $"{L.T("[固定]", "[Pin]")} {_pinnedLabel}", Tag = "pinned" });
            }
            foreach (var o in _outputs)
            {
                CompareOutputAComboBox.Items.Add(new ComboBoxItem { Content = $"[{o.Index}] {o.Name}", Tag = o.Index });
                CompareOutputBComboBox.Items.Add(new ComboBoxItem { Content = $"[{o.Index}] {o.Name}", Tag = o.Index });
            }

            SelectComboByTag(CompareOutputAComboBox, prevA, fallbackIndex: 0);
            SelectComboByTag(CompareOutputBComboBox, prevB, fallbackIndex: _outputs.Count > 1 ? 1 : 0);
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
        var prev = _activeOutput;
        if (prev is not null)
        {
            _outputLastFrames[prev.Index] = _currentFrame;
        }

        if (prev is not null && prev.Index != found.Index)
        {
            if (_outputSyncMode == "independent" && _outputLastFrames.TryGetValue(found.Index, out var remembered))
            {
                _currentFrame = remembered;
            }
            else if (_outputSyncMode == "time")
            {
                var prevFps = prev.FpsNum > 0 && prev.FpsDen > 0 ? (double)prev.FpsNum / prev.FpsDen : 24.0;
                var nextFps = found.FpsNum > 0 && found.FpsDen > 0 ? (double)found.FpsNum / found.FpsDen : prevFps;
                var seconds = _currentFrame / prevFps;
                _currentFrame = (uint)Math.Max(0, Math.Round(seconds * nextFps));
            }
        }

        _activeOutput = found;
        _lastRenderedOutputIndex = null;
        _lastRenderedTransfer = null;
        _lastRenderedSar = 1.0;
        _hdrSuggestDismissed = false;
        HdrSuggestBannerBorder.IsVisible = false;
        ActiveOutputChanged?.Invoke(found.Index);
        AlphaBannerBorder.IsVisible = found.HasAlpha;
        if (!found.HasAlpha)
        {
            SetAlphaMode("none");
        }
        SetCropBoxes(_canonicalCrop);
        ClampToolCoordinates(found.Width, found.Height);

        // Sync selection index without clearing ComboBox.Items (clearing inside SelectionChanged crashes Avalonia).
        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(OutputSelectorComboBox, found.Index, fallbackIndex: 0);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        ConfigureTimelineBounds(found);
        UpdateContextualControls();
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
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

    private uint GetStepSize()
    {
        var fps = _activeOutput is { FpsNum: > 0, FpsDen: > 0 }
            ? (double)_activeOutput.FpsNum / _activeOutput.FpsDen
            : 24.0;
        return (uint)_stepSize.ResolveFrameStep(fps);
    }

    private void OnStepSizeChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents || e.NewValue is null) return;
        _stepSize.SetActiveValue((double)e.NewValue.Value);
    }

    private void OnStepUnitToggled(object? sender, RoutedEventArgs e)
    {
        _stepSize.IsTimeMode = !_stepSize.IsTimeMode;
        _suppressUiEvents = true;
        try
        {
            if (_stepSize.IsTimeMode)
            {
                StepSizeBox.Minimum = (decimal)PreviewStepSize.MinSeconds;
                StepSizeBox.Maximum = (decimal)PreviewStepSize.MaxSeconds;
                StepSizeBox.Increment = 0.5m;
                StepSizeBox.FormatString = "0.##";
                StepSizeBox.Value = (decimal)_stepSize.Seconds;
            }
            else
            {
                StepSizeBox.Minimum = PreviewStepSize.MinFrames;
                StepSizeBox.Maximum = PreviewStepSize.MaxFrames;
                StepSizeBox.Increment = 1m;
                StepSizeBox.FormatString = "0";
                StepSizeBox.Value = _stepSize.Frames;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
        UpdateStepUnitButtonText();
    }

    private void UpdateStepUnitButtonText()
    {
        StepUnitToggleBtn.Content = _stepSize.IsTimeMode ? L.T("秒", "s") : L.T("帧", "f");
        ToolTip.SetTip(StepUnitToggleBtn, _stepSize.IsTimeMode
            ? L.T("当前步进单位：秒（点击切换为帧）", "Step unit: Seconds (click to switch to Frames)")
            : L.T("当前步进单位：帧（点击切换为秒）", "Step unit: Frames (click to switch to Seconds)"));
    }

    private void OnTimelineTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(TimelineTrackGrid).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual v && (v is Thumb || v.FindAncestorOfType<Thumb>() is not null)) return;
        var pt = e.GetPosition(ChapterTrack);
        if (ChapterTrack.TryHitTestChapter(pt.X, tolerancePx: 8.0, out var chapterFrame))
        {
            SeekToFrame(chapterFrame);
            e.Handled = true;
        }
    }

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
        if (ChapterComboBox.SelectedItem is ComboBoxItem { Tag: uint frame }) SeekToFrame(frame);
    }

    private void OnPrevChapterClicked(object? sender, RoutedEventArgs e) => JumpToPreviousChapter();
    private void OnNextChapterClicked(object? sender, RoutedEventArgs e) => JumpToNextChapter();
    private void OnPrevKeyframeClicked(object? sender, RoutedEventArgs e) => RunSafe(() => JumpToMarkerAsync(-1, "keyframe"), L.T("关键帧跳转失败", "Keyframe jump failed"));
    private void OnNextKeyframeClicked(object? sender, RoutedEventArgs e) => RunSafe(() => JumpToMarkerAsync(1, "keyframe"), L.T("关键帧跳转失败", "Keyframe jump failed"));
    private void OnPrevSceneClicked(object? sender, RoutedEventArgs e) => RunSafe(() => JumpToMarkerAsync(-1, "scene"), L.T("场景切点跳转失败", "Scene cut jump failed"));
    private void OnNextSceneClicked(object? sender, RoutedEventArgs e) => RunSafe(() => JumpToMarkerAsync(1, "scene"), L.T("场景切点跳转失败", "Scene cut jump failed"));

    private async Task JumpToMarkerAsync(int direction, string mode)
    {
        if (_activeOutput is null || !_worker.IsRunning || _activeOutput.NumFrames <= 1) return;
        StopPlayback();
        var cts = BeginOperation();
        try
        {
            var isScene = mode == "scene";
            StatusText.Text = isScene
                ? L.T("正在搜索场景切点...", "Searching for scene cut...")
                : L.T("正在搜索 I 帧 (Intra)...", "Searching for I-frame...");
            var res = await _worker.FindNextMarkerAsync(_activeOutput.Index, _currentFrame, direction, mode, maxScan: 600, cts.Token);
            if (_isClosing) return;

            if (res.FrameNumber is { } target)
            {
                SeekToFrame(target);
                StatusText.Text = L.T(
                    $"已跳转至 #{target} ({res.Label ?? mode}，扫描 {res.ScannedFrames} 帧，{res.ElapsedMs:F1} ms)",
                    $"Jumped to #{target} ({res.Label ?? mode}, scanned {res.ScannedFrames} in {res.ElapsedMs:F1} ms)");
            }
            else
            {
                var dirZh = direction > 0 ? "向后" : "向前";
                var dirEn = direction > 0 ? "forward" : "backward";
                StatusText.Text = isScene
                    ? L.T($"{dirZh}扫描 {res.ScannedFrames} 帧未发现场景切点。", $"No scene cut found within {res.ScannedFrames} frames ({dirEn}).")
                    : L.T($"{dirZh}扫描 {res.ScannedFrames} 帧未发现 I 帧（源滤镜可能未写入 _PictType）。", $"No I-frame found within {res.ScannedFrames} frames {dirEn} (_PictType may be absent).");
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = L.T("已取消跳转扫描。", "Marker search cancelled.");
        }
        catch (Exception ex)
        {
            ReportError(L.T("标记跳转失败", "Marker jump failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
        }
    }

    public void UpdateSessionKey(string newSessionKey)
    {
        if (string.IsNullOrWhiteSpace(newSessionKey)) return;
        _sessionScriptPath = newSessionKey;
        PersistCurrentSession();
    }

    private string? ResolveRealScriptFilePath() =>
        !string.IsNullOrWhiteSpace(_sessionScriptPath)
        && !_sessionScriptPath.StartsWith("tab:", StringComparison.OrdinalIgnoreCase)
        && !_sessionScriptPath.StartsWith("media:", StringComparison.OrdinalIgnoreCase)
            ? _sessionScriptPath
            : null;

    private void SchedulePersistCurrentSession()
    {
        if (string.IsNullOrWhiteSpace(_sessionScriptPath)) return;
        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Start();
    }

    private void PersistCurrentSession()
    {
        _sessionSaveTimer.Stop();
        if (string.IsNullOrWhiteSpace(_sessionScriptPath)) return;
        try
        {
            var crop = CurrentCropRect();
            var state = new ScriptSessionState(
                ScriptPath: _sessionScriptPath,
                LastFrame: _currentFrame,
                ActiveOutputIndex: _activeOutput?.Index ?? 0,
                Crop: crop.IsEmpty ? null : crop,
                Bookmarks: _basket.Items.Select(static i => new PersistedBasketItem(i.FrameNumber, i.Timecode, i.Tag)).ToArray(),
                Scenes: _sceneRanges.Select(static r => new PersistedSceneRange(r.StartFrame, r.EndFrame, r.Name)).ToArray(),
                Chapters: _chapters.Select(static c => new PersistedChapter(c.FrameNumber, c.Name)).ToArray());
            ScriptSessionStore.Save(state);
        }
        catch { }
    }

    private void RestoreSessionForScript(string scriptPath)
    {
        var saved = ScriptSessionStore.Load(scriptPath);
        _basket.Clear();
        _sceneRanges.Clear();
        _editingSceneRange = null;
        SceneRenameRow.IsVisible = false;
        _pendingSceneIn = null;
        PendingSceneInText.IsVisible = false;
        SceneLabelBox.Text = string.Empty;
        _chapters.Clear();
        SetCropBoxes(new CropRect(0, 0, 0, 0));

        if (saved is not null)
        {
            if (saved.Bookmarks is not null)
            {
                foreach (var b in saved.Bookmarks) _basket.Add(b.FrameNumber, b.Timecode, b.Tag);
            }
            if (saved.Scenes is not null)
            {
                foreach (var r in saved.Scenes) _sceneRanges.Add(new SceneRange(r.StartFrame, r.EndFrame, r.Name));
            }
            if (saved.Chapters is not null)
            {
                foreach (var c in saved.Chapters) _chapters.Add(new ChapterEntry(c.FrameNumber, c.Name));
            }
            if (saved.Crop is { IsEmpty: false } crop)
            {
                SetCropBoxes(crop);
            }
        }

        RebuildBasketList();
        RebuildSceneRangesList();
        UpdateChapterUi();
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private void JumpToPreviousChapter()
    {
        if (ChapterHelper.FindPrevious(_chapters, _currentFrame) is { } ch) SeekToFrame(ch.FrameNumber);
    }

    private void JumpToNextChapter()
    {
        if (ChapterHelper.FindNext(_chapters, _currentFrame) is { } ch) SeekToFrame(ch.FrameNumber);
    }

    private void OnAddChapterClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        ChapterHelper.Upsert(_chapters, _currentFrame);
        UpdateChapterUi();
        PersistCurrentSession();
        StatusText.Text = L.T($"已在 #{_currentFrame} 添加章节（共 {_chapters.Count} 个）。", $"Added chapter at frame #{_currentFrame} ({_chapters.Count} total).");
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
            PersistCurrentSession();
            StatusText.Text = L.T($"已删除章节（剩余 {_chapters.Count} 个）。", $"Removed chapter ({_chapters.Count} remaining).");
        }
    }

    private void OnStartRenameChapterClicked(object? sender, RoutedEventArgs e)
    {
        var target = _chapters.FirstOrDefault(c => c.FrameNumber == _currentFrame);
        if (target is null && ChapterComboBox.SelectedItem is ComboBoxItem { Tag: uint selFrame })
        {
            target = _chapters.FirstOrDefault(c => c.FrameNumber == selFrame);
        }
        if (target is null)
        {
            StatusText.Text = L.T("没有选中可重命名的章节。", "No chapter selected to rename.");
            return;
        }
        _renamingChapterFrame = target.FrameNumber;
        ChapterRenameBox.Text = target.Name;
        ChapterRenamePanel.IsVisible = true;
        ChapterRenameBox.Focus();
        ChapterRenameBox.SelectAll();
    }

    private void OnChapterRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; CommitChapterRename(); }
        else if (e.Key == Key.Escape) { e.Handled = true; CancelChapterRename(); }
    }

    private void OnConfirmRenameChapterClicked(object? sender, RoutedEventArgs e) => CommitChapterRename();
    private void OnCancelRenameChapterClicked(object? sender, RoutedEventArgs e) => CancelChapterRename();

    private void CommitChapterRename()
    {
        if (_renamingChapterFrame is { } frame && !string.IsNullOrWhiteSpace(ChapterRenameBox.Text))
        {
            var newName = ChapterRenameBox.Text.Trim();
            ChapterHelper.Upsert(_chapters, frame, newName);
            UpdateChapterUi();
            PersistCurrentSession();
            StatusText.Text = L.T($"已将 #{frame} 章节重命名为 '{newName}'。", $"Renamed chapter at #{frame} to '{newName}'.");
        }
        CancelChapterRename();
    }

    private void CancelChapterRename()
    {
        _renamingChapterFrame = null;
        ChapterRenamePanel.IsVisible = false;
        RequestPreviewFocus();
    }

    public async Task<bool> TryImportOgmChaptersFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        var text = await File.ReadAllTextAsync(path);
        var fpsNum = _activeOutput?.FpsNum ?? 24000;
        var fpsDen = _activeOutput?.FpsDen ?? 1001;
        var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : uint.MaxValue;
        var parsed = ChapterHelper.ParseOgmChapters(text, fpsNum, fpsDen, maxFrame);
        if (parsed.Count == 0) return false;
        _chapters.Clear();
        _chapters.AddRange(parsed);
        UpdateChapterUi();
        PersistCurrentSession();
        StatusText.Text = L.T($"已从 {Path.GetFileName(path)} 导入 {_chapters.Count} 个章节。", $"Imported {_chapters.Count} chapter(s) from {Path.GetFileName(path)}.");
        return true;
    }

    private void OnImportChaptersClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("导入 OGM 章节或 MKV/MP4 内嵌章节", "Import OGM or Embedded MKV/MP4 Chapters"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("章节或视频文件", "Chapter / Media File")) { Patterns = ["*.txt", "*.mkv", "*.mp4", "*.m4v", "*.mov", "*.m2ts", "*.ts", "*.webm"] },
                new FilePickerFileType(L.T("OGM 章节文件", "OGM Chapter File")) { Patterns = ["*.txt"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var fpsNum = _activeOutput?.FpsNum ?? 24000;
        var fpsDen = _activeOutput?.FpsDen ?? 1001;
        var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : uint.MaxValue;
        IReadOnlyList<ChapterEntry> parsed;
        if (ChapterHelper.IsChapterMediaContainer(path))
        {
            parsed = await ChapterHelper.TryExtractEmbeddedChaptersAsync(path, fpsNum, fpsDen, maxFrame);
            if (parsed.Count == 0)
            {
                StatusText.Text = L.T(
                    $"{Path.GetFileName(path)} 中未检测到内嵌章节（或未安装 ffprobe）。",
                    $"No embedded chapters found in {Path.GetFileName(path)} (or ffprobe unavailable).");
                return;
            }
        }
        else
        {
            var text = await File.ReadAllTextAsync(path);
            parsed = ChapterHelper.ParseOgmChapters(text, fpsNum, fpsDen, maxFrame);
        }
        _chapters.Clear();
        _chapters.AddRange(parsed);
        UpdateChapterUi();
        PersistCurrentSession();
        StatusText.Text = L.T($"已从 {Path.GetFileName(path)} 导入 {_chapters.Count} 个章节。", $"Imported {_chapters.Count} chapter(s) from {Path.GetFileName(path)}.");
    }, L.T("导入章节失败", "Import chapters failed"));

    private void OnExportChaptersClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_chapters.Count == 0)
        {
            StatusText.Text = L.T("没有可导出的章节。", "No chapters to export.");
            return;
        }
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("导出 OGM 章节", "Export OGM Chapters"),
            SuggestedFileName = "chapters.txt",
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType(L.T("OGM 章节文件", "OGM Chapter File")) { Patterns = ["*.txt"] }]
        });
        var path = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var fpsNum = _activeOutput?.FpsNum ?? 24000;
        var fpsDen = _activeOutput?.FpsDen ?? 1001;
        var ogm = ChapterHelper.ExportOgmChapters(_chapters, fpsNum, fpsDen);
        await File.WriteAllTextAsync(path, ogm);
        StatusText.Text = L.T($"已导出 {_chapters.Count} 个章节到 {path}。", $"Exported {_chapters.Count} chapter(s) to {path}.");
    }, L.T("导出章节失败", "Export chapters failed"));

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
                ChapterComboBox.Items.Add(new ComboBoxItem { Content = $"{ch.Name} · #{ch.FrameNumber} ({tc})", Tag = ch.FrameNumber });
                if (ch.FrameNumber <= _currentFrame) activeIdx = i;
            }
            ChapterComboBox.SelectedIndex = activeIdx;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        ChapterTrack.UpdateState(_chapters, _sceneRanges, maxFrame, _currentFrame);
        UpdateChapterButtonsEnabled();
        UpdateChaptersButtonLabel();
    }

    private void UpdateChapterButtonsEnabled()
    {
        var hasChapters = _chapters.Count > 0;
        ChapterComboBox.IsEnabled = hasChapters;
        ChapterPrevBtn.IsEnabled = hasChapters;
        ChapterNextBtn.IsEnabled = hasChapters;
        ChapterExportBtn.IsEnabled = hasChapters;
        ChapterRenameBtn.IsEnabled = hasChapters;
        ChapterDeleteBtn.IsEnabled = hasChapters;
    }

    private void UpdateChapterTrackOnly()
    {
        var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : 0u;
        ChapterTrack.UpdateState(_chapters, _sceneRanges, maxFrame, _currentFrame);
        UpdateChaptersButtonLabel();
        if (_chapters.Count == 0) return;

        var activeIdx = -1;
        for (var i = 0; i < _chapters.Count; i++)
        {
            if (_chapters[i].FrameNumber <= _currentFrame) activeIdx = i;
        }
        if (ChapterComboBox.SelectedIndex != activeIdx)
        {
            _suppressUiEvents = true;
            try { ChapterComboBox.SelectedIndex = activeIdx; }
            finally { _suppressUiEvents = false; }
        }
    }

    private void OnPlayPauseClicked(object? sender, RoutedEventArgs e) => TogglePlayback();

    private void OnPlaybackSpeedClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag }) return;
        if (!double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out var speed)) return;
        _playbackSpeed = Math.Clamp(speed, 0.25, 4.0);
        PlaybackSpeedDropDown.Content = $"{_playbackSpeed:0.##}×";
        if (_isPlaying)
        {
            _playbackAnchorFrame = _currentFrame;
            _playbackClock.Restart();
            UpdatePlaybackTimerInterval();
        }
    }

    private void OnTogglePlaybackDropFramesClicked(object? sender, RoutedEventArgs e)
    {
        _playbackDropFrames = !_playbackDropFrames;
        UpdatePlaybackDropFramesMenuText();
        if (_isPlaying)
        {
            _playbackAnchorFrame = _currentFrame;
            _playbackClock.Restart();
            UpdatePlaybackTimerInterval();
        }
    }

    private void UpdatePlaybackDropFramesMenuText()
    {
        PlaybackDropFramesMenuItem.Header = _playbackDropFrames
            ? L.T("✓ 丢帧保实时倍速", "✓ Drop frames (Real-time)")
            : L.T("逐帧播放（不丢帧）", "Play every frame (No drop)");
    }

    private void UpdatePlaybackTimerInterval()
    {
        var fps = _activeOutput is { FpsNum: > 0, FpsDen: > 0 }
            ? (double)_activeOutput.FpsNum / _activeOutput.FpsDen
            : 24.0;
        var targetFps = Math.Clamp(fps * _playbackSpeed, 1.0, 120.0);
        _playbackTimer.Interval = _playbackDropFrames
            ? TimeSpan.FromMilliseconds(16)
            : TimeSpan.FromSeconds(1.0 / targetFps);
    }

    private void TogglePlayback()
    {
        if (_isPlaying)
        {
            StopPlayback();
            return;
        }
        if (_activeOutput is null || _activeOutput.NumFrames <= 1) return;

        _playbackAnchorFrame = _currentFrame;
        _playbackClock.Restart();
        UpdatePlaybackTimerInterval();
        _isPlaying = true;
        PlayPauseIcon.Symbol = Symbol.Pause;
        CompactPlayIcon.Symbol = Symbol.Pause;
        _playbackTimer.Start();
    }

    private void StopPlayback()
    {
        _isPlaying = false;
        Volatile.Write(ref _playbackFramePending, 0);
        _playbackTimer.Stop();
        _playbackClock.Stop();
        PlayPauseIcon.Symbol = Symbol.Play;
        CompactPlayIcon.Symbol = Symbol.Play;
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (_activeOutput is null || _activeOutput.NumFrames <= 1)
        {
            StopPlayback();
            return;
        }

        if (_playbackDropFrames)
        {
            var fps = _activeOutput.FpsNum > 0 && _activeOutput.FpsDen > 0
                ? (double)_activeOutput.FpsNum / _activeOutput.FpsDen
                : 24.0;
            var elapsedFrames = (long)Math.Floor(_playbackClock.Elapsed.TotalSeconds * fps * _playbackSpeed);
            var target = (uint)((_playbackAnchorFrame + elapsedFrames) % _activeOutput.NumFrames);
            if (target != _currentFrame)
            {
                SeekToFrameCore(target, fromPlayback: true);
            }
            return;
        }

        if (Interlocked.CompareExchange(ref _playbackFramePending, 1, 0) != 0)
        {
            return;
        }

        var next = _currentFrame + 1;
        if (next >= _activeOutput.NumFrames) next = 0;
        SeekToFrameCore(next, fromPlayback: true);
    }

    private void OnZoomFlyoutOpening(object? sender, EventArgs e)
    {
        var pct = Math.Clamp((int)Math.Round(PreviewHost.EffectiveZoomFactor * 100.0), 12, 3200);
        CustomZoomBox.Value = pct;
    }

    private void OnZoomPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string tag }) return;
        if (tag == "fit")
        {
            PreviewHost.SetZoom(fit: true, factor: 1.0);
        }
        else if (double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out var factor))
        {
            PreviewHost.SetZoom(fit: false, factor: factor);
        }
        ZoomDropDownButton.Flyout?.Hide();
    }

    private void OnApplyCustomZoomClicked(object? sender, RoutedEventArgs e) => ApplyCustomZoomFromBox();

    private void OnCustomZoomKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ApplyCustomZoomFromBox();
        }
    }

    private void ApplyCustomZoomFromBox()
    {
        double pct;
        var rawText = CustomZoomBox.Text?.Trim().TrimEnd('%').Trim();
        if (!string.IsNullOrEmpty(rawText)
            && double.TryParse(rawText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            pct = Math.Clamp(parsed, 12.0, 3200.0);
        }
        else if (CustomZoomBox.Value is { } val)
        {
            pct = Math.Clamp((double)val, 12.0, 3200.0);
        }
        else
        {
            return;
        }
        CustomZoomBox.Value = (decimal)Math.Round(pct);
        PreviewHost.SetZoom(fit: false, factor: pct / 100.0);
        ZoomDropDownButton.Flyout?.Hide();
    }

    private void OnViewportZoomChanged(bool fit, double factor) => UpdateZoomButtonText();

    private void UpdateZoomButtonText()
    {
        var pct = (int)Math.Round(PreviewHost.EffectiveZoomFactor * 100.0);
        if (pct <= 0) pct = 100;
        ZoomDropDownLabel.Text = PreviewHost.FitToViewport
            ? $"{L.T("适应", "Fit")} {pct}%"
            : $"{pct}%";
        if (_lastDeckBreakpoint < 2) ScheduleDeckOverflowCheck();
    }

    private void OnSarToggled(object? sender, RoutedEventArgs e)
    {
        var sar = _activeOutput is not null && _lastRenderedOutputIndex == _activeOutput.Index
            ? _lastRenderedSar
            : _activeOutput is not null
                ? VideoMetrics.ComputeSarRatio(_activeOutput.InitialColor.SarNum, _activeOutput.InitialColor.SarDen)
                : 1.0;
        PreviewHost.SetSar(SarToggleButton.IsChecked == true, sar);
    }

    private void SyncToolPointerInterception()
    {
        PreviewHost.InterceptLeftClickForTool = PipetteToggleButton.IsChecked == true || LoupeToggleButton.IsChecked == true;
        PreviewHost.InterceptWheelForLoupe = _zKeyHeld || (LoupeToggleButton.IsChecked == true && _zHoldTempLoupe);
    }

    private void OnPipetteToggled(object? sender, RoutedEventArgs e)
    {
        var active = PipetteToggleButton.IsChecked == true;
        if (!active)
        {
            _lockedPipettePixel = null;
            PipetteHudBorder.IsVisible = false;
            PipetteInspectorBorder.IsVisible = false;
            PipetteUnlockBtn.IsVisible = false;
            UpdatePipetteReticleVisual(PreviewHost.CurrentDisplayRect);
        }
        else
        {
            PipetteInspectorBorder.IsVisible = true;
        }
        SyncToolPointerInterception();
    }

    private void OnLoupeToggled(object? sender, RoutedEventArgs e)
    {
        var active = LoupeToggleButton.IsChecked == true;
        if (!active)
        {
            _pinnedLoupePixel = null;
            LoupeHudBorder.IsVisible = false;
        }
        else
        {
            RefreshActiveLoupe();
        }
        SyncToolPointerInterception();
    }

    private void OnUnlockPipetteClicked(object? sender, RoutedEventArgs e) => UnlockPipette();

    private void UnlockPipette()
    {
        _lockedPipettePixel = null;
        PipetteUnlockBtn.IsVisible = false;
        UpdatePipetteReticleVisual(PreviewHost.CurrentDisplayRect);
        if (_lastHoveredPixel is { } h && PipetteToggleButton.IsChecked == true)
        {
            SchedulePipetteAt(h.X, h.Y, isLocked: false);
        }
        else
        {
            PipetteHudBorder.IsVisible = false;
        }
        StatusText.Text = L.T("已解锁吸管坐标。", "Pipette unlocked.");
    }

    private void UnpinLoupe()
    {
        _pinnedLoupePixel = null;
        if (_lastHoveredPixel is { } h && LoupeToggleButton.IsChecked == true)
        {
            ScheduleLoupeAt(h.X, h.Y, isPinned: false);
            PositionFloatingLoupe(_lastViewportPointerPos);
        }
        else
        {
            LoupeHudBorder.IsVisible = false;
        }
        StatusText.Text = L.T("已取消固定放大镜。", "Loupe unpinned.");
    }

    private void OnCopyPipetteDetailClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (Clipboard is not null && !string.IsNullOrWhiteSpace(PipetteDetailBox.Text))
        {
            await Clipboard.SetTextAsync(PipetteDetailBox.Text);
            StatusText.Text = L.T("已复制吸管采样数据。", "Copied pipette readout.");
        }
    }, L.T("复制吸管数据失败", "Failed to copy pipette readout"));

    private void OnCropToggled(object? sender, RoutedEventArgs e)
    {
        var active = CropToggleButton.IsChecked == true;
        CropBarBorder.IsVisible = active && _deckState == 0;
        CropOverlay.IsVisible = active;
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private CropRect CurrentCropRect() => _canonicalCrop;

    private CropRect ReadCropFromBoxes()
    {
        if (!_cropIsAbsolute)
        {
            return new CropRect(
                (uint)Math.Max(0, (long)(CropLeftBox.Value ?? 0)),
                (uint)Math.Max(0, (long)(CropRightBox.Value ?? 0)),
                (uint)Math.Max(0, (long)(CropTopBox.Value ?? 0)),
                (uint)Math.Max(0, (long)(CropBottomBox.Value ?? 0)));
        }

        var (clipW, clipH) = EffectiveActiveDimensions();
        if (clipW == 0 || clipH == 0) return _canonicalCrop;
        var x = (uint)Math.Clamp((long)(CropLeftBox.Value ?? 0), 0, (long)clipW - 1);
        var y = (uint)Math.Clamp((long)(CropRightBox.Value ?? 0), 0, (long)clipH - 1);
        var w = (uint)Math.Clamp((long)(CropTopBox.Value ?? clipW), 1, (long)(clipW - x));
        var h = (uint)Math.Clamp((long)(CropBottomBox.Value ?? clipH), 1, (long)(clipH - y));
        var right = clipW - x - w;
        var bottom = clipH - y - h;
        return new CropRect(x, right, y, bottom);
    }

    private void OnCropValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _canonicalCrop = ReadCropFromBoxes();
        if (_cropIsAbsolute)
        {
            var (clipW, clipH) = EffectiveActiveDimensions();
            var expectedW = clipW > _canonicalCrop.Left + _canonicalCrop.Right ? clipW - _canonicalCrop.Left - _canonicalCrop.Right : 0u;
            var expectedH = clipH > _canonicalCrop.Top + _canonicalCrop.Bottom ? clipH - _canonicalCrop.Top - _canonicalCrop.Bottom : 0u;
            if ((uint)Math.Max(0, (long)(CropLeftBox.Value ?? 0)) != _canonicalCrop.Left
                || (uint)Math.Max(0, (long)(CropRightBox.Value ?? 0)) != _canonicalCrop.Top
                || (uint)Math.Max(0, (long)(CropTopBox.Value ?? 0)) != expectedW
                || (uint)Math.Max(0, (long)(CropBottomBox.Value ?? 0)) != expectedH)
            {
                SetCropBoxes(_canonicalCrop);
            }
        }
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
        PersistCurrentSession();
    }

    private void OnCropModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _cropIsAbsolute = CropModeComboBox.SelectedIndex == 1;
        UpdateCropModeLabels();
        SetCropBoxes(_canonicalCrop);
        UpdateCropInsertButtonLabel();
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
    }

    private void UpdateCropModeLabels()
    {
        if (_cropIsAbsolute)
        {
            CropLbl0.Text = "X";
            CropLbl1.Text = "Y";
            CropLbl2.Text = "W";
            CropLbl3.Text = "H";
        }
        else
        {
            CropLbl0.Text = "L";
            CropLbl1.Text = "R";
            CropLbl2.Text = "T";
            CropLbl3.Text = "B";
        }
    }

    private void UpdateCropInsertButtonLabel()
    {
        var isAbs = CropModeComboBox.SelectedIndex == 1;
        CropInsertBtn.Content = isAbs
            ? L.T("应用 std.CropAbs", "Apply std.CropAbs")
            : L.T("应用 std.Crop", "Apply std.Crop");
    }

    public void ClearCommittedCropOverlay()
    {
        SetCropBoxes(new CropRect(0, 0, 0, 0));
        if (CropOverlay.IsVisible)
        {
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
        }
        PersistCurrentSession();
    }

    private (uint Width, uint Height) EffectiveActiveDimensions()
    {
        if (_activeOutput is null) return (0, 0);
        var w = _activeOutput.Width > 0 ? _activeOutput.Width : _lastRenderedWidth;
        var h = _activeOutput.Height > 0 ? _activeOutput.Height : _lastRenderedHeight;
        return (w, h);
    }

    private void UpdateCropOverlayVisual(Rect displayRect)
    {
        if (_activeOutput is null) return;
        var (w, h) = EffectiveActiveDimensions();
        var crop = CurrentCropRect();
        var check = CropHelper.Validate(crop, w, h, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        var warn = check.FormatWarning(L.IsZh);
        CropStatusText.Text = check.IsValid
            ? (warn is null
                ? $"{check.ResultWidth}×{check.ResultHeight} (mod{check.ModX}/mod{check.ModY} OK)"
                : $"{check.ResultWidth}×{check.ResultHeight} · ⚠ {warn}")
            : $"⚠ {warn}";
        CropOverlay.UpdateState(displayRect, w, h, crop, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
    }

    private void OnCropAutoDetectClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        CropAutoDetectButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            StatusText.Text = L.T("正在检测黑边...", "Detecting black borders...");
            var detected = await _worker.AutoCropAsync(_activeOutput.Index, sampleCount: 12, cts.Token);
            if (_isClosing) return;
            SetCropBoxes(detected.Crop);
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
            PersistCurrentSession();
            StatusText.Text = L.T(
                $"黑边检测完成 ({detected.SampledFrames} 帧, {detected.ElapsedMs:F1} ms): L={detected.Crop.Left} R={detected.Crop.Right} T={detected.Crop.Top} B={detected.Crop.Bottom}",
                $"Auto-crop ({detected.SampledFrames} frames in {detected.ElapsedMs:F1} ms): L={detected.Crop.Left} R={detected.Crop.Right} T={detected.Crop.Top} B={detected.Crop.Bottom}");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = L.T("已取消黑边检测。", "Auto-crop cancelled.");
        }
        catch (Exception ex)
        {
            ReportError(L.T("黑边检测失败", "Auto-crop failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
            CropAutoDetectButton.IsEnabled = true;
        }
    }, L.T("黑边检测失败", "Auto-crop failed"));

    public Task RunDirtyEdgeScanAsync(uint sampleCount = 12, uint maxEdgeLines = 4)
    {
        if (_deckState != 0) ApplyDeckState(0);
        if (CropToggleButton.IsChecked != true)
        {
            CropToggleButton.IsChecked = true;
            OnCropToggled(null, new RoutedEventArgs());
        }
        return RunDirtyEdgeScanCoreAsync(sampleCount, maxEdgeLines);
    }

    public void ApplyBluraySeamMarkers(string mplsName, BlurayPlaylistReport report)
    {
        if (report.Seams.Count == 0)
        {
            StatusText.Text = L.T(
                $"{mplsName}（{report.PlayItemCount} 个分段）：未检测到 M2TS 接缝。",
                $"{mplsName} ({report.PlayItemCount} PlayItems): no M2TS seams detected.");
            return;
        }
        foreach (var seam in report.Seams)
        {
            ChapterHelper.Upsert(_chapters, seam.FrameNumber, L.T($"接缝 #{seam.PlayItemIndex} ({seam.ClipName})", $"Seam #{seam.PlayItemIndex} ({seam.ClipName})"));
        }
        UpdateChapterUi();
        PersistCurrentSession();
        SeekToFrame(report.Seams[0].FrameNumber);
        StatusText.Text = L.T(
            $"已导入 {mplsName} 的 {report.Seams.Count} 处 M2TS 接缝为章节，已跳转至首处接缝 #{report.Seams[0].FrameNumber}。",
            $"Imported {report.Seams.Count} M2TS seam(s) from {mplsName} as chapters; jumped to #{report.Seams[0].FrameNumber}.");
    }

    private void OnScanDirtyEdgesClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => RunDirtyEdgeScanCoreAsync(sampleCount: 12, maxEdgeLines: 4), L.T("脏边扫描失败", "Dirty-edge scan failed"));

    private async Task RunDirtyEdgeScanCoreAsync(uint sampleCount, uint maxEdgeLines)
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        CropScanEdgesButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            StatusText.Text = sampleCount >= 24
                ? L.T($"正在深度扫描黑边与 Y/U/V 脏边（{sampleCount} 帧采样）...", $"Deep-scanning black bars & Y/U/V dirty edges ({sampleCount} samples)...")
                : L.T("正在扫描黑边与 Y/U/V 脏边...", "Scanning black bars and Y/U/V dirty border lines...");
            var res = await _worker.ScanDirtyEdgesAsync(_activeOutput.Index, sampleCount: sampleCount, maxEdgeLines: maxEdgeLines, cts.Token);
            if (_isClosing) return;
            _lastDirtyEdgeReport = res.Report;
            if (!res.Report.Crop.IsEmpty)
            {
                SetCropBoxes(res.Report.Crop);
                UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
                PersistCurrentSession();
            }
            CropApplyRepairButton.IsVisible = RepairScriptBuilder.HasRepairableFindings(res.Report);
            StatusText.Text = L.T(
                $"脏边扫描 ({res.Report.SampledFrames} 帧, {res.ElapsedMs:F1} ms): {res.Report.Summary}",
                $"Edge scan ({res.Report.SampledFrames} frames in {res.ElapsedMs:F1} ms): {res.Report.Summary}");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = L.T("已取消脏边扫描。", "Dirty-edge scan cancelled.");
        }
        catch (Exception ex)
        {
            ReportError(L.T("脏边扫描失败", "Dirty-edge scan failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
            CropScanEdgesButton.IsEnabled = true;
        }
    }

    private void OnApplyDirtyEdgeRepairClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null || _lastDirtyEdgeReport is null) return;
        SmartRepairRequested?.Invoke(_activeOutput.Index, _lastDirtyEdgeReport);
        CropApplyRepairButton.IsVisible = false;
        StatusText.Text = L.T($"已将脏边修复 ({_lastDirtyEdgeReport.Summary}) 写入脚本。", $"Applied repair ({_lastDirtyEdgeReport.Summary}) to script.");
    }

    private void OnOpenRepairWizardClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null) return;
        var activeIdx = _activeOutput.Index;
        var loadedPlugins = _loadedPluginsProvider?.Invoke();
        var dlg = new RepairWizardWindow(
            _lastDirtyEdgeReport,
            _activeOutput.SubsamplingW,
            _activeOutput.SubsamplingH,
            deepScanCallback: _worker.IsRunning ? async scanCt =>
            {
                var cts = BeginOperation();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, scanCt);
                try
                {
                    var res = await _worker.ScanDirtyEdgesAsync(activeIdx, sampleCount: 36, maxEdgeLines: 6, linked.Token);
                    if (_isClosing || scanCt.IsCancellationRequested) return null;
                    _lastDirtyEdgeReport = res.Report;
                    if (!res.Report.Crop.IsEmpty)
                    {
                        SetCropBoxes(res.Report.Crop);
                        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
                        PersistCurrentSession();
                    }
                    return res.Report;
                }
                finally
                {
                    EndOperation(cts);
                }
            } : null,
            loadedPlugins: loadedPlugins);
        await dlg.ShowDialog(this);
        if (dlg.Result is { } wizardOpts)
        {
            SmartRepairWizardRequested?.Invoke(activeIdx, wizardOpts);
            CropApplyRepairButton.IsVisible = false;
            StatusText.Text = L.T("已通过修复向导写入脚本并刷新预览。", "Applied Repair Wizard filters to script.");
        }
    }, L.T("打开修复向导失败", "Failed to open Repair Wizard"));

    private void OnCropAlignClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        var (w, h) = EffectiveActiveDimensions();
        var aligned = CropHelper.AlignToSubsampling(
            CurrentCropRect(), w, h, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        SetCropBoxes(aligned);
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
        PersistCurrentSession();
    }

    private void OnCropResetClicked(object? sender, RoutedEventArgs e)
    {
        SetCropBoxes(new CropRect(0, 0, 0, 0));
        UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
        PersistCurrentSession();
    }

    private void SetCropBoxes(CropRect crop)
    {
        _canonicalCrop = crop;
        _suppressUiEvents = true;
        try
        {
            if (_cropIsAbsolute)
            {
                var (clipW, clipH) = EffectiveActiveDimensions();
                var w = clipW > crop.Left + crop.Right ? clipW - crop.Left - crop.Right : 0u;
                var h = clipH > crop.Top + crop.Bottom ? clipH - crop.Top - crop.Bottom : 0u;
                CropLeftBox.Value = crop.Left;
                CropRightBox.Value = crop.Top;
                CropTopBox.Value = w;
                CropBottomBox.Value = h;
            }
            else
            {
                CropLeftBox.Value = crop.Left;
                CropRightBox.Value = crop.Right;
                CropTopBox.Value = crop.Top;
                CropBottomBox.Value = crop.Bottom;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnCopyCropSnippetClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null || Clipboard is null) return;
        var (w, h) = EffectiveActiveDimensions();
        var crop = CurrentCropRect();
        var check = CropHelper.Validate(crop, w, h, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        if (!check.IsValid || crop.IsEmpty)
        {
            StatusText.Text = crop.IsEmpty ? L.T("四边裁切量均为 0。", "Crop is 0 on all sides.") : (check.Warning ?? L.T("裁切参数无效。", "Invalid crop."));
            return;
        }
        var snippet = _cropIsAbsolute
            ? $"clip = core.std.CropAbs(clip, width={check.ResultWidth}, height={check.ResultHeight}, left={crop.Left}, top={crop.Top})"
            : CropHelper.BuildStdCropSnippet("clip", crop);
        await Clipboard.SetTextAsync(snippet);
        StatusText.Text = L.T($"已复制裁切代码：{snippet}", $"Copied crop code: {snippet}");
    }, L.T("复制裁切代码失败", "Failed to copy crop code"));

    private void OnInsertCropClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        var (w, h) = EffectiveActiveDimensions();
        var crop = CurrentCropRect();
        var check = CropHelper.Validate(crop, w, h, _activeOutput.SubsamplingW, _activeOutput.SubsamplingH);
        if (!check.IsValid || crop.IsEmpty)
        {
            StatusText.Text = crop.IsEmpty ? L.T("四边裁切量均为 0。", "Crop is 0 on all sides.") : (check.Warning ?? L.T("裁切参数无效。", "Invalid crop."));
            return;
        }
        var isAbsolute = CropModeComboBox.SelectedIndex == 1;
        if (SmartCropRequested is not null)
        {
            SmartCropRequested.Invoke(_activeOutput.Index, crop, isAbsolute, w, h);
        }
        else
        {
            SnippetInsertRequested?.Invoke(CropHelper.BuildStdCropSnippet("clip", crop));
        }
        StatusText.Text = isAbsolute
            ? L.T("已将 std.CropAbs 写入脚本。", "Applied std.CropAbs to script.")
            : L.T("已将 std.Crop 写入脚本。", "Applied std.Crop to script.");
    }

    private void OnInspectorTabClicked(object? sender, RoutedEventArgs e)
    {
        var isProps = ReferenceEquals(sender, TabPropsButton);
        var isBasket = ReferenceEquals(sender, TabBasketButton);
        var isScenes = ReferenceEquals(sender, TabScenesButton);
        TabPropsButton.IsChecked = isProps;
        TabBasketButton.IsChecked = isBasket;
        TabScenesButton.IsChecked = isScenes;
        InspectorPropsPanel.IsVisible = isProps;
        InspectorBasketPanel.IsVisible = isBasket;
        InspectorScenesPanel.IsVisible = isScenes;
        if (isProps && PropsToggleButton.IsChecked == true) ScheduleActiveFrameRender();
    }

    private void OnBasketAddClicked(object? sender, RoutedEventArgs e) => BookmarkCurrentFrame();

    private void ToggleBookmarkCurrentFrame()
    {
        if (_activeOutput is null) return;
        if (_basket.Remove(_currentFrame))
        {
            RebuildBasketList();
            PersistCurrentSession();
            BasketStatusText.Text = L.T($"已取消收藏帧 #{_currentFrame}（剩余 {_basket.Items.Count} 帧）。", $"Removed bookmark #{_currentFrame} ({_basket.Items.Count} total).");
            StatusText.Text = BasketStatusText.Text;
            return;
        }
        BookmarkCurrentFrame();
    }

    private void BookmarkCurrentFrame()
    {
        if (_activeOutput is null) return;
        var tc = VideoMetrics.FormatTimecode(_currentFrame, _activeOutput.FpsNum, _activeOutput.FpsDen);
        if (_basket.Add(_currentFrame, tc))
        {
            RebuildBasketList();
            PersistCurrentSession();
            BasketStatusText.Text = L.T($"已收藏帧 #{_currentFrame}（共 {_basket.Items.Count} 帧）。", $"Bookmarked frame #{_currentFrame} ({_basket.Items.Count} total).");
            StatusText.Text = BasketStatusText.Text;
        }
    }

    private void OnBasketClearClicked(object? sender, RoutedEventArgs e)
    {
        _basket.Clear();
        _basketTimeSync = false;
        _basketPrimaryOutputIndex = null;
        RebuildBasketList();
        PersistCurrentSession();
        SlowPicsResultPanel.IsVisible = false;
        _lastSlowPicsUrl = null;
        BasketStatusText.Text = L.T("已清空对比篮。", "Basket cleared.");
    }

    private void OnSmartSampleClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null || !_worker.IsRunning || _activeOutput.NumFrames == 0)
        {
            BasketStatusText.Text = L.T("请先运行脚本加载视频片段以运行智能抽帧。", "Run a script first to use Smart Frame Sampling.");
            return;
        }

        var dlg = new SmartSampleWindow(_activeOutput.NumFrames, _basket.Items.Count);
        await dlg.ShowDialog(this);
        if (dlg.Result is not { } opts) return;

        SmartSampleButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            BasketStatusText.Text = L.T("正在智能抽帧...", "Sampling frames...");
            var offsetB = _compareMode != "single" && CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
            var outBIdx = _compareMode != "single" && (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : -1;
            var targets = _outputs.Select(o => new SampleTarget(o.Index, o.Index == outBIdx ? offsetB : 0)).ToArray();
            var excludeFrames = opts.ExcludeExistingBasket
                ? _basket.Items.Select(static i => i.FrameNumber).ToArray()
                : [];

            var res = await _worker.SampleComparisonFramesAsync(
                _activeOutput.Index,
                targets,
                opts.StartFrame,
                opts.EndFrame,
                opts.NormalCount,
                opts.DarkCount,
                opts.LightCount,
                opts.PictureTypes,
                opts.RequireSamePictType,
                opts.SkipCombed,
                opts.Seed,
                opts.MinSpacing,
                excludeFrames,
                opts.TimeSync,
                cts.Token,
                opts.PictTypeScope,
                opts.MotionCount,
                opts.MaxIFramePct);
            if (_isClosing) return;

            _basketTimeSync = opts.TimeSync;
            _basketPrimaryOutputIndex = _activeOutput.Index;
            _basketPrimaryFps = _activeOutput.FpsNum > 0 && _activeOutput.FpsDen > 0
                ? (double)_activeOutput.FpsNum / _activeOutput.FpsDen
                : 24.0;

            var added = 0;
            foreach (var f in res.Frames)
            {
                var tc = VideoMetrics.FormatTimecode(f.FrameNumber, _activeOutput.FpsNum, _activeOutput.FpsDen);
                var tag = string.IsNullOrWhiteSpace(f.PictType) ? f.Category : $"{f.Category}/{f.PictType}";
                if (_basket.Add(f.FrameNumber, tc, tag)) added++;
            }
            RebuildBasketList();
            PersistCurrentSession();
            BasketStatusText.Text = L.T(
                $"已抽取 {added} 帧 (探测 {res.ProbedCount} 帧, {res.ElapsedMs:F1} ms)。",
                $"Sampled {added} frame(s) (probed {res.ProbedCount} in {res.ElapsedMs:F1} ms).");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (OperationCanceledException)
        {
            BasketStatusText.Text = L.T("已取消智能抽帧。", "Smart sampling cancelled.");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (Exception ex)
        {
            ReportError(L.T("智能抽帧失败", "Smart frame sampling failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
            SmartSampleButton.IsEnabled = true;
        }
    }, L.T("智能抽帧失败", "Smart frame sampling failed"));

    private void OnOpenComparisonExportClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null || !_worker.IsRunning || _basket.Items.Count == 0)
        {
            BasketStatusText.Text = L.T("请先收藏或抽取至少一帧到对比篮。", "Add or sample at least one frame into the Basket first.");
            return;
        }

        var sourceName = _outputs.Count > 0 ? _outputs[0].Name : null;
        var encodeName = _outputs.Count > 1 ? _outputs[1].Name : null;
        var dlg = new ComparisonExportWindow(
            _namingOptions,
            _documentTitle,
            sourceName,
            encodeName,
            _outputs,
            initialTimeSync: _basketTimeSync,
            initialPngBitDepth: _exportPngBitDepth,
            initialChromaKernel: _exportChromaKernel,
            initialErrorDiffusionDither: _exportErrorDiffusionDither);
        await dlg.ShowDialog(this);
        if (dlg.Result is not { } req) return;

        _basketTimeSync = req.TimeSync;
        _namingOptions = req.Naming;
        NamingOptionsChanged?.Invoke(_namingOptions);
        if (_exportPngBitDepth != req.PngBitDepth
            || _exportChromaKernel != req.ExportChromaKernel
            || _exportErrorDiffusionDither != req.ErrorDiffusionDither)
        {
            _exportPngBitDepth = req.PngBitDepth;
            _exportChromaKernel = req.ExportChromaKernel;
            _exportErrorDiffusionDither = req.ErrorDiffusionDither;
            ExportOptionsChanged?.Invoke(_exportPngBitDepth, _exportChromaKernel, _exportErrorDiffusionDither);
        }

        switch (req.Action)
        {
            case ComparisonExportAction.ExportPngPack:
                await ExportBasketPngPackAsync(req.Naming, req.SelectedOutputIndices, req.ApplyCurrentView, req.BurnFrameInfo, req.PngBitDepth, req.ExportChromaKernel, req.ErrorDiffusionDither);
                break;
            case ComparisonExportAction.ExportOfflineHtml:
                await ExportBasketOfflineHtmlAsync(req.Naming, req.HtmlMode, req.CollectionName, req.SelectedOutputIndices, req.ApplyCurrentView, req.BurnFrameInfo, req.PngBitDepth, req.ExportChromaKernel, req.ErrorDiffusionDither);
                break;
            case ComparisonExportAction.UploadSlowPics:
                await UploadBasketToSlowPicsAsync(req);
                break;
        }
    }, L.T("对比导出失败", "Comparison export failed"));

    private void OnCopySlowPicsUrlClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (Clipboard is not null && !string.IsNullOrWhiteSpace(_lastSlowPicsUrl))
        {
            await Clipboard.SetTextAsync(_lastSlowPicsUrl);
            BasketStatusText.Text = L.T($"已复制链接：{_lastSlowPicsUrl}", $"Copied {_lastSlowPicsUrl}");
        }
    }, L.T("复制链接失败", "Failed to copy URL"));

    private void OnOpenSlowPicsUrlClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSlowPicsUrl)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_lastSlowPicsUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ReportError(L.T("打开链接失败", "Open URL failed"), ex.Message);
        }
    }

    private void OnClearWorstFramesClicked(object? sender, RoutedEventArgs e)
    {
        WorstFramesListPanel.Children.Clear();
        WorstFramesScroll.IsVisible = false;
        WorstScanSummaryBadge.Text = string.Empty;
    }

    private void OnWorstMetricSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateContextualControls();
    }

    private void OnPickCompareVideoForWorstClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("选择外部视频与当前脚本对比扫描", "Select External Video for Comparison Scan"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("视频文件", "Video Files")) { Patterns = [.. MediaFormatCatalog.VideoPickerPatterns, "*.vpy"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            FilesDropRequested?.Invoke([path]);
        }
    }, L.T("选择对比视频失败", "Failed to pick comparison video"));

    private void OnScanWorstFramesClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var metric = (WorstMetricComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "psnr";
        var isCambi = string.Equals(metric, "cambi", StringComparison.OrdinalIgnoreCase);

        if (!_worker.IsRunning || _activeOutput is null)
        {
            return;
        }
        if (!isCambi && _outputs.Count < 2)
        {
            BasketStatusText.Text = L.T(
                "PSNR / SSIM 需要 2 路输出；请点击下方「选外部视频对比扫描」，或切换到 CAMBI 单路色带扫描。",
                "PSNR / SSIM requires 2 outputs — pick a comparison video below or switch to CAMBI banding scan.");
            return;
        }

        int outAIdx;
        int outBIdx;
        if (isCambi && _outputs.Count < 2)
        {
            outAIdx = _activeOutput.Index;
            outBIdx = _activeOutput.Index;
        }
        else
        {
            outAIdx = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is int ia ? ia : _outputs[0].Index;
            outBIdx = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : _outputs[Math.Min(1, _outputs.Count - 1)].Index;
            if (!isCambi && outAIdx == outBIdx && _outputs.Count >= 2)
            {
                outAIdx = _outputs[0].Index;
                outBIdx = _outputs[1].Index;
            }
        }
        var offsetB = _compareMode != "single" && CompareOffsetBBox.Value is { } ob ? (int)ob : 0;

        var sampleCount = uint.TryParse((WorstSampleCountComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out var sc) ? sc : 60u;
        var skipIntro = (float)(WorstSkipIntroBox.Value ?? 0m);
        var skipOutro = (float)(WorstSkipOutroBox.Value ?? 0m);

        ScanWorstButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            BasketStatusText.Text = isCambi
                ? L.T($"正在按 CAMBI 扫描输出 [{outBIdx}] 色带（{sampleCount} 帧）...", $"Scanning output [{outBIdx}] banding by CAMBI ({sampleCount}f)...")
                : L.T($"正在按 {metric.ToUpperInvariant()} 扫描 [{outAIdx}] vs [{outBIdx}]（{sampleCount} 帧）...", $"Scanning [{outAIdx}] vs [{outBIdx}] by {metric.ToUpperInvariant()} ({sampleCount}f)...");
            var res = await _worker.ScanWorstFramesAsync(outAIdx, outBIdx, offsetB, sampleCount: sampleCount, topK: 10, skipIntro, skipOutro, metric, cts.Token);
            if (_isClosing) return;

            WorstFramesListPanel.Children.Clear();
            foreach (var entry in res.Worst)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
                var jumpBtn = new Button
                {
                    Content = isCambi
                        ? $"#{entry.FrameB} · CAMBI {entry.PsnrDb:F2}"
                        : metric == "ssim"
                            ? $"#{entry.FrameA} · SSIM {entry.Ssim:F4} · {entry.PsnrDb:F1}dB"
                            : $"#{entry.FrameA} · {entry.PsnrDb:F2}dB · SSIM {entry.Ssim:F3}",
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    Padding = new Thickness(6, 2),
                    FontFamily = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default,
                    FontSize = 11
                };
                var frameNum = isCambi ? entry.FrameB : entry.FrameA;
                jumpBtn.Click += (_, _) => SeekToFrame(frameNum);
                var addBtn = new Button { Content = "+", Padding = new Thickness(6, 2) };
                ToolTip.SetTip(addBtn, L.T("加入对比篮", "Add frame to Basket"));
                addBtn.Click += (_, _) =>
                {
                    var fpsNum = _activeOutput?.FpsNum ?? 24000;
                    var fpsDen = _activeOutput?.FpsDen ?? 1001;
                    if (_basket.Add(frameNum, VideoMetrics.FormatTimecode(frameNum, fpsNum, fpsDen)))
                    {
                        RebuildBasketList();
                        PersistCurrentSession();
                    }
                };
                Grid.SetColumn(addBtn, 1);
                row.Children.Add(jumpBtn);
                row.Children.Add(addBtn);
                WorstFramesListPanel.Children.Add(row);
            }
            WorstFramesScroll.IsVisible = res.Worst.Count > 0;
            if (res.Worst.Count > 0)
            {
                WorstScanBodyPanel.IsVisible = true;
                WorstScanChevron.Text = "▾";
                WorstScanSummaryBadge.Text = $"{res.Worst.Count}";
            }
            BasketStatusText.Text = isCambi
                ? L.T($"扫描 {res.SampledFrames} 帧 ({res.ElapsedMs:F1} ms) · 平均 CAMBI {res.AvgPsnrDb:F2}", $"Scanned {res.SampledFrames}f in {res.ElapsedMs:F1} ms · Avg CAMBI {res.AvgPsnrDb:F2}")
                : L.T($"扫描 {res.SampledFrames} 帧 ({res.ElapsedMs:F1} ms) · PSNR {res.AvgPsnrDb:F2} dB · SSIM {res.AvgSsim:F4}", $"Scanned {res.SampledFrames}f in {res.ElapsedMs:F1} ms · PSNR {res.AvgPsnrDb:F2} dB · SSIM {res.AvgSsim:F4}");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (OperationCanceledException)
        {
            BasketStatusText.Text = L.T("已取消最差帧扫描。", "Worst-frame scan cancelled.");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (Exception ex)
        {
            ReportError(L.T("最差帧扫描失败", "Worst-frame scan failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
            UpdateContextualControls();
        }
    }, L.T("最差帧扫描失败", "Worst-frame scan failed"));

    private void RebuildBasketList()
    {
        BasketListPanel.Children.Clear();
        var mono = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;
        var dismissGeo = this.FindResource("IconDismiss") as StreamGeometry;

        if (_basket.Items.Count == 0)
        {
            var emptyHint = new TextBlock
            {
                Text = L.T("按 B 收藏当前帧，或点击「智能抽帧」自动采样", "Press B to bookmark frame, or use Smart Sample"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            emptyHint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SubtleTextBrush"));
            var emptyCard = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 16),
                Margin = new Thickness(0, 4, 0, 0),
                Child = new StackPanel
                {
                    Spacing = 4,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = L.T("对比篮为空", "Basket is empty"),
                            FontSize = 12,
                            FontWeight = FontWeight.Medium,
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
                        },
                        emptyHint
                    }
                }
            };
            emptyCard.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceSubtleBrush"));
            emptyCard.Bind(Border.BorderBrushProperty, this.GetResourceObservable("BorderSubtleBrush"));
            BasketListPanel.Children.Add(emptyCard);
            UpdateInspectorTabTitles();
            return;
        }

        foreach (var item in _basket.Items)
        {
            var card = new Border();
            card.Classes.Add("inspectorItem");

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
            var frameNumText = new TextBlock
            {
                Text = $"#{item.FrameNumber}",
                FontFamily = mono,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold
            };
            frameNumText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("AppAccentBrush"));
            var framePill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = frameNumText
            };
            framePill.Bind(Border.BackgroundProperty, this.GetResourceObservable("AppAccentSoftBrush"));

            var timeLabel = string.IsNullOrWhiteSpace(item.Tag)
                ? (string.IsNullOrWhiteSpace(item.Timecode) ? item.Label : item.Timecode)
                : $"{item.Timecode}  ·  {item.Tag}";
            var timeText = new TextBlock
            {
                Text = timeLabel,
                FontFamily = mono,
                FontSize = 11,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            timeText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SubtleTextBrush"));

            var contentStack = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            contentStack.Children.Add(framePill);
            contentStack.Children.Add(timeText);

            var jumpBtn = new Button
            {
                Content = contentStack,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Thickness(2, 1),
                MinHeight = 24,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0)
            };
            jumpBtn.Click += (_, _) => SeekToFrame(item.FrameNumber);

            var delBtn = new Button
            {
                Content = dismissGeo is not null
                    ? (object)new PathIcon { Data = dismissGeo, Width = 9, Height = 9 }
                    : "×",
                Width = 22,
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(0)
            };
            delBtn.Classes.Add("iconBtn");
            delBtn.Classes.Add("rowHoverAction");
            delBtn.Click += (_, _) =>
            {
                _basket.Remove(item.FrameNumber);
                RebuildBasketList();
                PersistCurrentSession();
            };

            Grid.SetColumn(delBtn, 1);
            row.Children.Add(jumpBtn);
            row.Children.Add(delBtn);
            card.Child = row;
            BasketListPanel.Children.Add(card);
        }
        UpdateInspectorTabTitles();
    }

    private void OnSavePngClicked(object? sender, RoutedEventArgs e) => RunSafe(() => ExportCurrentFramePngAsync(allowSilent: true), L.T("导出 PNG 失败", "PNG export failed"));
    private void OnSaveCompositePngClicked(object? sender, RoutedEventArgs e) => RunSafe(ExportCompositeViewPngAsync, L.T("导出合成视图 PNG 失败", "Composite PNG export failed"));
    private void OnSaveAllOutputsPngClicked(object? sender, RoutedEventArgs e) => RunSafe(ExportAllOutputsCurrentFramePngAsync, L.T("导出全部输出 PNG 失败", "Export all outputs PNG failed"));
    private void OnCopyFrameImageClicked(object? sender, RoutedEventArgs e) => RunSafe(CopyCurrentFrameImageToClipboardAsync, L.T("复制帧图像失败", "Copy frame failed"));

    private void OnInsertFrameNumberClicked(object? sender, RoutedEventArgs e)
    {
        InsertFrameNumberRequested?.Invoke(_currentFrame);
        StatusText.Text = L.T($"已插入帧号 #{_currentFrame} 到编辑器。", $"Inserted frame #{_currentFrame} into editor.");
    }

    private async Task CopyCurrentFrameImageToClipboardAsync()
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var tmpPath = Path.Combine(Path.GetTempPath(), $"vsscope_clip_{Guid.NewGuid():N}.png");
        try
        {
            CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
            var res = await _worker.ExportPngAsync(_activeOutput.Index, _currentFrame, tmpPath, crop, bitDepth: "bit8", chromaKernel: _exportChromaKernel, errorDiffusionDither: _exportErrorDiffusionDither);
            var bytes = await File.ReadAllBytesAsync(tmpPath);
            if (await ClipboardImageHelper.TryCopyPngBytesAsync(bytes))
            {
                StatusText.Text = L.T(
                    $"已复制帧 #{_currentFrame} ({res.Width}×{res.Height} PNG) 到剪贴板（{res.ElapsedMs:F1} ms）。",
                    $"Copied frame #{_currentFrame} ({res.Width}×{res.Height} PNG) to clipboard in {res.ElapsedMs:F1} ms.");
            }
            else if (Clipboard is not null)
            {
                await Clipboard.SetTextAsync(_currentFrame.ToString());
                StatusText.Text = L.T(
                    $"系统图像剪贴板工具不可用 — 已复制帧号 #{_currentFrame}。",
                    $"Image clipboard helper unavailable — copied frame number ({_currentFrame}) instead.");
            }
        }
        catch (Exception ex)
        {
            ReportError(L.T("复制当前帧失败", "Copy frame failed"), ex.Message);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private async Task ExportCurrentFramePngAsync(bool allowSilent = true)
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var tc = VideoMetrics.FormatTimecode(_currentFrame, _activeOutput.FpsNum, _activeOutput.FpsDen);
        string? path;
        if (allowSilent && _silentSnapshot)
        {
            path = SnapshotPathHelper.ResolveSilentSavePath(
                _snapshotTemplate,
                ResolveRealScriptFilePath(),
                _documentTitle,
                _activeOutput.Name,
                _activeOutput.Index,
                _currentFrame,
                tc);
        }
        else
        {
            var suggested = Path.GetFileName(SnapshotPathHelper.BuildSuggestedFileName(
                _snapshotTemplate,
                ResolveRealScriptFilePath(),
                _documentTitle,
                _activeOutput.Name,
                _activeOutput.Index,
                _currentFrame,
                tc));
            var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("保存无损帧快照 (PNG)", "Save Frame Snapshot (PNG)"),
                SuggestedFileName = suggested,
                DefaultExtension = "png",
                FileTypeChoices = [new FilePickerFileType(L.T("PNG 图像", "PNG Image")) { Patterns = ["*.png"] }]
            });
            path = picked?.TryGetLocalPath();
        }
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
            var res = await _worker.ExportPngAsync(_activeOutput.Index, _currentFrame, path, crop, bitDepth: _exportPngBitDepth, chromaKernel: _exportChromaKernel, errorDiffusionDither: _exportErrorDiffusionDither);
            var depthTag = res.BitDepth == 16 ? " · 16b" : string.Empty;
            var warnTag = string.IsNullOrWhiteSpace(res.ColorWarning) ? string.Empty : $" ⚠ {res.ColorWarning}";
            StatusText.Text = allowSilent && _silentSnapshot
                ? L.T($"已快速保存 PNG ({res.Width}×{res.Height}{depthTag}，{res.ElapsedMs:F1} ms) → {res.Path}{warnTag}", $"Saved PNG ({res.Width}×{res.Height}{depthTag}, {res.ElapsedMs:F1} ms) → {res.Path}{warnTag}")
                : L.T($"已保存无损 PNG ({res.Width}×{res.Height}{depthTag}，{res.ElapsedMs:F1} ms) → {res.Path}{warnTag}", $"Saved lossless PNG ({res.Width}×{res.Height}{depthTag}) in {res.ElapsedMs:F1} ms → {res.Path}{warnTag}");
        }
        catch (Exception ex)
        {
            ReportError(L.T("导出 PNG 失败", "PNG export failed"), ex.Message);
        }
    }

    private async Task ExportCompositeViewPngAsync()
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var modeTag = _compareMode == "single" ? "view" : _compareMode;
        var suggested = $"{SanitizeFileName(_activeOutput.Name)}_{modeTag}_f{_currentFrame:000000}.png";
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("保存当前视图 PNG (含色调映射/滤镜/对比)", "Save Current View PNG (with Tone Mapping / Filters / Compare)"),
            SuggestedFileName = suggested,
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType(L.T("PNG 图像", "PNG Image")) { Patterns = ["*.png"] }]
        });
        var path = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var res = await _worker.ExportCompositePngAsync(path);
            StatusText.Text = L.T(
                $"已保存当前视图 PNG ({res.Width}×{res.Height}，{res.ElapsedMs:F1} ms) → {res.Path}",
                $"Saved current view PNG ({res.Width}×{res.Height}) in {res.ElapsedMs:F1} ms → {res.Path}");
        }
        catch (Exception ex)
        {
            ReportError(L.T("保存当前视图 PNG 失败", "Current view PNG export failed"), ex.Message);
        }
    }

    private async Task ExportAllOutputsCurrentFramePngAsync()
    {
        if (_outputs.Count == 0 || !_worker.IsRunning) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T($"选择导出目录（当前帧 #{_currentFrame} 全部 {_outputs.Count} 路输出）", $"Select Folder for All {_outputs.Count} Outputs at Frame #{_currentFrame}"),
            AllowMultiple = false
        });
        var dir = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(dir)) return;

        var cts = BeginOperation();
        try
        {
            CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
            var offsetB = _compareMode != "single" && CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
            var outBIdx = _compareMode != "single" && (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : -1;
            var exported = 0;
            foreach (var o in _outputs)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (o.NumFrames == 0) continue;
                var delta = o.Index == outBIdx ? offsetB : 0;
                var baseFrame = MapExportFrameForOutput(_currentFrame, o, _activeOutput);
                var frameNum = (uint)Math.Clamp(baseFrame + delta, 0, o.NumFrames - 1);
                var validCrop = crop is not null && crop.Left + crop.Right < o.Width && crop.Top + crop.Bottom < o.Height ? crop : null;
                var fileName = $"{o.Index:00}_{SanitizeFileName(o.Name)}_f{frameNum:000000}.png";
                await _worker.ExportPngAsync(o.Index, frameNum, Path.Combine(dir, fileName), validCrop, ct: cts.Token, bitDepth: _exportPngBitDepth, chromaKernel: _exportChromaKernel, errorDiffusionDither: _exportErrorDiffusionDither);
                exported++;
            }
            StatusText.Text = L.T(
                $"已导出当前帧 #{_currentFrame} 全部 {exported} 路输出 PNG -> {dir}",
                $"Exported {exported} output PNG(s) for frame #{_currentFrame} -> {dir}");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = L.T("已取消导出全部输出 PNG。", "Cancelled exporting all outputs.");
        }
        catch (Exception ex)
        {
            ReportError(L.T("导出全部输出 PNG 失败", "Export all outputs failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
        }
    }

    private void OnExportBasketClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => ExportBasketPngPackAsync(_namingOptions, null, false, false), L.T("批量导出 PNG 失败", "Basket export failed"));

    private async Task ExportBasketPngPackAsync(
        ComparisonNamingOptions naming,
        IReadOnlyList<int>? selectedOutputIndices,
        bool applyCurrentView,
        bool burnFrameInfo,
        string pngBitDepth = "auto",
        string chromaKernel = "bicubic",
        bool errorDiffusionDither = true)
    {
        if (_activeOutput is null || !_worker.IsRunning || _basket.Items.Count == 0)
        {
            BasketStatusText.Text = L.T("请先收藏至少一帧到对比篮。", "Add at least one frame to the basket first.");
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("选择对比篮 PNG 导出目录", "Select Folder for Basket PNG Export"),
            AllowMultiple = false
        });
        var dir = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(dir)) return;

        var cts = BeginOperation();
        try
        {
            var exported = await RenderBasketPngsToDirectoryAsync(dir, naming, selectedOutputIndices: selectedOutputIndices, applyCurrentView: applyCurrentView, burnFrameInfo: burnFrameInfo, pngBitDepth: pngBitDepth, chromaKernel: chromaKernel, errorDiffusionDither: errorDiffusionDither, ct: cts.Token);
            var warnNote = string.IsNullOrWhiteSpace(exported.ColorWarning) ? string.Empty : $" ⚠ {exported.ColorWarning}";
            BasketStatusText.Text = L.T($"已导出 {exported.TotalCount} 张 PNG 到 {dir}{warnNote}", $"Exported {exported.TotalCount} PNG(s) to {dir}{warnNote}");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (OperationCanceledException)
        {
            BasketStatusText.Text = L.T("已取消批量导出。", "Basket export cancelled.");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (Exception ex)
        {
            ReportError(L.T("批量导出失败", "Basket export failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
        }
    }

    private async Task ExportBasketOfflineHtmlAsync(
        ComparisonNamingOptions naming,
        HtmlPackageMode mode,
        string title,
        IReadOnlyList<int>? selectedOutputIndices,
        bool applyCurrentView,
        bool burnFrameInfo,
        string pngBitDepth = "auto",
        string chromaKernel = "bicubic",
        bool errorDiffusionDither = true)
    {
        if (_activeOutput is null || !_worker.IsRunning || _basket.Items.Count == 0) return;

        var embed = OfflineHtmlExporter.ShouldEmbed(_basket.Items.Count, mode);
        var defaultTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(_documentTitle) : title;

        if (embed)
        {
            var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("保存独立离线对比 HTML", "Save Self-Contained Offline Comparison HTML"),
                SuggestedFileName = $"{SanitizeFileName(defaultTitle)}_comparison.html",
                DefaultExtension = "html",
                FileTypeChoices = [new FilePickerFileType(L.T("HTML 文档", "HTML Document")) { Patterns = ["*.html"] }]
            });
            var htmlPath = picked?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(htmlPath)) return;

            var tmpDir = Path.Combine(Path.GetTempPath(), $"vsscope_html_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            var cts = BeginOperation();
            try
            {
                BasketStatusText.Text = L.T("正在渲染 PNG 并生成内嵌离线 HTML...", "Rendering PNGs & embedding offline HTML...");
                var rendered = await RenderBasketPngsToDirectoryAsync(tmpDir, naming, selectedOutputIndices: selectedOutputIndices, applyCurrentView: applyCurrentView, burnFrameInfo: burnFrameInfo, pngBitDepth: pngBitDepth, chromaKernel: chromaKernel, errorDiffusionDither: errorDiffusionDither, ct: cts.Token);
                await OfflineHtmlExporter.WriteAsync(htmlPath, defaultTitle, rendered.HtmlGroups, embedImages: true, isChinese: L.IsZh, cts.Token);
                var htmlWarn = string.IsNullOrWhiteSpace(rendered.ColorWarning) ? string.Empty : $" ⚠ {rendered.ColorWarning}";
                BasketStatusText.Text = L.T($"已导出内嵌 HTML ({rendered.TotalCount} 张图) → {htmlPath}{htmlWarn}", $"Exported embedded HTML ({rendered.TotalCount} images) → {htmlPath}{htmlWarn}");
                StatusText.Text = BasketStatusText.Text;
            }
            catch (OperationCanceledException)
            {
                BasketStatusText.Text = L.T("已取消离线 HTML 导出。", "Offline HTML export cancelled.");
                StatusText.Text = BasketStatusText.Text;
            }
            catch (Exception ex)
            {
                ReportError(L.T("离线 HTML 导出失败", "Offline HTML export failed"), ex.Message);
            }
            finally
            {
                EndOperation(cts);
                _ = Task.Run(() => { try { Directory.Delete(tmpDir, recursive: true); } catch { } });
            }
        }
        else
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = L.T("选择外链离线 HTML 包导出目录", "Select Folder for Linked Offline HTML Package"),
                AllowMultiple = false
            });
            var dir = folders.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(dir)) return;

            var cts = BeginOperation();
            try
            {
                BasketStatusText.Text = L.T("正在渲染外链 images/ 与 index.html...", "Rendering linked images/ & index.html...");
                var imgDir = Path.Combine(dir, "images");
                Directory.CreateDirectory(imgDir);
                var rendered = await RenderBasketPngsToDirectoryAsync(imgDir, naming, relativePrefix: "images/", selectedOutputIndices: selectedOutputIndices, applyCurrentView: applyCurrentView, burnFrameInfo: burnFrameInfo, pngBitDepth: pngBitDepth, chromaKernel: chromaKernel, errorDiffusionDither: errorDiffusionDither, ct: cts.Token);
                var htmlPath = Path.Combine(dir, "index.html");
                await OfflineHtmlExporter.WriteAsync(htmlPath, defaultTitle, rendered.HtmlGroups, embedImages: false, isChinese: L.IsZh, cts.Token);
                var htmlWarn = string.IsNullOrWhiteSpace(rendered.ColorWarning) ? string.Empty : $" ⚠ {rendered.ColorWarning}";
                BasketStatusText.Text = L.T($"已导出外链 HTML ({rendered.TotalCount} 张图) → {htmlPath}{htmlWarn}", $"Exported linked HTML ({rendered.TotalCount} images) → {htmlPath}{htmlWarn}");
                StatusText.Text = BasketStatusText.Text;
            }
            catch (OperationCanceledException)
            {
                BasketStatusText.Text = L.T("已取消离线 HTML 导出。", "Offline HTML export cancelled.");
                StatusText.Text = BasketStatusText.Text;
            }
            catch (Exception ex)
            {
                ReportError(L.T("离线 HTML 导出失败", "Offline HTML export failed"), ex.Message);
            }
            finally
            {
                EndOperation(cts);
            }
        }
    }

    private async Task UploadBasketToSlowPicsAsync(ComparisonExportRequest req)
    {
        if (_activeOutput is null || !_worker.IsRunning || _basket.Items.Count == 0) return;

        var tmpDir = Path.Combine(Path.GetTempPath(), $"vsscope_slowpics_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        ExportBasketButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            BasketStatusText.Text = L.T("正在渲染 PNG 用于 slow.pics 上传...", "Rendering PNGs for slow.pics...");
            var rendered = await RenderBasketPngsToDirectoryAsync(
                tmpDir,
                req.Naming,
                selectedOutputIndices: req.SelectedOutputIndices,
                applyCurrentView: req.ApplyCurrentView,
                burnFrameInfo: req.BurnFrameInfo,
                pngBitDepth: req.PngBitDepth,
                chromaKernel: req.ExportChromaKernel,
                errorDiffusionDither: req.ErrorDiffusionDither,
                ct: cts.Token);
            if (rendered.SlowPicsSources.Count == 0)
            {
                BasketStatusText.Text = L.T("没有可上传的图片。", "No images rendered for upload.");
                return;
            }

            var uploader = new SlowPicsUploader();
            var progress = new Progress<SlowPicsUploadProgress>(p =>
                Dispatcher.UIThread.Post(() =>
                {
                    var stage = p.StageKind switch
                    {
                        SlowPicsUploadStage.Preparing => L.T("正在准备会话...", "Preparing session..."),
                        SlowPicsUploadStage.SigningIn => L.T("正在登录 slow.pics...", "Signing in..."),
                        SlowPicsUploadStage.Hashing => L.T("正在计算 PNG 校验...", "Hashing PNGs..."),
                        SlowPicsUploadStage.Creating => L.T("正在创建对比合集...", "Creating comparison..."),
                        SlowPicsUploadStage.Uploading => L.T("正在上传图片...", "Uploading images..."),
                        SlowPicsUploadStage.Completed => L.T("上传完成", "Completed"),
                        _ => p.Stage
                    };
                    BasketStatusText.Text = $"{stage} ({p.Completed}/{p.Total})";
                }));

            var uploadReq = new SlowPicsUploadRequest(
                string.IsNullOrWhiteSpace(req.CollectionName) ? Path.GetFileNameWithoutExtension(_documentTitle) : req.CollectionName,
                rendered.SlowPicsSources,
                req.SlowPicsPublic,
                req.SlowPicsNsfw,
                RemoveAfterDays: req.RemoveAfterDays,
                req.SlowPicsUsername,
                req.SlowPicsPassword,
                req.TmdbId,
                req.Tags);

            var result = await uploader.UploadAsync(uploadReq, progress, cts.Token);
            _lastSlowPicsUrl = result.CollectionUrl;
            SlowPicsResultPanel.IsVisible = true;
            var spWarn = string.IsNullOrWhiteSpace(rendered.ColorWarning) ? string.Empty : $" ⚠ {rendered.ColorWarning}";
            BasketStatusText.Text = L.T($"已上传 {result.UploadedCount} 张 ({result.SkippedCount} 复用): {result.CollectionUrl}{spWarn}", $"Uploaded {result.UploadedCount} ({result.SkippedCount} reused): {result.CollectionUrl}{spWarn}");
            StatusText.Text = $"slow.pics: {result.CollectionUrl}";
        }
        catch (OperationCanceledException)
        {
            BasketStatusText.Text = L.T("已取消 slow.pics 上传。", "slow.pics upload cancelled.");
            StatusText.Text = BasketStatusText.Text;
        }
        catch (Exception ex)
        {
            ReportError(L.T("slow.pics 上传失败", "slow.pics upload failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
            ExportBasketButton.IsEnabled = true;
            _ = Task.Run(() => { try { Directory.Delete(tmpDir, recursive: true); } catch { } });
        }
    }

    private readonly record struct BasketRenderPack(
        int TotalCount,
        IReadOnlyList<ComparisonHtmlGroup> HtmlGroups,
        IReadOnlyList<SlowPicsSourceGroup> SlowPicsSources,
        string? ColorWarning = null);

    private async Task<BasketRenderPack> RenderBasketPngsToDirectoryAsync(
        string directory,
        ComparisonNamingOptions naming,
        string? relativePrefix = null,
        IReadOnlyList<int>? selectedOutputIndices = null,
        bool applyCurrentView = false,
        bool burnFrameInfo = false,
        string pngBitDepth = "auto",
        string chromaKernel = "bicubic",
        bool errorDiffusionDither = true,
        CancellationToken ct = default)
    {
        CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
        var chosenSet = selectedOutputIndices is { Count: > 0 } ? selectedOutputIndices.ToHashSet() : null;
        var targetOutputs = chosenSet is not null
            ? _outputs.Where(o => chosenSet.Contains(o.Index)).ToArray()
            : [.. _outputs];
        if (targetOutputs.Length == 0) targetOutputs = [.. _outputs];

        var roles = ComparisonNamingRule.ResolveRoles(targetOutputs);
        var sourceName = targetOutputs.Length > 0 ? targetOutputs[0].Name : null;
        var encodeName = targetOutputs.Length > 1 ? targetOutputs[1].Name : null;
        var rule = new ComparisonNamingRule(naming, _documentTitle, sourceName, encodeName);

        var offsetB = _compareMode != "single" && CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var outBIdx = _compareMode != "single" && (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : -1;
        var baseView = applyCurrentView ? CurrentViewParams() : null;
        var slotAHdr = (CompareSlotAHdrComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "inherit";
        var outAIdx = _compareMode != "single" && (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is int ia ? ia : -1;

        var htmlGroups = new List<ComparisonHtmlGroup>(_basket.Items.Count);
        var perSource = targetOutputs.Select(_ => new List<SlowPicsImageItem>(_basket.Items.Count)).ToArray();
        var total = 0;
        string? firstColorWarning = null;

        foreach (var item in _basket.Items)
        {
            ct.ThrowIfCancellationRequested();
            var groupImages = new List<ComparisonHtmlImage>(targetOutputs.Length);
            for (var oi = 0; oi < targetOutputs.Length; oi++)
            {
                ct.ThrowIfCancellationRequested();
                var output = targetOutputs[oi];
                if (output.NumFrames == 0) continue;
                var delta = output.Index == outBIdx ? offsetB : 0;
                var baseFrame = MapExportFrameForOutput(item.FrameNumber, output, _activeOutput);
                var targetFrame = (uint)Math.Clamp(baseFrame + delta, 0, output.NumFrames - 1);
                var outputCrop = crop is not null
                    && crop.Left + crop.Right < output.Width
                    && crop.Top + crop.Bottom < output.Height
                    ? crop
                    : null;

                RenderViewParams? perOutputView = baseView;
                if (perOutputView is not null)
                {
                    if (output.Index == outAIdx && slotAHdr != "inherit")
                    {
                        perOutputView = perOutputView with { ToneMapMode = slotAHdr };
                    }
                    if (output.Index == outBIdx && (Math.Abs(_compareShiftX) > 0.001f || Math.Abs(_compareShiftY) > 0.001f))
                    {
                        perOutputView = perOutputView with { SubpixelOffsetX = _compareShiftX, SubpixelOffsetY = _compareShiftY };
                    }
                }

                string fileName;
                string fullPath;
                PngExportResult exportRes;
                if (rule.UsesPictType)
                {
                    var tmpPath = Path.Combine(directory, $".vsscope_tmp_{Guid.NewGuid():N}.png");
                    try
                    {
                        exportRes = await _worker.ExportPngAsync(output.Index, targetFrame, tmpPath, outputCrop, perOutputView, burnFrameInfo, frameInfoLabel: null, ct, pngBitDepth, chromaKernel, errorDiffusionDither);
                        fileName = rule.BuildFileName(item.FrameNumber, output.Index, targetFrame, roles[oi], output.Name, item.Timecode, exportRes.PictType);
                        fullPath = Path.Combine(directory, fileName);
                        File.Move(tmpPath, fullPath, overwrite: true);
                    }
                    catch
                    {
                        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                        throw;
                    }
                }
                else
                {
                    fileName = rule.BuildFileName(item.FrameNumber, output.Index, targetFrame, roles[oi], output.Name, item.Timecode, null);
                    fullPath = Path.Combine(directory, fileName);
                    exportRes = await _worker.ExportPngAsync(output.Index, targetFrame, fullPath, outputCrop, perOutputView, burnFrameInfo, frameInfoLabel: null, ct, pngBitDepth, chromaKernel, errorDiffusionDither);
                }

                if (firstColorWarning is null && !string.IsNullOrWhiteSpace(exportRes.ColorWarning))
                {
                    firstColorWarning = exportRes.ColorWarning;
                }
                total++;

                var href = relativePrefix is null ? fileName : relativePrefix + fileName;
                groupImages.Add(new ComparisonHtmlImage(output.Name, fullPath, href));
                perSource[oi].Add(new SlowPicsImageItem(fullPath, targetFrame, item.Timecode, item.Label, exportRes.PictType));
            }
            htmlGroups.Add(new ComparisonHtmlGroup(item.Label, item.FrameNumber, groupImages));
        }

        var slowPicsSources = new List<SlowPicsSourceGroup>(targetOutputs.Length);
        for (var oi = 0; oi < targetOutputs.Length; oi++)
        {
            if (perSource[oi].Count > 0)
            {
                slowPicsSources.Add(new SlowPicsSourceGroup(targetOutputs[oi].Name, perSource[oi]));
            }
        }
        return new BasketRenderPack(total, htmlGroups, slowPicsSources, firstColorWarning);
    }

    private long MapExportFrameForOutput(uint primaryFrame, OutputDescriptor target, OutputDescriptor? primary)
    {
        var refOut = (_basketPrimaryOutputIndex is { } pid ? _outputs.FirstOrDefault(o => o.Index == pid) : null) ?? primary;
        if (!_basketTimeSync || refOut is null || target.Index == refOut.Index) return primaryFrame;
        if (target.FpsNum <= 0 || target.FpsDen <= 0) return primaryFrame;
        var primaryFps = refOut.FpsNum > 0 && refOut.FpsDen > 0
            ? (double)refOut.FpsNum / refOut.FpsDen
            : _basketPrimaryFps;
        if (primaryFps <= 0.01) return primaryFrame;
        var targetFps = (double)target.FpsNum / target.FpsDen;
        if (Math.Abs(targetFps - primaryFps) < 0.005) return primaryFrame;
        return (long)Math.Round(primaryFrame * targetFps / primaryFps);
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
        PendingSceneInText.Text = L.T($"起点 In: #{_currentFrame}（跳转到终点后点击“终点 Out”）", $"In: #{_currentFrame} (seek and click Mark Out)");
        PendingSceneInText.IsVisible = true;
    }

    private void OnSceneMarkOutClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null) return;
        var start = _pendingSceneIn ?? _currentFrame;
        _pendingSceneIn = null;
        PendingSceneInText.IsVisible = false;
        var label = string.IsNullOrWhiteSpace(SceneLabelBox.Text) ? null : SceneLabelBox.Text.Trim();
        _sceneRanges.Add(SceneRangeHelper.Normalize(start, _currentFrame, label));
        _sceneRanges.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        SceneLabelBox.Text = string.Empty;
        RebuildSceneRangesList();
        PersistCurrentSession();
    }

    private void OnSceneClearClicked(object? sender, RoutedEventArgs e)
    {
        _pendingSceneIn = null;
        _editingSceneRange = null;
        PendingSceneInText.IsVisible = false;
        SceneRenameRow.IsVisible = false;
        _sceneRanges.Clear();
        RebuildSceneRangesList();
        PersistCurrentSession();
    }

    private void RebuildSceneRangesList()
    {
        SceneRangesListPanel.Children.Clear();
        var mono = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;
        var dismissGeo = this.FindResource("IconDismiss") as StreamGeometry;

        if (_sceneRanges.Count == 0)
        {
            var emptySceneHint = new TextBlock
            {
                Text = L.T("按 I 标记起点、按 O 标记终点创建分段", "Press I for In and O for Out to add a range"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            emptySceneHint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SubtleTextBrush"));
            var emptyCard = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 16),
                Margin = new Thickness(0, 4, 0, 0),
                Child = new StackPanel
                {
                    Spacing = 4,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = L.T("暂无分段区间", "No scene ranges yet"),
                            FontSize = 12,
                            FontWeight = FontWeight.Medium,
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
                        },
                        emptySceneHint
                    }
                }
            };
            emptyCard.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceSubtleBrush"));
            emptyCard.Bind(Border.BorderBrushProperty, this.GetResourceObservable("BorderSubtleBrush"));
            SceneRangesListPanel.Children.Add(emptyCard);
            UpdateChapterTrackOnly();
            UpdateInspectorTabTitles();
            return;
        }

        foreach (var range in _sceneRanges.ToArray())
        {
            var card = new Border();
            card.Classes.Add("inspectorItem");

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 4 };
            var jumpBtn = new Button
            {
                Content = range.Label,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Thickness(2, 1),
                MinHeight = 24,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontFamily = mono,
                FontSize = 11.5
            };
            ToolTip.SetTip(jumpBtn, L.T($"左键跳到起点 #{range.StartFrame}，右键跳到终点 #{range.EndFrame}", $"Left-click: start #{range.StartFrame}, Right-click: end #{range.EndFrame}"));
            jumpBtn.Click += (_, _) => SeekToFrame(range.StartFrame);
            jumpBtn.PointerReleased += (_, pe) =>
            {
                if (pe.InitialPressMouseButton == MouseButton.Right)
                {
                    SeekToFrame(range.EndFrame);
                    pe.Handled = true;
                }
            };
            var renameBtn = new Button
            {
                Content = "✎",
                Width = 22,
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(0),
                FontSize = 11
            };
            renameBtn.Classes.Add("iconBtn");
            renameBtn.Classes.Add("rowHoverAction");
            ToolTip.SetTip(renameBtn, L.T("编辑区间标签", "Edit range label"));
            renameBtn.Click += (_, _) =>
            {
                _editingSceneRange = range;
                SceneRenameBox.Text = range.Name ?? string.Empty;
                SceneRenameRow.IsVisible = true;
                SceneRenameBox.Focus();
                SceneRenameBox.SelectAll();
            };
            var delBtn = new Button
            {
                Content = dismissGeo is not null
                    ? (object)new PathIcon { Data = dismissGeo, Width = 9, Height = 9 }
                    : "×",
                Width = 22,
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(0)
            };
            delBtn.Classes.Add("iconBtn");
            delBtn.Classes.Add("rowHoverAction");
            delBtn.Click += (_, _) =>
            {
                if (_editingSceneRange == range)
                {
                    _editingSceneRange = null;
                    SceneRenameRow.IsVisible = false;
                }
                _sceneRanges.Remove(range);
                RebuildSceneRangesList();
                PersistCurrentSession();
            };
            Grid.SetColumn(renameBtn, 1);
            Grid.SetColumn(delBtn, 2);
            row.Children.Add(jumpBtn);
            row.Children.Add(renameBtn);
            row.Children.Add(delBtn);
            card.Child = row;
            SceneRangesListPanel.Children.Add(card);
        }
        UpdateChapterTrackOnly();
        UpdateInspectorTabTitles();
    }

    private void OnSceneRenameSaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_editingSceneRange is null) return;
        var idx = _sceneRanges.IndexOf(_editingSceneRange);
        if (idx >= 0)
        {
            var newName = string.IsNullOrWhiteSpace(SceneRenameBox.Text) ? null : SceneRenameBox.Text.Trim();
            _sceneRanges[idx] = _sceneRanges[idx] with { Name = newName };
        }
        _editingSceneRange = null;
        SceneRenameRow.IsVisible = false;
        RebuildSceneRangesList();
        PersistCurrentSession();
    }

    private void OnSceneRenameCancelClicked(object? sender, RoutedEventArgs e)
    {
        _editingSceneRange = null;
        SceneRenameRow.IsVisible = false;
    }

    private void OnSceneRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnSceneRenameSaveClicked(sender, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            OnSceneRenameCancelClicked(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void ApplyImportedScenes(string text, string sourceLabel)
    {
        uint? maxFrame = _activeOutput is { NumFrames: > 0 } ao ? ao.NumFrames - 1 : null;
        var fpsNum = _activeOutput?.FpsNum ?? 24000;
        var fpsDen = _activeOutput?.FpsDen ?? 1001;
        var parsed = SceneRangeHelper.ParseSceneText(text, maxFrame, fpsNum, fpsDen);
        if (parsed.Count == 0)
        {
            StatusText.Text = L.T($"未从 {sourceLabel} 解析到有效区间。", $"No valid scene ranges found in {sourceLabel}.");
            return;
        }
        _sceneRanges.Clear();
        _sceneRanges.AddRange(parsed);
        _editingSceneRange = null;
        SceneRenameRow.IsVisible = false;
        RebuildSceneRangesList();
        PersistCurrentSession();
        StatusText.Text = L.T($"已导入 {parsed.Count} 个区间（{sourceLabel}）。", $"Imported {parsed.Count} scene range(s) ({sourceLabel}).");
    }

    private void OnImportScenesClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("导入区间 / qpfile / Keyframes / 章节", "Import Scenes / qpfile / Keyframes / Chapters"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("区间 / qpfile / Keyframes", "Scenes / qpfile / Keyframes")) { Patterns = ["*.txt", "*.qpfile", "*.log", "*.csv", "*.keyframes"] },
                FilePickerFileTypes.All
            ]
        });
        var file = files.FirstOrDefault();
        if (file is null) return;
        await using var stream = await file.OpenReadAsync();
        using var reader = new StreamReader(stream);
        var text = await reader.ReadToEndAsync();
        ApplyImportedScenes(text, file.Name);
    }, L.T("导入区间失败", "Failed to import scenes"));

    private void OnPasteImportScenesClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (Clipboard is null) return;
        var text = await Clipboard.TryGetTextAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusText.Text = L.T("剪贴板为空。", "Clipboard is empty.");
            return;
        }
        ApplyImportedScenes(text, L.T("剪贴板", "clipboard"));
    }, L.T("剪贴板导入失败", "Failed to import scenes from clipboard"));

    private void OnCopyQpfileClicked(object? sender, RoutedEventArgs e)
    {
        uint? maxFrame = _activeOutput is { NumFrames: > 0 } ao ? ao.NumFrames - 1 : null;
        RunSafe(() => CopySnippetAsync(SceneRangeHelper.BuildQpfile(_sceneRanges, includeEndBoundary: false, maxFrame: maxFrame)), L.T("复制失败", "Copy failed"));
    }

    private void OnExportQpfileClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_sceneRanges.Count == 0)
        {
            StatusText.Text = L.T("没有可导出的区间。", "No scene ranges to export.");
            return;
        }
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("保存 qpfile", "Save qpfile"),
            SuggestedFileName = "qpfile.txt",
            DefaultExtension = "txt",
            FileTypeChoices =
            [
                new FilePickerFileType("x264 / x265 qpfile") { Patterns = ["*.txt", "*.qpfile"] },
                new FilePickerFileType(L.T("命名区间列表", "Named Scene List")) { Patterns = ["*.scenes.txt"] }
            ]
        });
        if (picked is null) return;
        uint? maxFrame = _activeOutput is { NumFrames: > 0 } ao ? ao.NumFrames - 1 : null;
        var isNamed = picked.Name.EndsWith(".scenes.txt", StringComparison.OrdinalIgnoreCase);
        var content = isNamed
            ? SceneRangeHelper.BuildNamedSceneList(_sceneRanges)
            : SceneRangeHelper.BuildQpfile(_sceneRanges, includeEndBoundary: false, maxFrame: maxFrame);
        await using var stream = await picked.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content);
        StatusText.Text = L.T($"已保存 {picked.Name}。", $"Saved {picked.Name}.");
    }, L.T("导出 qpfile 失败", "Failed to export qpfile"));

    private void OnInsertReplaceRangesClicked(object? sender, RoutedEventArgs e)
    {
        if (_sceneRanges.Count == 0) return;
        if (SmartRangesRequested is not null)
        {
            SmartRangesRequested.Invoke(_activeOutput?.Index ?? 0, _sceneRanges.ToArray());
        }
        else
        {
            var snippet = SceneRangeHelper.BuildReplaceRangesSnippet(_sceneRanges, "clip", "flt");
            if (string.IsNullOrWhiteSpace(snippet)) return;
            SnippetInsertRequested?.Invoke(snippet);
        }
        StatusText.Text = L.T("已将 replace_ranges 写入脚本。", "Applied replace_ranges to script.");
    }

    private void OnCopyReplaceRangesClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => CopySnippetAsync(SceneRangeHelper.BuildReplaceRangesSnippet(_sceneRanges)), L.T("复制失败", "Copy failed"));

    private void OnCopyZonesClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => CopySnippetAsync(SceneRangeHelper.BuildEncoderZones(_sceneRanges)), L.T("复制失败", "Copy failed"));

    private void OnCopyAv1anZonesClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => CopySnippetAsync(SceneRangeHelper.BuildAv1anZones(_sceneRanges)), L.T("复制失败", "Copy failed"));

    private async Task CopySnippetAsync(string text)
    {
        if (Clipboard is null || string.IsNullOrWhiteSpace(text)) return;
        await Clipboard.SetTextAsync(text);
        StatusText.Text = L.T("已复制到剪贴板。", "Copied to clipboard.");
    }

    private void OnPropsToggled(object? sender, RoutedEventArgs e)
    {
        var show = PropsToggleButton.IsChecked == true;
        InspectorSplitter.IsVisible = show;
        InspectorBorder.IsVisible = show;
        if (show)
        {
            var w = Bounds.Width > 0 ? Bounds.Width : (double.IsFinite(Width) ? Width : 1360.0);
            var maxInsp = Math.Max(260.0, Math.Min(520.0, w * 0.48));
            PreviewContentGrid.ColumnDefinitions[0].MinWidth = Math.Min(320.0, Math.Max(200.0, w - 264.0));
            PreviewContentGrid.ColumnDefinitions[1].Width = new GridLength(4);
            PreviewContentGrid.ColumnDefinitions[2].MinWidth = Math.Min(280.0, maxInsp);
            PreviewContentGrid.ColumnDefinitions[2].MaxWidth = maxInsp;
            PreviewContentGrid.ColumnDefinitions[2].Width = new GridLength(Math.Min(316.0, maxInsp));
        }
        else
        {
            PreviewContentGrid.ColumnDefinitions[0].MinWidth = 0;
            PreviewContentGrid.ColumnDefinitions[1].Width = new GridLength(0);
            PreviewContentGrid.ColumnDefinitions[2].MinWidth = 0;
            PreviewContentGrid.ColumnDefinitions[2].MaxWidth = double.PositiveInfinity;
            PreviewContentGrid.ColumnDefinitions[2].Width = new GridLength(0);
        }
        if (show && TabPropsButton.IsChecked == true) ScheduleActiveFrameRender();
    }

    private void OnFrameInfoHudToggled(object? sender, RoutedEventArgs e)
    {
        UpdateFrameInfoHud();
        UpdateResponsiveViewportHuds();
        RequestPreviewFocus();
    }

    private void UpdateFrameInfoHud()
    {
        var showHud = FrameInfoHudToggleButton.IsChecked == true;
        if (_compareMode == "single")
        {
            if (!showHud || _activeOutput is null)
            {
                SingleFrameInfoHudBorder.IsVisible = false;
                return;
            }
            var frameNo = _lastRenderedOutputIndex == _activeOutput.Index ? _lastRenderedFrameNumber : _currentFrame;
            SingleFrameInfoHudText.Text = BuildFrameInfoHudText(
                slotTag: null,
                output: _activeOutput,
                fallbackTitle: _documentTitle,
                frameNumber: frameNo,
                color: _lastRenderedColorProps,
                frameOffset: 0);
            SingleFrameInfoHudBorder.IsVisible = true;
            return;
        }

        SingleFrameInfoHudBorder.IsVisible = false;
        if (_lastRenderedCompare is not { } cmp) return;

        if (!showHud)
        {
            CompareBadgeAText.Text = cmp.LabelA;
            CompareBadgeBText.Text = cmp.LabelB;
            return;
        }

        if (cmp.SlotAPinned)
        {
            CompareBadgeAText.Text = $"A · {L.T("[固定]", "[Pin]")} {_pinnedLabel}\n{_pinnedWidth}×{_pinnedHeight}";
        }
        else
        {
            var outA = _outputs.FirstOrDefault(o => o.Index == cmp.OutputA) ?? _activeOutput;
            CompareBadgeAText.Text = outA is not null
                ? BuildFrameInfoHudText("A", outA, outA.Name, cmp.FrameA, _lastRenderedColorPropsA, frameOffset: 0)
                : cmp.LabelA;
        }

        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        CompareBadgeBText.Text = BuildFrameInfoHudText("B", cmp.OutputB, cmp.OutputB.Name, cmp.FrameB, _lastRenderedColorProps, offsetB);
    }

    private static string BuildFrameInfoHudText(
        string? slotTag,
        OutputDescriptor output,
        string fallbackTitle,
        uint frameNumber,
        FrameColorProps? color,
        int frameOffset)
    {
        var name = !string.IsNullOrWhiteSpace(output.Name) && !string.Equals(output.Name, $"Output {output.Index}", StringComparison.Ordinal)
            ? output.Name
            : (!string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle : $"Output {output.Index}");
        var header = slotTag is not null ? $"{slotTag} · [{output.Index}] {name}" : $"[{output.Index}] {name}";

        var tc = VideoMetrics.FormatTimecode(frameNumber, output.FpsNum, output.FpsDen);
        var pict = color?.PictType is { Length: > 0 } p ? $" · {p}" : string.Empty;
        var offsetPart = frameOffset != 0 ? $" ({(frameOffset > 0 ? "+" : string.Empty)}{frameOffset}f)" : string.Empty;
        var line2 = output.NumFrames > 0
            ? $"#{frameNumber} / {output.NumFrames - 1} ({tc}){pict}{offsetPart}"
            : $"#{frameNumber} ({tc}){pict}{offsetPart}";

        var isRgb = output.FormatName.StartsWith("RGB", StringComparison.OrdinalIgnoreCase);
        var fps = VideoMetrics.FormatFps(output.FpsNum, output.FpsDen);
        var colorText = color is not null
            ? VideoMetrics.FormatColorSummary(color, output.Width, output.Height, isRgb)
            : string.Empty;
        var line3 = string.IsNullOrWhiteSpace(colorText)
            ? $"{output.Width}×{output.Height} · {output.FormatName} ({output.BitsPerSample}b) · {fps}"
            : $"{output.Width}×{output.Height} · {output.FormatName} ({output.BitsPerSample}b) · {fps} · {colorText}";

        return $"{header}\n{line2}\n{line3}";
    }

    private void OnViewOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateNitsVisibility();
        UpdateFilterGainVisibility();
        ScheduleActiveFrameRender();
    }

    private void OnViewOptionClicked(object? sender, RoutedEventArgs e) => ScheduleActiveFrameRender();

    private void OnTargetNitsChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || TargetNitsText is null) return;
        TargetNitsText.Text = $"{Math.Round(e.NewValue):0} nits";
        ScheduleActiveFrameRender();
    }

    private void OnFilterGainChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || FilterGainText is null) return;
        FilterGainText.Text = $"{e.NewValue:0.0}×";
        ScheduleActiveFrameRender();
    }

    private void OnGridOverlayChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var tag = (GridOverlayComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        _gridSize = int.TryParse(tag, out var g) ? g : 0;
        UpdateGridOverlayVisual(PreviewHost.CurrentDisplayRect);
        RefreshDiagnosticBadgeFromLastState();
    }

    private void UpdateGridOverlayVisual(Rect displayRect)
    {
        var w = _lastRenderedWidth > 0 ? _lastRenderedWidth : (_activeOutput?.Width ?? 0);
        var h = _lastRenderedHeight > 0 ? _lastRenderedHeight : (_activeOutput?.Height ?? 0);
        if (w == 0 || h == 0)
        {
            GridOverlay.UpdateState(displayRect, 0, 0, 0);
            return;
        }
        GridOverlay.UpdateState(displayRect, w, h, _gridSize);
    }

    private void OnAlphaModeButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string mode })
        {
            SetAlphaMode(mode);
            ScheduleActiveFrameRender();
        }
    }

    private void SetAlphaMode(string mode)
    {
        _alphaMode = mode;
        AlphaOffBtn.IsChecked = mode == "none";
        AlphaCheckerBtn.IsChecked = mode == "checkerboard";
        AlphaTintBtn.IsChecked = mode == "mask_tint";
        AlphaPlaneBtn.IsChecked = mode == "alpha_plane";
    }

    private void OnPropsFilterChanged(object? sender, TextChangedEventArgs e) => RefreshPropsDisplay();
    private void OnPropsOnlyDiffsToggled(object? sender, RoutedEventArgs e) => RefreshPropsDisplay();

    private void OnCopyFramePropsClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (Clipboard is null) return;
        var lines = FramePropsHelper.BuildDisplayLines(
            _lastPropsB,
            _lastPropsA,
            onlyDiffs: _compareMode != "single" && PropsOnlyDiffsToggle.IsChecked == true,
            searchQuery: PropsSearchBox.Text,
            isChinese: L.IsZh);
        if (lines.Count == 0) return;
        await Clipboard.SetTextAsync(string.Join(Environment.NewLine, lines));
        StatusText.Text = L.T($"已复制 {lines.Count} 条帧属性。", $"Copied {lines.Count} frame property line(s).");
    }, L.T("复制帧属性失败", "Failed to copy frame properties"));

    private void RefreshPropsDisplay()
    {
        var onlyDiffs = _compareMode != "single" && PropsOnlyDiffsToggle.IsChecked == true;
        var items = FramePropsHelper.BuildGroupedItems(
            _lastPropsB,
            _lastPropsA,
            onlyDiffs,
            PropsSearchBox.Text,
            isChinese: L.IsZh,
            includeHeaders: true);

        var mono = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;
        var controls = new List<Control>(items.Count);
        foreach (var item in items)
        {
            if (item.IsHeader)
            {
                var headerTb = new TextBlock
                {
                    Text = item.Text,
                    FontSize = 10.5,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(0, controls.Count > 0 ? 6 : 1, 0, 1)
                };
                headerTb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("CompareSlotABrush"));
                controls.Add(new ListBoxItem
                {
                    Content = headerTb,
                    IsHitTestVisible = false,
                    Focusable = false,
                    Padding = new Thickness(0),
                    MinHeight = 0
                });
            }
            else
            {
                var tb = new TextBlock
                {
                    Text = item.Text,
                    FontFamily = mono,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap
                };
                if (item.IsAlert)
                {
                    tb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("AppWarningBrush"));
                    tb.FontWeight = FontWeight.SemiBold;
                }
                controls.Add(tb);
            }
        }
        FramePropsList.ItemsSource = controls;
    }

    private void OnHistogramToggled(object? sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _showHistogram = HistogramToggleButton.IsChecked == true;
        HistogramHudBorder.IsVisible = _showHistogram;
        if (_showHistogram)
        {
            UpdateHistogramHud(null);
            ScheduleActiveFrameRender();
        }
        else
        {
            _lastHistogram = null;
            HistogramView.UpdateData(null, HistogramPlanesBtn.IsChecked == true, HistogramLogBtn.IsChecked == true);
        }
        RefreshDiagnosticBadgeFromLastState();
    }

    private void OnCloseHistogramClicked(object? sender, RoutedEventArgs e)
    {
        _suppressUiEvents = true;
        try
        {
            HistogramToggleButton.IsChecked = false;
        }
        finally
        {
            _suppressUiEvents = false;
        }
        _showHistogram = false;
        _lastHistogram = null;
        HistogramView.UpdateData(null, HistogramPlanesBtn.IsChecked == true, HistogramLogBtn.IsChecked == true);
        HistogramHudBorder.IsVisible = false;
        RefreshDiagnosticBadgeFromLastState();
    }

    private void OnHistogramOptionClicked(object? sender, RoutedEventArgs e)
    {
        UpdateHistogramHud(_lastHistogram);
    }

    private void UpdateHistogramHud(FrameHistogramData? hist)
    {
        _lastHistogram = hist;
        if (!_showHistogram)
        {
            HistogramHudBorder.IsVisible = false;
            return;
        }
        HistogramHudBorder.IsVisible = true;
        var allPlanes = HistogramPlanesBtn.IsChecked == true;
        var logScale = HistogramLogBtn.IsChecked == true;
        if (hist is null)
        {
            HistogramView.UpdateData(null, allPlanes, logScale);
            HistogramStatsText.Text = L.T("等待帧数据...", "Waiting for frame...");
            return;
        }
        HistogramPlanesBtn.IsVisible = !hist.IsGray;
        HistogramPlanesBtn.Content = allPlanes
            ? (hist.IsRgb ? "RGB" : "YUV")
            : (hist.IsRgb ? L.T("均值", "Avg") : "Y");
        HistogramView.UpdateData(hist, allPlanes, logScale);
        var rangeTag = hist.IsFloat
            ? L.T("浮点", "Float")
            : (hist.IsFullRange ? L.T("全范围", "Full") : "TV");
        var depthSuffix = hist.IsFloat ? $"{hist.BitsPerSample}f" : $"{hist.BitsPerSample}b";
        var baseStats = L.T(
            $"最小 {hist.MinP0:F0} · 均值 {hist.MeanP0:F1} · 最大 {hist.MaxP0:F0} ({rangeTag} {depthSuffix})",
            $"Min {hist.MinP0:F0} · Mean {hist.MeanP0:F1} · Max {hist.MaxP0:F0} ({rangeTag} {depthSuffix})");
        if (hist.IsFloat && (hist.UnderLegalPct >= 0.05f || hist.OverLegalPct >= 0.05f))
        {
            HistogramStatsText.Text = $"{baseStats}\n<0.0: {hist.UnderLegalPct:F2}% · >1.0: {hist.OverLegalPct:F2}%";
        }
        else if (!hist.IsFloat && !hist.IsFullRange && (hist.UnderLegalPct >= 0.05f || hist.OverLegalPct >= 0.05f))
        {
            HistogramStatsText.Text = $"{baseStats}\n<16: {hist.UnderLegalPct:F2}% · >235: {hist.OverLegalPct:F2}%";
        }
        else
        {
            HistogramStatsText.Text = baseStats;
        }
    }

    private void UpdateSplitPlanesOverlayVisual(Rect displayRect)
    {
        var plane = (PlaneComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "color";
        var show = _activeOutput is not null
            && plane == "split_planes"
            && _compareMode == "single"
            && displayRect.Width > 0
            && displayRect.Height > 0;
        var hasAlpha = _activeOutput?.HasAlpha == true;
        SplitPlanesOverlay.UpdateState(displayRect, show, _activePlaneFamily, hasAlpha);
    }

    private void OnResetWysiwygClicked(object? sender, RoutedEventArgs e)
    {
        _suppressUiEvents = true;
        try
        {
            ToneMapComboBox.SelectedIndex = 0;
            CompareSlotAHdrComboBox.SelectedIndex = 0;
            PlaneComboBox.SelectedIndex = 0;
            FilterComboBox.SelectedIndex = 0;
            FilterGainSlider.Value = 1.0;
            FilterGainText.Text = "1.0×";
            GridOverlayComboBox.SelectedIndex = 0;
            _gridSize = 0;
            FieldsToggleButton.IsChecked = false;
            SetAlphaMode("none");
            UpdateNitsVisibility();
            UpdateFilterGainVisibility();
            UpdateGridOverlayVisual(PreviewHost.CurrentDisplayRect);
            UpdateSplitPlanesOverlayVisual(PreviewHost.CurrentDisplayRect);
        }
        finally
        {
            _suppressUiEvents = false;
        }
        UpdateContextualControls();
        ScheduleActiveFrameRender();
    }

    private void UpdateNitsVisibility()
    {
        if (NitsPanel is null) return;
        var mode = (ToneMapComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "passthrough";
        NitsPanel.IsVisible = HdrModeRow.IsVisible && mode is "bt2390" or "mobius" or "reinhard" or "clip";
    }

    private void UpdateFilterGainVisibility()
    {
        if (FilterGainPanel is null) return;
        var filter = (FilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        FilterGainPanel.IsVisible = filter is "shadow_boost" or "edge_highlight";
    }

    private RenderViewParams CurrentViewParams()
    {
        var toneMap = HdrModeRow?.IsVisible == true
            ? ((ToneMapComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "passthrough")
            : "passthrough";
        var plane = (PlaneComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "color";
        var filter = (FilterComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        var kernel = (ChromaKernelComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "bicubic";
        var nits = (float)(TargetNitsSlider?.Value ?? 203.0);
        var gain = (float)(FilterGainSlider?.Value ?? 1.0);
        var fields = FieldsToggleButton?.IsChecked == true;
        return new RenderViewParams(
            ChromaKernel: kernel,
            ToneMapMode: toneMap,
            TargetPeakNits: nits,
            PlaneMode: plane,
            DisplayFilter: filter,
            DitherMode: _ditherMode,
            SeparateFields: fields,
            AlphaMode: _alphaMode,
            FilterGain: gain);
    }

    private void OnPinSnapshotClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var pinned = await _worker.PinSnapshotAsync(_activeOutput.Index, _currentFrame, CurrentViewParams());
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
                SetCompareMode("wipe");
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
        UpdateCompareUiVisibility();
        StatusText.Text = L.T($"已固定当前帧 ({pinned.Width}×{pinned.Height}) 为对比 A。", $"Pinned current frame ({pinned.Width}×{pinned.Height}) as Slot A.");
        ScheduleActiveFrameRender();
    }, L.T("固定对比帧失败", "Pin frame failed"));

    private void OnCompareSegmentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string mode })
        {
            if (mode != "single" && _outputs.Count < 2 && !_hasPinnedSnapshot)
            {
                SetCompareMode("single");
                StatusText.Text = L.T("需要至少 2 路输出，或先将当前帧固定为对比 A。", "Need at least 2 outputs, or pin the current frame as Slot A first.");
                return;
            }
            SetCompareMode(mode);
            if (_compareMode != "blink")
            {
                _blinkTimer.Stop();
                BlinkAutoToggle.IsChecked = false;
            }
            UpdateCompareUiVisibility();
            ScheduleActiveFrameRender();
        }
    }

    private void SetCompareMode(string mode)
    {
        var prevMode = _compareMode;
        if (_tabHoldActive)
        {
            _tabHoldActive = false;
            _tabHoldPrevMode = null;
        }
        _compareMode = mode;
        if (prevMode == "side_by_side" && mode != "side_by_side" && _lastRenderedWidth >= 2)
        {
            var halfW = _lastRenderedWidth / 2;
            if (_lockedPipettePixel is { } lp && lp.X >= halfW)
            {
                _lockedPipettePixel = (lp.X - halfW, lp.Y);
            }
            if (_pinnedLoupePixel is { } ll && ll.X >= halfW)
            {
                _pinnedLoupePixel = (ll.X - halfW, ll.Y);
            }
        }
        SegCompareSingle.IsChecked = mode == "single";
        SegCompareWipe.IsChecked = mode == "wipe";
        SegCompareSbs.IsChecked = mode == "side_by_side";
        SegCompareDiff.IsChecked = mode == "difference";
        SegCompareBlink.IsChecked = mode == "blink";
    }

    private void ClampToolCoordinates(uint width, uint height)
    {
        if (width == 0 || height == 0) return;
        if (_lockedPipettePixel is { } lp)
        {
            _lockedPipettePixel = (Math.Min(lp.X, width - 1), Math.Min(lp.Y, height - 1));
        }
        if (_pinnedLoupePixel is { } ll)
        {
            _pinnedLoupePixel = (Math.Min(ll.X, width - 1), Math.Min(ll.Y, height - 1));
        }
    }

    private void OnCompareOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateSwapButtonState();
        UpdateContextualControls();
        ScheduleActiveFrameRender();
    }

    private void UpdateSwapButtonState()
    {
        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        SwapCompareBtn.IsEnabled = !Equals(tagA, "pinned");
    }

    private void OnEnableHdrBt2390Clicked(object? sender, RoutedEventArgs e)
    {
        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(ToneMapComboBox, "bt2390", fallbackIndex: 1);
            if (_compareMode != "single"
                && CompareSlotAHdrComboBox.IsVisible
                && (CompareSlotAHdrComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "passthrough")
            {
                SelectComboByTag(CompareSlotAHdrComboBox, "bt2390", fallbackIndex: 2);
            }
            UpdateNitsVisibility();
        }
        finally
        {
            _suppressUiEvents = false;
        }
        HdrSuggestBannerBorder.IsVisible = false;
        ScheduleActiveFrameRender();
    }

    private void OnDismissHdrSuggestClicked(object? sender, RoutedEventArgs e)
    {
        _hdrSuggestDismissed = true;
        HdrSuggestBannerBorder.IsVisible = false;
    }

    private void OnCompareOffsetChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateApplyShiftVisibility();
        ScheduleActiveFrameRender();
    }

    private void OnCompareShiftBoxChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _compareShiftX = (float)(CompareShiftXBox.Value ?? 0m);
        _compareShiftY = (float)(CompareShiftYBox.Value ?? 0m);
        UpdateCompareShiftResetButton();
        UpdateApplyShiftVisibility();
        ScheduleActiveFrameRender();
    }

    private void SyncCompareShiftBoxes()
    {
        _suppressUiEvents = true;
        try
        {
            CompareShiftXBox.Value = (decimal)Math.Round(_compareShiftX, 2);
            CompareShiftYBox.Value = (decimal)Math.Round(_compareShiftY, 2);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnBlinkIntervalChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if ((BlinkIntervalComboBox.SelectedItem as ComboBoxItem)?.Tag is string s && int.TryParse(s, out var ms))
        {
            _blinkTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(ms, 100, 5000));
        }
    }

    private void UpdateApplyShiftVisibility()
    {
        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var hasShift = Math.Abs(_compareShiftX) > 0.01f || Math.Abs(_compareShiftY) > 0.01f;
        var hasAny = offsetB != 0 || hasShift;
        var showApply = !_isQuickCompareActive && hasAny;
        CompareAlignActionsRow.IsVisible = hasAny;
        CompareApplyShiftButton.IsVisible = showApply;
        CompareCopyShiftButton.IsVisible = hasAny;
        Grid.SetColumn(CompareCopyShiftButton, showApply ? 1 : 0);
        Grid.SetColumnSpan(CompareCopyShiftButton, showApply ? 1 : 2);
        UpdateCompareAlignBadge();
    }

    private void UpdateCompareAlignBadge()
    {
        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var hasShift = Math.Abs(_compareShiftX) > 0.01f || Math.Abs(_compareShiftY) > 0.01f;
        if (offsetB != 0 || hasShift)
        {
            var tag = offsetB != 0 ? $"Δ{offsetB:+0;-0;0}" : "dX/Y";
            CompareAlignPopoverBtn.Content = L.T($"对齐 ({tag})", $"Align ({tag})");
        }
        else
        {
            CompareAlignPopoverBtn.Content = L.T("对齐", "Align");
        }
    }

    private void OnCompareApplyShiftClicked(object? sender, RoutedEventArgs e)
    {
        var outBIdx = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : (_activeOutput?.Index ?? 0);
        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var sx = _compareShiftX;
        var sy = _compareShiftY;
        if (offsetB == 0 && Math.Abs(sx) < 0.001f && Math.Abs(sy) < 0.001f) return;

        _suppressUiEvents = true;
        try { CompareOffsetBBox.Value = 0; }
        finally { _suppressUiEvents = false; }
        _compareShiftX = 0;
        _compareShiftY = 0;
        SyncCompareShiftBoxes();
        CompareResetShiftButton.IsVisible = false;
        CompareAlignActionsRow.IsVisible = false;
        CompareApplyShiftButton.IsVisible = false;

        SmartAlignmentRequested?.Invoke(outBIdx, offsetB, sx, sy);
        StatusText.Text = L.T(
            $"已向输出 [{outBIdx}] 应用对齐 (ΔB={offsetB}，位移={sx:0.##},{sy:0.##}) 并归零实时偏移。",
            $"Applied alignment (ΔB={offsetB}, shift={sx:0.##},{sy:0.##}) to output [{outBIdx}] and reset live offset.");
    }

    private void OnCompareUpscaleAlignClicked(object? sender, RoutedEventArgs e)
    {
        if ((CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outAIdx
            || (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outBIdx
            || outAIdx == outBIdx)
        {
            return;
        }
        var outA = _outputs.FirstOrDefault(o => o.Index == outAIdx);
        var outB = _outputs.FirstOrDefault(o => o.Index == outBIdx);
        if (outA is null || outB is null || outA.Width == 0 || outB.Width == 0) return;
        if (outA.Width == outB.Width && outA.Height == outB.Height) return;

        var areaA = (ulong)outA.Width * outA.Height;
        var areaB = (ulong)outB.Width * outB.Height;
        var lower = areaA <= areaB ? outA : outB;
        var targetW = Math.Max(outA.Width, outB.Width);
        var targetH = Math.Max(outA.Height, outB.Height);

        SmartUpscaleAlignRequested?.Invoke(lower.Index, targetW, targetH);
        StatusText.Text = L.T(
            $"已请求将输出 [{lower.Index}] ({lower.Width}×{lower.Height}) 向上对齐至 {targetW}×{targetH} (EwaLanczosSharp)。",
            $"Requested EwaLanczosSharp upscale alignment of output [{lower.Index}] ({lower.Width}×{lower.Height}) to {targetW}×{targetH}.");
    }

    private void OnCompareCopyShiftClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var sx = _compareShiftX;
        var sy = _compareShiftY;
        var lines = new List<string>(2);
        var cur = "clip";
        if (offsetB > 0)
        {
            lines.Add($"aligned = {cur}[{offsetB}:]");
            cur = "aligned";
        }
        else if (offsetB < 0)
        {
            lines.Add($"aligned = {cur}[0] * {-offsetB} + {cur}");
            cur = "aligned";
        }
        if (Math.Abs(sx) >= 0.001f || Math.Abs(sy) >= 0.001f)
        {
            lines.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"aligned = {cur}.resize.Bicubic(src_left={sx:0.###}, src_top={sy:0.###})"));
        }
        if (lines.Count == 0 || Clipboard is null) return;
        var snippet = string.Join(Environment.NewLine, lines);
        await Clipboard.SetTextAsync(snippet);
        StatusText.Text = L.T("已复制对齐代码片段到剪贴板。", "Copied alignment snippet to clipboard.");
    }, L.T("复制对齐代码失败", "Failed to copy alignment snippet"));

    private void OnCompareAlignClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (!_worker.IsRunning || _outputs.Count < 2)
        {
            StatusText.Text = L.T("需要 2 路实时输出 (A 与 B) 才能运行自动对齐。", "Need 2 live outputs (A and B) to run auto-alignment.");
            return;
        }
        if ((CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outAIdx
            || (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outBIdx)
        {
            StatusText.Text = L.T("请选择两路实时输出（非固定快照）进行自动对齐。", "Select two live outputs (not pinned snapshot) to align.");
            return;
        }

        CompareAlignButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            StatusText.Text = L.T("正在估算时间偏移与 0.05px 亚像素位移（最高 ±240 帧）...", "Estimating temporal offset & 0.05px subpixel shift (up to ±240f)...");
            var res = await _worker.AlignClipsAsync(outAIdx, outBIdx, _currentFrame, maxTemporalOffset: 240, maxSpatialShift: 12, cts.Token);
            if (_isClosing) return;

            _suppressUiEvents = true;
            try { CompareOffsetBBox.Value = res.FrameOffsetB; }
            finally { _suppressUiEvents = false; }

            _compareShiftX = res.ShiftX;
            _compareShiftY = res.ShiftY;
            SyncCompareShiftBoxes();
            UpdateCompareShiftResetButton();
            UpdateApplyShiftVisibility();
            var driftTag = Math.Abs(res.DriftFramesPer1000) >= 0.05
                ? L.T($" · 漂移 {res.DriftFramesPer1000:+0.##;-0.##} 帧/千帧", $" · drift {res.DriftFramesPer1000:+0.##;-0.##}f/1kf")
                : string.Empty;
            StatusText.Text = L.T(
                $"对齐完成 ({res.ElapsedMs:F1} ms) · ΔB={res.FrameOffsetB}，位移=({_compareShiftX:F2}, {_compareShiftY:F2}){driftTag} · MAE {res.MaeBefore:F2} → {res.MaeAfter:F2}",
                $"Aligned in {res.ElapsedMs:F1} ms · ΔB={res.FrameOffsetB}, shift=({_compareShiftX:F2}, {_compareShiftY:F2}){driftTag} · MAE {res.MaeBefore:F2} → {res.MaeAfter:F2}");
            ScheduleActiveFrameRender();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = L.T("已取消自动对齐。", "Clip alignment cancelled.");
        }
        catch (Exception ex)
        {
            ReportError(L.T("自动对齐失败", "Clip alignment failed"), ex.Message);
        }
        finally
        {
            EndOperation(cts);
            UpdateContextualControls();
        }
    }, L.T("自动对齐失败", "Clip alignment failed"));

    private void OnCompareResetShiftClicked(object? sender, RoutedEventArgs e)
    {
        _compareShiftX = 0;
        _compareShiftY = 0;
        SyncCompareShiftBoxes();
        CompareResetShiftButton.IsVisible = false;
        UpdateApplyShiftVisibility();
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
        UpdateContextualControls();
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

    private void OnWipeHandleCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _draggingWipe = false;
    }

    private void OnBlinkManualFlipClicked(object? sender, RoutedEventArgs e)
    {
        _blinkShowB = !_blinkShowB;
        BlinkToggleSlotButton.Content = _blinkShowB ? L.T("显示: B", "Show: B") : L.T("显示: A", "Show: A");
        ScheduleActiveFrameRender();
    }

    private void OnBlinkAutoToggled(object? sender, RoutedEventArgs e)
    {
        if (BlinkAutoToggle.IsChecked == true) _blinkTimer.Start();
        else _blinkTimer.Stop();
    }

    private void UpdateCompareUiVisibility()
    {
        var comparing = _compareMode != "single";
        OutputSelectorComboBox.IsEnabled = !comparing;
        ToolTip.SetTip(OutputSelectorComboBox, comparing
            ? L.T("对比模式已开启 — 请在对比栏切换 Slot A / Slot B", "Compare mode active — use Slot A / B in Compare Bar")
            : L.T("输出槽位 (数字键 0-9)", "Output slot (0-9 keys)"));
        CompareBarBorder.IsVisible = comparing && _deckState == 0;
        CompareOverlayLayer.IsVisible = comparing;
        PropsOnlyDiffsToggle.IsVisible = comparing;
        if (!comparing) PropsOnlyDiffsToggle.IsChecked = false;
        WipeControlsPanel.IsVisible = _compareMode == "wipe";
        WipeDividerHandle.IsVisible = _compareMode == "wipe";
        DiffControlsPanel.IsVisible = _compareMode == "difference";
        BlinkControlsPanel.IsVisible = _compareMode == "blink";
        UpdateSwapButtonState();
        UpdateContextualControls();
        UpdateFrameInfoHud();
        UpdateResponsiveViewportHuds();
        UpdateWipeHandlePosition(PreviewHost.CurrentDisplayRect);
    }

    private static bool IsHdrTransfer(int? transfer) => transfer is 16 or 18;

    private void UpdateContextualControls(FrameColorProps? renderedColor = null, FrameColorProps? renderedColorA = null)
    {
        var comparing = _compareMode != "single";
        var canCompare = _outputs.Count >= 2 || _hasPinnedSnapshot;
        var hasMultiOutputs = _outputs.Count >= 2;

        // 1. Compare segment buttons, Save-All-Outputs menu item, and Worst-Frame Scan card
        SegCompareWipe.IsEnabled = canCompare;
        SegCompareSbs.IsEnabled = canCompare;
        SegCompareDiff.IsEnabled = canCompare;
        SegCompareBlink.IsEnabled = canCompare;
        if (canCompare)
        {
            ToolTip.SetTip(SegCompareWipe, L.T("卷帘对比 (C 循环)", "Wipe compare (C to cycle)"));
            ToolTip.SetTip(SegCompareSbs, L.T("并排对比 (C 循环)", "Side-by-side compare (C to cycle)"));
            ToolTip.SetTip(SegCompareDiff, L.T("差异对比 (C 循环)", "Difference compare (C to cycle)"));
            ToolTip.SetTip(SegCompareBlink, L.T("闪烁对比 (C 循环 / Tab 瞬切)", "Blink compare (C to cycle / hold Tab)"));
        }
        else
        {
            var needCompareTip = L.T("需至少 2 路输出，或先将当前帧固定为对比 A", "Requires ≥2 outputs, or pin the current frame as Slot A first");
            ToolTip.SetTip(SegCompareWipe, needCompareTip);
            ToolTip.SetTip(SegCompareSbs, needCompareTip);
            ToolTip.SetTip(SegCompareDiff, needCompareTip);
            ToolTip.SetTip(SegCompareBlink, needCompareTip);
        }

        MenuSaveAllOutputsPngItem.IsVisible = hasMultiOutputs;
        WorstScanCardBorder.IsVisible = _outputs.Count > 0;
        var worstMetric = (WorstMetricComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "psnr";
        var isCambiMetric = string.Equals(worstMetric, "cambi", StringComparison.OrdinalIgnoreCase);
        WorstScanHeaderText.Text = hasMultiOutputs
            ? L.T("最差帧扫描 (A vs B)", "Worst-Frame Scan (A vs B)")
            : L.T("最差帧 / 色带扫描", "Worst-Frame / Banding Scan");
        if (_opCts is null)
        {
            ScanWorstButton.IsEnabled = hasMultiOutputs || isCambiMetric;
        }

        // Resolve Slot A / Slot B descriptors when comparing
        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var slotAPinned = comparing && Equals(tagA, "pinned") && _hasPinnedSnapshot;
        var outA = comparing && !slotAPinned
            ? (_outputs.FirstOrDefault(o => tagA is int ia && o.Index == ia) ?? _activeOutput)
            : null;
        var tagB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var outB = comparing
            ? (_outputs.FirstOrDefault(o => tagB is int ib && o.Index == ib) ?? _activeOutput)
            : _activeOutput;

        // 2. Compare Size Fit row & Auto Align availability
        var aW = slotAPinned ? _pinnedWidth : (outA?.Width ?? 0);
        var aH = slotAPinned ? _pinnedHeight : (outA?.Height ?? 0);
        var bW = outB?.Width ?? 0;
        var bH = outB?.Height ?? 0;
        var resMismatch = comparing && aW > 0 && bW > 0 && (aW != bW || aH != bH);
        CompareSizeAlignRow.IsVisible = resMismatch;

        var canAutoAlign = comparing && !slotAPinned && hasMultiOutputs && outA is not null && outB is not null && outA.Index != outB.Index;
        CompareUpscaleAlignButton.IsVisible = resMismatch && canAutoAlign;
        if (_opCts is null)
        {
            CompareAlignButton.IsEnabled = canAutoAlign;
        }
        ToolTip.SetTip(CompareAlignButton, canAutoAlign
            ? L.T("自动检测时间偏移 ΔB 与亚像素位移", "Auto-detect temporal ΔB and subpixel spatial shift")
            : L.T("需要选择两路不同的实时输出（非固定快照）", "Requires two different live outputs (not a pinned snapshot)"));

        // 3. HDR controls (PQ=16 / HLG=18 only — completely no-op on SDR or pinned FP16 snapshot)
        var useCachedRenderMeta = renderedColor is null && outB is not null && _lastRenderedOutputIndex == outB.Index;
        var activeTransfer = renderedColor?.Transfer
            ?? (useCachedRenderMeta ? _lastRenderedTransfer : outB?.InitialColor.Transfer);
        var useCachedSlotAMeta = renderedColorA is null && outA is not null && _lastRenderedSlotAOutputIndex == outA.Index;
        var slotATransfer = renderedColorA?.Transfer
            ?? (useCachedSlotAMeta ? _lastRenderedSlotATransfer : outA?.InitialColor.Transfer);
        var slotAIsHdr = comparing && !slotAPinned && IsHdrTransfer(slotATransfer);
        var slotBIsHdr = IsHdrTransfer(activeTransfer);
        var anyHdr = slotAIsHdr || slotBIsHdr;

        var prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            HdrModeRow.IsVisible = anyHdr;
            if (!anyHdr && ToneMapComboBox.SelectedIndex != 0)
            {
                ToneMapComboBox.SelectedIndex = 0;
            }
            UpdateNitsVisibility();

            CompareSlotAHdrComboBox.IsVisible = comparing && slotAIsHdr;
            if (!CompareSlotAHdrComboBox.IsVisible && CompareSlotAHdrComboBox.SelectedIndex != 0)
            {
                CompareSlotAHdrComboBox.SelectedIndex = 0;
            }

            // 4. Plane View options & Alpha banner (strictly scoped to currently displayed slot(s))
            var prevFamily = _activePlaneFamily;
            var planeFamily = ResolveActivePlaneFamily(comparing, slotAPinned, outA, outB);
            UpdatePlaneLabels(planeFamily);
            var isGray = planeFamily == "gray";
            var hasAlpha = comparing
                ? (!slotAPinned && outA?.HasAlpha == true) || outB?.HasAlpha == true
                : _activeOutput?.HasAlpha == true;
            Plane1Item.IsVisible = !isGray;
            Plane2Item.IsVisible = !isGray;
            PlaneSplitItem.IsVisible = !isGray || hasAlpha;
            PlaneAlphaItem.IsVisible = hasAlpha;
            if (PlaneComboBox.SelectedItem is ComboBoxItem { IsVisible: false })
            {
                PlaneComboBox.SelectedIndex = 0;
            }
            UpdateSplitPlanesOverlayVisual(PreviewHost.CurrentDisplayRect);
            if (!string.Equals(prevFamily, planeFamily, StringComparison.Ordinal))
            {
                RefreshDiagnosticBadgeFromLastState();
            }
            AlphaBannerBorder.IsVisible = hasAlpha;
            if (!hasAlpha && _alphaMode != "none")
            {
                SetAlphaMode("none");
            }

            // 5. Chroma Upsampling (only applies to chroma-subsampled YUV, no-op for RGB / GRAY / YUV444)
            var hasSubsampling = comparing
                ? (!slotAPinned && outA is { } a && (a.SubsamplingW > 0 || a.SubsamplingH > 0))
                    || (outB is { } b && (b.SubsamplingW > 0 || b.SubsamplingH > 0))
                : _activeOutput is { } ao && (ao.SubsamplingW > 0 || ao.SubsamplingH > 0);
            ChromaRow.IsVisible = hasSubsampling;

            // 6. SAR Display Aspect Ratio (only meaningful when SAR != 1:1)
            var sar = renderedColor is not null
                ? VideoMetrics.ComputeSarRatio(renderedColor.SarNum, renderedColor.SarDen)
                : useCachedRenderMeta
                    ? _lastRenderedSar
                    : outB is not null
                        ? VideoMetrics.ComputeSarRatio(outB.InitialColor.SarNum, outB.InitialColor.SarDen)
                        : 1.0;
            var hasNonSquareSar = Math.Abs(sar - 1.0) >= 0.001;
            SarToggleButton.IsVisible = hasNonSquareSar;
            if (!hasNonSquareSar && SarToggleButton.IsChecked == true)
            {
                SarToggleButton.IsChecked = false;
                PreviewHost.SetSar(false, 1.0);
            }
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private void UpdateWipeHandlePosition(Rect displayRect)
    {
        if (_compareMode != "wipe" || displayRect.Width <= 0) return;
        var x = displayRect.X + displayRect.Width * _wipeSplitRatio - WipeDividerHandle.Width * 0.5;
        WipeDividerHandle.Margin = new Thickness(x, 0, 0, 0);
    }

    private void ScheduleActiveFrameRender()
    {
        if (_activeOutput is null || !_worker.IsRunning || _isClosing) return;
        _hasScheduledRender = true;
        var baseView = CurrentViewParams();
        var wantProps = PropsToggleButton.IsChecked == true && TabPropsButton.IsChecked == true;

        if (_compareMode == "single")
        {
            _renderScheduler.Schedule(new FrameRenderRequest(
                _activeOutput,
                _currentFrame,
                baseView,
                wantProps,
                Compare: null,
                IncludeHistogram: _showHistogram));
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
        var frameB = (uint)Math.Clamp((long)_currentFrame + offsetB, 0, Math.Max(0, (long)outB.NumFrames - 1));

        var slotAHdr = CompareSlotAHdrComboBox.IsVisible
            ? ((CompareSlotAHdrComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "inherit")
            : "inherit";
        var viewA = slotAHdr == "inherit" ? baseView : baseView with { ToneMapMode = slotAHdr };
        var viewB = Math.Abs(_compareShiftX) > 0.001f || Math.Abs(_compareShiftY) > 0.001f
            ? baseView with { SubpixelOffsetX = _compareShiftX, SubpixelOffsetY = _compareShiftY }
            : baseView;

        var diffStyle = (DiffStyleComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "absolute";
        var diffGain = float.TryParse((DiffGainComboBox.SelectedItem as ComboBoxItem)?.Tag as string, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 4.0f;
        var sizeAlign = (CompareSizeAlignComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "uniform_fit";

        var cmpParams = new CompareParams(_compareMode, (float)_wipeSplitRatio, diffStyle, diffGain, _blinkShowB, sizeAlign);

        var aW = slotAPinned ? _pinnedWidth : outA.Width;
        var aH = slotAPinned ? _pinnedHeight : outA.Height;
        var maxW = Math.Max(aW, outB.Width);
        var expectedW = _compareMode == "side_by_side" ? maxW * 2 : maxW;
        var expectedH = Math.Max(aH, outB.Height);

        var labelA = slotAPinned ? $"A: {L.T("[固定]", "[Pin]")} {_pinnedLabel}" : $"A: [{outA.Index}] {outA.Name} #{frameA}";
        var labelB = $"B: [{outB.Index}] {outB.Name} #{frameB}";

        _renderScheduler.Schedule(new FrameRenderRequest(
            outB,
            frameB,
            viewB,
            IncludeAllProps: wantProps,
            Compare: new CompareRenderSpec(
                slotAPinned, outA.Index, frameA, viewA,
                outB, frameB, viewB, cmpParams,
                expectedW, expectedH, labelA, labelB),
            IncludeHistogram: _showHistogram));
    }

    private async Task ExecuteRenderRequestAsync(FrameRenderRequest req, CancellationToken ct)
    {
        try
        {
            var output = req.Output;
            if (!_worker.IsRunning) return;

            bool useZeroCopy;
            bool resetExt;
            if (_interopInitialized)
            {
                useZeroCopy = _workerSupportsZeroCopy() && PreviewHost.SupportsZeroCopy;
                resetExt = useZeroCopy && PreviewHost.NeedsExternalSurfaceReset;
            }
            else
            {
                (useZeroCopy, resetExt) = await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await EnsureGpuInteropReadyAsync();
                    var zc = _workerSupportsZeroCopy() && PreviewHost.SupportsZeroCopy;
                    return (zc, zc && PreviewHost.NeedsExternalSurfaceReset);
                });
            }

            SharedFrameBuffer? shmArg = null;
            if (!useZeroCopy)
            {
                var needW = req.Compare?.ExpectedWidth ?? output.Width;
                var needH = req.Compare?.ExpectedHeight ?? output.Height;
                if (needW == 0) needW = _lastRenderedWidth > 0 ? _lastRenderedWidth : 3840u;
                if (needH == 0) needH = _lastRenderedHeight > 0 ? _lastRenderedHeight : 2160u;
                _shm.EnsureCapacity(checked((int)needW * (int)needH * 4));
                shmArg = _shm;
            }

            FrameRenderResult rendered;
            if (req.Compare is { } cmp)
            {
                rendered = await _worker.RenderCompareAsync(
                    cmp.SlotAPinned, cmp.OutputA, cmp.FrameA, cmp.ViewA,
                    cmp.OutputB.Index, cmp.FrameB, cmp.ViewB, cmp.Params,
                    useExternalSurface: useZeroCopy, shm: shmArg,
                    includeAllProps: req.IncludeAllProps, resetExternalSurface: resetExt,
                    includeHistogram: req.IncludeHistogram, ct: ct).ConfigureAwait(false);
            }
            else
            {
                rendered = await _worker.RenderFrameAsync(
                    output.Index, req.FrameNumber, req.View,
                    useExternalSurface: useZeroCopy, shm: shmArg,
                    includeAllProps: req.IncludeAllProps, resetExternalSurface: resetExt,
                    includeHistogram: req.IncludeHistogram, ct: ct).ConfigureAwait(false);
            }

            if (_isClosing) return;

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_isClosing) return;
                if (req.Compare is null && !ReferenceEquals(_activeOutput, output)) return;
                var w = (int)rendered.Width;
                var h = (int)rendered.Height;
                var dimsChanged = _lastRenderedWidth != rendered.Width || _lastRenderedHeight != rendered.Height;
                _lastRenderedWidth = rendered.Width;
                _lastRenderedHeight = rendered.Height;
                if (dimsChanged)
                {
                    if (!_tabHoldActive) ClampToolCoordinates(rendered.Width, rendered.Height);
                    if (req.Compare is null && _cropIsAbsolute) SetCropBoxes(_canonicalCrop);
                }

                if (rendered.ExternalSurface is { } ext)
                {
                    try
                    {
                        await PreviewHost.PresentExternalSurfaceAsync(ext);
                        if (_isClosing) return;
                        ViewportPlaceholder.IsVisible = false;
                    }
                    catch (Exception ex)
                    {
                        if (_isClosing) return;
                        PreviewHost.DisableZeroCopyFallback();
                        ReportError(L.T("GPU 共享显存导入失败，已自动切换为内存传输模式", "GPU zero-copy surface import failed — fell back to shared memory"), ex.Message);
                        ScheduleActiveFrameRender();
                        return;
                    }
                }
                else if (rendered.ShmBytesWritten == w * h * 4)
                {
                    PreviewHost.PresentShmFrame(_shm, w, h);
                    ViewportPlaceholder.IsVisible = false;
                }

                if (req.Compare is { } c)
                {
                    CompareBadgeAText.Text = c.LabelA;
                    CompareBadgeBText.Text = c.LabelB;
                    if (dimsChanged && _compareMode == "wipe")
                    {
                        UpdateWipeHandlePosition(PreviewHost.CurrentDisplayRect);
                    }
                }
                if (dimsChanged)
                {
                    var rect = PreviewHost.CurrentDisplayRect;
                    if (CropOverlay.IsVisible) UpdateCropOverlayVisual(rect);
                    if (_gridSize > 0) UpdateGridOverlayVisual(rect);
                    if (_lockedPipettePixel.HasValue) UpdatePipetteReticleVisual(rect);
                }
                UpdatePreviewMetrics(output, rendered, req.View, req.Compare);
                RefreshLockedPipette();
                RefreshPinnedLoupe();
            });
        }
        finally
        {
            Volatile.Write(ref _playbackFramePending, 0);
        }
    }

    private void UpdatePreviewMetrics(OutputDescriptor output, FrameRenderResult rendered, RenderViewParams view, CompareRenderSpec? compare)
    {
        var slotAIdx = compare is { SlotAPinned: false } cmpSlot ? cmpSlot.OutputA : (int?)null;
        var slotATransfer = rendered.ColorA?.Transfer;
        var sar = VideoMetrics.ComputeSarRatio(rendered.Color.SarNum, rendered.Color.SarDen);
        var contextualChanged = _lastRenderedOutputIndex != output.Index
            || _lastRenderedTransfer != rendered.Color.Transfer
            || Math.Abs(_lastRenderedSar - sar) >= 0.0005
            || _lastRenderedSlotAOutputIndex != slotAIdx
            || _lastRenderedSlotATransfer != slotATransfer;
        _lastRenderedOutputIndex = output.Index;
        _lastRenderedTransfer = rendered.Color.Transfer;
        _lastRenderedSar = sar;
        _lastRenderedSlotAOutputIndex = slotAIdx;
        _lastRenderedSlotATransfer = slotATransfer;
        _lastRenderedView = view;
        _lastRenderedCompare = compare;
        _lastRenderedColorProps = rendered.Color;
        _lastRenderedColorPropsA = rendered.ColorA;
        _lastRenderedFrameNumber = rendered.FrameNumber;
        if (contextualChanged)
        {
            UpdateContextualControls(rendered.Color, rendered.ColorA);
        }
        UpdateFrameInfoHud();
        PreviewHost.SetSar(SarToggleButton.IsVisible && SarToggleButton.IsChecked == true, sar);

        var isRgb = output.FormatName.StartsWith("RGB", StringComparison.OrdinalIgnoreCase);
        var colorSummary = VideoMetrics.FormatColorSummary(rendered.Color, rendered.Width, rendered.Height, isRgb);
        var pict = rendered.Color.PictType is { Length: > 0 } p ? $" · {p}" : string.Empty;
        var tc = VideoMetrics.FormatTimecode(rendered.FrameNumber, output.FpsNum, output.FpsDen);

        ColorMetricsText.Text = colorSummary;
        ToolTip.SetTip(ColorMetricsText, colorSummary);
        ToolTip.SetTip(FormatText, $"{output.FormatName} ({output.BitsPerSample}b) · {colorSummary}");
        FrameProgressText.Text = $"/ {(output.NumFrames > 0 ? output.NumFrames - 1 : 0)}{pict}";
        TimecodeText.Text = tc;
        ResolutionText.Text = $"{rendered.Width}×{rendered.Height}";
        FormatText.Text = $"{output.FormatName} ({output.BitsPerSample}b)";
        FpsText.Text = VideoMetrics.FormatFps(output.FpsNum, output.FpsDen);
        ToolTip.SetTip(ResolutionText, $"{rendered.Width}×{rendered.Height} · {rendered.GpuRenderMs:F2} ms / {rendered.TotalMs:F2} ms");
        if (_deckState == 2) UpdatePureRestoreLabel();

        UpdateDiagnosticBadge(view, compare, rendered.Color);

        int? detectedHdrTransfer = null;
        if (view.ToneMapMode == "passthrough" && rendered.Color.Transfer is 16 or 18)
        {
            detectedHdrTransfer = rendered.Color.Transfer;
        }
        else if (compare is { } hdrCmp && !hdrCmp.SlotAPinned && hdrCmp.ViewA.ToneMapMode == "passthrough")
        {
            var slotATr = rendered.ColorA?.Transfer ?? _outputs.FirstOrDefault(o => o.Index == hdrCmp.OutputA)?.InitialColor.Transfer;
            if (slotATr is 16 or 18)
            {
                detectedHdrTransfer = slotATr;
            }
        }

        if (detectedHdrTransfer is { } hdrTr && !_hdrSuggestDismissed)
        {
            var hdrKind = hdrTr == 16 ? "HDR10 (PQ)" : "HDR (HLG)";
            HdrSuggestText.Text = L.T(
                $"检测到 {hdrKind} 信号（当前为直通模式）",
                $"Detected {hdrKind} transfer (currently passthrough)");
            HdrSuggestBannerBorder.IsVisible = true;
        }
        else
        {
            HdrSuggestBannerBorder.IsVisible = false;
        }

        if (PropsToggleButton.IsChecked == true && TabPropsButton.IsChecked == true)
        {
            InspectorColorSummary.Text = colorSummary;
            _lastPropsB = rendered.Properties;
            _lastPropsA = rendered.PropertiesA ?? [];
            RefreshPropsDisplay();
        }
        UpdateSplitPlanesOverlayVisual(PreviewHost.CurrentDisplayRect);
        if (_showHistogram)
        {
            UpdateHistogramHud(rendered.Histogram);
        }
    }

    private void RefreshDiagnosticBadgeFromLastState()
    {
        var view = _lastRenderedView ?? CurrentViewParams();
        UpdateDiagnosticBadge(view, _lastRenderedCompare, _lastRenderedColorProps);
    }

    private void UpdateDiagnosticBadge(RenderViewParams view, CompareRenderSpec? compare, FrameColorProps? colorProps)
    {
        var badges = new List<string>(6);
        var hasResettable = false;
        if (HdrModeRow.IsVisible && view.ToneMapMode != "passthrough")
        {
            badges.Add($"HDR: {FormatToneMapBadge(view.ToneMapMode)} ({view.TargetPeakNits:0} nits)");
            hasResettable = true;
        }
        if (CompareSlotAHdrComboBox.IsVisible && compare is { } cmp && cmp.ViewA.ToneMapMode != "passthrough" && cmp.ViewA.ToneMapMode != view.ToneMapMode)
        {
            badges.Add($"A HDR: {FormatToneMapBadge(cmp.ViewA.ToneMapMode)} ({cmp.ViewA.TargetPeakNits:0} nits)");
            hasResettable = true;
        }
        if (view.PlaneMode != "color")
        {
            badges.Add(L.T($"平面: {FormatPlaneBadge(view.PlaneMode)}", $"Plane: {FormatPlaneBadge(view.PlaneMode)}"));
            hasResettable = true;
        }
        if (view.AlphaMode != "none")
        {
            badges.Add($"Alpha: {FormatAlphaBadge(view.AlphaMode)}");
            hasResettable = true;
        }
        if (view.DisplayFilter != "none")
        {
            var flt = FormatFilterBadge(view.DisplayFilter);
            var fltPrefix = L.T("滤镜", "Filter");
            badges.Add(view.DisplayFilter is "shadow_boost" or "edge_highlight" && view.FilterGain > 1.05f
                ? $"{fltPrefix}: {flt} ({view.FilterGain:0.#}×)"
                : $"{fltPrefix}: {flt}");
            hasResettable = true;
        }
        if (_gridSize > 0)
        {
            badges.Add(L.T($"网格: {_gridSize}×{_gridSize}", $"Grid: {_gridSize}×{_gridSize}"));
            hasResettable = true;
        }
        if (view.SeparateFields)
        {
            badges.Add(L.T("分场显示", "Separate Fields"));
            hasResettable = true;
        }
        if (colorProps is { } cp && VideoMetrics.IsDolbyVisionProfile5Likely(cp))
        {
            badges.Add("DV Profile 5 (IPTPQc2)");
        }

        DiagnosticBadgeBorder.IsVisible = badges.Count > 0;
        DiagnosticBadgeText.Text = string.Join(" · ", badges);
        ResetWysiwygBannerBtn.IsVisible = hasResettable;
        ViewActiveDot.IsVisible = hasResettable;
    }

    private static string FormatToneMapBadge(string mode) => mode switch
    {
        "nit_heatmap" => L.T("亮度热力图", "Nits Heatmap"),
        "bt2390" => "BT.2390",
        "mobius" => "Mobius",
        "reinhard" => "Reinhard",
        "clip" => "Clip",
        _ => mode
    };

    private string ResolveActivePlaneFamily(bool comparing, bool slotAPinned, OutputDescriptor? outA, OutputDescriptor? outB)
    {
        var hasYuv = false;
        var hasRgb = false;
        var hasGray = false;

        void Classify(OutputDescriptor? desc)
        {
            if (desc is null) return;
            if (desc.FormatName.StartsWith("RGB", StringComparison.OrdinalIgnoreCase)) hasRgb = true;
            else if (desc.FormatName.StartsWith("GRAY", StringComparison.OrdinalIgnoreCase)) hasGray = true;
            else hasYuv = true;
        }

        if (comparing)
        {
            if (!slotAPinned) Classify(outA);
            Classify(outB);
        }
        else
        {
            Classify(_activeOutput);
        }

        if (hasRgb && hasYuv) return "mixed";
        if (hasRgb) return "rgb";
        if (hasYuv) return "yuv";
        if (hasGray) return "gray";
        return "yuv";
    }

    private void UpdatePlaneLabels(string family)
    {
        _activePlaneFamily = family;
        switch (family)
        {
            case "rgb":
                Plane0Item.Content = L.T("R 通道", "R Channel");
                Plane1Item.Content = L.T("G 通道", "G Channel");
                Plane2Item.Content = L.T("B 通道", "B Channel");
                break;
            case "gray":
                Plane0Item.Content = L.T("Y (灰度)", "Y (Gray)");
                Plane1Item.Content = L.T("U (色度 Cb)", "U (Chroma Cb)");
                Plane2Item.Content = L.T("V (色度 Cr)", "V (Chroma Cr)");
                break;
            case "mixed":
                Plane0Item.Content = "Y / R";
                Plane1Item.Content = "U / G";
                Plane2Item.Content = "V / B";
                break;
            default:
                Plane0Item.Content = L.T("Y (亮度)", "Y (Luma)");
                Plane1Item.Content = L.T("U (色度 Cb)", "U (Chroma Cb)");
                Plane2Item.Content = L.T("V (色度 Cr)", "V (Chroma Cr)");
                break;
        }
    }

    private string FormatPlaneBadge(string mode) => (mode, _activePlaneFamily) switch
    {
        ("plane0", "rgb") => "R",
        ("plane1", "rgb") => "G",
        ("plane2", "rgb") => "B",
        ("plane0", "mixed") => "Y/R",
        ("plane1", "mixed") => "U/G",
        ("plane2", "mixed") => "V/B",
        ("plane0", _) => "Y",
        ("plane1", _) => "U",
        ("plane2", _) => "V",
        ("split_planes", "rgb") => "R|G|B",
        ("split_planes", "yuv") => "Y|U|V",
        ("split_planes", _) => "Split",
        ("alpha", _) => "Alpha",
        _ => mode
    };

    private static string FormatAlphaBadge(string mode) => mode switch
    {
        "checkerboard" => L.T("棋盘格", "Checker"),
        "mask_tint" => L.T("遮罩着色", "Mask Tint"),
        "alpha_plane" => L.T("Alpha 平面", "Alpha Plane"),
        _ => mode
    };

    private static string FormatFilterBadge(string filter) => filter switch
    {
        "legal_range_alert" => L.T("有限范围越界", "TV Range Alert"),
        "shadow_boost" => L.T("暗部提亮", "Shadow Boost"),
        "edge_highlight" => L.T("边缘高亮", "Edge Highlight"),
        "solar" => "Solarize",
        _ => filter
    };

    private void OnViewportPointerMoved(Point pos)
    {
        _lastViewportPointerPos = pos;
        if (LoupeToggleButton.IsChecked == true && !_pinnedLoupePixel.HasValue && LoupeHudBorder.IsVisible)
        {
            PositionFloatingLoupe(pos);
        }
    }

    private void OnViewportPixelClicked(uint x, uint y)
    {
        if (PipetteToggleButton.IsChecked == true)
        {
            _lockedPipettePixel = (x, y);
            PipetteUnlockBtn.IsVisible = true;
            UpdatePipetteReticleVisual(PreviewHost.CurrentDisplayRect);
            SchedulePipetteAt(x, y, isLocked: true);
            StatusText.Text = L.T($"已锁定吸管坐标 ({x}, {y})（右键或 Esc 解锁）", $"Pipette locked at ({x}, {y}) (Right-click or Esc to unlock)");
        }
        if (LoupeToggleButton.IsChecked == true)
        {
            _pinnedLoupePixel = (x, y);
            _pinnedLoupeAnchorPos = _lastViewportPointerPos;
            ScheduleLoupeAt(x, y, isPinned: true);
            PositionFloatingLoupe(_pinnedLoupeAnchorPos);
            StatusText.Text = L.T($"已固定放大镜 ({x}, {y})（右键或 Esc 取消）", $"Loupe pinned at ({x}, {y}) (Right-click or Esc to unpin)");
        }
    }

    private void OnViewportToolUnlockRequested()
    {
        if (_lockedPipettePixel.HasValue)
        {
            UnlockPipette();
        }
        if (_pinnedLoupePixel.HasValue)
        {
            UnpinLoupe();
        }
    }

    private void OnLoupeZoomWheelDelta(int delta)
    {
        var next = Controls.LoupeOverlay.StepZoom(_loupeZoom, delta);
        if (next == _loupeZoom) return;
        _loupeZoom = next;
        StatusText.Text = L.T($"放大镜倍率：{_loupeZoom}×", $"Loupe magnification: {_loupeZoom}×");
        RefreshActiveLoupe();
    }

    private void RefreshActiveLoupe()
    {
        if (LoupeToggleButton.IsChecked != true) return;
        if (_pinnedLoupePixel is { } p)
        {
            ScheduleLoupeAt(p.X, p.Y, isPinned: true);
            PositionFloatingLoupe(_pinnedLoupeAnchorPos);
        }
        else if (_lastHoveredPixel is { } h)
        {
            ScheduleLoupeAt(h.X, h.Y, isPinned: false);
            PositionFloatingLoupe(_lastViewportPointerPos);
        }
    }

    private (uint X, uint Y)? _lastHoveredPixel;

    private void UpdatePipetteReticleVisual(Rect displayRect)
    {
        var w = _lastRenderedWidth > 0 ? _lastRenderedWidth : (_activeOutput?.Width ?? 0);
        var h = _lastRenderedHeight > 0 ? _lastRenderedHeight : (_activeOutput?.Height ?? 0);
        if (_lockedPipettePixel is { } lp && PipetteToggleButton.IsChecked == true)
        {
            PipetteReticle.UpdateState(displayRect, w, h, lp.X, lp.Y, _compareMode == "side_by_side");
        }
        else
        {
            PipetteReticle.UpdateState(displayRect, 0, 0, null, null, false);
        }
    }

    private void PositionFloatingLoupe(Point anchor)
    {
        var canvasW = FloatingLoupeCanvas.Bounds.Width;
        var canvasH = FloatingLoupeCanvas.Bounds.Height;
        if (canvasW <= 0 || canvasH <= 0) return;

        var estW = Math.Max(LoupeHudBorder.Bounds.Width, Math.Max(LoupeView.Width + 14.0, 182.0));
        var estH = Math.Max(LoupeHudBorder.Bounds.Height, Math.Max(LoupeView.Height + 48.0, 212.0));
        var left = anchor.X + 18.0;
        var top = anchor.Y + 18.0;

        if (left + estW > canvasW - 8.0) left = anchor.X - estW - 18.0;
        if (top + estH > canvasH - 8.0) top = anchor.Y - estH - 18.0;

        left = Math.Clamp(left, 8.0, Math.Max(8.0, canvasW - estW - 8.0));
        top = Math.Clamp(top, 8.0, Math.Max(8.0, canvasH - estH - 8.0));
        Canvas.SetLeft(LoupeHudBorder, left);
        Canvas.SetTop(LoupeHudBorder, top);
    }

    private void RefreshLockedPipette()
    {
        if (_lockedPipettePixel is { } lp && PipetteToggleButton.IsChecked == true)
        {
            SchedulePipetteAt(lp.X, lp.Y, isLocked: true);
        }
    }

    private void RefreshPinnedLoupe()
    {
        if (_pinnedLoupePixel is { } ll && LoupeToggleButton.IsChecked == true)
        {
            ScheduleLoupeAt(ll.X, ll.Y, isPinned: true);
            PositionFloatingLoupe(_pinnedLoupeAnchorPos);
        }
    }

    private string CurrentCompareSizeAlign() =>
        (CompareSizeAlignComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "uniform_fit";

    private static bool TryMapCompareViewportToSlot(
        uint localX,
        uint localY,
        uint targetW,
        uint targetH,
        uint srcW,
        uint srcH,
        string sizeAlign,
        out uint sx,
        out uint sy)
    {
        sx = 0;
        sy = 0;
        if (srcW == 0 || srcH == 0 || targetW == 0 || targetH == 0) return false;
        if (srcW == targetW && srcH == targetH)
        {
            sx = Math.Min(localX, srcW - 1);
            sy = Math.Min(localY, srcH - 1);
            return true;
        }
        if (sizeAlign == "center_1to1")
        {
            var ox = ((int)targetW - (int)srcW) / 2;
            var oy = ((int)targetH - (int)srcH) / 2;
            var rx = (int)localX - ox;
            var ry = (int)localY - oy;
            if (rx < 0 || ry < 0 || rx >= (int)srcW || ry >= (int)srcH) return false;
            sx = (uint)rx;
            sy = (uint)ry;
            return true;
        }
        var scale = Math.Min((double)targetW / srcW, (double)targetH / srcH);
        var fitW = srcW * scale;
        var fitH = srcH * scale;
        var offX = (targetW - fitW) * 0.5;
        var offY = (targetH - fitH) * 0.5;
        var lx = (localX + 0.5) - offX;
        var ly = (localY + 0.5) - offY;
        if (lx < 0.0 || ly < 0.0 || lx > fitW || ly > fitH) return false;
        sx = (uint)Math.Clamp((int)Math.Floor((lx / fitW) * srcW), 0, (int)srcW - 1);
        sy = (uint)Math.Clamp((int)Math.Floor((ly / fitH) * srcH), 0, (int)srcH - 1);
        return true;
    }

    private void OnViewportPixelHovered(uint? x, uint? y)
    {
        var wantPipette = PipetteToggleButton.IsChecked == true;
        var wantLoupe = LoupeToggleButton.IsChecked == true;
        if (!wantPipette && !wantLoupe)
        {
            _lastHoveredPixel = x.HasValue && y.HasValue ? (x.Value, y.Value) : null;
            return;
        }
        if (_activeOutput is null || x is null || y is null)
        {
            _lastHoveredPixel = null;
            if (!_lockedPipettePixel.HasValue) PipetteHudBorder.IsVisible = false;
            if (!_pinnedLoupePixel.HasValue) LoupeHudBorder.IsVisible = false;
            return;
        }
        _lastHoveredPixel = (x.Value, y.Value);

        if (wantLoupe && !_pinnedLoupePixel.HasValue)
        {
            ScheduleLoupeAt(x.Value, y.Value, isPinned: false);
            PositionFloatingLoupe(_lastViewportPointerPos);
        }
        else if (!wantLoupe)
        {
            LoupeHudBorder.IsVisible = false;
        }

        if (wantPipette && !_lockedPipettePixel.HasValue)
        {
            SchedulePipetteAt(x.Value, y.Value, isLocked: false);
        }
        else if (!wantPipette)
        {
            PipetteHudBorder.IsVisible = false;
        }
    }

    private void ScheduleLoupeAt(uint x, uint y, bool isPinned)
    {
        var comparing = _compareMode != "single";
        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var slotAPinned = Equals(tagA, "pinned") && _hasPinnedSnapshot;
        var dual = comparing && _loupeDualMode;
        _loupeScheduler.Schedule(new LoupeRequest(
            x, y, _loupeZoom, dual, _compareMode, CurrentCompareSizeAlign(), slotAPinned, isPinned));
    }

    private void SchedulePipetteAt(uint x, uint y, bool isLocked)
    {
        if (_activeOutput is null) return;
        if (_compareMode == "single")
        {
            var w = Math.Max(1u, _activeOutput.Width);
            var h = Math.Max(1u, _activeOutput.Height);
            var vx = Math.Min(x, w - 1);
            var vy = Math.Min(y, h - 1);
            var px = vx;
            var py = vy;
            var plane = (PlaneComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "color";
            if (plane == "split_planes")
            {
                if (_activePlaneFamily == "gray")
                {
                    if (_activeOutput.HasAlpha && w > 2)
                    {
                        var midX = w >> 1;
                        var isRight = vx > midX;
                        var lx = isRight ? vx - midX - 1 : Math.Min(vx, Math.Max(midX, 1u) - 1);
                        var qw = isRight ? Math.Max(w - midX - 1, 1u) : Math.Max(midX, 1u);
                        px = Math.Min((uint)((ulong)lx * w / qw), w - 1);
                    }
                }
                else if (w > 2 && h > 2)
                {
                    var midX = w >> 1;
                    var midY = h >> 1;
                    var isRight = vx > midX;
                    var isBottom = vy > midY;
                    var lx = isRight ? vx - midX - 1 : Math.Min(vx, Math.Max(midX, 1u) - 1);
                    var ly = isBottom ? vy - midY - 1 : Math.Min(vy, Math.Max(midY, 1u) - 1);
                    var qw = isRight ? Math.Max(w - midX - 1, 1u) : Math.Max(midX, 1u);
                    var qh = isBottom ? Math.Max(h - midY - 1, 1u) : Math.Max(midY, 1u);
                    px = Math.Min((uint)((ulong)lx * w / qw), w - 1);
                    py = Math.Min((uint)((ulong)ly * h / qh), h - 1);
                }
            }
            _pipetteScheduler.Schedule(new PipetteRequest(
                CompareDual: false,
                OutputA: _activeOutput.Index, FrameA: _currentFrame, Ax: px, Ay: py, HasSlotA: true, SlotAPinned: false,
                OutputB: _activeOutput.Index, FrameB: _currentFrame, Bx: px, By: py, HasSlotB: false,
                ViewportX: vx, ViewportY: vy, IsLocked: isLocked,
                CompareMode: "single", SizeAlign: "uniform_fit"));
            return;
        }

        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var tagB = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag;
        var slotAPinned = Equals(tagA, "pinned") && _hasPinnedSnapshot;
        var outA = tagA is int ia ? _outputs.FirstOrDefault(o => o.Index == ia) ?? _activeOutput : _activeOutput;
        var outB = tagB is int ib ? _outputs.FirstOrDefault(o => o.Index == ib) ?? _activeOutput : _activeOutput;

        var aW = slotAPinned ? _pinnedWidth : outA.Width;
        var aH = slotAPinned ? _pinnedHeight : outA.Height;
        var bW = outB.Width;
        var bH = outB.Height;
        var maxW = Math.Max(1u, Math.Max(aW, bW));
        var maxH = Math.Max(1u, Math.Max(aH, bH));

        var localX = _compareMode == "side_by_side" && x >= maxW ? x - maxW : x;
        localX = Math.Min(localX, maxW - 1);
        var localY = Math.Min(y, maxH - 1);

        var sizeAlign = CurrentCompareSizeAlign();
        uint ax = localX;
        uint ay = localY;
        var hasA = !slotAPinned && TryMapCompareViewportToSlot(localX, localY, maxW, maxH, outA.Width, outA.Height, sizeAlign, out ax, out ay);
        var hasB = TryMapCompareViewportToSlot(localX, localY, maxW, maxH, outB.Width, outB.Height, sizeAlign, out var bx, out var by);

        var frameA = outA.NumFrames > 0 ? Math.Min(_currentFrame, outA.NumFrames - 1) : 0u;
        var offsetB = CompareOffsetBBox.Value is { } ob ? (long)ob : 0L;
        var frameB = (uint)Math.Clamp((long)_currentFrame + offsetB, 0, Math.Max(0, (long)outB.NumFrames - 1));

        _pipetteScheduler.Schedule(new PipetteRequest(
            CompareDual: true,
            OutputA: outA.Index, FrameA: frameA, Ax: ax, Ay: ay, HasSlotA: hasA, SlotAPinned: slotAPinned,
            OutputB: outB.Index, FrameB: frameB, Bx: bx, By: by, HasSlotB: hasB,
            ViewportX: localX, ViewportY: localY, IsLocked: isLocked,
            CompareMode: _compareMode, SizeAlign: sizeAlign));
    }

    private static string FormatPlaneValues(PixelSample sample, bool compact)
    {
        var parts = sample.Planes.Select(p => sample.IsFloat
            ? $"{p.Name}:{p.Raw:F4}"
            : (compact ? $"{p.Name}:{p.Raw:0}" : $"{p.Name}:{p.Raw:0} ({p.Normalized:F4})"));
        var s = string.Join(" ", parts);
        if (sample.Alpha is { } a) s += $" A:{a.Raw:0}";
        return s;
    }

    private async Task ExecutePipetteRequestAsync(PipetteRequest req, CancellationToken ct)
    {
        if (!_worker.IsRunning) return;

        string hudText;
        string detailText;
        var lockBadge = req.IsLocked ? $"{L.T("[锁定]", "[LOCK]")} " : string.Empty;

        if (!req.CompareDual)
        {
            var sample = await _worker.SamplePixelAsync(req.OutputA, req.FrameA, req.Ax, req.Ay, ct).ConfigureAwait(false);
            if (_isClosing) return;
            hudText = $"{lockBadge}({sample.X}, {sample.Y}) {sample.ColorFamily} {sample.BitsPerSample}b · {FormatPlaneValues(sample, compact: false)}";
            detailText = $"{hudText}\n{L.T($"第 {req.FrameA} 帧 · 输出 [{req.OutputA}]", $"Frame #{req.FrameA} · Output [{req.OutputA}]")}";
        }
        else
        {
            PixelSample? sampleA = null;
            if (req.HasSlotA && !req.SlotAPinned)
            {
                sampleA = await _worker.SamplePixelAsync(req.OutputA, req.FrameA, req.Ax, req.Ay, ct).ConfigureAwait(false);
            }
            PixelSample? sampleB = null;
            if (req.HasSlotB)
            {
                sampleB = await _worker.SamplePixelAsync(req.OutputB, req.FrameB, req.Bx, req.By, ct).ConfigureAwait(false);
            }
            if (_isClosing) return;

            var aStr = req.SlotAPinned
                ? L.T("固定快照", "Pinned")
                : (sampleA is not null ? FormatPlaneValues(sampleA, compact: true) : L.T("填充区", "pad"));
            var bStr = sampleB is not null ? FormatPlaneValues(sampleB, compact: true) : L.T("填充区", "pad");

            string deltaStr = string.Empty;
            if (sampleA is not null && sampleB is not null
                && sampleA.Planes.Count == sampleB.Planes.Count
                && sampleA.ColorFamily == sampleB.ColorFamily
                && sampleA.BitsPerSample == sampleB.BitsPerSample)
            {
                var deltas = new List<string>(sampleA.Planes.Count);
                for (var i = 0; i < sampleA.Planes.Count; i++)
                {
                    var d = sampleB.Planes[i].Raw - sampleA.Planes[i].Raw;
                    deltas.Add(sampleA.IsFloat ? $"{d:+0.0000;-0.0000;0}" : $"{d:+0;-0;0}");
                }
                deltaStr = $"  |  Δ({string.Join(", ", deltas)})";
            }

            hudText = $"{lockBadge}({req.ViewportX}, {req.ViewportY})  A[{aStr}]  B[{bStr}]{deltaStr}";
            detailText = $"{lockBadge}({req.ViewportX}, {req.ViewportY})\nA: {(sampleA is not null ? $"{sampleA.ColorFamily} {sampleA.BitsPerSample}b {FormatPlaneValues(sampleA, compact: false)}" : aStr)}\nB: {(sampleB is not null ? $"{sampleB.ColorFamily} {sampleB.BitsPerSample}b {FormatPlaneValues(sampleB, compact: false)}" : bStr)}"
                + (string.IsNullOrEmpty(deltaStr) ? string.Empty : $"\n{deltaStr.Trim()}");
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (PipetteToggleButton.IsChecked == true)
            {
                PipetteHudText.Text = hudText;
                PipetteHudBorder.IsVisible = true;
                PipetteDetailBox.Text = detailText;
                PipetteInspectorBorder.IsVisible = true;
            }
        });
    }

    private async Task ExecuteLoupeRequestAsync(LoupeRequest req, CancellationToken ct)
    {
        if (!_worker.IsRunning) return;
        var radius = Controls.LoupeOverlay.RadiusForZoom(req.Zoom);
        var isYuv420 = _activeOutput is { SubsamplingW: 1, SubsamplingH: 1 };
        var pinTag = req.IsPinned ? $"{L.T("[固定]", "[PIN]")} " : string.Empty;

        var halfW = _lastRenderedWidth >= 2 ? _lastRenderedWidth / 2 : 0u;
        var displayX = req.CompareMode == "side_by_side" && halfW > 0 && req.X >= halfW ? req.X - halfW : req.X;

        if (req.DualCompare)
        {
            var dual = await _worker.SampleComparePatchesAsync(
                req.X, req.Y, radius, req.CompareMode, req.SizeAlign, req.SlotAPinned, ct).ConfigureAwait(false);
            if (_isClosing) return;

            var ca = dual.CenterA;
            var cb = dual.CenterB;
            var dr = cb[0] - ca[0];
            var dg = cb[1] - ca[1];
            var db = cb[2] - ca[2];
            var footer = $"{pinTag}({displayX}, {req.Y}) · {req.Zoom}×\nA({ca[0]},{ca[1]},{ca[2]})  B({cb[0]},{cb[1]},{cb[2]})  Δ({dr:+0;-0;0},{dg:+0;-0;0},{db:+0;-0;0})";

            Dispatcher.UIThread.Post(() =>
            {
                if (LoupeToggleButton.IsChecked == true)
                {
                    LoupeView.UpdateDualPatches((int)dual.Width, (int)dual.Height, dual.RgbaA, dual.RgbaB, req.Zoom, (int)displayX, (int)req.Y, isYuv420);
                    LoupeCoordText.Text = footer;
                    LoupeHudBorder.IsVisible = true;
                    PositionFloatingLoupe(req.IsPinned ? _pinnedLoupeAnchorPos : _lastViewportPointerPos);
                }
            });
            return;
        }

        var patch = await _worker.SamplePatchAsync(req.X, req.Y, radius, ct).ConfigureAwait(false);
        if (_isClosing) return;

        var centerIdx = (int)((patch.Height / 2) * patch.Width + (patch.Width / 2)) * 4;
        var rgbStr = centerIdx + 2 < patch.Rgba.Length
            ? $"\nRGB({patch.Rgba[centerIdx]}, {patch.Rgba[centerIdx + 1]}, {patch.Rgba[centerIdx + 2]})"
            : string.Empty;
        var singleFooter = $"{pinTag}({displayX}, {req.Y}) · {req.Zoom}×{rgbStr}";

        Dispatcher.UIThread.Post(() =>
        {
            if (LoupeToggleButton.IsChecked == true)
            {
                LoupeView.UpdateSinglePatch((int)patch.Width, (int)patch.Height, patch.Rgba, req.Zoom, (int)displayX, (int)req.Y, isYuv420);
                LoupeCoordText.Text = singleFooter;
                LoupeHudBorder.IsVisible = true;
                PositionFloatingLoupe(req.IsPinned ? _pinnedLoupeAnchorPos : _lastViewportPointerPos);
            }
        });
    }

    private void ReportError(string prefix, string message)
    {
        StatusText.Text = $"{prefix}: {message.Split('\n', 2)[0]}";
        ErrorReported?.Invoke(prefix, message);
    }
}
