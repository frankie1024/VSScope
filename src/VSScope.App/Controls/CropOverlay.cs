using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VSScope.Core;

namespace VSScope.App.Controls;

public sealed class CropOverlay : Control
{
    private static readonly IBrush MaskBrush = new SolidColorBrush(Color.FromArgb(148, 0, 0, 0));
    private static readonly IPen FramePen = new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 1.5);

    private Rect _displayRect;
    private uint _frameW;
    private uint _frameH;
    private CropRect _crop = new(0, 0, 0, 0);

    public CropOverlay()
    {
        IsHitTestVisible = false;
    }

    public void UpdateState(Rect displayRect, uint frameW, uint frameH, CropRect crop)
    {
        _displayRect = displayRect;
        _frameW = frameW;
        _frameH = frameH;
        _crop = crop;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!IsVisible || _frameW == 0 || _frameH == 0 || _displayRect.Width <= 0 || _displayRect.Height <= 0)
        {
            return;
        }
        if (_crop.Left + _crop.Right >= _frameW || _crop.Top + _crop.Bottom >= _frameH)
        {
            return;
        }

        var sx = _displayRect.Width / _frameW;
        var sy = _displayRect.Height / _frameH;
        var l = _crop.Left * sx;
        var r = _crop.Right * sx;
        var t = _crop.Top * sy;
        var b = _crop.Bottom * sy;

        var keepX = _displayRect.X + l;
        var keepY = _displayRect.Y + t;
        var keepW = Math.Max(0, _displayRect.Width - l - r);
        var keepH = Math.Max(0, _displayRect.Height - t - b);

        if (t > 0) context.FillRectangle(MaskBrush, new Rect(_displayRect.X, _displayRect.Y, _displayRect.Width, t));
        if (b > 0) context.FillRectangle(MaskBrush, new Rect(_displayRect.X, keepY + keepH, _displayRect.Width, b));
        if (l > 0) context.FillRectangle(MaskBrush, new Rect(_displayRect.X, keepY, l, keepH));
        if (r > 0) context.FillRectangle(MaskBrush, new Rect(keepX + keepW, keepY, r, keepH));

        context.DrawRectangle(FramePen, new Rect(keepX, keepY, keepW, keepH));
    }
}
