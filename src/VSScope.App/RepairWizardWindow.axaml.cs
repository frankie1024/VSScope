using Avalonia.Controls;
using Avalonia.Interactivity;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class RepairWizardWindow : Window
{
    private DirtyEdgeReport? _report;
    private string? _scanError;
    private readonly uint _subW;
    private readonly uint _subH;
    private readonly Func<CancellationToken, Task<DirtyEdgeReport?>>? _deepScanCallback;
    private CancellationTokenSource? _deepScanCts;
    private bool _suppressUiEvents = true;

    public RepairWizardOptions? Result { get; private set; }

    public RepairWizardWindow() : this(null, 1, 1, null, null) { }

    public RepairWizardWindow(
        DirtyEdgeReport? initialReport,
        uint subsamplingW,
        uint subsamplingH,
        Func<CancellationToken, Task<DirtyEdgeReport?>>? deepScanCallback,
        IReadOnlySet<string>? loadedPlugins = null)
    {
        _report = initialReport;
        _subW = subsamplingW;
        _subH = subsamplingH;
        _deepScanCallback = deepScanCallback;
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);

        Closed += (_, _) =>
        {
            var cts = Interlocked.Exchange(ref _deepScanCts, null);
            try { cts?.Cancel(); } catch { }
            cts?.Dispose();
        };

        string Badge(string label, string? requiredNs)
        {
            if (requiredNs is null || loadedPlugins is not { Count: > 0 } || loadedPlugins.Contains(requiredNs))
            {
                return label;
            }
            return $"{label}  ⚠ ({L.T("缺少", "missing")}: {requiredNs})";
        }

        Title = L.T("画面诊断与修复向导 — VSScope", "Video Repair & Diagnostic Wizard — VSScope");
        TitleText.Text = L.T("组合脏边修复、反交错/IVTC、反锯齿与去色带", "Combine Dirty-Edge Fix, IVTC/Deinterlace, AA & Deband");
        DeepScanBtn.Content = L.T("深度扫描脏边 (24 帧)", "Deep Edge Scan (24f)");
        DeepScanBtn.IsVisible = deepScanCallback is not null;

        LblEdgeMode.Text = L.T("黑边/脏边处理", "Border / Edge Fix");
        EdgeFixerItem.Content = Badge(L.T("edgefixer.Continuity（推荐，保持分辨率）", "edgefixer.Continuity (Recommended)"), "edgefixer");
        FillBordersItem.Content = Badge(L.T("fb.FillBorders（fixborders 填充）", "fb.FillBorders (fixborders)"), "fb");
        CropOnlyItem.Content = L.T("仅 std.CropRel（按模数额外裁掉脏边）", "Crop Only (std.CropRel mod-aligned)");

        LblDeinterlace.Text = L.T("反交错 / IVTC", "Deinterlace / IVTC");
        DeintNoneItem.Content = L.T("不处理", "None");
        DeintVivtcItem.Content = Badge(L.T("vivtc IVTC（VFM + VDecimate 29.97→23.976）", "vivtc IVTC (VFM + VDecimate)"), "vivtc");
        DeintBwdifItem.Content = Badge(L.T("bwdif.Bwdif（快速高质量反交错）", "bwdif.Bwdif (Fast Deinterlace)"), "bwdif");
        DeintQtgmcItem.Content = L.T("havsfunc QTGMC（Slow，高质量）", "havsfunc QTGMC (Slow)");

        LblAa.Text = L.T("反锯齿 (AA)", "Anti-Aliasing (AA)");
        AaNoneItem.Content = L.T("不处理", "None");
        AaEedi3Item.Content = L.T("vsaa Eedi3（强效边缘插值）", "vsaa Eedi3");
        AaNnedi3Item.Content = L.T("vsaa Nnedi3（自然锐利）", "vsaa Nnedi3");

        LblDeband.Text = L.T("去色带 (Deband)", "Deband");
        DebandNoneItem.Content = L.T("不处理", "None");
        DebandF3kdbItem.Content = Badge(L.T("neo_f3kdb.Deband（经典动画去色带）", "neo_f3kdb.Deband"), "neo_f3kdb");
        DebandPlaceboItem.Content = Badge(L.T("placebo.Deband（GPU Vulkan 去色带）", "placebo.Deband"), "placebo");

        LblPreview.Text = L.T("将写入脚本的滤镜代码预览", "Preview of script snippet to insert");
        CancelBtn.Content = L.T("取消", "Cancel");
        ApplyBtn.Content = L.T("写入脚本并预览", "Apply & Preview");

        // Auto-select the best installed border-repair plugin so users don't hit missing-plugin errors
        if (loadedPlugins is { Count: > 0 })
        {
            if (loadedPlugins.Contains("edgefixer")) EdgeModeComboBox.SelectedIndex = 0;
            else if (loadedPlugins.Contains("fb")) EdgeModeComboBox.SelectedIndex = 1;
            else EdgeModeComboBox.SelectedIndex = 2;
        }

        _suppressUiEvents = false;
        UpdateSummaryAndPreview();
    }

    private RepairWizardOptions BuildOptions()
    {
        var edgeMode = ((EdgeModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "fillborders" => DirtyEdgeRepairMode.FillBorders,
            "croponly" => DirtyEdgeRepairMode.CropOnly,
            _ => DirtyEdgeRepairMode.EdgeFixerContinuity
        };
        var deint = ((DeinterlaceComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "vivtc" => RepairDeinterlacePreset.VivtcIvtc,
            "bwdif" => RepairDeinterlacePreset.Bwdif,
            "qtgmc" => RepairDeinterlacePreset.Qtgmc,
            _ => RepairDeinterlacePreset.None
        };
        var aa = ((AaComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "eedi3" => RepairAaPreset.Eedi3,
            "nnedi3" => RepairAaPreset.Nnedi3,
            _ => RepairAaPreset.None
        };
        var deband = ((DebandComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "neo_f3kdb" => RepairDebandPreset.NeoF3kdb,
            "placebo" => RepairDebandPreset.Placebo,
            _ => RepairDebandPreset.None
        };
        return new RepairWizardOptions(_report, edgeMode, aa, deband, deint, _subW, _subH);
    }

    private void OnOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdateSummaryAndPreview();
    }

    private void UpdateSummaryAndPreview()
    {
        if (EdgeSummaryText is null || PreviewCodeBox is null) return;
        if (!string.IsNullOrWhiteSpace(_scanError))
        {
            EdgeSummaryText.Text = $"⚠ {_scanError}";
        }
        else
        {
            EdgeSummaryText.Text = _report is not null
                ? L.T($"已扫描 ({_report.SampledFrames} 帧，置信度 {_report.Confidence:P0})：{_report.Summary}",
                      $"Scanned ({_report.SampledFrames}f, conf {_report.Confidence:P0}): {_report.Summary}")
                : L.T("尚未扫描脏边 — 可点击右侧「深度扫描」或直接勾选下方修复预设。",
                      "No edge scan yet — click Deep Edge Scan or choose presets below.");
        }

        var opts = BuildOptions();
        var (snippet, imports) = RepairScriptBuilder.BuildWizardSnippet(opts);
        if (string.IsNullOrWhiteSpace(snippet))
        {
            PreviewCodeBox.Text = L.T("# （未选择任何修复项）", "# (No repair steps selected)");
            ApplyBtn.IsEnabled = false;
            return;
        }

        var full = imports.Count > 0
            ? string.Join('\n', imports) + "\n\n" + snippet
            : snippet;
        PreviewCodeBox.Text = full.Replace("{var}", "clip", StringComparison.Ordinal).Replace("{target}", "repaired", StringComparison.Ordinal);
        ApplyBtn.IsEnabled = true;
    }

    private async void OnDeepScanClicked(object? sender, RoutedEventArgs e)
    {
        if (_deepScanCallback is null) return;
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _deepScanCts, cts);
        try { prev?.Cancel(); } catch { }
        prev?.Dispose();

        DeepScanBtn.IsEnabled = false;
        _scanError = null;
        EdgeSummaryText.Text = L.T("正在深度扫描 24 帧黑边与 Y/U/V 脏边...", "Running 24-frame deep border & dirty-edge scan...");
        try
        {
            var scanned = await _deepScanCallback(cts.Token);
            if (cts.IsCancellationRequested) return;
            if (scanned is not null)
            {
                _report = scanned;
            }
        }
        catch (OperationCanceledException)
        {
            _scanError = L.T("深度扫描已取消。", "Deep scan cancelled.");
        }
        catch (Exception ex)
        {
            _scanError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _deepScanCts, null, cts), cts))
            {
                cts.Dispose();
            }
            if (IsVisible)
            {
                DeepScanBtn.IsEnabled = true;
                UpdateSummaryAndPreview();
            }
        }
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnApplyClicked(object? sender, RoutedEventArgs e)
    {
        Result = BuildOptions();
        Close();
    }
}
