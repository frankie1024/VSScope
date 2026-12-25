using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using VSScope.Core;

namespace VSScope.App.Controls;

public enum CropMaskStyle
{
    OuterBrackets,
    SolidGrayMatte,
    SolidBlackMatte,
    Hidden
}

public sealed class CropOverlay : Control
{
    private enum DragEdge { None, Left, Right, Top, Bottom }

    private const double GrabMargin = 10.0;
    private static readonly IBrush DimMaskBrush = new SolidColorBrush(Color.FromArgb(156, 0, 0, 0));
    private static readonly IBrush SolidGrayMatteBrush = new SolidColorBrush(Color.FromRgb(0x52, 0x52, 0x56));
    private static readonly IBrush SolidBlackMatteBrush = Brushes.Black;
    private static readonly IPen OuterBracketPen = new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 1.5);
    private static readonly IPen ActiveEdgePen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xCA, 0x28)), 1.5);
    private static readonly IBrush HandleBrush = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7));
    private static readonly IBrush ActiveHandleBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xCA, 0x28));
    private static readonly Cursor HorizontalCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor VerticalCursor = new(StandardCursorType.SizeNorthSouth);

    private Rect _displayRect;
    private uint _frameW;
    private uint _frameH;
    private uint _subW = 1;
    private uint _subH = 1;
    private CropRect _crop = new(0, 0, 0, 0);
    private CropMaskStyle _maskStyle = CropMaskStyle.OuterBrackets;
    private DragEdge _hoverEdge = DragEdge.None;
    private DragEdge _draggingEdge = DragEdge.None;

    public CropMaskStyle MaskStyle => _maskStyle;

    public event Action<CropRect>? CropDragged;

    public CropOverlay()
    {
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) =>
        {
            if (_draggingEdge != DragEdge.None)
            {
                _draggingEdge = DragEdge.None;
                _hoverEdge = DragEdge.None;
                Cursor = Cursor.Default;
                InvalidateVisual();
            }
        };
        PointerExited += (_, _) =>
        {
            if (_draggingEdge == DragEdge.None && _hoverEdge != DragEdge.None)
            {
                _hoverEdge = DragEdge.None;
                Cursor = Cursor.Default;
                InvalidateVisual();
            }
        };
    }

    public void SetMaskStyle(CropMaskStyle style)
    {
        if (_maskStyle == style) return;
        _maskStyle = style;
        InvalidateVisual();
    }

    public void UpdateState(Rect displayRect, uint frameW, uint frameH, CropRect crop, uint subsamplingW = 1, uint subsamplingH = 1)
    {
        _displayRect = displayRect;
        _frameW = frameW;
        _frameH = frameH;
        _crop = crop;
        _subW = subsamplingW;
        _subH = subsamplingH;
        InvalidateVisual();
    }

    private (double KeepX, double KeepY, double KeepW, double KeepH) ComputeKeepBox()
    {
        var sx = _displayRect.Width / _frameW;
        var sy = _displayRect.Height / _frameH;
        var l = _crop.Left * sx;
        var r = _crop.Right * sx;
        var t = _crop.Top * sy;
        var b = _crop.Bottom * sy;
        return (_displayRect.X + l, _displayRect.Y + t, Math.Max(0, _displayRect.Width - l - r), Math.Max(0, _displayRect.Height - t - b));
    }

    private DragEdge HitTestEdge(Point pt)
    {
        if (!IsVisible || _maskStyle == CropMaskStyle.Hidden || _frameW == 0 || _frameH == 0 || _displayRect.Width <= 0 || _displayRect.Height <= 0)
        {
            return DragEdge.None;
        }
        var (kx, ky, kw, kh) = ComputeKeepBox();
        var inY = pt.Y >= ky - GrabMargin && pt.Y <= ky + kh + GrabMargin;
        var inX = pt.X >= kx - GrabMargin && pt.X <= kx + kw + GrabMargin;

        var dL = inY ? Math.Abs(pt.X - kx) : double.MaxValue;
        var dR = inY ? Math.Abs(pt.X - (kx + kw)) : double.MaxValue;
        var dT = inX ? Math.Abs(pt.Y - ky) : double.MaxValue;
        var dB = inX ? Math.Abs(pt.Y - (ky + kh)) : double.MaxValue;

        var best = Math.Min(Math.Min(dL, dR), Math.Min(dT, dB));
        if (best > GrabMargin) return DragEdge.None;
        if (best == dL) return DragEdge.Left;
        if (best == dR) return DragEdge.Right;
        if (best == dT) return DragEdge.Top;
        return DragEdge.Bottom;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var edge = HitTestEdge(e.GetPosition(this));
        if (edge == DragEdge.None) return;

        _draggingEdge = edge;
        _hoverEdge = edge;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (_draggingEdge == DragEdge.None)
        {
            var edge = HitTestEdge(pos);
            if (edge != _hoverEdge)
            {
                _hoverEdge = edge;
                Cursor = edge switch
                {
                    DragEdge.Left or DragEdge.Right => HorizontalCursor,
                    DragEdge.Top or DragEdge.Bottom => VerticalCursor,
                    _ => Cursor.Default
                };
                InvalidateVisual();
            }
            return;
        }

        if (_frameW == 0 || _frameH == 0 || _displayRect.Width <= 0 || _displayRect.Height <= 0) return;

        var fine = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var modX = fine ? 1u : (1u << (int)Math.Min(_subW, 2));
        var modY = fine ? 1u : (1u << (int)Math.Min(_subH, 2));

        uint Align(double px, uint maxVal, uint mod)
        {
            var clamped = Math.Clamp(px, 0.0, maxVal);
            var rounded = (uint)Math.Round(clamped / mod) * mod;
            return Math.Min(rounded, (maxVal / mod) * mod);
        }

        var next = _crop;
        switch (_draggingEdge)
        {
            case DragEdge.Left:
            {
                var px = (pos.X - _displayRect.X) / _displayRect.Width * _frameW;
                var maxL = _frameW > _crop.Right + modX * 2 ? _frameW - _crop.Right - modX * 2 : 0u;
                next = _crop with { Left = Align(px, maxL, modX) };
                break;
            }
            case DragEdge.Right:
            {
                var px = (_displayRect.Right - pos.X) / _displayRect.Width * _frameW;
                var maxR = _frameW > _crop.Left + modX * 2 ? _frameW - _crop.Left - modX * 2 : 0u;
                next = _crop with { Right = Align(px, maxR, modX) };
                break;
            }
            case DragEdge.Top:
            {
                var py = (pos.Y - _displayRect.Y) / _displayRect.Height * _frameH;
                var maxT = _frameH > _crop.Bottom + modY * 2 ? _frameH - _crop.Bottom - modY * 2 : 0u;
                next = _crop with { Top = Align(py, maxT, modY) };
                break;
            }
            case DragEdge.Bottom:
            {
                var py = (_displayRect.Bottom - pos.Y) / _displayRect.Height * _frameH;
                var maxB = _frameH > _crop.Top + modY * 2 ? _frameH - _crop.Top - modY * 2 : 0u;
                next = _crop with { Bottom = Align(py, maxB, modY) };
                break;
            }
        }

        if (next != _crop)
        {
            _crop = next;
            InvalidateVisual();
            CropDragged?.Invoke(next);
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingEdge == DragEdge.None) return;
        _draggingEdge = DragEdge.None;
        e.Pointer.Capture(null);
        e.Handled = true;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!IsVisible || _maskStyle == CropMaskStyle.Hidden || _frameW == 0 || _frameH == 0 || _displayRect.Width <= 0 || _displayRect.Height <= 0)
        {
            return;
        }
        if (_crop.Left + _crop.Right >= _frameW || _crop.Top + _crop.Bottom >= _frameH)
        {
            return;
        }

        var (keepX, keepY, keepW, keepH) = ComputeKeepBox();
        var l = keepX - _displayRect.X;
        var t = keepY - _displayRect.Y;
        var r = _displayRect.Right - (keepX + keepW);
        var b = _displayRect.Bottom - (keepY + keepH);

        // 1. Draw mask strictly OUTSIDE the kept region (0.0px occlusion inside kept pixels)
        var maskBrush = _maskStyle switch
        {
            CropMaskStyle.SolidGrayMatte => SolidGrayMatteBrush,
            CropMaskStyle.SolidBlackMatte => SolidBlackMatteBrush,
            _ => DimMaskBrush
        };
        if (t > 0) context.FillRectangle(maskBrush, new Rect(_displayRect.X, _displayRect.Y, _displayRect.Width, t));
        if (b > 0) context.FillRectangle(maskBrush, new Rect(_displayRect.X, keepY + keepH, _displayRect.Width, b));
        if (l > 0) context.FillRectangle(maskBrush, new Rect(_displayRect.X, keepY, l, keepH));
        if (r > 0) context.FillRectangle(maskBrush, new Rect(keepX + keepW, keepY, r, keepH));

        // 2. Transparent grab strips on all 4 edges so pointer dragging works in both bracket and solid matte modes
        context.FillRectangle(Brushes.Transparent, new Rect(keepX - GrabMargin, keepY - GrabMargin, GrabMargin * 2, keepH + GrabMargin * 2));
        context.FillRectangle(Brushes.Transparent, new Rect(keepX + keepW - GrabMargin, keepY - GrabMargin, GrabMargin * 2, keepH + GrabMargin * 2));
        context.FillRectangle(Brushes.Transparent, new Rect(keepX - GrabMargin, keepY - GrabMargin, keepW + GrabMargin * 2, GrabMargin * 2));
        context.FillRectangle(Brushes.Transparent, new Rect(keepX - GrabMargin, keepY + keepH - GrabMargin, keepW + GrabMargin * 2, GrabMargin * 2));

        // Strict outward offset so 1.5px stroke never touches kept edge pixels at any DPI scale
        var px = 1.0 / Math.Max(1.0, VisualRoot?.RenderScaling ?? 1.0);
        var o = Math.Max(1.25, 1.5 * px);
        var leftOut = keepX - o;
        var rightOut = keepX + keepW + o;
        var topOut = keepY - o;
        var bottomOut = keepY + keepH + o;

        var active = _draggingEdge != DragEdge.None ? _draggingEdge : _hoverEdge;

        if (_maskStyle == CropMaskStyle.OuterBrackets)
        {
            // 3. Full 4-corner outer L-brackets (both horizontal and vertical arms, strictly outside kept rect)
            var arm = Math.Clamp(Math.Min(keepW, keepH) * 0.14, 12.0, 26.0);

            // Top-Left L
            context.DrawLine(OuterBracketPen, new Point(leftOut, keepY + arm), new Point(leftOut, topOut));
            context.DrawLine(OuterBracketPen, new Point(leftOut, topOut), new Point(keepX + arm, topOut));
            // Top-Right L
            context.DrawLine(OuterBracketPen, new Point(keepX + keepW - arm, topOut), new Point(rightOut, topOut));
            context.DrawLine(OuterBracketPen, new Point(rightOut, topOut), new Point(rightOut, keepY + arm));
            // Bottom-Left L
            context.DrawLine(OuterBracketPen, new Point(leftOut, keepY + keepH - arm), new Point(leftOut, bottomOut));
            context.DrawLine(OuterBracketPen, new Point(leftOut, bottomOut), new Point(keepX + arm, bottomOut));
            // Bottom-Right L
            context.DrawLine(OuterBracketPen, new Point(keepX + keepW - arm, bottomOut), new Point(rightOut, bottomOut));
            context.DrawLine(OuterBracketPen, new Point(rightOut, bottomOut), new Point(rightOut, keepY + keepH - arm));

            // 4. Outward midpoint drag grips on all 4 sides (Left, Right, Top, Bottom — strictly outside kept rect)
            var midX = keepX + keepW * 0.5;
            var midY = keepY + keepH * 0.5;
            var gripT = 3.0;
            var gripLen = 24.0;
            var gripGap = 1.0;

            context.FillRectangle(active == DragEdge.Left ? ActiveHandleBrush : HandleBrush,
                new Rect(keepX - gripGap - gripT, midY - gripLen * 0.5, gripT, gripLen), 1.5f);
            context.FillRectangle(active == DragEdge.Right ? ActiveHandleBrush : HandleBrush,
                new Rect(keepX + keepW + gripGap, midY - gripLen * 0.5, gripT, gripLen), 1.5f);
            context.FillRectangle(active == DragEdge.Top ? ActiveHandleBrush : HandleBrush,
                new Rect(midX - gripLen * 0.5, keepY - gripGap - gripT, gripLen, gripT), 1.5f);
            context.FillRectangle(active == DragEdge.Bottom ? ActiveHandleBrush : HandleBrush,
                new Rect(midX - gripLen * 0.5, keepY + keepH + gripGap, gripLen, gripT), 1.5f);
        }

        // 5. Show single crisp outward guide line only while hovering (brackets mode) or actively dragging (any mode)
        var showGuide = _maskStyle == CropMaskStyle.OuterBrackets
            ? active != DragEdge.None
            : _draggingEdge != DragEdge.None;
        if (showGuide)
        {
            if (active == DragEdge.Left) context.DrawLine(ActiveEdgePen, new Point(leftOut, topOut), new Point(leftOut, bottomOut));
            else if (active == DragEdge.Right) context.DrawLine(ActiveEdgePen, new Point(rightOut, topOut), new Point(rightOut, bottomOut));
            else if (active == DragEdge.Top) context.DrawLine(ActiveEdgePen, new Point(leftOut, topOut), new Point(rightOut, topOut));
            else if (active == DragEdge.Bottom) context.DrawLine(ActiveEdgePen, new Point(leftOut, bottomOut), new Point(rightOut, bottomOut));
        }
    }
}
