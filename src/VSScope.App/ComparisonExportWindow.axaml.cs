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

        Title = L.T("对比导出与智能命名 — VSScope", "Comparison Export & Naming — VSScope");
        SecNamingText.Text = L.T("智能文件命名规则", "Smart File Naming Rule");
        LblTemplate.Text = L.T("命名模板", "Template");
        LblPattern.Text = L.T("正则提取", "Regex Pattern");
        LblParams.Text = L.T("参数覆盖", "Params");
        PatternBox.Watermark = L.T("可选命名捕获组，如 (?<params>crf\\d+)", "optional named groups, e.g. (?<params>crf\\d+)");
        ParamsBox.Watermark = L.T("可选覆盖 {params}", "optional override for {params}");
        SecHtmlText.Text = L.T("离线对比 HTML", "Offline Comparison HTML");
        LblHtmlMode.Text = L.T("打包模式", "Package Mode");
        HtmlAutoItem.Content = L.T("自动（≤10 帧单文件内嵌，>10 帧文件夹链接）", "Auto (Single File ≤10 frames, Folder Linked >10)");
        HtmlEmbedItem.Content = L.T("单文件内嵌（Base64 PNG）", "Single-File Embedded (Base64 PNGs)");
        HtmlLinkedItem.Content = L.T("文件夹链接（images/ + index.html）", "Folder Linked (images/ + index.html)");
        SecSlowPicsText.Text = L.T("上传 slow.pics", "slow.pics Upload");
        LblCollection.Text = L.T("合集标题", "Collection");
        CollectionNameBox.Watermark = L.T("合集名称", "Collection title");
        SlowPicsPublicCheck.Content = L.T("公开合集", "Public");
        LblAccount.Text = L.T("账号（可选）", "Account");
        SlowPicsUserBox.Watermark = L.T("用户名（留空则匿名）", "Username (optional)");
        SlowPicsPassBox.Watermark = L.T("密码（可选）", "Password (optional)");
        ResetNamingBtn.Content = L.T("重置命名", "Reset Naming");
        CancelBtn.Content = L.T("取消", "Cancel");
        ExportPngBtn.Content = L.T("导出 PNG", "Export PNGs");
        ExportHtmlBtn.Content = L.T("离线 HTML", "Offline HTML");
        UploadSlowPicsBtn.Content = L.T("上传 slow.pics", "Upload slow.pics");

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
            NamingPreviewText.Text = L.T($"预览：{preview}", $"Preview: {preview}");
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

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();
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
