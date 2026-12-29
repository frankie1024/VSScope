using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace VSScope.App;

public sealed record SmartSampleOptions(
    uint StartFrame,
    uint EndFrame,
    uint NormalCount,
    uint DarkCount,
    uint LightCount,
    IReadOnlyList<string> PictureTypes,
    bool RequireSamePictType,
    bool SkipCombed,
    ulong? Seed = null,
    uint MinSpacing = 0,
    bool ExcludeExistingBasket = true,
    bool TimeSync = false,
    string PictTypeScope = "primary",
    uint MotionCount = 0,
    byte? MaxIFramePct = null);

public sealed partial class SmartSampleWindow : Window
{
    private readonly uint _totalFrames;
    private bool _syncingQuotas;
    public SmartSampleOptions? Result { get; private set; }

    public SmartSampleWindow() : this(1000, 0) { }

    public SmartSampleWindow(uint totalFrames, int existingBasketCount = 0)
    {
        _totalFrames = totalFrames;
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        Title = L.T("智能抽帧 — VSScope", "Smart Frame Sampling — VSScope");
        HeadingText.Text = L.T("按亮度分布自动抽取代表帧到对比篮", "Sample Representative Frames into Basket");
        LblStart.Text = L.T("起始帧", "Start");
        LblEnd.Text = L.T("结束帧", "End");
        RangeFilmPresetBtn.Content = L.T("电影（跳过首尾 8%）", "Film (Skip 8% Intro/Outro)");
        RangeAnimePresetBtn.Content = L.T("动画（保留 OP/ED 全片）", "Anime (Full 0–100% incl. OP/ED)");
        QuotaQuickPresetBtn.Content = L.T("快速 (10 帧)", "Quick (10)");
        QuotaStdPresetBtn.Content = L.T("验收 (20 帧·暗场+高动态)", "QC (20 · Dark+Motion)");
        LblCustomTotal.Text = L.T("自定义总数", "Custom");
        ApplyCustomTotalBtn.Content = L.T("按比例分配", "Distribute");
        LblNormal.Text = L.T("常规亮度", "Normal");
        LblDark.Text = L.T("暗场", "Dark");
        LblMotion.Text = L.T("高动态", "High Motion");
        LblLight.Text = L.T("亮场", "Light");
        LblMinSpacing.Text = L.T("最小间隔 (帧)", "Min Spacing (frames)");
        UseSeedCheck.Content = L.T("种子", "Seed");
        ToolTip.SetTip(RandomizeSeedBtn, L.T("随机生成新种子", "Generate random seed"));
        LblPictTypes.Text = L.T("允许的帧类型（不选则不限）", "Allowed Picture Types (none = any)");
        PictICheck.Content = L.T("I 帧", "I-Frame");
        PictPCheck.Content = L.T("P 帧", "P-Frame");
        PictBCheck.Content = L.T("B 帧", "B-Frame");
        LblPictScope.Text = L.T("帧型过滤对象", "Filter Scope");
        PictScopePrimaryItem.Content = L.T("仅主输出（默认）", "Primary output only (Default)");
        PictScopeAllItem.Content = L.T("全部输出均须满足", "All outputs must match");
        PictScopeSecondaryItem.Content = L.T("仅对比目标（Encode / 槽位 B）", "Secondary outputs only (Encode)");
        LimitIFrameCheck.Content = L.T("限制 I 帧占比上限", "Cap I-frame ratio");
        ToolTip.SetTip(LimitIFrameCheck, L.T("保持 IPB 帧型分布均衡，避免 I 帧占比过高", "Keep a balanced IPB mix without excess I-frames"));
        RequireSamePictCheck.Content = L.T("要求所有输出帧类型 (_PictType) 一致", "Require matching _PictType across outputs");
        SkipCombedCheck.Content = L.T("跳过拉丝/交错帧 (_Combed=1)", "Skip combed frames (_Combed=1)");
        ExcludeBasketCheck.Content = existingBasketCount > 0
            ? L.T($"排除对比篮中已有的 {existingBasketCount} 帧", $"Exclude {existingBasketCount} frame(s) already in Basket")
            : L.T("排除对比篮中已有帧", "Exclude frames already in Basket");
        TimeSyncCheck.Content = L.T("跨帧率按时间戳同步对应帧 (TimeSync)", "Sync cross-FPS outputs by timestamp (TimeSync)");
        CancelBtn.Content = L.T("取消", "Cancel");
        ConfirmBtn.Content = L.T("开始抽帧", "Sample");

        var max = totalFrames > 0 ? totalFrames - 1 : 0u;
        var skip = totalFrames > 100 ? (uint)Math.Round(max * 0.08) : 0u;
        StartFrameBox.Maximum = max;
        EndFrameBox.Maximum = max;
        StartFrameBox.Value = skip;
        EndFrameBox.Value = max >= skip ? max - skip : max;
        if (totalFrames < 100) MinSpacingBox.Value = 0;
        UpdateQuotaSummary();
    }

    private void OnRangeFilmPresetClicked(object? sender, RoutedEventArgs e)
    {
        var max = _totalFrames > 0 ? _totalFrames - 1 : 0u;
        var skip = _totalFrames > 100 ? (uint)Math.Round(max * 0.08) : 0u;
        StartFrameBox.Value = skip;
        EndFrameBox.Value = max >= skip ? max - skip : max;
    }

    private void OnRangeAnimePresetClicked(object? sender, RoutedEventArgs e)
    {
        var max = _totalFrames > 0 ? _totalFrames - 1 : 0u;
        StartFrameBox.Value = 0;
        EndFrameBox.Value = max;
    }

    private void OnQuotaQuickPresetClicked(object? sender, RoutedEventArgs e)
    {
        ApplyProportionalQuota(10);
    }

    private void OnQuotaStdPresetClicked(object? sender, RoutedEventArgs e)
    {
        ApplyProportionalQuota(20);
        LimitIFrameCheck.IsChecked = true;
        MaxIFramePctBox.Value = 15;
    }

    private void OnCustomTotalKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnApplyCustomTotalClicked(sender, new RoutedEventArgs());
        }
    }

    private void OnApplyCustomTotalClicked(object? sender, RoutedEventArgs e)
    {
        var total = Math.Clamp((int)(CustomTotalBox.Value ?? 20), 1, 300);
        ApplyProportionalQuota(total);
    }

    private void ApplyProportionalQuota(int total)
    {
        // Distribute 30% Normal, 30% Dark, 25% High-Motion, 15% Light (capped at 100 per bucket)
        var dark = Math.Min(100, (int)Math.Round(total * 0.30));
        var motion = Math.Min(100, (int)Math.Round(total * 0.25));
        var light = Math.Min(100, (int)Math.Round(total * 0.15));
        var normal = Math.Clamp(total - dark - motion - light, 0, 100);
        // Handle rounding/cap remainder cleanly
        var rem = total - (normal + dark + motion + light);
        while (rem > 0)
        {
            if (normal < 100) { normal++; rem--; continue; }
            if (dark < 100) { dark++; rem--; continue; }
            if (motion < 100) { motion++; rem--; continue; }
            if (light < 100) { light++; rem--; continue; }
            break;
        }
        _syncingQuotas = true;
        try
        {
            NormalCountBox.Value = normal;
            DarkCountBox.Value = dark;
            MotionCountBox.Value = motion;
            LightCountBox.Value = light;
            CustomTotalBox.Value = Math.Clamp(normal + dark + motion + light, 1, 300);
        }
        finally
        {
            _syncingQuotas = false;
        }
        UpdateQuotaSummary();
    }

    private void OnQuotaBoxChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_syncingQuotas) return;
        UpdateQuotaSummary();
    }

    private void UpdateQuotaSummary()
    {
        if (QuotaSummaryText is null || NormalCountBox is null || DarkCountBox is null || MotionCountBox is null || LightCountBox is null) return;
        var sum = (int)(NormalCountBox.Value ?? 0) + (int)(DarkCountBox.Value ?? 0) + (int)(MotionCountBox.Value ?? 0) + (int)(LightCountBox.Value ?? 0);
        QuotaSummaryText.Text = L.T($"合计：{sum} 组", $"Total: {sum}");
        if (CustomTotalBox is not null && sum > 0)
        {
            CustomTotalBox.Value = Math.Clamp(sum, 1, 300);
        }
    }

    private void OnPictScopeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (RequireSamePictCheck is null) return;
        var scope = (PictScopeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (scope == "secondary_only")
        {
            RequireSamePictCheck.IsChecked = false;
        }
    }

    private void OnLimitIFrameToggled(object? sender, RoutedEventArgs e)
    {
        if (MaxIFramePctBox is null) return;
        MaxIFramePctBox.IsEnabled = LimitIFrameCheck.IsChecked == true;
    }

    private void OnRandomizeSeedClicked(object? sender, RoutedEventArgs e)
    {
        SeedBox.Value = Random.Shared.Next(1, 99_999_999);
        UseSeedCheck.IsChecked = true;
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnConfirmClicked(object? sender, RoutedEventArgs e)
    {
        var start = (uint)Math.Max(0, (long)(StartFrameBox.Value ?? 0));
        var rawEnd = (uint)Math.Max(0, (long)(EndFrameBox.Value ?? start));
        if (rawEnd < start)
        {
            (start, rawEnd) = (rawEnd, start);
        }
        var normal = (uint)Math.Max(0, (long)(NormalCountBox.Value ?? 0));
        var dark = (uint)Math.Max(0, (long)(DarkCountBox.Value ?? 0));
        var motion = (uint)Math.Max(0, (long)(MotionCountBox.Value ?? 0));
        var light = (uint)Math.Max(0, (long)(LightCountBox.Value ?? 0));
        if (normal + dark + motion + light == 0)
        {
            ValidationText.Text = L.T("请至少设置一个抽帧数量（常规/暗场/高动态/亮场）。", "Set at least one sample count (Normal, Dark, High Motion, or Light).");
            ValidationText.IsVisible = true;
            return;
        }
        ValidationText.IsVisible = false;

        var types = new List<string>(3);
        if (PictICheck.IsChecked == true) types.Add("I");
        if (PictPCheck.IsChecked == true) types.Add("P");
        if (PictBCheck.IsChecked == true) types.Add("B");

        ulong? seed = UseSeedCheck.IsChecked == true ? (ulong)Math.Max(0, (long)(SeedBox.Value ?? 42)) : null;
        var minSpacing = (uint)Math.Max(0, (long)(MinSpacingBox.Value ?? 0));
        var pictScope = (PictScopeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "primary";
        byte? maxIFramePct = LimitIFrameCheck.IsChecked == true
            ? (byte)Math.Clamp((int)(MaxIFramePctBox.Value ?? 15), 5, 50)
            : null;

        Result = new SmartSampleOptions(
            start,
            rawEnd,
            normal,
            dark,
            light,
            types,
            RequireSamePictCheck.IsChecked == true,
            SkipCombedCheck.IsChecked == true,
            seed,
            minSpacing,
            ExcludeBasketCheck.IsChecked == true,
            TimeSyncCheck.IsChecked == true,
            pictScope,
            motion,
            maxIFramePct);
        Close();
    }
}
