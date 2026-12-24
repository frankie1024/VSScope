using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VSScope.App.Controls;

/// <summary>
/// Renders high-contrast locked pipette crosshair reticle(s) over the video viewport,
/// automatically mirroring onto both halves in Side-by-Side compare mode.
/// </summary>
public sealed class PipetteReticleOverlay : Control
{
    private static readonly IPen ShadowPen = new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), 3.0);
    private static readonly IPen PrimaryPen = new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 1.5);
    private static readonly IPen MirrorPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)), 1.5);

    private Rect _displayRect;
    private uint _frameWidth;
    private uint _frameHeight;
    private uint? _lockedX;
    private uint? _lockedY;
    private bool _sideBySide;

    public PipetteReticleOverlay()
    {
        IsHitTestVisible = false;
    }

    public void UpdateState(Rect displayRect, uint frameWidth, uint frameHeight, uint? lockedX, uint? lockedY, bool sideBySide)
    {
        _displayRect = displayRect;
        _frameWidth = frameWidth;
        _frameHeight = frameHeight;
        _lockedX = lockedX;
        _lockedY = lockedY;
        _sideBySide = sideBySide;
        IsVisible = lockedX.HasValue && lockedY.HasValue && frameWidth > 0 && frameHeight > 0 && displayRect.Width > 0;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_lockedX is not { } lx || _lockedY is not { } ly
            || _frameWidth == 0 || _frameHeight == 0
            || _displayRect.Width <= 0 || _displayRect.Height <= 0)
        {
            return;
        }

        DrawReticle(context, lx, ly, PrimaryPen);

        if (_sideBySide && _frameWidth >= 2)
        {
            var halfW = _frameWidth / 2;
            var mirrorX = lx < halfW ? lx + halfW : lx - halfW;
            if (mirrorX < _frameWidth)
            {
                DrawReticle(context, mirrorX, ly, MirrorPen);
            }
        }
    }

    private void DrawReticle(DrawingContext context, uint px, uint py, IPen accentPen)
    {
        var cx = _displayRect.X + (px + 0.5) / _frameWidth * _displayRect.Width;
        var cy = _displayRect.Y + (py + 0.5) / _frameHeight * _displayRect.Height;
        const double inner = 4.0;
        const double outer = 14.0;

        // Horizontal arms
        DrawArm(context, new Point(cx - outer, cy), new Point(cx - inner, cy), accentPen);
        DrawArm(context, new Point(cx + inner, cy), new Point(cx + outer, cy), accentPen);
        // Vertical arms
        DrawArm(context, new Point(cx, cy - outer), new Point(cx, cy - inner), accentPen);
        DrawArm(context, new Point(cx, cy + inner), new Point(cx, cy + outer), accentPen);
        // Center box
        var box = new Rect(cx - 2.5, cy - 2.5, 5.0, 5.0);
        context.DrawRectangle(ShadowPen, box);
        context.DrawRectangle(accentPen, box);
    }

    private static void DrawArm(DrawingContext context, Point p1, Point p2, IPen accentPen)
    {
        context.DrawLine(ShadowPen, p1, p2);
        context.DrawLine(accentPen, p1, p2);
    }
}
