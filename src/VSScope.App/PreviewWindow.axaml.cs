using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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

    private readonly WorkerClient _worker;
    private readonly SharedFrameBuffer _shm;
    private readonly Func<bool> _workerSupportsZeroCopy;
    private readonly LatestWinsScheduler<FrameRenderRequest> _renderScheduler;
    private readonly LatestWinsScheduler<PipetteRequest> _pipetteScheduler;
    private readonly LatestWinsScheduler<LoupeRequest> _loupeScheduler;
    private readonly DispatcherTimer _playbackTimer = new();
    private readonly Stopwatch _playbackClock = new();
    private readonly DispatcherTimer _blinkTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly ComparisonBasket _basket = new();
    private readonly List<SceneRange> _sceneRanges = [];
    private readonly List<ChapterEntry> _chapters = [];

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
    private bool _suppressUiEvents = true;
    private bool _isPlaying;
    private bool _isClosing;
    private bool _isFullscreen = true;
    private WindowState _restoreWindowState = WindowState.Maximized;
    private bool _interopInitialized;
    private bool _tabHoldActive;
    private string? _tabHoldPrevMode;
    private bool _tabHoldPrevBlinkB;
    private bool _zHoldTempLoupe;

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
    private string _documentTitle = "script.vpy";
    private ComparisonNamingOptions _namingOptions = new(ComparisonNamingRule.DefaultTemplate);
    private string? _lastSlowPicsUrl;
    private string _alphaMode = "none";
    private DirtyEdgeReport? _lastDirtyEdgeReport;
    private IReadOnlyList<FramePropertyEntry> _lastPropsB = [];
    private IReadOnlyList<FramePropertyEntry> _lastPropsA = [];
    private uint? _renamingChapterFrame;
    private CancellationTokenSource? _opCts;

    public event Action? ReloadRequested;
    public event Action? FocusEditorRequested;
    public event Action? SettingsRequested;
    public event Action<string>? SnippetInsertRequested;
    public event Action<uint>? InsertFrameNumberRequested;
    public event Action<int, CropRect, bool, uint, uint>? SmartCropRequested;
    public event Action<int, DirtyEdgeReport>? SmartRepairRequested;
    public event Action<int, IReadOnlyList<SceneRange>>? SmartRangesRequested;
    public event Action<int, int, float, float>? SmartAlignmentRequested;
    public event Action<ComparisonNamingOptions>? NamingOptionsChanged;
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
        RestorePreviewGeometry(initialSettings);
        _suppressUiEvents = false;
        ApplySettings(initialSettings);
        ApplyLocalization();
        StatusText.Text = L.T("就绪", "Ready");
        L.LanguageChanged += OnLanguageChanged;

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
        PreviewHost.DisplayRectChanged += rect =>
        {
            UpdateWipeHandlePosition(rect);
            UpdateCropOverlayVisual(rect);
            UpdateGridOverlayVisual(rect);
            UpdateZoomButtonText();
        };
        CropOverlay.CropDragged += crop =>
        {
            SetCropBoxes(crop);
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
            PersistCurrentSession();
        };

        _playbackTimer.Tick += OnPlaybackTick;
        _blinkTimer.Tick += (_, _) =>
        {
            _blinkShowB = !_blinkShowB;
            BlinkToggleSlotButton.Content = _blinkShowB ? L.T("显示: B", "Show: B") : L.T("显示: A", "Show: A");
            ScheduleActiveFrameRender();
        };

        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnFileDropped, RoutingStrategies.Tunnel);
        KeyDown += OnWindowKeyDown;
        KeyUp += OnWindowKeyUp;
        Deactivated += (_, _) => CancelHoldStates();
        PropertyChanged += (_, ev) =>
        {
            if (ev.Property == WindowStateProperty && WindowState != WindowState.Minimized)
            {
                _isFullscreen = WindowState == WindowState.FullScreen;
            }
        };
        Opened += (_, _) => RunSafe(async () =>
        {
            ApplyFullscreenPresentation(true, recordRestoreState: false);
            PreviewHost.Focus();
            await EnsureGpuInteropReadyAsync();
            if (_activeOutput is not null)
            {
                ScheduleActiveFrameRender();
            }
        }, L.T("预览初始化失败", "Preview initialization failed"));
        Closed += (_, _) =>
        {
            _isClosing = true;
            PersistCurrentSession();
            L.LanguageChanged -= OnLanguageChanged;
            if (!_isFullscreen && WindowState == WindowState.Normal)
            {
                GeometryChanged?.Invoke(Width, Height, Position.X, Position.Y);
            }
            if (_opCts is { } cts)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
                _opCts = null;
            }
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

    private void RestorePreviewGeometry(AppSettings s)
    {
        if (s.PreviewWidth is >= 920 and <= 3840) Width = s.PreviewWidth.Value;
        if (s.PreviewHeight is >= 580 and <= 2160) Height = s.PreviewHeight.Value;
        if (s.PreviewX is { } px && s.PreviewY is { } py && px > -1920 && px < 7680 && py > -1080 && py < 4320)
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
        if (!_isClosing) ApplyLocalization();
    });

    private void ApplyLocalization()
    {
        ViewportPlaceholder.Text = L.T("按 F5 运行脚本，或直接拖入视频 / .vpy 文件", "Press F5 to evaluate script or drop a video / .vpy file");
        AlphaOffBtn.Content = L.T("关闭", "Off");
        AlphaCheckerBtn.Content = L.T("棋盘格", "Checker");
        AlphaTintBtn.Content = L.T("蒙版着色", "Mask Tint");
        AlphaPlaneBtn.Content = L.T("Alpha 平面", "Alpha Plane");
        ResetWysiwygBannerBtn.Content = L.T("恢复严格 WYSIWYG", "Reset WYSIWYG");
        ExitPreviewLabel.Text = L.T("退出", "Exit");
        ToolTip.SetTip(ShortcutsBtn, L.T("快捷键速查 (F1)", "Keyboard shortcuts (F1)"));
        ToolTip.SetTip(ExitPreviewBtn, L.T("关闭预览并返回编辑器 (Esc)", "Close preview and return to editor (Esc)"));

        TabPropsButton.Content = L.T("帧属性", "Props");
        TabBasketButton.Content = L.T("对比篮", "Basket");
        TabScenesButton.Content = L.T("区间", "Scenes");
        PropsSearchBox.Watermark = L.T("过滤属性...", "Filter props...");
        PropsOnlyDiffsToggle.Content = L.T("仅差异", "Diffs");
        ToolTip.SetTip(PropsOnlyDiffsToggle, L.T("仅显示 Slot A 与 Slot B 存在差异的帧属性", "Show only property differences between Slot A and Slot B"));
        PropsCopyBtn.Content = L.T("复制", "Copy");
        ToolTip.SetTip(PropsCopyBtn, L.T("复制当前可见的帧属性", "Copy visible frame properties"));

        BasketAddBtn.Content = L.T("+ 收藏帧 (B)", "+ Bookmark (B)");
        SmartSampleButton.Content = L.T("智能抽帧...", "Sample...");
        ToolTip.SetTip(SmartSampleButton, L.T("按常规/暗场/亮场自动抽帧到对比篮", "Smart sample Normal/Dark/Light frames into Basket"));
        BasketClearBtn.Content = L.T("清空", "Clear");
        ScanWorstButton.Content = L.T("扫描最差帧 (A vs B)", "Scan Worst (A vs B)");
        ToolTip.SetTip(ScanWorstButton, L.T("在 Slot A 和 Slot B 之间采样定位 PSNR 最低的帧", "Sample frames between Slot A and Slot B to locate lowest-PSNR frames"));
        ToolTip.SetTip(ClearWorstFramesBtn, L.T("清空最差帧扫描列表", "Clear worst-frame scan list"));
        ExportBasketButton.Content = L.T("导出 / slow.pics...", "Export / slow.pics...");
        QuickPngsBtn.Content = "PNGs";
        ToolTip.SetTip(QuickPngsBtn, L.T("按当前命名规则快速批量导出 PNG", "Quick export PNG pack using current naming rule"));
        CopySlowPicsUrlButton.Content = L.T("复制链接", "Copy URL");
        OpenSlowPicsUrlButton.Content = L.T("打开 slow.pics", "Open slow.pics");

        SceneMarkInBtn.Content = L.T("起点 In", "Mark In");
        SceneMarkOutBtn.Content = L.T("终点 Out", "Mark Out");
        SceneClearBtn.Content = L.T("清空", "Clear");
        InsertRangesBtn.Content = L.T("写入脚本", "Insert ranges");
        CopyRangesBtn.Content = L.T("复制区间", "Copy ranges");
        CopyZonesBtn.Content = L.T("复制 Zones", "Copy Zones");
        CopyAv1anZonesBtn.Content = "Av1an Zones";

        CropRelItem.Content = L.T("相对 (Rel)", "Relative");
        CropAbsItem.Content = L.T("绝对 (Abs)", "Absolute");
        CropAutoDetectButton.Content = L.T("检测黑边", "Auto Detect");
        CropScanEdgesButton.Content = L.T("扫描脏边", "Scan Edges");
        CropApplyRepairButton.Content = L.T("应用修复", "Apply Repair");
        CropAlignBtn.Content = L.T("对齐模数", "Align Mod");
        CropResetBtn.Content = L.T("重置", "Reset");
        UpdateCropInsertButtonLabel();

        CompareSlotAHdrInheritItem.Content = L.T("A: 跟随视图", "A: Same HDR");
        CompareSlotAHdrRawItem.Content = L.T("A: 直通", "A: Raw");
        ToolTip.SetTip(CompareSlotAHdrComboBox, L.T("Slot A 独立 HDR 色调映射", "Independent Slot A HDR Tone Mapping"));
        SwapCompareBtn.Content = L.T("交换 A↔B", "Swap A↔B");
        ToolTip.SetTip(CompareDeltaBLabel, L.T("Slot B 帧偏移量", "Frame offset for Slot B"));
        CompareAlignButton.Content = L.T("自动对齐", "Align");
        ToolTip.SetTip(CompareAlignButton, L.T("自动检测时间偏移 ΔB 与亚像素位移", "Auto-detect temporal ΔB and subpixel spatial shift"));
        CompareApplyShiftButton.Content = L.T("写入脚本", "Apply to Script");
        ToolTip.SetTip(CompareApplyShiftButton, L.T("将时间偏移 ΔB 与亚像素位移写入 Slot B 脚本", "Write detected temporal ΔB and subpixel shift into Slot B in editor"));
        ToolTip.SetTip(CompareResetShiftButton, L.T("重置空间对齐位移", "Reset spatial alignment shift"));
        WipeCenterBtn.Content = L.T("居中", "Center");
        DiffAbsItem.Content = L.T("绝对差值", "Absolute");
        DiffSignedItem.Content = L.T("有符号差", "Signed");
        DiffHeatItem.Content = L.T("热力图", "Heatmap");
        BlinkToggleSlotButton.Content = _blinkShowB ? L.T("显示: B", "Show: B") : L.T("显示: A", "Show: A");
        BlinkAutoToggle.Content = L.T("自动闪烁", "Auto Blink");

        LblOut.Text = L.T("输出", "Out");
        LblFrame.Text = L.T("帧", "Frame");
        LblZoom.Text = L.T("缩放", "Zoom");
        LblStep.Text = L.T("步进", "Step");
        ZoomFitMenuItem.Header = L.T("适应窗口 (Ctrl+0)", "Fit (Ctrl+0)");
        Zoom100MenuItem.Header = L.T("100% 物理 1:1 (Ctrl+1)", "100% 1:1 (Ctrl+1)");
        CancelOpButton.Content = L.T("取消", "Cancel");

        ToolTip.SetTip(FocusEditorBtn, L.T("回到脚本编辑器 (F6)", "Focus script editor (F6)"));
        ToolTip.SetTip(ReloadScriptBtn, L.T("热重载脚本 (F5)", "Hot-reload script from editor (F5)"));
        ToolTip.SetTip(SaveExportSplitBtn, L.T("保存参考 PNG (S) / 导出菜单", "Save reference PNG (S) / Export menu"));
        MenuSavePngItem.Header = L.T("保存参考 PNG (zimg)", "Save Reference PNG (zimg)");
        MenuCopyImgItem.Header = L.T("复制当前帧图像 (PNG)", "Copy Frame Image (PNG)");
        MenuInsertFrameItem.Header = L.T("插入当前帧号到编辑器", "Insert Frame # into Editor");
        MenuBookmarkItem.Header = L.T("收藏当前帧到对比篮", "Bookmark Frame to Basket");
        MenuPinSnapshotItem.Header = L.T("钉选当前显存快照到 Slot A", "Pin Snapshot to Slot A");

        ToolTip.SetTip(LoupeToggleButton, L.T("像素放大镜", "Pixel magnifier loupe"));
        ToolTip.SetTip(PipetteToggleButton, L.T("原生字节精确吸管", "Native bit-exact pixel pipette"));
        ToolTip.SetTip(CropToggleButton, L.T("交互拖边裁切 & 自动检测", "Interactive crop & Auto Detect"));
        ToolTip.SetTip(PinSnapshotButton, L.T("钉选当前显存快照到 Slot A", "Pin current VRAM snapshot to Slot A"));
        ToolTip.SetTip(PropsToggleButton, L.T("切换右侧检查器 (帧属性 / 对比篮 / 区间)", "Toggle Inspector (Props / Basket / Scenes)"));
        ToolTip.SetTip(FullscreenBtn, L.T("切换全屏 / 窗口模式 (F11)", "Toggle Fullscreen / Windowed (F11)"));
        ToolTip.SetTip(SettingsBtn, L.T("设置 (Ctrl+,)", "Settings (Ctrl+,)"));

        ChapterComboBox.PlaceholderText = L.T("章节", "Chapters");
        ToolTip.SetTip(ChapterComboBox, L.T("跳转章节 ([ / ])", "Jump to chapter ([ / ])"));
        ToolTip.SetTip(AddChapterBtn, L.T("在当前帧添加章节", "Add chapter at current frame"));
        ToolTip.SetTip(ChapterMoreBtn, L.T("章节操作", "Chapter actions"));
        MenuPrevChapterItem.Header = L.T("上一章节 ([)", "Previous Chapter ([)");
        MenuNextChapterItem.Header = L.T("下一章节 (])", "Next Chapter (])");
        MenuPrevKeyframeItem.Header = L.T("上一关键帧 I-Frame (Shift+←)", "Previous Keyframe (Shift+←)");
        MenuNextKeyframeItem.Header = L.T("下一关键帧 I-Frame (Shift+→)", "Next Keyframe (Shift+→)");
        MenuPrevSceneItem.Header = L.T("上一场景切点 (Alt+←)", "Previous Scene Cut (Alt+←)");
        MenuNextSceneItem.Header = L.T("下一场景切点 (Alt+→)", "Next Scene Cut (Alt+→)");
        MenuImportChaptersItem.Header = L.T("导入 OGM 章节...", "Import OGM Chapters...");
        MenuExportChaptersItem.Header = L.T("导出 OGM 章节...", "Export OGM Chapters...");
        MenuRenameChapterItem.Header = L.T("重命名当前章节...", "Rename Current Chapter...");
        MenuRemoveChapterItem.Header = L.T("删除当前章节", "Remove Current Chapter");
        ToolTip.SetTip(FirstFrameBtn, L.T("第一帧 (Home)", "First frame (Home)"));
        ToolTip.SetTip(StepBackBtn, L.T("上一帧 (←)", "Step back (Left)"));
        ToolTip.SetTip(PlayPauseButton, L.T("播放 / 暂停 (Space)", "Play / Pause (Space)"));
        ToolTip.SetTip(StepForwardBtn, L.T("下一帧 (→)", "Step forward (Right)"));
        ToolTip.SetTip(LastFrameBtn, L.T("最后一帧 (End)", "Last frame (End)"));
        ToolTip.SetTip(PlaybackSpeedDropDown, L.T("播放倍速与实时丢帧追赶", "Playback speed & real-time frame drop"));
        UpdatePlaybackDropFramesMenuText();

        ToolTip.SetTip(CompareModeDropDown, L.T("A/B 对比模式", "A/B Comparison mode"));
        MenuCompareSingle.Header = L.T("单视图", "Single");
        MenuCompareWipe.Header = L.T("卷帘分割", "Wipe (Split)");
        MenuCompareSbs.Header = L.T("并排对比", "Side-by-Side");
        MenuCompareDiff.Header = L.T("差异 / 热力图", "Difference / Heatmap");
        MenuCompareBlink.Header = L.T("闪烁对比", "Blink");
        SetCompareMode(_compareMode);

        ViewMenuDropDown.Content = L.T("视图", "View");
        ToolTip.SetTip(ViewMenuDropDown, L.T("HDR 色调映射、平面、诊断滤镜、色度核、SAR 与分场", "HDR Tone Map, Plane, Diagnostic Filter, Chroma, SAR, Fields"));
        LblViewHeader.Text = L.T("视图与诊断", "View & Diagnostics");
        LblHdrMode.Text = L.T("HDR 模式", "HDR Mode");
        HdrRawItem.Content = L.T("直通 (WYSIWYG)", "Raw (WYSIWYG)");
        HdrNitMapItem.Content = L.T("亮度热力图", "Nit Map");
        LblTargetPeak.Text = L.T("目标峰值", "Target Peak");
        LblPlane.Text = L.T("平面视图", "Plane");
        PlaneColorItem.Content = L.T("彩色", "Color");
        Plane0Item.Content = L.T("平面 0 (Y/R)", "Plane 0");
        Plane1Item.Content = L.T("平面 1 (U/G)", "Plane 1");
        Plane2Item.Content = L.T("平面 2 (V/B)", "Plane 2");
        PlaneAlphaItem.Content = L.T("Alpha 通道", "Alpha");
        LblFilter.Text = L.T("诊断滤镜", "Filter");
        FilterOffItem.Content = L.T("关闭 (WYSIWYG)", "Off (WYSIWYG)");
        FilterLegalItem.Content = L.T("合法范围告警", "Legal Range Alert");
        LblFilterGain.Text = L.T("滤镜增益", "Filter Gain");
        LblGridOverlay.Text = L.T("网格叠加", "Grid Overlay");
        GridOffItem.Content = L.T("关闭", "Off");
        LblChroma.Text = L.T("色度核", "Chroma");
        SarToggleButton.Content = L.T("应用 SAR 显示宽高比", "Apply SAR display aspect ratio");
        FieldsToggleButton.Content = L.T("GPU 隔行分场显示", "Separate interlaced fields (GPU)");
        ResetWysiwygFlyoutBtn.Content = L.T("恢复严格 WYSIWYG", "Reset Strict WYSIWYG");

        LblRenameChapter.Text = L.T("重命名章节", "Rename Chapter");
        SaveRenameChapterBtn.Content = L.T("保存", "Save");
        CancelRenameChapterBtn.Content = L.T("取消", "Cancel");

        UpdateZoomButtonText();
        UpdateCompareUiVisibility();
    }

    public void ApplySettings(AppSettings settings)
    {
        _ditherMode = settings.DitherMode;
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
        ScheduleActiveFrameRender();
    }

    public async Task EnsureGpuInteropReadyAsync()
    {
        if (_interopInitialized) return;
        await PreviewHost.InitializeGpuInteropAsync();
        _interopInitialized = true;
    }

    public void UpdateOutputs(
        IReadOnlyList<OutputDescriptor> outputs,
        int preferredOutputIndex,
        uint preferredFrame,
        string? titleHint,
        bool enableCompareWipe = false,
        string? sessionScriptPath = null,
        bool preserveSessionBinding = false)
    {
        StopPlayback();
        CancelHoldStates();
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
            StatusText.Text = L.T("脚本求值完成，但没有视频输出。", "Script evaluated with 0 video outputs.");
            return;
        }

        _activeOutput = outputs.FirstOrDefault(o => o.Index == preferredOutputIndex) ?? outputs[0];
        _lastRenderedWidth = _activeOutput.Width;
        _lastRenderedHeight = _activeOutput.Height;
        _currentFrame = preferredFrame;
        if (sessionChanged && _sessionScriptPath is not null)
        {
            RestoreSessionForScript(_sessionScriptPath);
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
        Title = string.IsNullOrWhiteSpace(titleHint)
            ? $"[{_activeOutput.Index}] {_activeOutput.Name} — VSScope Preview"
            : $"{titleHint} — VSScope Preview";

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
        ScheduleActiveFrameRender();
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
        _activeOutput = null;
        _hasPinnedSnapshot = false;
        _compareShiftX = 0;
        _compareShiftY = 0;
        CompareResetShiftButton.IsVisible = false;
        WorstFramesListPanel.Children.Clear();
        WorstFramesScroll.IsVisible = false;
        PreviewHost.ResetSurface();
        StatusText.Text = L.T("正在重启 Worker...", "Worker restarting...");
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
            FrameNumberBox.Focus();
            return;
        }
        if (ctrl && e.Key == Key.S)
        {
            e.Handled = true;
            RunSafe(ExportCurrentFramePngAsync, L.T("导出 PNG 失败", "PNG export failed"));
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

        if (FrameNumberBox.IsKeyboardFocusWithin
            || StepSizeBox.IsKeyboardFocusWithin
            || CompareOffsetBBox.IsKeyboardFocusWithin
            || CropLeftBox.IsKeyboardFocusWithin
            || CropRightBox.IsKeyboardFocusWithin
            || CropTopBox.IsKeyboardFocusWithin
            || CropBottomBox.IsKeyboardFocusWithin
            || ChapterRenameBox.IsKeyboardFocusWithin
            || PropsSearchBox.IsKeyboardFocusWithin
            || e.Source is TextBox)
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
                RunSafe(ExportCurrentFramePngAsync, L.T("导出 PNG 失败", "PNG export failed"));
                break;
            case Key.B when noMods:
                e.Handled = true;
                BookmarkCurrentFrame();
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
                e.Handled = true;
                if (_compareMode != "single") BeginTabHoldFlip();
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
            case Key.A when !ctrl && !alt && _activeOutput?.HasAlpha == true:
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
                if (!_zHoldTempLoupe && LoupeToggleButton.IsChecked != true)
                {
                    _zHoldTempLoupe = true;
                    LoupeToggleButton.IsChecked = true;
                    OnLoupeToggled(null, new RoutedEventArgs());
                }
                break;
            case Key.OemOpenBrackets when noMods:
                e.Handled = true;
                JumpToPreviousChapter();
                break;
            case Key.OemCloseBrackets when noMods:
                e.Handled = true;
                JumpToNextChapter();
                break;
            case >= Key.D0 and <= Key.D9 when !ctrl && !alt:
                var digit = e.Key - Key.D0;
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
        else if (e.Key == Key.Z && _zHoldTempLoupe)
        {
            e.Handled = true;
            _zHoldTempLoupe = false;
            LoupeToggleButton.IsChecked = false;
            OnLoupeToggled(null, new RoutedEventArgs());
        }
    }

    private void CancelHoldStates()
    {
        if (_tabHoldActive) EndTabHoldFlip();
        if (_zHoldTempLoupe)
        {
            _zHoldTempLoupe = false;
            LoupeToggleButton.IsChecked = false;
            OnLoupeToggled(null, new RoutedEventArgs());
        }
    }

    private void HandleEscapeKey()
    {
        if (_opCts is { } activeOp)
        {
            try { activeOp.Cancel(); } catch { }
            StatusText.Text = L.T("正在取消操作...", "Cancelling operation...");
            return;
        }
        if (ChapterRenamePanel.IsVisible)
        {
            CancelChapterRename();
            return;
        }
        if (FrameNumberBox.IsKeyboardFocusWithin
            || StepSizeBox.IsKeyboardFocusWithin
            || CompareOffsetBBox.IsKeyboardFocusWithin
            || CropLeftBox.IsKeyboardFocusWithin
            || CropRightBox.IsKeyboardFocusWithin
            || CropTopBox.IsKeyboardFocusWithin
            || CropBottomBox.IsKeyboardFocusWithin
            || PropsSearchBox.IsKeyboardFocusWithin)
        {
            PreviewHost.Focus();
            return;
        }
        if (PipetteToggleButton.IsChecked == true)
        {
            PipetteToggleButton.IsChecked = false;
            OnPipetteToggled(null, new RoutedEventArgs());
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
            StatusText.Text = L.T("需要至少 2 路输出或先钉选快照才能开启对比模式。", "Need at least 2 outputs or a pinned snapshot to enter compare mode.");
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
        if (_tabHoldActive || _compareMode == "single") return;
        _tabHoldActive = true;
        _tabHoldPrevMode = _compareMode;
        _tabHoldPrevBlinkB = _blinkShowB;
        _blinkTimer.Stop();
        WipeDividerHandle.IsVisible = false;
        _compareMode = "blink";
        _blinkShowB = !_tabHoldPrevBlinkB;
        if (_tabHoldPrevMode != "blink") _blinkShowB = true;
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
        var count = FilterComboBox.Items.Count;
        if (count <= 0) return;
        var cur = Math.Max(0, FilterComboBox.SelectedIndex);
        FilterComboBox.SelectedIndex = (cur + (reverse ? -1 : 1) + count) % count;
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
        if (WindowState == WindowState.Minimized)
        {
            ApplyFullscreenPresentation(_isFullscreen, recordRestoreState: false);
        }
        Activate();
    }

    private void OnToggleFullscreenClicked(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen() => ApplyFullscreenPresentation(!_isFullscreen, recordRestoreState: true);

    private void ApplyFullscreenPresentation(bool fullscreen, bool recordRestoreState)
    {
        _isFullscreen = fullscreen;
        if (_isFullscreen)
        {
            if (recordRestoreState && WindowState is not WindowState.FullScreen and not WindowState.Minimized)
            {
                _restoreWindowState = WindowState;
            }
            RootGrid.Margin = new Thickness(4);
            RootGrid.RowSpacing = 6;
            WindowState = WindowState.FullScreen;
        }
        else
        {
            RootGrid.Margin = new Thickness(8);
            RootGrid.RowSpacing = 8;
            WindowState = _restoreWindowState == WindowState.FullScreen ? WindowState.Maximized : _restoreWindowState;
        }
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
                CompareOutputAComboBox.Items.Add(new ComboBoxItem { Content = $"📌 {_pinnedLabel}", Tag = "pinned" });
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
        _activeOutput = found;
        ActiveOutputChanged?.Invoke(found.Index);
        AlphaBannerBorder.IsVisible = found.HasAlpha;
        if (!found.HasAlpha)
        {
            SetAlphaMode("none");
            if (Equals((PlaneComboBox.SelectedItem as ComboBoxItem)?.Tag, "alpha"))
            {
                _suppressUiEvents = true;
                try { PlaneComboBox.SelectedIndex = 0; }
                finally { _suppressUiEvents = false; }
            }
        }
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
                : L.T("正在搜索 I 帧关键帧...", "Searching for I-frame keyframe...");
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
                StatusText.Text = isScene
                    ? L.T($"向该方向扫描 {res.ScannedFrames} 帧未发现场景切点。", $"No scene cut found within {res.ScannedFrames} frames.")
                    : L.T($"向该方向扫描 {res.ScannedFrames} 帧未发现 I 帧（源滤镜可能未写入 _PictType）。", $"No I-frame found within {res.ScannedFrames} frames (_PictType may be absent).");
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

    private void PersistCurrentSession()
    {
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
                Scenes: _sceneRanges.Select(static r => new PersistedSceneRange(r.StartFrame, r.EndFrame)).ToArray(),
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
                foreach (var r in saved.Scenes) _sceneRanges.Add(new SceneRange(r.StartFrame, r.EndFrame));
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
    }

    private void OnImportChaptersClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("导入 OGM 章节", "Import OGM Chapters"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("OGM 章节文件", "OGM Chapter File")) { Patterns = ["*.txt"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var text = await File.ReadAllTextAsync(path);
        var fpsNum = _activeOutput?.FpsNum ?? 24000;
        var fpsDen = _activeOutput?.FpsDen ?? 1001;
        var maxFrame = _activeOutput is { NumFrames: > 0 } ? _activeOutput.NumFrames - 1 : uint.MaxValue;
        var parsed = ChapterHelper.ParseOgmChapters(text, fpsNum, fpsDen, maxFrame);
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
        _playbackTimer.Start();
    }

    private void StopPlayback()
    {
        _isPlaying = false;
        _playbackTimer.Stop();
        _playbackClock.Stop();
        PlayPauseIcon.Symbol = Symbol.Play;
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

        var next = _currentFrame + 1;
        if (next >= _activeOutput.NumFrames) next = 0;
        SeekToFrameCore(next, fromPlayback: true);
    }

    private void OnZoomPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag }) return;
        if (tag == "fit")
        {
            PreviewHost.SetZoom(fit: true, factor: 1.0);
        }
        else if (double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out var factor))
        {
            PreviewHost.SetZoom(fit: false, factor: factor);
        }
    }

    private void OnViewportZoomChanged(bool fit, double factor) => UpdateZoomButtonText();

    private void UpdateZoomButtonText()
    {
        var pct = (int)Math.Round(PreviewHost.EffectiveZoomFactor * 100.0);
        if (pct <= 0) pct = 100;
        ZoomDropDownButton.Content = PreviewHost.FitToViewport
            ? $"{L.T("适应", "Fit")} ({pct}%)"
            : $"{pct}%";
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
        if (PipetteToggleButton.IsChecked != true) PipetteHudBorder.IsVisible = false;
    }

    private void OnLoupeToggled(object? sender, RoutedEventArgs e)
    {
        if (LoupeToggleButton.IsChecked != true) LoupeHudBorder.IsVisible = false;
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
        PersistCurrentSession();
    }

    private void OnCropModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateCropInsertButtonLabel();
    }

    private void UpdateCropInsertButtonLabel()
    {
        var isAbs = CropModeComboBox.SelectedIndex == 1;
        CropInsertBtn.Content = isAbs
            ? L.T("应用 CropAbs", "Insert CropAbs")
            : L.T("应用 CropRel", "Insert CropRel");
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
        CropStatusText.Text = check.IsValid
            ? (check.Warning is null
                ? $"{check.ResultWidth}×{check.ResultHeight} (mod{check.ModX}/mod{check.ModY} OK)"
                : $"{check.ResultWidth}×{check.ResultHeight} · ⚠ {check.Warning}")
            : $"⚠ {check.Warning}";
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

    private void OnScanDirtyEdgesClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        CropScanEdgesButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            StatusText.Text = L.T("正在扫描黑边与 Y/U/V 脏边...", "Scanning black bars and Y/U/V dirty border lines...");
            var res = await _worker.ScanDirtyEdgesAsync(_activeOutput.Index, sampleCount: 12, maxEdgeLines: 4, cts.Token);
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
    }, L.T("脏边扫描失败", "Dirty-edge scan failed"));

    private void OnApplyDirtyEdgeRepairClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeOutput is null || _lastDirtyEdgeReport is null) return;
        SmartRepairRequested?.Invoke(_activeOutput.Index, _lastDirtyEdgeReport);
        CropApplyRepairButton.IsVisible = false;
        StatusText.Text = L.T($"已将脏边修复 ({_lastDirtyEdgeReport.Summary}) 写入脚本。", $"Applied repair ({_lastDirtyEdgeReport.Summary}) to script.");
    }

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
            : L.T("已将 std.CropRel 写入脚本。", "Applied std.CropRel to script.");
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
            BasketStatusText.Text = L.T("请先求值一个片段以运行智能抽帧。", "Evaluate a clip first to run Smart Frame Sampling.");
            return;
        }

        var dlg = new SmartSampleWindow(_activeOutput.NumFrames);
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
                cts.Token);
            if (_isClosing) return;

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
        var dlg = new ComparisonExportWindow(_namingOptions, _documentTitle, sourceName, encodeName);
        await dlg.ShowDialog(this);
        if (dlg.Result is not { } req) return;

        _namingOptions = req.Naming;
        NamingOptionsChanged?.Invoke(_namingOptions);

        switch (req.Action)
        {
            case ComparisonExportAction.ExportPngPack:
                await ExportBasketPngPackAsync(req.Naming);
                break;
            case ComparisonExportAction.ExportOfflineHtml:
                await ExportBasketOfflineHtmlAsync(req.Naming, req.HtmlMode, req.CollectionName);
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
    }

    private void OnScanWorstFramesClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (!_worker.IsRunning || _outputs.Count < 2)
        {
            BasketStatusText.Text = L.T("需要至少 2 路输出才能扫描最差帧 (A vs B)。", "Need at least 2 outputs to scan worst frames (A vs B).");
            return;
        }
        var outAIdx = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is int ia ? ia : _outputs[0].Index;
        var outBIdx = (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : _outputs[1].Index;
        if (outAIdx == outBIdx)
        {
            outAIdx = _outputs[0].Index;
            outBIdx = _outputs[1].Index;
        }
        var offsetB = _compareMode != "single" && CompareOffsetBBox.Value is { } ob ? (int)ob : 0;

        ScanWorstButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            BasketStatusText.Text = L.T($"正在扫描 [{outAIdx}] vs [{outBIdx}]...", $"Scanning [{outAIdx}] vs [{outBIdx}]...");
            var res = await _worker.ScanWorstFramesAsync(outAIdx, outBIdx, offsetB, sampleCount: 60, topK: 10, cts.Token);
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
            BasketStatusText.Text = L.T(
                $"扫描 {res.SampledFrames} 帧 ({res.ElapsedMs:F1} ms) · 平均 {res.AvgPsnrDb:F2} dB",
                $"Scanned {res.SampledFrames} frames in {res.ElapsedMs:F1} ms · Avg {res.AvgPsnrDb:F2} dB");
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
            ScanWorstButton.IsEnabled = true;
        }
    }, L.T("最差帧扫描失败", "Worst-frame scan failed"));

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
                PersistCurrentSession();
            };
            Grid.SetColumn(delBtn, 1);
            row.Children.Add(jumpBtn);
            row.Children.Add(delBtn);
            BasketListPanel.Children.Add(row);
        }
    }

    private void OnSavePngClicked(object? sender, RoutedEventArgs e) => RunSafe(ExportCurrentFramePngAsync, L.T("导出 PNG 失败", "PNG export failed"));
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
            var res = await _worker.ExportPngAsync(_activeOutput.Index, _currentFrame, tmpPath, crop);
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
                    $"Image clipboard helper unavailable — copied frame #{_currentFrame} number.");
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

    private async Task ExportCurrentFramePngAsync()
    {
        if (_activeOutput is null || !_worker.IsRunning) return;
        var suggested = $"{SanitizeFileName(_activeOutput.Name)}_f{_currentFrame:000000}.png";
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("导出参考 PNG (zimg)", "Export Reference PNG (zimg)"),
            SuggestedFileName = suggested,
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType(L.T("PNG 图像", "PNG Image")) { Patterns = ["*.png"] }]
        });
        var path = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
            var res = await _worker.ExportPngAsync(_activeOutput.Index, _currentFrame, path, crop);
            StatusText.Text = L.T(
                $"已导出 zimg 参考 PNG ({res.Width}×{res.Height}，{res.ElapsedMs:F1} ms) -> {res.Path}",
                $"Exported zimg reference PNG ({res.Width}×{res.Height}) in {res.ElapsedMs:F1} ms -> {res.Path}");
        }
        catch (Exception ex)
        {
            ReportError(L.T("导出 PNG 失败", "PNG export failed"), ex.Message);
        }
    }

    private void OnExportBasketClicked(object? sender, RoutedEventArgs e) =>
        RunSafe(() => ExportBasketPngPackAsync(_namingOptions), L.T("批量导出 PNG 失败", "Basket export failed"));

    private async Task ExportBasketPngPackAsync(ComparisonNamingOptions naming)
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
            var exported = await RenderBasketPngsToDirectoryAsync(dir, naming, ct: cts.Token);
            BasketStatusText.Text = L.T($"已导出 {exported.TotalCount} 张 PNG 到 {dir}", $"Exported {exported.TotalCount} PNG(s) to {dir}");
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

    private async Task ExportBasketOfflineHtmlAsync(ComparisonNamingOptions naming, HtmlPackageMode mode, string title)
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
                var rendered = await RenderBasketPngsToDirectoryAsync(tmpDir, naming, ct: cts.Token);
                await OfflineHtmlExporter.WriteAsync(htmlPath, defaultTitle, rendered.HtmlGroups, embedImages: true, cts.Token);
                BasketStatusText.Text = L.T($"已导出内嵌 HTML ({rendered.TotalCount} 张图) -> {htmlPath}", $"Exported embedded HTML ({rendered.TotalCount} images) -> {htmlPath}");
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
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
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
                var rendered = await RenderBasketPngsToDirectoryAsync(imgDir, naming, relativePrefix: "images/", ct: cts.Token);
                var htmlPath = Path.Combine(dir, "index.html");
                await OfflineHtmlExporter.WriteAsync(htmlPath, defaultTitle, rendered.HtmlGroups, embedImages: false, cts.Token);
                BasketStatusText.Text = L.T($"已导出外链 HTML ({rendered.TotalCount} 张图) -> {htmlPath}", $"Exported linked HTML ({rendered.TotalCount} images) -> {htmlPath}");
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
            BasketStatusText.Text = L.T("正在渲染确定性 zimg PNG 用于 slow.pics 上传...", "Rendering deterministic zimg PNGs for slow.pics...");
            var rendered = await RenderBasketPngsToDirectoryAsync(tmpDir, req.Naming, ct: cts.Token);
            if (rendered.SlowPicsSources.Count == 0)
            {
                BasketStatusText.Text = L.T("没有可上传的图片。", "No images rendered for upload.");
                return;
            }

            var uploader = new SlowPicsUploader();
            var progress = new Progress<SlowPicsUploadProgress>(p =>
                Dispatcher.UIThread.Post(() => BasketStatusText.Text = $"{p.Stage} ({p.Completed}/{p.Total})"));

            var uploadReq = new SlowPicsUploadRequest(
                string.IsNullOrWhiteSpace(req.CollectionName) ? Path.GetFileNameWithoutExtension(_documentTitle) : req.CollectionName,
                rendered.SlowPicsSources,
                req.SlowPicsPublic,
                req.SlowPicsNsfw,
                RemoveAfterDays: 0,
                req.SlowPicsUsername,
                req.SlowPicsPassword);

            var result = await uploader.UploadAsync(uploadReq, progress, cts.Token);
            _lastSlowPicsUrl = result.CollectionUrl;
            SlowPicsResultPanel.IsVisible = true;
            BasketStatusText.Text = L.T($"已上传 {result.UploadedCount} 张 ({result.SkippedCount} 复用): {result.CollectionUrl}", $"Uploaded {result.UploadedCount} ({result.SkippedCount} reused): {result.CollectionUrl}");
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
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private readonly record struct BasketRenderPack(
        int TotalCount,
        IReadOnlyList<ComparisonHtmlGroup> HtmlGroups,
        IReadOnlyList<SlowPicsSourceGroup> SlowPicsSources);

    private async Task<BasketRenderPack> RenderBasketPngsToDirectoryAsync(
        string directory,
        ComparisonNamingOptions naming,
        string? relativePrefix = null,
        CancellationToken ct = default)
    {
        CropRect? crop = CropToggleButton.IsChecked == true && !CurrentCropRect().IsEmpty ? CurrentCropRect() : null;
        var roles = ComparisonNamingRule.ResolveRoles(_outputs);
        var sourceName = _outputs.Count > 0 ? _outputs[0].Name : null;
        var encodeName = _outputs.Count > 1 ? _outputs[1].Name : null;
        var rule = new ComparisonNamingRule(naming, _documentTitle, sourceName, encodeName);

        var offsetB = _compareMode != "single" && CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var outBIdx = _compareMode != "single" && (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is int ib ? ib : -1;

        var htmlGroups = new List<ComparisonHtmlGroup>(_basket.Items.Count);
        var perSource = _outputs.Select(o => new List<SlowPicsImageItem>(_basket.Items.Count)).ToArray();
        var total = 0;

        foreach (var item in _basket.Items)
        {
            ct.ThrowIfCancellationRequested();
            var groupImages = new List<ComparisonHtmlImage>(_outputs.Count);
            for (var oi = 0; oi < _outputs.Count; oi++)
            {
                ct.ThrowIfCancellationRequested();
                var output = _outputs[oi];
                if (output.NumFrames == 0) continue;
                var delta = output.Index == outBIdx ? offsetB : 0;
                var targetFrame = (uint)Math.Clamp((long)item.FrameNumber + delta, 0, output.NumFrames - 1);
                var outputCrop = crop is not null
                    && crop.Left + crop.Right < output.Width
                    && crop.Top + crop.Bottom < output.Height
                    ? crop
                    : null;

                var fileName = rule.BuildFileName(item.FrameNumber, output.Index, targetFrame, roles[oi], output.Name);
                var fullPath = Path.Combine(directory, fileName);
                await _worker.ExportPngAsync(output.Index, targetFrame, fullPath, outputCrop, ct);
                total++;

                var href = relativePrefix is null ? fileName : relativePrefix + fileName;
                groupImages.Add(new ComparisonHtmlImage(output.Name, fullPath, href));
                perSource[oi].Add(new SlowPicsImageItem(fullPath, targetFrame, item.Timecode, item.Label));
            }
            htmlGroups.Add(new ComparisonHtmlGroup(item.Label, item.FrameNumber, groupImages));
        }

        var slowPicsSources = new List<SlowPicsSourceGroup>(_outputs.Count);
        for (var oi = 0; oi < _outputs.Count; oi++)
        {
            if (perSource[oi].Count > 0)
            {
                slowPicsSources.Add(new SlowPicsSourceGroup(_outputs[oi].Name, perSource[oi]));
            }
        }
        return new BasketRenderPack(total, htmlGroups, slowPicsSources);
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
        _sceneRanges.Add(SceneRangeHelper.Normalize(start, _currentFrame));
        _sceneRanges.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        RebuildSceneRangesList();
        PersistCurrentSession();
    }

    private void OnSceneClearClicked(object? sender, RoutedEventArgs e)
    {
        _pendingSceneIn = null;
        PendingSceneInText.IsVisible = false;
        _sceneRanges.Clear();
        RebuildSceneRangesList();
        PersistCurrentSession();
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
                PersistCurrentSession();
            };
            Grid.SetColumn(delBtn, 1);
            row.Children.Add(jumpBtn);
            row.Children.Add(delBtn);
            SceneRangesListPanel.Children.Add(row);
        }
    }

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
        InspectorBorder.IsVisible = show;
        PreviewContentGrid.ColumnDefinitions[1].Width = show ? new GridLength(290) : new GridLength(0);
        if (show) ScheduleActiveFrameRender();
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
        TargetNitsText.Text = $"{Math.Round(e.NewValue):0} nit";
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
        ScheduleActiveFrameRender();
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
            searchQuery: PropsSearchBox.Text);
        if (lines.Count == 0) return;
        await Clipboard.SetTextAsync(string.Join(Environment.NewLine, lines));
        StatusText.Text = L.T($"已复制 {lines.Count} 条帧属性。", $"Copied {lines.Count} frame property line(s).");
    }, L.T("复制帧属性失败", "Failed to copy frame properties"));

    private void RefreshPropsDisplay()
    {
        var onlyDiffs = _compareMode != "single" && PropsOnlyDiffsToggle.IsChecked == true;
        var lines = FramePropsHelper.BuildDisplayLines(_lastPropsB, _lastPropsA, onlyDiffs, PropsSearchBox.Text);
        FramePropsList.ItemsSource = lines;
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

    private void UpdateFilterGainVisibility()
    {
        if (FilterGainPanel is null) return;
        var filter = (FilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        FilterGainPanel.IsVisible = filter is "shadow_boost" or "edge_highlight";
    }

    private RenderViewParams CurrentViewParams()
    {
        var toneMap = (ToneMapComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "passthrough";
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
        StatusText.Text = L.T($"已钉选显存快照 ({pinned.Width}×{pinned.Height}) 到 Slot A。", $"Pinned VRAM snapshot ({pinned.Width}×{pinned.Height}) as Slot A.");
        ScheduleActiveFrameRender();
    }, L.T("钉选快照失败", "Pin snapshot failed"));

    private void OnCompareModeMenuClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
        {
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
        if (_tabHoldActive)
        {
            _tabHoldActive = false;
            _tabHoldPrevMode = null;
        }
        _compareMode = mode;
        CompareModeDropDown.Content = mode switch
        {
            "wipe" => L.T("卷帘", "Wipe"),
            "side_by_side" => L.T("并排", "Side-by-Side"),
            "difference" => L.T("差异", "Difference"),
            "blink" => L.T("闪烁", "Blink"),
            _ => L.T("单视图", "Single")
        };
    }

    private void OnCompareOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateSwapButtonState();
        ScheduleActiveFrameRender();
    }

    private void UpdateSwapButtonState()
    {
        var tagA = (CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag;
        SwapCompareBtn.IsEnabled = !Equals(tagA, "pinned");
    }

    private void OnCompareOffsetChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateApplyShiftVisibility();
        ScheduleActiveFrameRender();
    }

    private void UpdateApplyShiftVisibility()
    {
        var offsetB = CompareOffsetBBox.Value is { } ob ? (int)ob : 0;
        var hasShift = Math.Abs(_compareShiftX) > 0.01f || Math.Abs(_compareShiftY) > 0.01f;
        CompareApplyShiftButton.IsVisible = offsetB != 0 || hasShift;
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
        CompareResetShiftButton.IsVisible = false;
        CompareApplyShiftButton.IsVisible = false;

        SmartAlignmentRequested?.Invoke(outBIdx, offsetB, sx, sy);
        StatusText.Text = L.T(
            $"已向输出 [{outBIdx}] 应用对齐 (ΔB={offsetB}, shift={sx:0.##},{sy:0.##}) 并归零实时偏移。",
            $"Applied alignment (ΔB={offsetB}, shift={sx:0.##},{sy:0.##}) to output [{outBIdx}] and reset live offset.");
    }

    private void OnCompareAlignClicked(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        if (!_worker.IsRunning || _outputs.Count < 2)
        {
            StatusText.Text = L.T("需要 2 路实时输出 (A 与 B) 才能运行自动时空对齐。", "Need 2 live outputs (A and B) to run spatiotemporal alignment.");
            return;
        }
        if ((CompareOutputAComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outAIdx
            || (CompareOutputBComboBox.SelectedItem as ComboBoxItem)?.Tag is not int outBIdx)
        {
            StatusText.Text = L.T("请选择两路实时输出（非钉选快照）进行自动对齐。", "Select two live outputs (not pinned snapshot) to align.");
            return;
        }

        CompareAlignButton.IsEnabled = false;
        var cts = BeginOperation();
        try
        {
            StatusText.Text = L.T("正在估算时间偏移与亚像素位移...", "Estimating temporal offset and subpixel shift...");
            var res = await _worker.AlignClipsAsync(outAIdx, outBIdx, _currentFrame, maxTemporalOffset: 12, maxSpatialShift: 8, cts.Token);
            if (_isClosing) return;

            _suppressUiEvents = true;
            try { CompareOffsetBBox.Value = res.FrameOffsetB; }
            finally { _suppressUiEvents = false; }

            _compareShiftX = res.ShiftX;
            _compareShiftY = res.ShiftY;
            var hasShift = Math.Abs(_compareShiftX) > 0.01f || Math.Abs(_compareShiftY) > 0.01f;
            CompareResetShiftButton.IsVisible = hasShift;
            CompareResetShiftButton.Content = $"Shift ({_compareShiftX:+0.##;-0.##;0},{_compareShiftY:+0.##;-0.##;0}) ×";
            UpdateApplyShiftVisibility();
            StatusText.Text = L.T(
                $"对齐完成 ({res.ElapsedMs:F1} ms) · ΔB={res.FrameOffsetB}, shift=({_compareShiftX:F2}, {_compareShiftY:F2}) · MAE {res.MaeBefore:F2} → {res.MaeAfter:F2}",
                $"Aligned in {res.ElapsedMs:F1} ms · ΔB={res.FrameOffsetB}, shift=({_compareShiftX:F2}, {_compareShiftY:F2}) · MAE {res.MaeBefore:F2} → {res.MaeAfter:F2}");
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
            CompareAlignButton.IsEnabled = true;
        }
    }, L.T("自动对齐失败", "Clip alignment failed"));

    private void OnCompareResetShiftClicked(object? sender, RoutedEventArgs e)
    {
        _compareShiftX = 0;
        _compareShiftY = 0;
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
        CompareBarBorder.IsVisible = comparing;
        CompareOverlayLayer.IsVisible = comparing;
        PropsOnlyDiffsToggle.IsVisible = comparing;
        if (!comparing) PropsOnlyDiffsToggle.IsChecked = false;
        WipeControlsPanel.IsVisible = _compareMode == "wipe";
        WipeDividerHandle.IsVisible = _compareMode == "wipe";
        DiffControlsPanel.IsVisible = _compareMode == "difference";
        BlinkControlsPanel.IsVisible = _compareMode == "blink";
        UpdateSwapButtonState();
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
        if (_activeOutput is null || !_worker.IsRunning || _isClosing) return;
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
        var frameB = (uint)Math.Clamp((long)_currentFrame + offsetB, 0, Math.Max(0, (long)outB.NumFrames - 1));

        var slotAHdr = (CompareSlotAHdrComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "inherit";
        var viewA = slotAHdr == "inherit" ? baseView : baseView with { ToneMapMode = slotAHdr };
        var viewB = Math.Abs(_compareShiftX) > 0.001f || Math.Abs(_compareShiftY) > 0.001f
            ? baseView with { SubpixelOffsetX = _compareShiftX, SubpixelOffsetY = _compareShiftY }
            : baseView;

        var diffStyle = (DiffStyleComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "absolute";
        var diffGain = float.TryParse((DiffGainComboBox.SelectedItem as ComboBoxItem)?.Tag as string, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 4.0f;

        var cmpParams = new CompareParams(_compareMode, (float)_wipeSplitRatio, diffStyle, diffGain, _blinkShowB);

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
            IncludeAllProps: PropsToggleButton.IsChecked == true,
            Compare: new CompareRenderSpec(
                slotAPinned, outA.Index, frameA, viewA,
                outB, frameB, viewB, cmpParams,
                expectedW, expectedH, labelA, labelB)));
    }

    private async Task ExecuteRenderRequestAsync(FrameRenderRequest req, CancellationToken ct)
    {
        var output = req.Output;
        if (!_worker.IsRunning) return;

        var (useZeroCopy, resetExt) = await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await EnsureGpuInteropReadyAsync();
            var zc = _workerSupportsZeroCopy() && PreviewHost.SupportsZeroCopy;
            return (zc, zc && PreviewHost.NeedsExternalSurfaceReset);
        });

        SharedFrameBuffer? shmArg = null;
        if (!useZeroCopy)
        {
            var needW = req.Compare?.ExpectedWidth ?? output.Width;
            var needH = req.Compare?.ExpectedHeight ?? output.Height;
            _shm.EnsureCapacity(checked((int)Math.Max(needW, 1u) * (int)Math.Max(needH, 1u) * 4));
            shmArg = _shm;
        }

        FrameRenderResult rendered;
        if (req.Compare is { } cmp)
        {
            rendered = await _worker.RenderCompareAsync(
                cmp.SlotAPinned, cmp.OutputA, cmp.FrameA, cmp.ViewA,
                cmp.OutputB.Index, cmp.FrameB, cmp.ViewB, cmp.Params,
                useExternalSurface: useZeroCopy, shm: shmArg,
                includeAllProps: req.IncludeAllProps, resetExternalSurface: resetExt, ct: ct).ConfigureAwait(false);
        }
        else
        {
            rendered = await _worker.RenderFrameAsync(
                output.Index, req.FrameNumber, req.View,
                useExternalSurface: useZeroCopy, shm: shmArg,
                includeAllProps: req.IncludeAllProps, resetExternalSurface: resetExt, ct: ct).ConfigureAwait(false);
        }

        if (_isClosing) return;

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_isClosing) return;
            if (req.Compare is null && !ReferenceEquals(_activeOutput, output)) return;
            var w = (int)rendered.Width;
            var h = (int)rendered.Height;
            _lastRenderedWidth = rendered.Width;
            _lastRenderedHeight = rendered.Height;

            if (rendered.ExternalSurface is { } ext)
            {
                try
                {
                    await PreviewHost.PresentExternalSurfaceAsync(ext);
                    ViewportPlaceholder.IsVisible = false;
                }
                catch (Exception ex)
                {
                    PreviewHost.DisableZeroCopyFallback();
                    ReportError(L.T("零拷贝导入失败，已自动回退 SHM", "Zero-copy import failed — switched to SHM"), ex.Message);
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
                UpdateWipeHandlePosition(PreviewHost.CurrentDisplayRect);
            }
            UpdateCropOverlayVisual(PreviewHost.CurrentDisplayRect);
            UpdateGridOverlayVisual(PreviewHost.CurrentDisplayRect);
            UpdatePreviewMetrics(output, rendered, req.View, req.Compare);
        });
    }

    private void UpdatePreviewMetrics(OutputDescriptor output, FrameRenderResult rendered, RenderViewParams view, CompareRenderSpec? compare)
    {
        var sar = VideoMetrics.ComputeSarRatio(rendered.Color.SarNum, rendered.Color.SarDen);
        PreviewHost.SetSar(SarToggleButton.IsChecked == true, sar);

        var isRgb = output.FormatName.StartsWith("RGB", StringComparison.OrdinalIgnoreCase);
        var colorSummary = VideoMetrics.FormatColorSummary(rendered.Color, rendered.Width, rendered.Height, isRgb);
        var pict = rendered.Color.PictType is { Length: > 0 } p ? $" · {p}" : string.Empty;
        var tc = VideoMetrics.FormatTimecode(rendered.FrameNumber, output.FpsNum, output.FpsDen);

        ColorMetricsText.Text = colorSummary;
        FrameProgressText.Text = $"{rendered.FrameNumber} / {(output.NumFrames > 0 ? output.NumFrames - 1 : 0)}{pict}";
        TimecodeText.Text = tc;
        ResolutionText.Text = $"{rendered.Width}×{rendered.Height}";
        FormatText.Text = $"{output.FormatName} ({output.BitsPerSample}b)";
        FpsText.Text = VideoMetrics.FormatFps(output.FpsNum, output.FpsDen);
        LatencyText.Text = $"{PreviewHost.ActiveTransportLabel} · GPU {rendered.GpuRenderMs:F2} ms / {rendered.TotalMs:F2} ms";

        var badges = new List<string>(6);
        var hasResettable = false;
        if (view.ToneMapMode != "passthrough")
        {
            badges.Add($"HDR:{FormatToneMapBadge(view.ToneMapMode)}({view.TargetPeakNits:0}nit)");
            hasResettable = true;
        }
        if (compare is { } cmp && cmp.ViewA.ToneMapMode != "passthrough" && cmp.ViewA.ToneMapMode != view.ToneMapMode)
        {
            badges.Add($"A:HDR:{FormatToneMapBadge(cmp.ViewA.ToneMapMode)}({cmp.ViewA.TargetPeakNits:0}nit)");
            hasResettable = true;
        }
        if (view.PlaneMode != "color")
        {
            badges.Add($"Plane:{FormatPlaneBadge(view.PlaneMode)}");
            hasResettable = true;
        }
        if (view.AlphaMode != "none")
        {
            badges.Add($"Alpha:{FormatAlphaBadge(view.AlphaMode)}");
            hasResettable = true;
        }
        if (view.DisplayFilter != "none")
        {
            var flt = FormatFilterBadge(view.DisplayFilter);
            badges.Add(view.DisplayFilter is "shadow_boost" or "edge_highlight" && view.FilterGain > 1.05f
                ? $"Filter:{flt}({view.FilterGain:0.#}×)"
                : $"Filter:{flt}");
            hasResettable = true;
        }
        if (_gridSize > 0)
        {
            badges.Add($"Grid:{_gridSize}×{_gridSize}");
            hasResettable = true;
        }
        if (view.SeparateFields)
        {
            badges.Add(L.T("隔行分场", "SeparateFields"));
            hasResettable = true;
        }
        if (VideoMetrics.IsDolbyVisionProfile5Likely(rendered.Color))
        {
            badges.Add("DV Profile 5 (IPTPQc2)");
        }

        DiagnosticBadgeBorder.IsVisible = badges.Count > 0;
        DiagnosticBadgeText.Text = string.Join(" · ", badges);
        ResetWysiwygBannerBtn.IsVisible = hasResettable;

        if (PropsToggleButton.IsChecked == true)
        {
            InspectorColorSummary.Text = colorSummary;
            _lastPropsB = rendered.Properties;
            _lastPropsA = rendered.PropertiesA ?? [];
            RefreshPropsDisplay();
        }
    }

    private static string FormatToneMapBadge(string mode) => mode switch
    {
        "nit_heatmap" => "NitMap",
        "bt2390" => "BT.2390",
        "mobius" => "Mobius",
        "reinhard" => "Reinhard",
        "clip" => "Clip",
        _ => mode
    };

    private static string FormatPlaneBadge(string mode) => mode switch
    {
        "plane0" => "Plane0",
        "plane1" => "Plane1",
        "plane2" => "Plane2",
        "alpha" => "Alpha",
        _ => mode
    };

    private static string FormatAlphaBadge(string mode) => mode switch
    {
        "checkerboard" => "Checker",
        "mask_tint" => "MaskTint",
        "alpha_plane" => "AlphaPlane",
        _ => mode
    };

    private static string FormatFilterBadge(string filter) => filter switch
    {
        "legal_range_alert" => "LegalAlert",
        "shadow_boost" => "ShadowBoost",
        "edge_highlight" => "EdgeHighlight",
        "solar" => "Solar",
        _ => filter
    };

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

        if (wantLoupe) _loupeScheduler.Schedule(new LoupeRequest(x.Value, y.Value));
        else LoupeHudBorder.IsVisible = false;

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
        var slotAPinned = Equals(tagA, "pinned") && _hasPinnedSnapshot;
        var outA = tagA is int ia ? _outputs.FirstOrDefault(o => o.Index == ia) : null;
        var outB = tagB is int ib ? _outputs.FirstOrDefault(o => o.Index == ib) ?? _activeOutput : _activeOutput;

        var aW = slotAPinned ? _pinnedWidth : (outA?.Width ?? _activeOutput.Width);
        var aH = slotAPinned ? _pinnedHeight : (outA?.Height ?? _activeOutput.Height);
        var bW = outB.Width;
        var bH = outB.Height;
        var maxW = Math.Max(1u, Math.Max(aW, bW));
        var maxH = Math.Max(1u, Math.Max(aH, bH));

        var localX = x.Value;
        var localY = y.Value;
        var isSlotA = false;

        if (_compareMode == "side_by_side")
        {
            if (localX < maxW)
            {
                isSlotA = true;
            }
            else
            {
                isSlotA = false;
                localX -= maxW;
            }
        }
        else if (_compareMode == "wipe")
        {
            isSlotA = localX < (uint)Math.Round(_wipeSplitRatio * maxW);
        }
        else if (_compareMode == "blink")
        {
            isSlotA = !_blinkShowB;
        }

        if (isSlotA && slotAPinned)
        {
            _pipetteScheduler.ClearPending();
            PipetteHudText.Text = L.T(
                $"({localX}, {localY}) 已钉选快照（不支持原始像素采样）",
                $"({localX}, {localY}) Pinned snapshot (raw sampling unavailable)");
            PipetteHudBorder.IsVisible = true;
            return;
        }

        var target = isSlotA ? (outA ?? _activeOutput) : outB;
        var tW = Math.Max(1u, target.Width);
        var tH = Math.Max(1u, target.Height);
        var px = tW == maxW
            ? Math.Min(localX, tW - 1)
            : Math.Min((uint)((ulong)localX * tW / maxW), tW - 1);
        var py = tH == maxH
            ? Math.Min(localY, tH - 1)
            : Math.Min((uint)((ulong)localY * tH / maxH), tH - 1);

        uint frame;
        if (isSlotA)
        {
            frame = target.NumFrames > 0 ? Math.Min(_currentFrame, target.NumFrames - 1) : 0u;
        }
        else
        {
            var offsetB = CompareOffsetBBox.Value is { } ob ? (long)ob : 0L;
            frame = (uint)Math.Clamp((long)_currentFrame + offsetB, 0, Math.Max(0, (long)target.NumFrames - 1));
        }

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
        if (sample.Alpha is { } a) text += $"  A:{a.Raw:0}";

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

    private void ReportError(string prefix, string message)
    {
        StatusText.Text = $"{prefix}: {message.Split('\n', 2)[0]}";
        ErrorReported?.Invoke(prefix, message);
    }
}
