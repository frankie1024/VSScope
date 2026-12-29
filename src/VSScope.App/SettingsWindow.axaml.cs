using System.Diagnostics;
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
    private readonly InstallChannel _installChannel;
    private readonly string _currentVersion;
    private CancellationTokenSource? _updateCts;

    public AppSettings? SavedSettings { get; private set; }
    public UpdateCheckResult? LatestUpdateResult { get; private set; }

    public SettingsWindow() : this(new AppSettings(), null, null, false, null) { }

    public SettingsWindow(
        AppSettings current,
        string? activeVsLibPath = null,
        Func<string?>? generateStubCallback = null,
        bool feConnected = false,
        UpdateCheckResult? cachedUpdateResult = null)
    {
        _initial = AppSettingsStore.Normalize(current);
        _activeVsLibPath = activeVsLibPath;
        _generateStubCallback = generateStubCallback;
        _feConnected = feConnected;
        _installChannel = UpdateChecker.DetectInstallChannel();
        _currentVersion = UpdateChecker.GetCurrentVersion();
        LatestUpdateResult = cachedUpdateResult;
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        FileAssocSectionBorder.IsVisible = FileAssociationHelper.IsSupported;
        NavIntegrationsBtn.IsVisible = FileAssociationHelper.IsSupported || OperatingSystem.IsWindows();
        GenerateStubBtn.IsVisible = generateStubCallback is not null;
        ApplyLocalization();
        LoadValues(_initial);
        UpdateFePipeRowVisibility();
        RefreshVpyAssociationStatus();
        RenderUpdateResult(LatestUpdateResult);
        Closed += (_, _) =>
        {
            try { _updateCts?.Cancel(); } catch { }
            _updateCts?.Dispose();
            _updateCts = null;
        };
    }

    private void ApplyLocalization()
    {
        Title = L.T("设置 — VSScope", "Settings — VSScope");
        NavTitleText.Text = L.T("设置", "SETTINGS");
        NavAppearanceLabel.Text = L.T("外观与编辑器", "Appearance");
        NavPreviewLabel.Text = L.T("预览与渲染", "Preview & GPU");
        NavRuntimeLabel.Text = L.T("运行时环境", "Runtime");
        NavIntegrationsLabel.Text = L.T("关联与联动", "Integrations");
        NavAboutLabel.Text = L.T("关于与更新", "About & Updates");
        NavVersionText.Text = $"VSScope v{_currentVersion}";
        NavChannelText.Text = _installChannel == InstallChannel.PyPiWheel
            ? L.T("PyPI Wheel 版", "PyPI Wheel")
            : L.T($"桌面便携版 · {UpdateChecker.GetPlatformRid()}", $"Desktop · {UpdateChecker.GetPlatformRid()}");

        SecAppearanceText.Text = L.T("外观与编辑器", "Appearance & Editor");
        LblLanguage.Text = L.T("界面语言", "Language");
        LangSystemItem.Content = L.T("跟随系统", "Follow System");
        LblTheme.Text = L.T("主题", "Theme");
        ThemeSystemItem.Content = L.T("跟随系统", "System");
        ThemeDarkItem.Content = L.T("深色", "Dark");
        ThemeLightItem.Content = L.T("浅色", "Light");
        LblStartupBehavior.Text = L.T("启动时", "On Startup");
        StartupNewTabItem.Content = L.T("打开新的空白标签页（默认）", "Open a new blank tab (Default)");
        StartupRestoreItem.Content = L.T("继续上次未关闭的标签页", "Continue where you left off");
        LblFontSize.Text = L.T("编辑器字号", "Editor Font Size");
        LineNumbersLabel.Text = L.T("在编辑器中显示行号", "Show line numbers in script editor");
        WordWrapLabel.Text = L.T("编辑器自动换行 (Alt+Z)", "Word wrap in script editor (Alt+Z)");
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
        LblExportBitDepth.Text = L.T("PNG 导出位深", "PNG Export Bit Depth");
        ExportBitDepthAutoItem.Content = L.T("自动（HDR 用 16-bit）", "Auto (16-bit for HDR)");
        ExportBitDepth8Item.Content = L.T("8-bit RGB24", "8-bit RGB24");
        ExportBitDepth16Item.Content = L.T("16-bit RGB48", "16-bit RGB48");
        LblExportChroma.Text = L.T("PNG 导出色度上采样", "PNG Export Chroma Kernel");
        ExportErrorDiffusionLabel.Text = L.T("8-bit PNG 导出启用误差扩散抖动", "Enable error-diffusion dithering for 8-bit PNG export");
        LblChroma.Text = L.T("预览色度升采样算法 (GPU)", "Preview Chroma Upsampling (GPU)");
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

        SecAboutPageTitle.Text = L.T("关于 VSScope 与软件更新", "About VSScope & Updates");
        AboutAppTitleText.Text = $"VSScope v{_currentVersion}";
        AboutChannelBadgeText.Text = _installChannel == InstallChannel.PyPiWheel ? "PyPI Wheel" : "Desktop Portable";
        OpenRepoBtn.Content = "GitHub";
        OpenReleasesBtn.Content = L.T("发布页 (Releases)", "Releases");
        OpenIssuesBtn.Content = L.T("问题反馈 (Issues)", "Issues");
        SecUpdatesText.Text = L.T("版本更新检查", "Software Updates");
        AutoCheckUpdatesLabel.Text = L.T("启动时自动检查更新", "Automatically check for updates on startup");
        CheckUpdateBtn.Content = L.T("检查更新", "Check for Updates");
        UpdateOpenReleaseBtn.Content = L.T("打开发布页", "View Release Notes");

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
        NavAboutBtn.IsChecked = tag == "about";

        PageAppearance.IsVisible = tag == "appearance";
        PagePreview.IsVisible = tag == "preview";
        PageRuntime.IsVisible = tag == "runtime";
        PageIntegrations.IsVisible = tag == "integrations";
        PageAbout.IsVisible = tag == "about";
    }

    private void LoadValues(AppSettings s)
    {
        SelectByTag(LanguageBox, s.Language, 0);
        SelectByTag(ThemeBox, s.Theme, 0);
        SelectByTag(StartupBehaviorBox, s.StartupBehavior, 0);
        FontSizeBox.Value = (decimal)s.EditorFontSize;
        LineNumbersCheck.IsChecked = s.ShowLineNumbers;
        WordWrapCheck.IsChecked = s.WordWrap;
        SignatureHelpCheck.IsChecked = s.ShowSignatureHelp;
        AutoDiagnosticsCheck.IsChecked = s.AutoDiagnostics;
        AutoReloadOnSaveCheck.IsChecked = s.AutoReloadPreviewOnSave;
        SelectByTag(DisplayScalingBox, s.DisplayScalingMode, 0);
        SelectByTag(OutputSyncModeBox, s.OutputSyncMode, 0);
        SilentSnapshotCheck.IsChecked = s.SilentSnapshot;
        SnapshotTemplateBox.Text = s.SnapshotTemplate;
        SnapshotTemplateBox.IsEnabled = s.SilentSnapshot;
        SelectByTag(ExportBitDepthBox, s.ExportPngBitDepth, 0);
        SelectByTag(ExportChromaKernelBox, s.ExportChromaKernel, 0);
        ExportErrorDiffusionCheck.IsChecked = s.ExportErrorDiffusionDither;
        SelectByTag(ChromaKernelBox, s.ChromaKernel, 2);
        SelectByTag(DitherModeBox, s.DitherMode, 0);
        TargetNitsBox.Value = (decimal)Math.Round(s.DefaultTargetPeakNits);
        CacheBudgetBox.Value = s.CacheBudgetMb;
        VsLibPathBox.Text = s.VsScriptLibPath;
        PythonExePathBox.Text = s.PythonExecutablePath;
        ShowSendToFeCheck.IsChecked = s.ShowSendToFe;
        FePipeBox.Text = s.FePipeName;
        AutoCheckUpdatesCheck.IsChecked = s.AutoCheckUpdates;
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

    private void RenderUpdateResult(UpdateCheckResult? result)
    {
        NavAboutLabel.Text = result?.HasUpdate == true
            ? L.T("关于与更新 ●", "About & Updates ●")
            : L.T("关于与更新", "About & Updates");

        if (result is null)
        {
            UpdateStatusText.Text = L.T($"当前版本：v{_currentVersion}", $"Current version: v{_currentVersion}");
            UpdateNotesBorder.IsVisible = false;
            UpdateActionRow.IsVisible = false;
            return;
        }

        if (result.HasUpdate)
        {
            var dateStr = result.PublishedAt is { } dt ? $" · {dt.LocalDateTime:yyyy-MM-dd}" : string.Empty;
            UpdateStatusText.Text = L.T(
                $"发现新版本 v{result.LatestVersion}（当前 v{result.CurrentVersion}，来源：{result.Source}{dateStr}）",
                $"Update available: v{result.LatestVersion} (current v{result.CurrentVersion}, via {result.Source}{dateStr})");
            if (!string.IsNullOrWhiteSpace(result.ReleaseNotes))
            {
                UpdateNotesText.Text = result.ReleaseNotes;
                UpdateNotesBorder.IsVisible = true;
            }
            else
            {
                UpdateNotesBorder.IsVisible = false;
            }

            if (_installChannel == InstallChannel.PyPiWheel)
            {
                UpdatePrimaryActionBtn.Content = L.T("复制 pip 升级命令", "Copy pip Upgrade Command");
            }
            else if (!string.IsNullOrWhiteSpace(result.AssetName))
            {
                var sizeStr = result.AssetSizeBytes is > 0 ? $" ({result.AssetSizeBytes.Value / (1024.0 * 1024.0):F1} MB)" : string.Empty;
                UpdatePrimaryActionBtn.Content = L.T($"下载更新包{sizeStr}", $"Download Update{sizeStr}");
            }
            else
            {
                UpdatePrimaryActionBtn.Content = L.T("前往下载新版", "Download Latest");
            }
            UpdateActionRow.IsVisible = true;
        }
        else
        {
            UpdateStatusText.Text = L.T(
                $"已是最新版本 v{result.CurrentVersion}",
                $"You're up to date (v{result.CurrentVersion})");
            UpdateNotesBorder.IsVisible = false;
            UpdateActionRow.IsVisible = false;
        }
    }

    private async void OnCheckUpdatesClicked(object? sender, RoutedEventArgs e)
    {
        try { _updateCts?.Cancel(); } catch { }
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        CheckUpdateBtn.IsEnabled = false;
        CheckUpdateBtn.Content = L.T("检查中...", "Checking...");
        UpdateStatusText.Text = L.T("正在向 GitHub Releases / PyPI 查询最新版本...", "Querying GitHub Releases / PyPI for latest version...");
        try
        {
            var checker = new UpdateChecker();
            var res = await checker.CheckForUpdatesAsync(_currentVersion, ct: ct);
            LatestUpdateResult = res;
            RenderUpdateResult(res);
        }
        catch (OperationCanceledException)
        {
            // Window closed or superseded
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = L.T($"检查更新失败：{ex.Message}", $"Update check failed: {ex.Message}");
            UpdateNotesBorder.IsVisible = false;
            UpdateActionRow.IsVisible = false;
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
            CheckUpdateBtn.Content = L.T("检查更新", "Check for Updates");
        }
    }

    private async void OnUpdatePrimaryActionClicked(object? sender, RoutedEventArgs e)
    {
        if (LatestUpdateResult is not { } res) return;
        if (_installChannel == InstallChannel.PyPiWheel)
        {
            if (Clipboard is not null)
            {
                await Clipboard.SetTextAsync("pip install -U vsscope");
                UpdateStatusText.Text = L.T("已复制升级命令：pip install -U vsscope（uv 用户可运行 uv tool upgrade vsscope）", "Copied: pip install -U vsscope (or run: uv tool upgrade vsscope)");
            }
            return;
        }
        OpenExternalUrl(string.IsNullOrWhiteSpace(res.DownloadUrl) ? res.ReleaseUrl : res.DownloadUrl);
    }

    private void OnUpdateOpenReleaseClicked(object? sender, RoutedEventArgs e) =>
        OpenExternalUrl(LatestUpdateResult?.ReleaseUrl ?? UpdateChecker.ReleasesUrl);

    private void OnOpenRepoClicked(object? sender, RoutedEventArgs e) => OpenExternalUrl(UpdateChecker.RepoUrl);
    private void OnOpenReleasesClicked(object? sender, RoutedEventArgs e) => OpenExternalUrl(UpdateChecker.ReleasesUrl);
    private void OnOpenIssuesClicked(object? sender, RoutedEventArgs e) => OpenExternalUrl(UpdateChecker.IssuesUrl);

    private void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            UpdateStatusText.Text = L.T("已阻止非法的外部链接。", "Blocked invalid external URL.");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = L.T($"无法打开链接：{ex.Message}", $"Could not open URL: {ex.Message}");
        }
    }

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        var updated = AppSettingsStore.Normalize(_initial with
        {
            Language = (LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
            Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
            StartupBehavior = (StartupBehaviorBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "new_tab",
            EditorFontSize = (double)(FontSizeBox.Value ?? 13m),
            ShowLineNumbers = LineNumbersCheck.IsChecked == true,
            WordWrap = WordWrapCheck.IsChecked == true,
            ShowSignatureHelp = SignatureHelpCheck.IsChecked == true,
            AutoDiagnostics = AutoDiagnosticsCheck.IsChecked == true,
            AutoReloadPreviewOnSave = AutoReloadOnSaveCheck.IsChecked == true,
            DisplayScalingMode = (DisplayScalingBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto",
            OutputSyncMode = (OutputSyncModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "frame",
            SilentSnapshot = SilentSnapshotCheck.IsChecked == true,
            SnapshotTemplate = SnapshotTemplateBox.Text?.Trim() ?? SnapshotPathHelper.DefaultTemplate,
            ExportPngBitDepth = (ExportBitDepthBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto",
            ExportChromaKernel = (ExportChromaKernelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "bicubic",
            ExportErrorDiffusionDither = ExportErrorDiffusionCheck.IsChecked == true,
            ChromaKernel = (ChromaKernelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "bicubic",
            DitherMode = (DitherModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "ordered",
            DefaultTargetPeakNits = (float)(TargetNitsBox.Value ?? 203m),
            CacheBudgetMb = (int)(CacheBudgetBox.Value ?? 1024m),
            VsScriptLibPath = VsLibPathBox.Text?.Trim() ?? string.Empty,
            PythonExecutablePath = PythonExePathBox.Text?.Trim() ?? string.Empty,
            ShowSendToFe = ShowSendToFeCheck.IsChecked == true,
            FePipeName = FePipeBox.Text ?? FeBridgeClient.DefaultPipeName,
            AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true
        });
        SavedSettings = updated;
        Close();
    }
}
