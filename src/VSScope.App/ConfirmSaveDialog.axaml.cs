using Avalonia.Controls;
using Avalonia.Interactivity;

namespace VSScope.App;

public enum SavePromptChoice
{
    Cancel,
    Discard,
    Save
}

public sealed partial class ConfirmSaveDialog : Window
{
    public SavePromptChoice Choice { get; private set; } = SavePromptChoice.Cancel;

    public ConfirmSaveDialog() : this("Untitled.vpy") { }

    public ConfirmSaveDialog(string documentName)
    {
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        Title = L.T("未保存的更改 — VSScope", "Unsaved Changes — VSScope");
        HeadingText.Text = L.T("是否保存更改？", "Save changes?");
        MessageText.Text = L.T(
            $"文档 “{documentName}” 有尚未保存的修改。如果直接关闭，这些更改将会丢失。",
            $"\"{documentName}\" has unsaved changes. Your edits will be lost if you close without saving.");
        SaveBtn.Content = L.T("保存", "Save");
        DiscardBtn.Content = L.T("不保存", "Don't Save");
        CancelBtn.Content = L.T("取消", "Cancel");
    }

    public static ConfirmSaveDialog CreateDiscardReloadPrompt(string documentName)
    {
        var dlg = new ConfirmSaveDialog(documentName);
        dlg.Title = L.T("从磁盘重新加载 — VSScope", "Reload from Disk — VSScope");
        dlg.HeadingText.Text = L.T("放弃当前未保存修改并重新加载？", "Discard unsaved changes and reload?");
        dlg.MessageText.Text = L.T(
            $"文档 “{documentName}” 有未保存修改。从磁盘重新加载将覆盖编辑器中的未保存内容。",
            $"\"{documentName}\" has unsaved edits. Reloading from disk will discard them.");
        dlg.SaveBtn.IsVisible = false;
        dlg.DiscardBtn.Content = L.T("放弃并重新加载", "Discard & Reload");
        dlg.DiscardBtn.IsDefault = true;
        dlg.SaveBtn.IsDefault = false;
        return dlg;
    }

    public static ConfirmSaveDialog CreateExternalOverwritePrompt(string documentName)
    {
        var dlg = new ConfirmSaveDialog(documentName);
        dlg.Title = L.T("文件已被外部修改 — VSScope", "File Modified Externally — VSScope");
        dlg.HeadingText.Text = L.T("磁盘上的文件已在外部被修改，仍要覆盖保存吗？", "File changed on disk. Overwrite it?");
        dlg.MessageText.Text = L.T(
            $"文档 “{documentName}” 自上次打开/保存后在磁盘上发生了变化。覆盖保存将丢弃外部更改。",
            $"\"{documentName}\" was modified externally since it was last loaded/saved. Overwriting will replace external changes.");
        dlg.SaveBtn.Content = L.T("覆盖保存", "Overwrite");
        dlg.DiscardBtn.IsVisible = false;
        return dlg;
    }

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        Choice = SavePromptChoice.Save;
        Close();
    }

    private void OnDiscardClicked(object? sender, RoutedEventArgs e)
    {
        Choice = SavePromptChoice.Discard;
        Close();
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Choice = SavePromptChoice.Cancel;
        Close();
    }
}
