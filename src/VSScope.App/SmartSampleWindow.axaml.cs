using Avalonia.Controls;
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
    bool TimeSync = false);

public sealed partial class SmartSampleWindow : Window
{
    public SmartSampleOptions? Result { get; private set; }

    public SmartSampleWindow() : this(1000, 0) { }

    public SmartSampleWindow(uint totalFrames, int existingBasketCount = 0)
    {
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        Title = L.T("智能抽帧 — VSScope", "Smart Frame Sampling — VSScope");
        HeadingText.Text = L.T("按亮度分布自动抽取代表帧到对比篮", "Sample Representative Frames into Basket");
        LblStart.Text = L.T("起始帧", "Start");
        LblEnd.Text = L.T("结束帧", "End");
        LblNormal.Text = L.T("常规亮度", "Normal");
        LblDark.Text = L.T("暗场", "Dark");
        LblLight.Text = L.T("亮场", "Light");
        LblMinSpacing.Text = L.T("最小间隔 (帧)", "Min Spacing (frames)");
        UseSeedCheck.Content = L.T("种子", "Seed");
        ToolTip.SetTip(RandomizeSeedBtn, L.T("随机生成新种子", "Generate random seed"));
        LblPictTypes.Text = L.T("允许的帧类型（全部不选表示不限制）", "Allowed Picture Types (leave all unchecked for any)");
        PictICheck.Content = L.T("I 帧", "I-Frame");
        PictPCheck.Content = L.T("P 帧", "P-Frame");
        PictBCheck.Content = L.T("B 帧", "B-Frame");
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
        var light = (uint)Math.Max(0, (long)(LightCountBox.Value ?? 0));
        if (normal + dark + light == 0)
        {
            ValidationText.Text = L.T("请至少设置一个抽帧数量（常规/暗场/亮场）。", "Set at least one sample count (Normal, Dark, or Light).");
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
            TimeSyncCheck.IsChecked == true);
        Close();
    }
}
