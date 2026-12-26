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
        TitleText.Text = L.T("自动诊断黑边/可变黑边、脏边、交错/拉丝与锯齿并组合修复", "Auto-diagnose black bars, variable borders, dirty edges, combing & aliasing and build repair pipeline");
        DeepScanBtn.Content = L.T("深度诊断扫描 (36 帧)", "Deep Diagnostic Scan (36f)");
        DeepScanBtn.IsVisible = deepScanCallback is not null;

        LblEdgeMode.Text = L.T("黑边/脏边处理", "Border / Edge Fix");
        BbmodItem.Content = L.T("awsmfunc.bbmod（边缘亮度/色度平衡修复，BD 推荐）", "awsmfunc.bbmod (BalanceBorders Mod, Recommended for BD)");
        EdgeFixerItem.Content = Badge(L.T("edgefixer.Continuity（连续性修边，保持分辨率）", "edgefixer.Continuity (Continuity Edge Fix, Preserves Resolution)"), "edgefixer");
        FillBordersItem.Content = Badge(L.T("fb.FillBorders（fillmargins 模式填充）", "fb.FillBorders (fillmargins mode)"), "fb");
        CropOnlyItem.Content = L.T("仅 std.Crop（按色度模数额外裁掉脏边）", "Crop Only (std.Crop Subsampling-Aligned)");

        LblDeinterlace.Text = L.T("反交错 / IVTC", "Deinterlace / IVTC");
        DeintNoneItem.Content = L.T("不处理", "None");
        DeintVivtcItem.Content = Badge(L.T("vsdeinterlace IVTC（vfm + vdecimate，29.97→23.976）", "vsdeinterlace IVTC (vfm + vdecimate, 29.97→23.976)"), "vivtc");
        DeintBwdifItem.Content = Badge(L.T("vsaa.BWDIF（快速运动自适应反交错）", "vsaa.BWDIF (Fast Motion-Adaptive Deinterlace)"), "bwdif");
        DeintQtgmcItem.Content = L.T("vsdeinterlace.QTempGaussMC（高质量运动补偿反交错）", "vsdeinterlace.QTempGaussMC (High-Quality QTGMC)");

        LblAa.Text = L.T("抗锯齿 (AA)", "Anti-Aliasing (AA)");
        AaNoneItem.Content = L.T("不处理", "None");
        AaEedi3Item.Content = L.T("vsaa.based_aa + EEDI3（强效边缘导向抗锯齿）", "vsaa.based_aa + EEDI3 (Strong Edge-Directed AA)");
        AaNnedi3Item.Content = L.T("vsaa.based_aa + NNEDI3（平衡推荐）", "vsaa.based_aa + NNEDI3 (Balanced, Recommended)");

        LblDeband.Text = L.T("去色带 (Deband)", "Deband");
        DebandNoneItem.Content = L.T("不处理", "None");
        DebandF3kdbItem.Content = L.T("vsdeband.f3k_deband（经典 f3kdb 去色带）", "vsdeband.f3k_deband (Classic f3kdb Deband)");
        DebandPlaceboItem.Content = Badge(L.T("placebo_deband + detail_mask_neo（细节遮罩保护，推荐）", "placebo_deband + detail_mask_neo (Detail-Masked, Recommended)"), "placebo");

        LblPreview.Text = L.T("将写入脚本的滤镜代码预览", "Preview of script snippet to insert");
        CancelBtn.Content = L.T("取消", "Cancel");
        ApplyBtn.Content = L.T("写入脚本并预览", "Apply & Preview");

        // Auto-select the best installed border-repair plugin so users don't hit missing-plugin errors
        if (loadedPlugins is { Count: > 0 })
        {
            if (loadedPlugins.Contains("edgefixer")) EdgeModeComboBox.SelectedIndex = 1;
            else if (loadedPlugins.Contains("fb")) EdgeModeComboBox.SelectedIndex = 2;
            else EdgeModeComboBox.SelectedIndex = 3; // std.Crop only (no external border plugin required)
        }

        if (_report is not null)
        {
            ApplyAutoRecommendations(_report, loadedPlugins);
        }

        _suppressUiEvents = false;
        UpdateSummaryAndPreview();
    }

    private void ApplyAutoRecommendations(DirtyEdgeReport report, IReadOnlySet<string>? loadedPlugins = null)
    {
        var prev = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            if (report.InterlaceDetected && DeinterlaceComboBox.SelectedIndex == 0)
            {
                if (string.Equals(report.InterlaceRecommendation, "vivtc", StringComparison.OrdinalIgnoreCase)
                    && (loadedPlugins is not { Count: > 0 } || loadedPlugins.Contains("vivtc")))
                {
                    DeinterlaceComboBox.SelectedIndex = 1; // vivtc IVTC
                }
                else if (loadedPlugins is not { Count: > 0 } || loadedPlugins.Contains("bwdif"))
                {
                    DeinterlaceComboBox.SelectedIndex = 2; // bwdif
                }
                else
                {
                    DeinterlaceComboBox.SelectedIndex = 3; // QTGMC
                }
            }
            if (report.AliasingDetected && AaComboBox.SelectedIndex == 0)
            {
                AaComboBox.SelectedIndex = 2; // vsaa Nnedi3 (balanced default)
            }
        }
        finally
        {
            _suppressUiEvents = prev;
        }
    }

    private RepairWizardOptions BuildOptions()
    {
        var edgeMode = ((EdgeModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "bbmod" => DirtyEdgeRepairMode.AwsmfuncBbmod,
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
            "f3k_deband" => RepairDebandPreset.F3kDeband,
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
                ? FormatReportSummary(_report)
                : L.T("尚未运行诊断扫描 — 可点击右侧「深度诊断扫描」自动检测黑边、可变黑边、脏边、隔行拉丝与锯齿。",
                      "No diagnostic scan yet — click Deep Diagnostic Scan to auto-detect borders, variable crop, dirty edges, combing & aliasing.");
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
        PreviewCodeBox.Text = full
            .Replace("{var}", "clip", StringComparison.Ordinal)
            .Replace("{target}", "repaired", StringComparison.Ordinal)
            .Replace("{alias}", "awf", StringComparison.Ordinal);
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
        EdgeSummaryText.Text = L.T("正在深度扫描 36 帧（黑边/可变黑边、Y/U/V 脏边、隔行拉丝、锯齿）...", "Running 36-frame deep scan (borders, variable crop, Y/U/V dirty edges, combing & aliasing)...");
        try
        {
            var scanned = await _deepScanCallback(cts.Token);
            if (cts.IsCancellationRequested) return;
            if (scanned is not null)
            {
                _report = scanned;
                ApplyAutoRecommendations(scanned);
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

    private static string FormatReportSummary(DirtyEdgeReport r)
    {
        var summary = RepairScriptBuilder.FormatReportSummary(r, L.IsZh);
        var lines = new List<string>(4)
        {
            L.T($"已扫描 {r.SampledFrames} 帧（置信度 {r.Confidence:P0}）：{summary}",
                $"Scanned {r.SampledFrames}f (conf {r.Confidence:P0}): {summary}")
        };
        if (r.VariableCrop)
        {
            var fList = r.VariableCropFrames is { Count: > 0 } ? $" (#{string.Join(", #", r.VariableCropFrames)})" : string.Empty;
            lines.Add(L.T($"⚠ 检测到可变黑边（差异 ≥ {r.VariableCropDelta} px）{fList} — 建议核对画幅切换帧，勿盲目全局裁切。",
                          $"⚠ Variable borders detected (Δ≥{r.VariableCropDelta}px){fList} — verify aspect-ratio changes before cropping."));
        }
        if (r.InterlaceDetected)
        {
            var rec = string.Equals(r.InterlaceRecommendation, "vivtc", StringComparison.OrdinalIgnoreCase) ? "vivtc IVTC" : "BWDIF / QTGMC";
            var fList = r.CombingFrames is { Count: > 0 } ? $" (#{string.Join(", #", r.CombingFrames)})" : string.Empty;
            lines.Add(L.T($"⚠ 检测到交错/拉丝（峰值 {r.CombingScore:F2}%）{fList} — 已自动推荐 {rec}。",
                          $"⚠ Interlacing / combing detected (peak {r.CombingScore:F2}%){fList} — recommended: {rec}."));
        }
        if (r.AliasingDetected)
        {
            var fList = r.AliasingFrames is { Count: > 0 } ? $" (#{string.Join(", #", r.AliasingFrames)})" : string.Empty;
            lines.Add(L.T($"⚠ 检测到斜线锯齿（{r.AliasingScore} 个区域）{fList} — 已自动推荐抗锯齿 (AA)。",
                          $"⚠ Diagonal aliasing detected ({r.AliasingScore} tiles){fList} — recommended: AA."));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnApplyClicked(object? sender, RoutedEventArgs e)
    {
        Result = BuildOptions();
        Close();
    }
}
