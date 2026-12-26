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

        var viewport = new Rect(Bounds.Size);
        if (viewport.Width < 40 || viewport.Height < 24) return;

        var x0 = _displayRect.X;
        var y0 = _displayRect.Y;
        var halfW = _displayRect.Width * 0.5;
        var halfH = _displayRect.Height * 0.5;
        var xm = x0 + halfW;
        var ym = y0 + halfH;
        var rightW = Math.Max(0, _displayRect.Right - xm);
        var botH = Math.Max(0, _displayRect.Bottom - ym);

        if (_family == "gray")
        {
            if (_hasAlpha)
            {
                DrawBadgeInQuad(context, new Rect(x0, y0, halfW, _displayRect.Height).Intersect(viewport), "Y", alignRight: false);
                DrawBadgeInQuad(context, new Rect(xm, y0, rightW, _displayRect.Height).Intersect(viewport), "Alpha", alignRight: true);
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

        // Clamp each quadrant into the visible viewport so badges stay readable when zoomed > 100%,
        // while keeping them on outer left/right edges away from the top-center diagnostic banner.
        DrawBadgeInQuad(context, new Rect(x0, y0, halfW, halfH).Intersect(viewport), p0, alignRight: false);
        DrawBadgeInQuad(context, new Rect(xm, y0, rightW, halfH).Intersect(viewport), p1, alignRight: true);
        DrawBadgeInQuad(context, new Rect(x0, ym, halfW, botH).Intersect(viewport), p2, alignRight: false);
        DrawBadgeInQuad(context, new Rect(xm, ym, rightW, botH).Intersect(viewport), p3, alignRight: true);
    }

    private static void DrawBadgeInQuad(DrawingContext context, Rect visibleQuad, string label, bool alignRight)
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
        if (visibleQuad.Width < w + 12 || visibleQuad.Height < h + 10) return;

        var left = alignRight ? visibleQuad.Right - 8 - w : visibleQuad.X + 8;
        var top = visibleQuad.Y + 8;
        var rect = new Rect(left, top, w, h);
        context.DrawRectangle(BadgeBg, BadgeBorder, rect, 3.0, 3.0);
        context.DrawText(ft, new Point(left + 6, top + 2));
    }
}
