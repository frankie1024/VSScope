using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace VSScope.App;

public sealed partial class ShortcutsWindow : Window
{
    private readonly List<(string Title, IReadOnlyList<(string Key, string Desc)> Items)> _sections = [];

    public ShortcutsWindow()
    {
        InitializeComponent();
        PlatformWindowHelper.ConfigureWindowSurface(this);
        Title = L.T("预览快捷键参考 (F1) — VSScope", "Preview Keyboard Shortcuts (F1) — VSScope");
        SearchBox.Watermark = L.T("搜索快捷键或功能说明（如 放大镜 / F5 / Tab）...", "Filter shortcuts by key or description...");
        CloseBtn.Content = L.T("关闭", "Close");

        _sections.Add((L.T("窗口与通用", "Window & General"),
        [
            ("F5 / Ctrl+R", L.T("重新加载编辑器脚本并刷新预览", "Reload script from editor and refresh preview")),
            ("F6", L.T("切换焦点到脚本编辑器", "Focus script editor")),
            ("F11", L.T("切换全屏 / 窗口模式", "Toggle Fullscreen / Windowed")),
            ("H", L.T("循环折叠底部控制台（完整 → 极简时间轴 → 纯净画面）", "Cycle bottom console (Full → Compact Timeline → Pure Frame)")),
            ("Esc", L.T("逐层取消（纯画面恢复 → 输入框 → 探针 → 放大镜 → 裁切 → 对比 → 关闭）", "Layered dismiss (Restore → Input → Inspector → Loupe → Crop → Compare → Close)")),
            ("F1", L.T("显示此快捷键参考", "Show keyboard shortcuts")),
            ("Ctrl+,", L.T("打开设置", "Open Settings"))
        ]));

        _sections.Add((L.T("播放、步进与跳转", "Playback, Stepping & Navigation"),
        [
            ("Space", L.T("播放 / 暂停", "Play / Pause")),
            ("← / → / ↑ / ↓", L.T("按步进前后移动帧", "Step frame backward / forward")),
            ("Home / End", L.T("跳到首帧 / 尾帧", "Jump to first / last frame")),
            ("Ctrl+G", L.T("聚焦帧号输入框", "Focus frame number box")),
            ("Shift+← / →", L.T("上一 / 下一 I 帧 (Intra)", "Previous / Next I-frame (Intra)")),
            ("Alt+← / →", L.T("上一 / 下一场景切点", "Previous / Next scene cut")),
            ("[ / ]", L.T("上一 / 下一章节", "Previous / Next chapter"))
        ]));

        _sections.Add((L.T("输出槽位与 A/B 对比", "Outputs & A/B Comparison"),
        [
            ("0–9", L.T("切换主输出（对比模式下切换 Slot A）", "Select output (Slot A in compare mode)")),
            ("Shift+0–9", L.T("对比模式下切换 Slot B 输出", "Select Slot B output in compare mode")),
            ("C / Shift+C", L.T("正向 / 反向循环切换对比模式", "Cycle compare mode forward / backward")),
            ("X", L.T("交换 Slot A ↔ Slot B", "Swap Slot A ↔ Slot B")),
            (L.T("Tab（按住）", "Tab (Hold)"), L.T("多路输出时按住瞬切查看对比输出，松开恢复", "Hold to flip to alternate output, release to restore")),
            ("Alt+, / Alt+.", L.T("微调 Slot B 帧偏移 ΔB (-1 / +1)", "Nudge Slot B frame offset ΔB (-1 / +1)"))
        ]));

        _sections.Add((L.T("缩放、视图、像素探针与放大镜", "Zoom, View, Pixel Inspector & Loupe"),
        [
            ("Ctrl+0 / Ctrl+1", L.T("适应窗口 / 100% 物理 1:1", "Fit to viewport / 100% native 1:1")),
            (L.T("+ / - / 滚轮", "+ / - / Wheel"), L.T("放大 / 缩小视口", "Zoom in / out")),
            ("F / Shift+F", L.T("循环切换视图模式（原始 / Y / U / V / 分平面 / 暗部提亮 / Solarize / 边缘高亮 / 有限范围越界）", "Cycle view modes (Original / Y / U / V / Split Planes / Shadow Boost / Solarize / Edge Highlight / TV Range Alert)")),
            ("Alt+F", L.T("一键还原原始直通画面", "Reset to direct original view")),
            ("A / Shift+A", L.T("循环切换 Alpha 叠加模式", "Cycle Alpha overlay mode")),
            (L.T("Z（按住） / Shift+Z", "Z (Hold) / Shift+Z"), L.T("临时按住放大镜 / 持久开关放大镜", "Hold temporary loupe / toggle persistent loupe")),
            (L.T("Z + 滚轮 / [ ] / M", "Z + Wheel / [ ] / M"), L.T("调整放大镜倍率 (2×–16×) / 切换双画面 A|B 放大镜", "Adjust loupe zoom (2×–16×) / toggle Dual A|B loupe")),
            (L.T("左键 / 右键", "Left / Right Click"), L.T("探针或放大镜激活时：锁定/固定坐标 · 右键取消（中键或 Shift+拖拽平移）", "With Inspector/Loupe active: Left-click locks/pins · Right-click clears (Middle or Shift+Drag pans)"))
        ]));

        _sections.Add((L.T("截图、对比篮与区间", "Snapshot, Basket & Scening"),
        [
            ("S / Ctrl+S", L.T("保存无损 PNG", "Save lossless PNG")),
            ("Ctrl+C", L.T("复制当前帧 PNG 到剪贴板", "Copy current frame PNG to clipboard")),
            ("B", L.T("收藏 / 取消收藏当前帧到对比篮", "Toggle bookmark for current frame in Basket")),
            ("I / O", L.T("标记区间起点 In / 终点 Out", "Mark Scene In / Out"))
        ]));

        RenderSections(string.Empty);
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e) =>
        RenderSections(SearchBox.Text ?? string.Empty);

    private void RenderSections(string query)
    {
        ContentPanel.Children.Clear();
        var q = query.Trim();
        var monoFont = this.FindResource("AppMonoFont") as FontFamily ?? FontFamily.Default;
        var matchedAny = false;

        foreach (var (title, items) in _sections)
        {
            var filtered = string.IsNullOrEmpty(q)
                ? items
                : items.Where(i =>
                    i.Key.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || i.Desc.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || title.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

            if (filtered.Count == 0) continue;
            matchedAny = true;

            var card = new Border();
            card.Classes.Add("studioCard");

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = FontWeight.SemiBold,
                FontSize = 13,
                Margin = new Thickness(0, 0, 0, 2)
            });

            foreach (var (key, desc) in filtered)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("196,*"), ColumnSpacing = 12 };
                var badge = new Border
                {
                    Padding = new Thickness(8, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = key, FontFamily = monoFont, FontSize = 11.5 }
                };
                badge.Classes.Add("kbd");

                var descBlock = new TextBlock
                {
                    Text = desc,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                };
                descBlock.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SubtleTextBrush"));

                Grid.SetColumn(descBlock, 1);
                row.Children.Add(badge);
                row.Children.Add(descBlock);
                panel.Children.Add(row);
            }

            card.Child = panel;
            ContentPanel.Children.Add(card);
        }

        if (!matchedAny)
        {
            var empty = new TextBlock
            {
                Text = L.T("没有匹配的快捷键。", "No matching shortcuts found."),
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 28, 0, 0)
            };
            empty.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SubtleTextBrush"));
            ContentPanel.Children.Add(empty);
        }
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();
}
