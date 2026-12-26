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
        Title = L.T("压制前预检 (F9) — VSScope", "Encode Preflight Check (F9) — VSScope");
        HeaderText.Text = L.T("检测到影响压制的预览辅助代码或警告", "Preview helpers or warnings detected before encode");
        SubtitleText.Text = L.T(
            "建议选择“自动修复并继续”，将在编辑器中安全清理预览辅助代码（支持 Ctrl+Z 撤销）后再发送到编码器或复制脚本。",
            "Choose 'Auto-Fix & Continue' to safely clean preview helpers in the editor (undoable via Ctrl+Z) before sending to encoder or copying script.");

        void AddIssue(string text, bool isWarningOnly = false)
        {
            var tb = new TextBlock
            {
                Text = (isWarningOnly ? "⚠ " : "• ") + text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            };
            tb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(isWarningOnly ? "AppWarningBrush" : "AppErrorBrush"));
            IssuesPanel.Children.Add(tb);
        }

        if (report.HasActiveSampling)
            AddIssue(L.T("分段抽样预览 (SelectRangeEvery) 处于开启状态 — 压制只会输出抽样片段。", "Interval Sample Preview (SelectRangeEvery) is active — encode would only output sampled segments."));
        if (report.HasActiveAbCompare)
            AddIssue(L.T("滤镜前后 A/B 对比处于开启状态 — 脚本包含临时对比输出。", "Before/After A/B compare is active — script contains temporary compare outputs."));
        if (report.HasActiveManagedFrameInfo)
            AddIssue(L.T("帧信息叠加 (FrameInfo) 处于开启状态 — 画面会硬叠加调试文字。", "FrameInfo overlay is active — debug text would be burned into video."));
        if (report.HasUnguardedVsviewImport)
            AddIssue(L.T("包含未做异常捕获保护的 vsview / vspreview 导入或辅助调用（在 vspipe 环境下可能报错）。", "Contains unguarded vsview/vspreview imports or helper calls (may fail under vspipe)."));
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
