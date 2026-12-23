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
    bool SkipCombed);

public sealed partial class SmartSampleWindow : Window
{
    public SmartSampleOptions? Result { get; private set; }

    public SmartSampleWindow() : this(1000) { }

    public SmartSampleWindow(uint totalFrames)
    {
        InitializeComponent();
        Title = L.T("智能抽帧 — VSScope", "Smart Frame Sampling — VSScope");
        HeadingText.Text = L.T("按亮度分桶抽取代表帧到对比篮", "Sample Representative Frames into Basket");
        LblStart.Text = L.T("起始帧", "Start");
        LblEnd.Text = L.T("结束帧", "End");
        LblNormal.Text = L.T("正常场景", "Normal");
        LblDark.Text = L.T("暗场", "Dark");
        LblLight.Text = L.T("亮场", "Light");
        LblPictTypes.Text = L.T("允许的帧类型（全部不选表示不限制）", "Allowed Picture Types (leave all unchecked for any)");
        RequireSamePictCheck.Content = L.T("要求所有输出帧类型 (_PictType) 一致", "Require matching _PictType across outputs");
        SkipCombedCheck.Content = L.T("跳过梳状交错帧 (_Combed=1)", "Skip combed frames (_Combed=1)");
        CancelBtn.Content = L.T("取消", "Cancel");
        ConfirmBtn.Content = L.T("开始抽帧", "Sample");

        var max = totalFrames > 0 ? totalFrames - 1 : 0u;
        var skip = totalFrames > 100 ? (uint)Math.Round(max * 0.08) : 0u;
        StartFrameBox.Maximum = max;
        EndFrameBox.Maximum = max;
        StartFrameBox.Value = skip;
        EndFrameBox.Value = max >= skip ? max - skip : max;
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
            ValidationText.Text = L.T("请至少设置一个抽帧数量（正常/暗场/亮场）。", "Set at least one sample count (Normal, Dark, or Light).");
            ValidationText.IsVisible = true;
            return;
        }
        ValidationText.IsVisible = false;

        var types = new List<string>(3);
        if (PictICheck.IsChecked == true) types.Add("I");
        if (PictPCheck.IsChecked == true) types.Add("P");
        if (PictBCheck.IsChecked == true) types.Add("B");

        Result = new SmartSampleOptions(
            start,
            rawEnd,
            normal,
            dark,
            light,
            types,
            RequireSamePictCheck.IsChecked == true,
            SkipCombedCheck.IsChecked == true);
        Close();
    }
}
