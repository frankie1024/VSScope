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
        Title = L.T("未保存的更改 — VSScope", "Unsaved Changes — VSScope");
        HeadingText.Text = L.T("是否保存更改？", "Save changes?");
        MessageText.Text = L.T(
            $"文档 “{documentName}” 有尚未保存的修改。如果直接关闭，这些更改将会丢失。",
            $"\"{documentName}\" has unsaved changes. Your edits will be lost if you close without saving.");
        SaveBtn.Content = L.T("保存", "Save");
        DiscardBtn.Content = L.T("不保存", "Don't Save");
        CancelBtn.Content = L.T("取消", "Cancel");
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
