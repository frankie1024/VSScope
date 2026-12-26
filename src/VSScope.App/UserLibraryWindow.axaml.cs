using Avalonia.Controls;
using Avalonia.Interactivity;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class UserLibraryWindow : Window
{
    private readonly record struct LibraryItemRow(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly string _currentScript;
    private UserLibraryDocument _library;
    private string? _editingSnippetId;
    private string? _editingTemplateId;
    private bool _suppressUiEvents = true;

    public UserSnippet? SnippetToInsert { get; private set; }
    public UserScriptTemplate? TemplateToOpen { get; private set; }

    public UserLibraryWindow() : this(string.Empty) { }

    public UserLibraryWindow(string currentScript)
    {
        _currentScript = currentScript;
        _library = UserLibraryStore.Load();
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        _suppressUiEvents = false;
        Title = L.T("片段与脚本模板库 — VSScope", "Snippet & Template Library — VSScope");
        TabSnippetsButton.Content = L.T("滤镜片段", "Filter Snippets");
        TabTemplatesButton.Content = L.T("脚本模板", "Script Templates");
        PlaceholderHintText.Text = L.T("占位符：{var}, {target}, {alias}", "Placeholders: {var}, {target}, {alias}");
        NewSnippetBtn.Content = L.T("+ 新建", "+ New");
        PinSnippetBtn.Content = L.T("置顶", "Pin");
        DeleteSnippetBtn.Content = L.T("删除", "Delete");
        LblSnipName.Text = L.T("名称", "Name");
        LblSnipVar.Text = L.T("输出变量", "Output Var");
        LblSnipImport.Text = L.T("导入语句", "Import Line");
        SnippetNameBox.Watermark = L.T("例如：自定义去色带", "e.g. Custom Deband");
        SnippetVarBox.Watermark = L.T("可选，例如 deband", "Optional, e.g. deband");
        SnippetImportBox.Watermark = L.T("可选，例如 import vsdeband as vsd", "Optional, e.g. import vsdeband as vsd");
        SaveSnippetBtn.Content = L.T("保存片段", "Save Snippet");
        InsertSnippetBtn.Content = L.T("保存并插入", "Save & Insert");

        NewTemplateBtn.Content = L.T("+ 新建", "+ New");
        PinTemplateBtn.Content = L.T("置顶", "Pin");
        DeleteTemplateBtn.Content = L.T("删除", "Delete");
        LblTplName.Text = L.T("名称", "Name");
        TemplateNameBox.Watermark = L.T("例如：动画 1080p 基准模板", "e.g. Anime 1080p Base Template");
        TemplateContentBox.Watermark = L.T("完整的 VapourSynth 脚本模板...", "Full VapourSynth script template...");
        FromCurrentBtn.Content = L.T("载入当前脚本", "From Current Script");
        SaveTemplateBtn.Content = L.T("保存模板", "Save Template");
        OpenTemplateBtn.Content = L.T("保存并在新标签打开", "Save & Open in New Tab");
        CloseBtn.Content = L.T("关闭", "Close");
        RefreshLists();
    }

    private void OnTabChanged(object? sender, RoutedEventArgs e)
    {
        var isSnippets = ReferenceEquals(sender, TabSnippetsButton);
        TabSnippetsButton.IsChecked = isSnippets;
        TabTemplatesButton.IsChecked = !isSnippets;
        SnippetsPanel.IsVisible = isSnippets;
        TemplatesPanel.IsVisible = !isSnippets;
        PlaceholderHintText.IsVisible = isSnippets;
    }

    private void RefreshLists()
    {
        _suppressUiEvents = true;
        try
        {
            var snippetRows = _library.Snippets
                .Select(s => new LibraryItemRow(s.Id, s.IsPinned ? $"★ {s.Name}" : s.Name))
                .ToArray();
            var templateRows = _library.ScriptTemplates
                .Select(t => new LibraryItemRow(t.Id, t.IsPinned ? $"★ {t.Name}" : t.Name))
                .ToArray();
            SnippetsList.ItemsSource = snippetRows;
            TemplatesList.ItemsSource = templateRows;

            if (_editingSnippetId is not null)
            {
                var idx = Array.FindIndex(snippetRows, r => r.Id == _editingSnippetId);
                SnippetsList.SelectedIndex = idx;
            }
            if (_editingTemplateId is not null)
            {
                var idx = Array.FindIndex(templateRows, r => r.Id == _editingTemplateId);
                TemplatesList.SelectedIndex = idx;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
        StatusText.Text = L.T(
            $"共 {_library.Snippets.Count} 个自定义片段 · {_library.ScriptTemplates.Count} 个脚本模板",
            $"{_library.Snippets.Count} user snippet(s) · {_library.ScriptTemplates.Count} script template(s)");
    }

    private void OnSnippetSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || SnippetsList.SelectedItem is not LibraryItemRow row) return;
        var item = _library.Snippets.FirstOrDefault(s => s.Id == row.Id);
        if (item is null) return;
        _editingSnippetId = item.Id;
        SnippetNameBox.Text = item.Name;
        SnippetVarBox.Text = item.OutputVariable ?? string.Empty;
        SnippetImportBox.Text = item.ImportLine ?? string.Empty;
        SnippetCodeBox.Text = item.Code;
    }

    private void OnNewSnippetClicked(object? sender, RoutedEventArgs e)
    {
        _editingSnippetId = null;
        SnippetsList.SelectedItem = null;
        SnippetNameBox.Text = string.Empty;
        SnippetVarBox.Text = string.Empty;
        SnippetImportBox.Text = string.Empty;
        SnippetCodeBox.Text = "{target} = core.std.BoxBlur({var}, hradius=1, vradius=1)";
        SnippetNameBox.Focus();
    }

    private void OnPinSnippetClicked(object? sender, RoutedEventArgs e)
    {
        if (_editingSnippetId is null) return;
        _library = UserLibraryStore.ToggleSnippetPin(_editingSnippetId);
        RefreshLists();
    }

    private void OnDeleteSnippetClicked(object? sender, RoutedEventArgs e)
    {
        if (_editingSnippetId is null) return;
        _library = UserLibraryStore.RemoveSnippet(_editingSnippetId);
        _editingSnippetId = null;
        SnippetNameBox.Text = string.Empty;
        SnippetVarBox.Text = string.Empty;
        SnippetImportBox.Text = string.Empty;
        SnippetCodeBox.Text = string.Empty;
        RefreshLists();
    }

    private UserSnippet? SaveCurrentSnippet()
    {
        var name = SnippetNameBox.Text?.Trim();
        var code = SnippetCodeBox.Text;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
        {
            StatusText.Text = L.T("片段名称和代码不能为空。", "Snippet name and code are required.");
            return null;
        }

        var prevIds = new HashSet<string>(_library.Snippets.Select(static s => s.Id), StringComparer.Ordinal);
        _library = UserLibraryStore.AddOrUpdateSnippet(
            name,
            code,
            SnippetVarBox.Text,
            SnippetImportBox.Text,
            _editingSnippetId);
        var saved = (_editingSnippetId is not null
            ? _library.Snippets.FirstOrDefault(s => s.Id == _editingSnippetId)
            : null)
            ?? _library.Snippets.FirstOrDefault(s => !prevIds.Contains(s.Id))
            ?? _library.Snippets.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        _editingSnippetId = saved?.Id;
        RefreshLists();
        StatusText.Text = L.T($"已保存片段“{name}”。", $"Saved snippet '{name}'.");
        return saved;
    }

    private void OnSaveSnippetClicked(object? sender, RoutedEventArgs e) => SaveCurrentSnippet();

    private void OnInsertSnippetClicked(object? sender, RoutedEventArgs e)
    {
        var saved = SaveCurrentSnippet();
        if (saved is null) return;
        SnippetToInsert = saved;
        Close();
    }

    private void OnTemplateSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || TemplatesList.SelectedItem is not LibraryItemRow row) return;
        var item = _library.ScriptTemplates.FirstOrDefault(t => t.Id == row.Id);
        if (item is null) return;
        _editingTemplateId = item.Id;
        TemplateNameBox.Text = item.Name;
        TemplateContentBox.Text = item.Content;
    }

    private void OnNewTemplateClicked(object? sender, RoutedEventArgs e)
    {
        _editingTemplateId = null;
        TemplatesList.SelectedItem = null;
        TemplateNameBox.Text = string.Empty;
        TemplateContentBox.Text = _currentScript;
        TemplateNameBox.Focus();
    }

    private void OnLoadCurrentScriptClicked(object? sender, RoutedEventArgs e)
    {
        TemplateContentBox.Text = _currentScript;
        StatusText.Text = L.T("已将当前编辑器脚本载入模板草稿。", "Loaded current editor script into template draft.");
    }

    private void OnPinTemplateClicked(object? sender, RoutedEventArgs e)
    {
        if (_editingTemplateId is null) return;
        _library = UserLibraryStore.ToggleTemplatePin(_editingTemplateId);
        RefreshLists();
    }

    private void OnDeleteTemplateClicked(object? sender, RoutedEventArgs e)
    {
        if (_editingTemplateId is null) return;
        _library = UserLibraryStore.RemoveTemplate(_editingTemplateId);
        _editingTemplateId = null;
        TemplateNameBox.Text = string.Empty;
        TemplateContentBox.Text = string.Empty;
        RefreshLists();
    }

    private UserScriptTemplate? SaveCurrentTemplate()
    {
        var name = TemplateNameBox.Text?.Trim();
        var content = TemplateContentBox.Text;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(content))
        {
            StatusText.Text = L.T("模板名称和脚本内容不能为空。", "Template name and script content are required.");
            return null;
        }

        var prevIds = new HashSet<string>(_library.ScriptTemplates.Select(static t => t.Id), StringComparer.Ordinal);
        _library = UserLibraryStore.AddOrUpdateTemplate(name, content, _editingTemplateId);
        var saved = (_editingTemplateId is not null
            ? _library.ScriptTemplates.FirstOrDefault(t => t.Id == _editingTemplateId)
            : null)
            ?? _library.ScriptTemplates.FirstOrDefault(t => !prevIds.Contains(t.Id))
            ?? _library.ScriptTemplates.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        _editingTemplateId = saved?.Id;
        RefreshLists();
        StatusText.Text = L.T($"已保存脚本模板“{name}”。", $"Saved script template '{name}'.");
        return saved;
    }

    private void OnSaveTemplateClicked(object? sender, RoutedEventArgs e) => SaveCurrentTemplate();

    private void OnApplyTemplateClicked(object? sender, RoutedEventArgs e)
    {
        var saved = SaveCurrentTemplate();
        if (saved is null) return;
        TemplateToOpen = saved;
        Close();
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();
}
