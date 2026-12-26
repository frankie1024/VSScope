using Avalonia;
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
    string? SlowPicsPassword,
    IReadOnlyList<int> SelectedOutputIndices,
    bool ApplyCurrentView = false,
    bool BurnFrameInfo = false,
    int RemoveAfterDays = 0,
    string? TmdbId = null,
    IReadOnlyList<string>? Tags = null,
    bool TimeSync = false);

public sealed partial class ComparisonExportWindow : Window
{
    private readonly string _docName;
    private readonly string? _sourceName;
    private readonly string? _encodeName;
    private readonly List<(OutputDescriptor Output, CheckBox Box)> _outputChecks = [];
    private bool _suppressUiEvents = true;

    public ComparisonExportRequest? Result { get; private set; }
    public ComparisonNamingOptions UpdatedNaming { get; private set; }

    public ComparisonExportWindow() : this(new ComparisonNamingOptions(ComparisonNamingRule.DefaultTemplate), "script.vpy", "Source", "Encode", []) { }

    public ComparisonExportWindow(
        ComparisonNamingOptions initialNaming,
        string documentName,
        string? sourceName,
        string? encodeName,
        IReadOnlyList<OutputDescriptor>? outputs = null,
        bool initialTimeSync = false)
    {
        _docName = documentName;
        _sourceName = sourceName;
        _encodeName = encodeName;
        UpdatedNaming = initialNaming;
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);

        Title = L.T("导出对比图 — VSScope", "Comparison Export — VSScope");
        SecOutputsText.Text = L.T("输出选择与渲染选项", "Output Selection & Render Options");
        ApplyCurrentViewCheck.Content = L.T("应用当前预览视图（HDR 色调映射 / 亚像素对齐 / 分场显示）", "Apply active view (HDR Tone Mapping / Subpixel Shift / Separate Fields)");
        BurnFrameInfoCheck.Content = L.T("左上角叠加帧号与 _PictType 标签", "Burn frame number & _PictType badge (top-left)");
        TimeSyncExportCheck.Content = L.T("跨帧率按时间戳同步对应帧 (TimeSync)", "Sync cross-FPS outputs by timestamp (TimeSync)");
        TimeSyncExportCheck.IsChecked = initialTimeSync;

        SecNamingText.Text = L.T("文件命名规则", "File Naming Rule");
        LblTemplate.Text = L.T("命名模板", "Template");
        LblPattern.Text = L.T("正则提取", "Regex Pattern");
        LblParams.Text = L.T("参数覆盖", "Params");
        PatternBox.Watermark = L.T("可选命名捕获组，如 (?<params>crf\\d+)", "Optional named groups, e.g. (?<params>crf\\d+)");
        ParamsBox.Watermark = L.T("可选覆盖 {params}", "Optional override for {params}");
        SecHtmlText.Text = L.T("离线对比 HTML", "Offline Comparison HTML");
        LblHtmlMode.Text = L.T("打包模式", "Package Mode");
        HtmlAutoItem.Content = L.T("自动（≤10 帧单文件内嵌，>10 帧文件夹链接）", "Auto (Single File ≤10 frames, Folder Linked >10)");
        HtmlEmbedItem.Content = L.T("单文件内嵌（Base64 PNG）", "Single-File Embedded (Base64 PNGs)");
        HtmlLinkedItem.Content = L.T("文件夹链接（images/ + index.html）", "Folder Linked (images/ + index.html)");
        SecSlowPicsText.Text = L.T("上传 slow.pics", "slow.pics Upload");
        LblCollection.Text = L.T("合集标题", "Collection");
        CollectionNameBox.Watermark = L.T("合集名称", "Collection title");
        LblTmdbTags.Text = L.T("标签 / TMDB", "Tags / TMDB");
        TagsBox.Watermark = L.T("标签（逗号分隔，如 anime, 1080p）", "Tags (comma-separated, e.g. anime, 1080p)");
        TmdbIdBox.Watermark = "MOVIE_123 / TV_456";
        LblRemoveAfter.Text = L.T("过期时间", "Remove After");
        RemoveNeverItem.Content = L.T("永不过期", "Never");
        Remove1dItem.Content = L.T("1 天后自动删除", "1 day");
        Remove7dItem.Content = L.T("7 天后自动删除", "7 days");
        Remove30dItem.Content = L.T("30 天后自动删除", "30 days");
        Remove180dItem.Content = L.T("180 天后自动删除", "180 days");
        SlowPicsPublicCheck.Content = L.T("公开合集", "Public");
        LblAccount.Text = L.T("账号（可选）", "Account");
        SlowPicsUserBox.Watermark = L.T("用户名（留空则匿名）", "Username (optional)");
        SlowPicsPassBox.Watermark = L.T("密码（可选）", "Password (optional)");
        RememberAuthCheck.Content = SlowPicsAuthStore.SupportsSecurePasswordStorage
            ? L.T("本地加密记住账号密码", "Remember credentials (encrypted locally)")
            : L.T("记住用户名", "Remember username");
        ClearSavedAuthBtn.Content = L.T("清除已存凭据", "Clear Saved");
        ResetNamingBtn.Content = L.T("重置命名", "Reset Naming");
        CancelBtn.Content = L.T("取消", "Cancel");
        ExportPngBtn.Content = L.T("导出 PNG", "Export PNGs");
        ExportHtmlBtn.Content = L.T("离线 HTML", "Offline HTML");
        UploadSlowPicsBtn.Content = L.T("上传 slow.pics", "Upload slow.pics");

        if (outputs is { Count: > 0 })
        {
            foreach (var o in outputs)
            {
                var cb = new CheckBox
                {
                    Content = $"[{o.Index}] {o.Name}",
                    IsChecked = true,
                    Margin = new Thickness(0, 0, 12, 4)
                };
                cb.IsCheckedChanged += (_, _) => UpdatePreview();
                _outputChecks.Add((o, cb));
                OutputsCheckPanel.Children.Add(cb);
            }
        }

        if (SlowPicsAuthStore.Load() is { } saved)
        {
            SlowPicsUserBox.Text = saved.Username;
            SlowPicsPassBox.Text = saved.Password;
            RememberAuthCheck.IsChecked = true;
            ClearSavedAuthBtn.IsVisible = true;
        }
        else
        {
            ClearSavedAuthBtn.IsVisible = false;
        }

        TemplateBox.Text = string.IsNullOrWhiteSpace(initialNaming.Template) ? ComparisonNamingRule.DefaultTemplate : initialNaming.Template;
        PatternBox.Text = initialNaming.Pattern;
        ParamsBox.Text = initialNaming.Parameters;
        CollectionNameBox.Text = Path.GetFileNameWithoutExtension(documentName);
        _suppressUiEvents = false;
        UpdatePreview();
    }

    private ComparisonNamingOptions CurrentNaming() => new(
        TemplateBox.Text ?? ComparisonNamingRule.DefaultTemplate,
        PatternBox.Text ?? string.Empty,
        ParamsBox.Text ?? string.Empty);

    private void OnNamingInputChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var opts = CurrentNaming();
        var checkedOutputs = _outputChecks.Where(static x => x.Box.IsChecked == true).Select(static x => x.Output).ToList();
        var srcName = checkedOutputs.Count > 0 ? checkedOutputs[0].Name : _sourceName;
        var encName = checkedOutputs.Count > 1 ? checkedOutputs[1].Name : _encodeName;
        if (ComparisonNamingRule.TryValidate(opts, _docName, srcName, encName, out var preview, out var err))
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

    private void OnClearSavedAuthClicked(object? sender, RoutedEventArgs e)
    {
        SlowPicsAuthStore.Clear();
        SlowPicsUserBox.Text = string.Empty;
        SlowPicsPassBox.Text = string.Empty;
        RememberAuthCheck.IsChecked = false;
        ClearSavedAuthBtn.IsVisible = false;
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

        var selectedOutputs = _outputChecks
            .Where(static x => x.Box.IsChecked == true)
            .Select(static x => x.Output.Index)
            .ToArray();
        if (_outputChecks.Count > 0 && selectedOutputs.Length == 0)
        {
            NamingPreviewText.Text = L.T("⚠ 请至少勾选 1 路输出。", "⚠ Select at least one output.");
            return;
        }

        var user = string.IsNullOrWhiteSpace(SlowPicsUserBox.Text) ? null : SlowPicsUserBox.Text.Trim();
        var pass = string.IsNullOrEmpty(SlowPicsPassBox.Text) ? null : SlowPicsPassBox.Text;
        if (action == ComparisonExportAction.UploadSlowPics)
        {
            try
            {
                if (RememberAuthCheck.IsChecked == true && !string.IsNullOrWhiteSpace(user))
                {
                    SlowPicsAuthStore.Save(user, pass ?? string.Empty);
                }
                else if (RememberAuthCheck.IsChecked != true)
                {
                    SlowPicsAuthStore.Clear();
                }
            }
            catch (Exception ex)
            {
                NamingPreviewText.Text = $"⚠ {ex.Message}";
                return;
            }
        }

        UpdatedNaming = naming;
        var htmlMode = ((HtmlModeBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "embedded" => HtmlPackageMode.SingleFileEmbedded,
            "linked" => HtmlPackageMode.FolderLinked,
            _ => HtmlPackageMode.Auto
        };
        var removeAfter = int.TryParse((RemoveAfterComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out var d) ? d : 0;
        var tags = (TagsBox.Text ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Result = new ComparisonExportRequest(
            action,
            naming,
            htmlMode,
            CollectionNameBox.Text?.Trim() ?? string.Empty,
            SlowPicsPublicCheck.IsChecked == true,
            SlowPicsNsfwCheck.IsChecked == true,
            user,
            pass,
            selectedOutputs,
            ApplyCurrentViewCheck.IsChecked == true,
            BurnFrameInfoCheck.IsChecked == true,
            removeAfter,
            string.IsNullOrWhiteSpace(TmdbIdBox.Text) ? null : TmdbIdBox.Text.Trim(),
            tags.Length > 0 ? tags : null,
            TimeSyncExportCheck.IsChecked == true);
        Close();
    }
}
