using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using VSScope.Core;

namespace VSScope.App;

public enum PreflightChoice
{
    Cancel,
    AutoFixAndContinue,
    ContinueAnyway
}

public sealed partial class PreflightDialog : Window
{
    public PreflightChoice Choice { get; private set; } = PreflightChoice.Cancel;

    public PreflightDialog() : this(new EncodePreflightReport(false, false, false, false, 1, false)) { }

    public PreflightDialog(EncodePreflightReport report)
    {
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        Title = L.T("压制前预检 (F9)", "Encode Preflight Check (F9)");
        HeaderText.Text = L.T("检测到影响压制的预览辅助代码或警告", "Preview helpers or warnings detected before encode");
        SubtitleText.Text = L.T(
            "建议选择“自动修复并继续”，将在编辑器中安全清理预览辅助代码（支持 Ctrl+Z 撤销）后再发送/复制。",
            "Choose 'Auto-Fix & Continue' to safely clean preview helpers in the editor (undoable via Ctrl+Z) before sending/copying.");

        var warnBrush = this.FindResource("AppWarningBrush") as IBrush ?? Brushes.Orange;
        var errBrush = this.FindResource("AppErrorBrush") as IBrush ?? Brushes.Red;

        void AddIssue(string text, bool isWarningOnly = false)
        {
            IssuesPanel.Children.Add(new TextBlock
            {
                Text = (isWarningOnly ? "⚠ " : "• ") + text,
                FontSize = 12.5,
                Foreground = isWarningOnly ? warnBrush : errBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (report.HasActiveSampling)
            AddIssue(L.T("样片抽帧 (SelectRangeEvery) 处于开启状态 — 压制只会输出抽样帧。", "Sample Preview (SelectRangeEvery) is active — encode would only output sampled frames."));
        if (report.HasActiveAbCompare)
            AddIssue(L.T("滤镜前后 A/B 对比处于开启状态 — 存在临时对比输出。", "Before/After A/B compare is active — temporary compare outputs will be removed."));
        if (report.HasActiveManagedFrameInfo)
            AddIssue(L.T("叠加帧信息 (FrameInfo) 处于开启状态 — 画面会烧录调试文字。", "FrameInfo overlay is active — debug text would be burned into video."));
        if (report.HasUnguardedVsviewImport)
            AddIssue(L.T("包含未受保护的 vsview / vspreview 导入或 set_output 包装（vspipe 环境中可能报错）。", "Contains unguarded vsview/vspreview import or helper calls (may fail in vspipe)."));
        if (report.HasMultipleOutputs)
            AddIssue(L.T($"脚本包含 {report.OutputCount} 路视频输出（压制通常仅需主输出 index=0）。", $"Script defines {report.OutputCount} video outputs (encoding normally uses output 0 only)."), isWarningOnly: true);
        if (report.HasManualDebugOverlay)
            AddIssue(L.T("检测到手动添加的 text.FrameProps / FrameNum / ClipInfo 调试叠加（请确认是否需要保留）。", "Detected manual text.FrameProps/FrameNum/ClipInfo debug overlay (verify whether intended)."), isWarningOnly: true);

        AutoFixBtn.IsVisible = report.HasAutoFixableIssues;
        AutoFixBtn.Content = L.T("自动修复并继续", "Auto-Fix & Continue");
        ContinueBtn.Content = L.T("忽略并继续", "Continue Anyway");
        CancelBtn.Content = L.T("取消", "Cancel");
        if (!report.HasAutoFixableIssues)
        {
            ContinueBtn.IsDefault = true;
            AutoFixBtn.IsDefault = false;
        }
    }

    private void OnAutoFixClicked(object? sender, RoutedEventArgs e)
    {
        Choice = PreflightChoice.AutoFixAndContinue;
        Close();
    }

    private void OnContinueAnywayClicked(object? sender, RoutedEventArgs e)
    {
        Choice = PreflightChoice.ContinueAnyway;
        Close();
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Choice = PreflightChoice.Cancel;
        Close();
    }
}
