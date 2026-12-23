using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace VSScope.App.Controls;

public sealed class LoupeOverlay : Control, IDisposable
{
    private const double CellSize = 11.0;
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)), 0.5);
    private static readonly IPen CenterPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F)), 1.5);
    private static readonly IPen OuterPen = new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 1.5);

    private WriteableBitmap? _bitmap;
    private int _patchW;
    private int _patchH;

    public LoupeOverlay()
    {
        IsHitTestVisible = false;
        Width = 15 * CellSize;
        Height = 15 * CellSize;
    }

    public void UpdatePatch(int width, int height, byte[] rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4) return;
        if (_bitmap is null || _patchW != width || _patchH != height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Rgba8888,
                AlphaFormat.Opaque);
            _patchW = width;
            _patchH = height;
            Width = width * CellSize;
            Height = height * CellSize;
        }

        using (var fb = _bitmap.Lock())
        {
            var srcRowBytes = width * 4;
            if (fb.RowBytes == srcRowBytes)
            {
                Marshal.Copy(rgba, 0, fb.Address, srcRowBytes * height);
            }
            else
            {
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(rgba, y * srcRowBytes, IntPtr.Add(fb.Address, y * fb.RowBytes), srcRowBytes);
                }
            }
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_bitmap is null || _patchW <= 0 || _patchH <= 0) return;

        var totalW = _patchW * CellSize;
        var totalH = _patchH * CellSize;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            context.DrawImage(_bitmap, new Rect(0, 0, _patchW, _patchH), new Rect(0, 0, totalW, totalH));
        }

        for (var x = 1; x < _patchW; x++)
        {
            context.DrawLine(GridPen, new Point(x * CellSize, 0), new Point(x * CellSize, totalH));
        }
        for (var y = 1; y < _patchH; y++)
        {
            context.DrawLine(GridPen, new Point(0, y * CellSize), new Point(totalW, y * CellSize));
        }

        var cx = (_patchW / 2) * CellSize;
        var cy = (_patchH / 2) * CellSize;
        context.DrawRectangle(CenterPen, new Rect(cx, cy, CellSize, CellSize));
        context.DrawRectangle(OuterPen, new Rect(0.75, 0.75, totalW - 1.5, totalH - 1.5));
    }

    public void Dispose()
    {
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
