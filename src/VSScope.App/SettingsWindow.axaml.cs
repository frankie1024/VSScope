using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class SettingsWindow : Window
{
    private readonly AppSettings _initial;
    private readonly Func<string?>? _generateStubCallback;
    private readonly string? _activeVsLibPath;
    private readonly bool _feConnected;

    public AppSettings? SavedSettings { get; private set; }

    public SettingsWindow() : this(new AppSettings(), null, null, false) { }

    public SettingsWindow(AppSettings current, string? activeVsLibPath = null, Func<string?>? generateStubCallback = null, bool feConnected = false)
    {
        _initial = AppSettingsStore.Normalize(current);
        _activeVsLibPath = activeVsLibPath;
        _generateStubCallback = generateStubCallback;
        _feConnected = feConnected;
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        FileAssocSectionBorder.IsVisible = FileAssociationHelper.IsSupported;
        NavIntegrationsBtn.IsVisible = FileAssociationHelper.IsSupported || OperatingSystem.IsWindows();
        GenerateStubBtn.IsVisible = generateStubCallback is not null;
        ApplyLocalization();
        LoadValues(_initial);
        UpdateFePipeRowVisibility();
        RefreshVpyAssociationStatus();
    }

    private void ApplyLocalization()
    {
        Title = L.T("设置 — VSScope", "Settings — VSScope");
        NavTitleText.Text = L.T("设置", "SETTINGS");
        NavAppearanceLabel.Text = L.T("外观与编辑器", "Appearance");
        NavPreviewLabel.Text = L.T("预览与渲染", "Preview & GPU");
        NavRuntimeLabel.Text = L.T("运行时环境", "Runtime");
        NavIntegrationsLabel.Text = L.T("关联与联动", "Integrations");

        SecAppearanceText.Text = L.T("外观与编辑器", "Appearance & Editor");
        LblLanguage.Text = L.T("界面语言", "Language");
        LangSystemItem.Content = L.T("跟随系统", "Follow System");
        LblTheme.Text = L.T("主题", "Theme");
        ThemeSystemItem.Content = L.T("跟随系统", "System");
        ThemeDarkItem.Content = L.T("深色", "Dark");
        ThemeLightItem.Content = L.T("浅色", "Light");
        LblFontSize.Text = L.T("编辑器字号", "Editor Font Size");
        LineNumbersLabel.Text = L.T("在编辑器中显示行号", "Show line numbers in script editor");
        SignatureHelpLabel.Text = L.T("在编辑器底部显示函数参数签名提示", "Show function parameter signature help bar");
        AutoDiagnosticsLabel.Text = L.T("实时语法与插件诊断", "Live syntax & plugin diagnostics");
        AutoReloadOnSaveLabel.Text = L.T("保存脚本 (Ctrl+S) 时自动刷新预览", "Auto-reload open preview window on Save (Ctrl+S)");

        SecPreviewText.Text = L.T("预览与渲染", "Preview & Rendering");
        LblDisplayScaling.Text = L.T("显示缩放算法", "Display Scaling Kernel");
        DisplayScalingAutoItem.Content = L.T("自动（≥100% 最近邻 / <100% 双线性）", "Auto (Nearest ≥100%, Bilinear <100%)");
        DisplayScalingNearestItem.Content = L.T("最近邻 (Nearest Neighbor)", "Nearest Neighbor");
        DisplayScalingBilinearItem.Content = L.T("双线性 (Bilinear)", "Bilinear");
        LblOutputSyncMode.Text = L.T("切换输出帧同步", "Output Switch Sync");
        OutputSyncFrameItem.Content = L.T("按帧号同步", "Sync by Frame #");
        OutputSyncTimeItem.Content = L.T("按时间戳同步", "Sync by Timestamp");
        OutputSyncIndependentItem.Content = L.T("各路独立记住帧号", "Remember per Output");
        SilentSnapshotLabel.Text = L.T("静默截图（按 S 不弹框，直接按模板保存）", "Silent snapshot (S saves directly using template)");
        LblSnapshotTemplate.Text = L.T("截图命名模板", "Snapshot Template");
        SnapshotTemplateBox.Watermark = SnapshotPathHelper.DefaultTemplate;
        ToolTip.SetTip(SnapshotTemplateBox, L.T("可用变量：{scriptName} {output} {frame} {time} {ext}", "Tokens: {scriptName} {output} {frame} {time} {ext}"));
        LblChroma.Text = L.T("色度升采样算法", "Chroma Upsampling Kernel");
        ChromaPointItem.Content = "Point";
        ChromaBilinearItem.Content = "Bilinear";
        ChromaBicubicItem.Content = "Bicubic (Mitchell)";
        ChromaSpline36Item.Content = "Spline36";
        LblDither.Text = L.T("8-bit 输出抖动", "8-bit Output Dithering");
        DitherOrderedItem.Content = L.T("有序 4×4 抖动（推荐）", "Ordered 4×4 (Recommended)");
        DitherNoneItem.Content = L.T("无抖动（就近舍入）", "None (Round)");
        LblTargetNits.Text = L.T("默认 HDR 目标峰值 (nits)", "Default HDR Target Peak (nits)");
        LblCacheBudget.Text = L.T("帧缓存上限 (MB)", "Frame Cache Limit (MB)");

        SecRuntimeText.Text = L.T("Python 与 VapourSynth 运行时", "Python & VapourSynth Runtime");
        LblVsLib.Text = L.T("VSScript 库路径", "VSScript Library");
        var defaultVsLibName = OperatingSystem.IsWindows() ? "vsscript.dll" : "libvapoursynth-script.so";
        var defaultPythonName = OperatingSystem.IsWindows() ? "python.exe" : "python3";
        VsLibPathBox.Watermark = !string.IsNullOrWhiteSpace(_activeVsLibPath)
            ? L.T($"自动检测：{_activeVsLibPath}", $"Auto: {_activeVsLibPath}")
            : L.T($"留空则自动搜索 {defaultVsLibName}", $"Leave empty to auto-detect {defaultVsLibName}");
        LblPythonExe.Text = L.T("Python 路径", "Python Path");
        PythonExePathBox.Watermark = L.T($"可选：自定义 {defaultPythonName} 路径", $"Optional: custom {defaultPythonName} path");
        BrowseVsLibBtn.Content = L.T("浏览...", "Browse...");
        BrowsePythonBtn.Content = L.T("浏览...", "Browse...");
        GenerateStubBtn.Content = L.T("生成 vapoursynth.pyi 类型存根", "Generate vapoursynth.pyi Stub");
        RuntimeHintText.Text = L.T("修改运行时路径并保存后将自动重启预览引擎。", "Changing runtime paths restarts the preview engine on Save.");

        SecIntegrationsPageTitle.Text = L.T("系统关联与外部联动", "System & External Integrations");
        SecFileAssocText.Text = L.T("系统文件关联（当前用户，免管理员权限）", "File Association (Current User, No Admin)");
        SecFeText.Text = L.T("外部编码器联动", "External Encoder Integration");
        ShowSendToFeLabel.Text = L.T("启用 FlowEncode 联动（在工具栏显示 F9 压制按钮）", "Enable FlowEncode integration (show Encode F9 button)");
        LblFePipe.Text = L.T("通信通道名称", "Bridge Channel");

        ResetBtn.Content = L.T("恢复默认", "Reset Defaults");
        CancelBtn.Content = L.T("取消", "Cancel");
        SaveBtn.Content = L.T("保存", "Save");
    }

    private void OnNavTabClicked(object? sender, RoutedEventArgs e)
    {
        var tag = (sender as ToggleButton)?.Tag as string ?? "appearance";
        NavAppearanceBtn.IsChecked = tag == "appearance";
        NavPreviewBtn.IsChecked = tag == "preview";
        NavRuntimeBtn.IsChecked = tag == "runtime";
        NavIntegrationsBtn.IsChecked = tag == "integrations";

        PageAppearance.IsVisible = tag == "appearance";
        PagePreview.IsVisible = tag == "preview";
        PageRuntime.IsVisible = tag == "runtime";
        PageIntegrations.IsVisible = tag == "integrations";
    }

    private void LoadValues(AppSettings s)
    {
        SelectByTag(LanguageBox, s.Language, 0);
        SelectByTag(ThemeBox, s.Theme, 0);
        FontSizeBox.Value = (decimal)s.EditorFontSize;
        LineNumbersCheck.IsChecked = s.ShowLineNumbers;
        SignatureHelpCheck.IsChecked = s.ShowSignatureHelp;
        AutoDiagnosticsCheck.IsChecked = s.AutoDiagnostics;
        AutoReloadOnSaveCheck.IsChecked = s.AutoReloadPreviewOnSave;
        SelectByTag(DisplayScalingBox, s.DisplayScalingMode, 0);
        SelectByTag(OutputSyncModeBox, s.OutputSyncMode, 0);
        SilentSnapshotCheck.IsChecked = s.SilentSnapshot;
        SnapshotTemplateBox.Text = s.SnapshotTemplate;
        SnapshotTemplateBox.IsEnabled = s.SilentSnapshot;
        SelectByTag(ChromaKernelBox, s.ChromaKernel, 2);
        SelectByTag(DitherModeBox, s.DitherMode, 0);
        TargetNitsBox.Value = (decimal)Math.Round(s.DefaultTargetPeakNits);
        CacheBudgetBox.Value = s.CacheBudgetMb;
        VsLibPathBox.Text = s.VsScriptLibPath;
        PythonExePathBox.Text = s.PythonExecutablePath;
        ShowSendToFeCheck.IsChecked = s.ShowSendToFe;
        FePipeBox.Text = s.FePipeName;
    }

    private static void SelectByTag(ComboBox box, string tag, int fallback)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem { Tag: string t } && t == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        }
        box.SelectedIndex = fallback;
    }

    private void OnShowSendToFeChanged(object? sender, RoutedEventArgs e) => UpdateFePipeRowVisibility();

    private void OnSilentSnapshotToggled(object? sender, RoutedEventArgs e)
    {
        SnapshotTemplateBox.IsEnabled = SilentSnapshotCheck.IsChecked == true;
    }

    private void UpdateFePipeRowVisibility()
    {
        var win = OperatingSystem.IsWindows();
        FeIntegrationCard.IsVisible = win;
        FePipeRow.IsVisible = win && (_feConnected || ShowSendToFeCheck.IsChecked == true);
    }

    private void OnResetDefaultsClicked(object? sender, RoutedEventArgs e)
    {
        LoadValues(new AppSettings());
        UpdateFePipeRowVisibility();
    }

    private async void OnBrowseVsLibClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("选择 VSScript 动态库", "Select VSScript Library"),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(L.T("VSScript 动态库", "VSScript Library")) { Patterns = ["vsscript.dll", "*.dll", "*.so*"] },
                    FilePickerFileTypes.All
                ]
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path)) VsLibPathBox.Text = path;
        }
        catch (Exception ex)
        {
            RuntimeHintText.Text = $"⚠ {ex.Message}";
        }
    }

    private async void OnBrowsePythonClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("选择 Python 可执行文件", "Select Python Executable"),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(L.T("Python 可执行文件", "Python Executable")) { Patterns = ["python*.exe", "python*"] },
                    FilePickerFileTypes.All
                ]
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path)) PythonExePathBox.Text = path;
        }
        catch (Exception ex)
        {
            RuntimeHintText.Text = $"⚠ {ex.Message}";
        }
    }

    private void OnGenerateStubClicked(object? sender, RoutedEventArgs e)
    {
        if (_generateStubCallback is null) return;
        try
        {
            var written = _generateStubCallback();
            RuntimeHintText.Text = !string.IsNullOrWhiteSpace(written)
                ? L.T($"已生成类型存根：{written}", $"Generated stub: {written}")
                : L.T("暂无已加载的插件信息，请等待预览引擎就绪后再试。", "No loaded plugin info yet; wait for engine ready.");
        }
        catch (Exception ex)
        {
            RuntimeHintText.Text = $"⚠ {ex.Message}";
        }
    }

    private void RefreshVpyAssociationStatus(string? overrideMessage = null)
    {
        if (!FileAssociationHelper.IsSupported) return;
        var associated = FileAssociationHelper.IsVpyAssociated();
        VpyAssocStatusText.Text = overrideMessage ?? (associated
            ? L.T("已关联 .vpy — 在资源管理器双击 .vpy 文件可直接打开编辑与预览。", "Associated — double-clicking .vpy files in Explorer opens VSScope.")
            : L.T("未关联 — 启用后双击 .vpy 文件将直接用 VSScope 打开并显示专属图标。", "Not associated — enable to open .vpy files directly on double-click."));
        ToggleVpyAssocBtn.Content = associated
            ? L.T("取消 .vpy 关联", "Remove .vpy Association")
            : L.T("关联 .vpy 文件", "Associate .vpy");
    }

    private void OnToggleVpyAssocClicked(object? sender, RoutedEventArgs e)
    {
        var associated = FileAssociationHelper.IsVpyAssociated();
        var (_, message) = associated
            ? FileAssociationHelper.UnregisterVpyAssociation()
            : FileAssociationHelper.RegisterVpyAssociation();
        RefreshVpyAssociationStatus(message);
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        var updated = AppSettingsStore.Normalize(_initial with
        {
            Language = (LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
            Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
            EditorFontSize = (double)(FontSizeBox.Value ?? 13m),
            ShowLineNumbers = LineNumbersCheck.IsChecked == true,
            ShowSignatureHelp = SignatureHelpCheck.IsChecked == true,
            AutoDiagnostics = AutoDiagnosticsCheck.IsChecked == true,
            AutoReloadPreviewOnSave = AutoReloadOnSaveCheck.IsChecked == true,
            DisplayScalingMode = (DisplayScalingBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto",
            OutputSyncMode = (OutputSyncModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "frame",
            SilentSnapshot = SilentSnapshotCheck.IsChecked == true,
            SnapshotTemplate = SnapshotTemplateBox.Text?.Trim() ?? SnapshotPathHelper.DefaultTemplate,
            ChromaKernel = (ChromaKernelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "bicubic",
            DitherMode = (DitherModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "ordered",
            DefaultTargetPeakNits = (float)(TargetNitsBox.Value ?? 203m),
            CacheBudgetMb = (int)(CacheBudgetBox.Value ?? 1024m),
            VsScriptLibPath = VsLibPathBox.Text?.Trim() ?? string.Empty,
            PythonExecutablePath = PythonExePathBox.Text?.Trim() ?? string.Empty,
            ShowSendToFe = ShowSendToFeCheck.IsChecked == true,
            FePipeName = FePipeBox.Text ?? FeBridgeClient.DefaultPipeName
        });
        SavedSettings = updated;
        Close();
    }
}
