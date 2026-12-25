using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace VSScope.App.Controls;

public sealed class LoupeOverlay : Control, IDisposable
{
    public static readonly int[] ZoomLevels = [2, 4, 6, 8, 12, 16];

    private const double SinglePaneSize = 168.0;
    private const double DualPaneSize = 154.0;
    private const double DualGap = 6.0;

    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)), 0.5);
    private static readonly IPen ChromaGridPen = new Pen(new SolidColorBrush(Color.FromArgb(145, 0x00, 0xE5, 0xFF)), 0.85);
    private static readonly IPen CenterPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F)), 1.5);
    private static readonly IPen OuterAPen = new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 1.5);
    private static readonly IPen OuterBPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)), 1.5);
    private static readonly IBrush BadgeBgBrush = new SolidColorBrush(Color.FromArgb(200, 14, 18, 24));
    private static readonly IBrush BadgeABrush = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7));
    private static readonly IBrush BadgeBBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D));
    private static readonly Typeface BadgeTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
    private static readonly FormattedText BadgeTextA = new("A", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, BadgeTypeface, 10.5, BadgeABrush);
    private static readonly FormattedText BadgeTextB = new("B", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, BadgeTypeface, 10.5, BadgeBBrush);

    private WriteableBitmap? _bitmapA;
    private WriteableBitmap? _bitmapB;
    private int _patchW;
    private int _patchH;
    private bool _isDual;
    private int _zoom = 8;
    private int _centerX;
    private int _centerY;
    private bool _showChromaGrid;

    public LoupeOverlay()
    {
        IsHitTestVisible = false;
        Width = SinglePaneSize;
        Height = SinglePaneSize;
    }

    public static uint RadiusForZoom(int zoom) => zoom switch
    {
        <= 2 => 28u,
        <= 4 => 18u,
        <= 6 => 13u,
        <= 8 => 10u,
        <= 12 => 7u,
        _ => 5u
    };

    public static int StepZoom(int currentZoom, int delta)
    {
        var idx = Array.IndexOf(ZoomLevels, currentZoom);
        if (idx < 0) idx = 3; // 8x default
        var next = Math.Clamp(idx + Math.Sign(delta), 0, ZoomLevels.Length - 1);
        return ZoomLevels[next];
    }

    public void UpdateSinglePatch(int width, int height, byte[] rgba, int zoom, int centerX, int centerY, bool isYuv420)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4) return;
        _isDual = false;
        _zoom = zoom;
        _centerX = centerX;
        _centerY = centerY;
        _showChromaGrid = isYuv420 && zoom >= 8;
        EnsureBitmap(ref _bitmapA, width, height);
        CopyRgba(_bitmapA!, width, height, rgba);
        _patchW = width;
        _patchH = height;
        Width = SinglePaneSize;
        Height = SinglePaneSize;
        InvalidateVisual();
    }

    public void UpdateDualPatches(int width, int height, byte[] rgbaA, byte[] rgbaB, int zoom, int centerX, int centerY, bool isYuv420)
    {
        if (width <= 0 || height <= 0 || rgbaA.Length < width * height * 4 || rgbaB.Length < width * height * 4) return;
        _isDual = true;
        _zoom = zoom;
        _centerX = centerX;
        _centerY = centerY;
        _showChromaGrid = isYuv420 && zoom >= 8;
        EnsureBitmap(ref _bitmapA, width, height);
        EnsureBitmap(ref _bitmapB, width, height);
        CopyRgba(_bitmapA!, width, height, rgbaA);
        CopyRgba(_bitmapB!, width, height, rgbaB);
        _patchW = width;
        _patchH = height;
        Width = DualPaneSize * 2 + DualGap;
        Height = DualPaneSize;
        InvalidateVisual();
    }

    private static void EnsureBitmap(ref WriteableBitmap? bmp, int width, int height)
    {
        if (bmp is not null && bmp.PixelSize.Width == width && bmp.PixelSize.Height == height) return;
        bmp?.Dispose();
        bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Rgba8888,
            AlphaFormat.Opaque);
    }

    private static void CopyRgba(WriteableBitmap bmp, int width, int height, byte[] rgba)
    {
        using var fb = bmp.Lock();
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

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_bitmapA is null || _patchW <= 0 || _patchH <= 0) return;

        if (!_isDual)
        {
            DrawPane(context, _bitmapA, new Rect(0, 0, SinglePaneSize, SinglePaneSize), OuterAPen, null, null);
            return;
        }

        DrawPane(context, _bitmapA, new Rect(0, 0, DualPaneSize, DualPaneSize), OuterAPen, "A", BadgeABrush);
        if (_bitmapB is not null)
        {
            DrawPane(context, _bitmapB, new Rect(DualPaneSize + DualGap, 0, DualPaneSize, DualPaneSize), OuterBPen, "B", BadgeBBrush);
        }
    }

    private void DrawPane(DrawingContext context, WriteableBitmap bitmap, Rect dst, IPen borderPen, string? badgeText, IBrush? badgeBrush)
    {
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            context.DrawImage(bitmap, new Rect(0, 0, _patchW, _patchH), dst);
        }

        var cellW = dst.Width / _patchW;
        var cellH = dst.Height / _patchH;
        var radiusX = _patchW / 2;
        var radiusY = _patchH / 2;
        var originX = _centerX - radiusX;
        var originY = _centerY - radiusY;

        if (_zoom >= 6)
        {
            for (var x = 1; x < _patchW; x++)
            {
                var px = dst.X + x * cellW;
                var pen = _showChromaGrid && ((originX + x) & 1) == 0 ? ChromaGridPen : GridPen;
                context.DrawLine(pen, new Point(px, dst.Y), new Point(px, dst.Bottom));
            }
            for (var y = 1; y < _patchH; y++)
            {
                var py = dst.Y + y * cellH;
                var pen = _showChromaGrid && ((originY + y) & 1) == 0 ? ChromaGridPen : GridPen;
                context.DrawLine(pen, new Point(dst.X, py), new Point(dst.Right, py));
            }
        }

        var cx = dst.X + radiusX * cellW;
        var cy = dst.Y + radiusY * cellH;
        context.DrawRectangle(CenterPen, new Rect(cx, cy, cellW, cellH));
        context.DrawRectangle(borderPen, new Rect(dst.X + 0.75, dst.Y + 0.75, dst.Width - 1.5, dst.Height - 1.5));

        if (!string.IsNullOrEmpty(badgeText) && badgeBrush is not null)
        {
            var badgeRect = new Rect(dst.X + 4, dst.Y + 4, 18, 16);
            context.FillRectangle(BadgeBgBrush, badgeRect, 3);
            var ft = badgeText == "A" ? BadgeTextA
                : badgeText == "B" ? BadgeTextB
                : new FormattedText(
                    badgeText,
                    System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    BadgeTypeface,
                    10.5,
                    badgeBrush);
            context.DrawText(ft, new Point(badgeRect.X + (badgeRect.Width - ft.Width) * 0.5, badgeRect.Y + (badgeRect.Height - ft.Height) * 0.5));
        }
    }

    public void Dispose()
    {
        _bitmapA?.Dispose();
        _bitmapA = null;
        _bitmapB?.Dispose();
        _bitmapB = null;
    }
}
