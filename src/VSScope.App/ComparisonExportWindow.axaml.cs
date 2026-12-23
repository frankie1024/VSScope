using Avalonia.Controls;
using Avalonia.Interactivity;
using VSScope.Core;

namespace VSScope.App;

public enum ComparisonExportAction
{
    None,
    ExportPngPack,
    ExportOfflineHtml,
    UploadSlowPics
}

public sealed record ComparisonExportRequest(
    ComparisonExportAction Action,
    ComparisonNamingOptions Naming,
    HtmlPackageMode HtmlMode,
    string CollectionName,
    bool SlowPicsPublic,
    bool SlowPicsNsfw,
    string? SlowPicsUsername,
    string? SlowPicsPassword);

public sealed partial class ComparisonExportWindow : Window
{
    private readonly string _docName;
    private readonly string? _sourceName;
    private readonly string? _encodeName;

    public ComparisonExportRequest? Result { get; private set; }
    public ComparisonNamingOptions UpdatedNaming { get; private set; }

    public ComparisonExportWindow() : this(new ComparisonNamingOptions(ComparisonNamingRule.DefaultTemplate), "script.vpy", "Source", "Encode") { }

    public ComparisonExportWindow(
        ComparisonNamingOptions initialNaming,
        string documentName,
        string? sourceName,
        string? encodeName)
    {
        _docName = documentName;
        _sourceName = sourceName;
        _encodeName = encodeName;
        UpdatedNaming = initialNaming;
        InitializeComponent();

        TemplateBox.Text = string.IsNullOrWhiteSpace(initialNaming.Template) ? ComparisonNamingRule.DefaultTemplate : initialNaming.Template;
        PatternBox.Text = initialNaming.Pattern;
        ParamsBox.Text = initialNaming.Parameters;
        CollectionNameBox.Text = Path.GetFileNameWithoutExtension(documentName);
        UpdatePreview();
    }

    private ComparisonNamingOptions CurrentNaming() => new(
        TemplateBox.Text ?? ComparisonNamingRule.DefaultTemplate,
        PatternBox.Text ?? string.Empty,
        ParamsBox.Text ?? string.Empty);

    private void OnNamingInputChanged(object? sender, TextChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        var opts = CurrentNaming();
        if (ComparisonNamingRule.TryValidate(opts, _docName, _sourceName, _encodeName, out var preview, out var err))
        {
            NamingPreviewText.Text = $"Preview: {preview}";
        }
        else
        {
            NamingPreviewText.Text = $"⚠ {err}";
        }
    }

    private void OnResetNamingClicked(object? sender, RoutedEventArgs e)
    {
        TemplateBox.Text = ComparisonNamingRule.DefaultTemplate;
        PatternBox.Text = string.Empty;
        ParamsBox.Text = string.Empty;
        UpdatePreview();
    }

    private void OnExportPngClicked(object? sender, RoutedEventArgs e) => Finish(ComparisonExportAction.ExportPngPack);
    private void OnExportHtmlClicked(object? sender, RoutedEventArgs e) => Finish(ComparisonExportAction.ExportOfflineHtml);
    private void OnUploadSlowPicsClicked(object? sender, RoutedEventArgs e) => Finish(ComparisonExportAction.UploadSlowPics);

    private void Finish(ComparisonExportAction action)
    {
        var naming = CurrentNaming();
        if (!ComparisonNamingRule.TryValidate(naming, _docName, _sourceName, _encodeName, out _, out var err))
        {
            NamingPreviewText.Text = $"⚠ {err}";
            return;
        }

        UpdatedNaming = naming;
        var htmlMode = ((HtmlModeBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "embedded" => HtmlPackageMode.SingleFileEmbedded,
            "linked" => HtmlPackageMode.FolderLinked,
            _ => HtmlPackageMode.Auto
        };
        Result = new ComparisonExportRequest(
            action,
            naming,
            htmlMode,
            CollectionNameBox.Text?.Trim() ?? string.Empty,
            SlowPicsPublicCheck.IsChecked == true,
            SlowPicsNsfwCheck.IsChecked == true,
            string.IsNullOrWhiteSpace(SlowPicsUserBox.Text) ? null : SlowPicsUserBox.Text.Trim(),
            string.IsNullOrEmpty(SlowPicsPassBox.Text) ? null : SlowPicsPassBox.Text);
        Close();
    }
}
