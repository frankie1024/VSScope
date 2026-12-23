using Avalonia.Controls;
using Avalonia.Interactivity;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class SettingsWindow : Window
{
    public AppSettings? SavedSettings { get; private set; }

    public SettingsWindow() : this(new AppSettings()) { }

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        LoadValues(AppSettingsStore.Normalize(current));
    }

    private void LoadValues(AppSettings s)
    {
        SelectByTag(ThemeBox, s.Theme, 0);
        FontSizeBox.Value = (decimal)s.EditorFontSize;
        LineNumbersCheck.IsChecked = s.ShowLineNumbers;
        AutoDiagnosticsCheck.IsChecked = s.AutoDiagnostics;
        AutoReloadOnSaveCheck.IsChecked = s.AutoReloadPreviewOnSave;
        SelectByTag(ChromaKernelBox, s.ChromaKernel, 2);
        SelectByTag(DitherModeBox, s.DitherMode, 0);
        TargetNitsBox.Value = (decimal)Math.Round(s.DefaultTargetPeakNits);
        CacheBudgetBox.Value = s.CacheBudgetMb;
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

    private void OnResetDefaultsClicked(object? sender, RoutedEventArgs e) => LoadValues(new AppSettings());

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        var updated = AppSettingsStore.Normalize(new AppSettings
        {
            Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
            EditorFontSize = (double)(FontSizeBox.Value ?? 13m),
            ShowLineNumbers = LineNumbersCheck.IsChecked == true,
            AutoDiagnostics = AutoDiagnosticsCheck.IsChecked == true,
            AutoReloadPreviewOnSave = AutoReloadOnSaveCheck.IsChecked == true,
            ChromaKernel = (ChromaKernelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "bicubic",
            DitherMode = (DitherModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "ordered",
            DefaultTargetPeakNits = (float)(TargetNitsBox.Value ?? 203m),
            CacheBudgetMb = (int)(CacheBudgetBox.Value ?? 1024m),
            ShowSendToFe = ShowSendToFeCheck.IsChecked == true,
            FePipeName = FePipeBox.Text ?? FeBridgeClient.DefaultPipeName
        });
        SavedSettings = updated;
        Close();
    }
}
