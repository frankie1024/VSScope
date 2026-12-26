using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VSScope.App.Controls;

/// <summary>
/// Renders unobtrusive quadrant corner labels (Y/U/V/Color or R/G/B/Alpha) over the video display rect
/// when Split Planes mode is active.
/// </summary>
public sealed class SplitPlanesOverlay : Control
{
    private static readonly IBrush BadgeBg = new SolidColorBrush(Color.FromArgb(180, 14, 17, 22));
    private static readonly IPen BadgeBorder = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1.0);
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.FromArgb(240, 245, 247, 250));
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private Rect _displayRect;
    private string _family = "yuv";
    private bool _hasAlpha;

    public SplitPlanesOverlay()
    {
        IsHitTestVisible = false;
    }

    public void UpdateState(Rect displayRect, bool visible, string family, bool hasAlpha)
    {
        _displayRect = displayRect;
        _family = family;
        _hasAlpha = hasAlpha;
        IsVisible = visible;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!IsVisible || _displayRect.Width < 120 || _displayRect.Height < 80) return;

        var x0 = _displayRect.X;
        var y0 = _displayRect.Y;
        var xRight = _displayRect.Right;
        var ym = _displayRect.Y + _displayRect.Height * 0.5;

        if (_family == "gray")
        {
            if (_hasAlpha)
            {
                DrawBadge(context, x0 + 8, y0 + 8, "Y", alignRight: false);
                DrawBadge(context, xRight - 8, y0 + 8, "Alpha", alignRight: true);
            }
            return;
        }

        var (p0, p1, p2) = _family switch
        {
            "rgb" => ("R", "G", "B"),
            "mixed" => ("Y / R", "U / G", "V / B"),
            _ => (L.T("Y（亮度）", "Y (Luma)"), "U (Cb)", "V (Cr)")
        };
        var p3 = _hasAlpha ? "Alpha" : L.T("彩色", "Color");

        // Place labels along the outer left/right edges so they never collide with the
        // top-center diagnostic banner or bottom-left/bottom-right HUD overlays.
        DrawBadge(context, x0 + 8, y0 + 8, p0, alignRight: false);
        DrawBadge(context, xRight - 8, y0 + 8, p1, alignRight: true);
        DrawBadge(context, x0 + 8, ym + 8, p2, alignRight: false);
        DrawBadge(context, xRight - 8, ym + 8, p3, alignRight: true);
    }

    private static void DrawBadge(DrawingContext context, double x, double y, string label, bool alignRight)
    {
        var ft = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            LabelTypeface,
            11.0,
            TextBrush);
        var w = ft.Width + 12;
        var h = ft.Height + 4;
        var left = alignRight ? x - w : x;
        var rect = new Rect(left, y, w, h);
        context.DrawRectangle(BadgeBg, BadgeBorder, rect, 3.0, 3.0);
        context.DrawText(ft, new Point(left + 6, y + 2));
    }
}
