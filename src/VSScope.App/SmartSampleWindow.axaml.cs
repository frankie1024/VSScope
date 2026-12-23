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
        var end = (uint)Math.Max(start, (long)(EndFrameBox.Value ?? start));
        var types = new List<string>(3);
        if (PictICheck.IsChecked == true) types.Add("I");
        if (PictPCheck.IsChecked == true) types.Add("P");
        if (PictBCheck.IsChecked == true) types.Add("B");

        Result = new SmartSampleOptions(
            start,
            end,
            (uint)Math.Max(0, (long)(NormalCountBox.Value ?? 0)),
            (uint)Math.Max(0, (long)(DarkCountBox.Value ?? 0)),
            (uint)Math.Max(0, (long)(LightCountBox.Value ?? 0)),
            types,
            RequireSamePictCheck.IsChecked == true,
            SkipCombedCheck.IsChecked == true);
        Close();
    }
}
