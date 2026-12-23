using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VSScope.App.Controls;

public sealed class GridOverlay : Control
{
    private static readonly IPen MinorPen = new Pen(new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)), 1.0);
    private static readonly IPen MajorPen = new Pen(new SolidColorBrush(Color.FromArgb(165, 79, 195, 247)), 1.0);

    private Rect _displayRect;
    private uint _frameW;
    private uint _frameH;
    private int _gridSize;

    public GridOverlay()
    {
        IsHitTestVisible = false;
    }

    public int GridSize => _gridSize;

    public void UpdateState(Rect displayRect, uint frameW, uint frameH, int gridSize)
    {
        _displayRect = displayRect;
        _frameW = frameW;
        _frameH = frameH;
        _gridSize = gridSize;
        IsVisible = gridSize > 0;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!IsVisible || _gridSize <= 0 || _frameW == 0 || _frameH == 0 || _displayRect.Width <= 0 || _displayRect.Height <= 0)
        {
            return;
        }

        var sx = _displayRect.Width / _frameW;
        var sy = _displayRect.Height / _frameH;
        var stepX = _gridSize * sx;
        var stepY = _gridSize * sy;
        // Avoid solid haze when zoomed far out so cells are smaller than 4 DIPs.
        if (stepX < 4.0 || stepY < 4.0)
        {
            return;
        }

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling is > 0 and var s ? s : 1.0;
        var halfPx = 0.5 / scale;
        var majorEvery = _gridSize <= 16 ? 4 : 2;
        var col = 1;
        for (var px = _gridSize; px < _frameW; px += _gridSize, col++)
        {
            var x = Math.Round((_displayRect.X + px * sx) * scale) / scale + halfPx;
            var pen = (col % majorEvery == 0) ? MajorPen : MinorPen;
            context.DrawLine(pen, new Point(x, _displayRect.Y), new Point(x, _displayRect.Bottom));
        }

        var row = 1;
        for (var py = _gridSize; py < _frameH; py += _gridSize, row++)
        {
            var y = Math.Round((_displayRect.Y + py * sy) * scale) / scale + halfPx;
            var pen = (row % majorEvery == 0) ? MajorPen : MinorPen;
            context.DrawLine(pen, new Point(_displayRect.X, y), new Point(_displayRect.Right, y));
        }
    }
}
