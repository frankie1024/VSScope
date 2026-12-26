using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using FluentAvalonia.Styling;

namespace VSScope.App.Controls;

/// <summary>
/// Renders the FlowEncode 2-layer atmospheric editor backdrop (vertical linear gradient + top-right radial glow)
/// in floating-point precision with Interleaved Gradient Noise (IGN) TPDF dithering to eliminate 8-bit banding.
/// Cached in a WriteableBitmap and only regenerated when bounds or theme variant change (0% idle CPU).
/// </summary>
public sealed class DitheredEditorBackdrop : Control
{
    private WriteableBitmap? _cache;
    private int _cacheW;
    private int _cacheH;
    private ThemeVariant? _cacheTheme;

    public DitheredEditorBackdrop()
    {
        IsHitTestVisible = false;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        DisposeCache();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _cacheTheme = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width < 1 || bounds.Height < 1) return;

        var theme = ActualThemeVariant;
        if (Equals(theme, FluentAvaloniaTheme.HighContrastTheme))
        {
            if (this.TryFindResource("EditorSurfaceBrush", theme, out var res) && res is IBrush hcBrush)
            {
                context.FillRectangle(hcBrush, new Rect(bounds.Size));
            }
            return;
        }

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var pxW = Math.Clamp((int)Math.Ceiling(bounds.Width * scale), 1, 2560);
        var pxH = Math.Clamp((int)Math.Ceiling(bounds.Height * scale), 1, 1600);

        if (_cache is null || _cacheW != pxW || _cacheH != pxH || !Equals(_cacheTheme, theme))
        {
            RebuildBitmap(pxW, pxH, theme);
        }

        if (_cache is not null)
        {
            context.DrawImage(_cache, new Rect(0, 0, pxW, pxH), new Rect(bounds.Size));
        }
    }

    private unsafe void RebuildBitmap(int width, int height, ThemeVariant theme)
    {
        DisposeCache();

        var isDark = Equals(theme, ThemeVariant.Dark);

        // Exact FlowEncode atmospheric stops (R, G, B in 0..255)
        float topR, topG, topB;
        float botR, botG, botB;
        float glowR, glowG, glowB, glowAlpha;

        if (isDark)
        {
            // #182026 -> #14181B + radial #24EF8451 (top-right)
            topR = 0x18; topG = 0x20; topB = 0x26;
            botR = 0x14; botG = 0x18; botB = 0x1B;
            glowR = 0xEF; glowG = 0x84; glowB = 0x51;
            glowAlpha = 0x24 / 255.0f;
        }
        else
        {
            // #FBF9F5 -> #F6F3EE + radial #1FB76124 (top-right)
            topR = 0xFB; topG = 0xF9; topB = 0xF5;
            botR = 0xF6; botG = 0xF3; botB = 0xEE;
            glowR = 0xB7; glowG = 0x61; glowB = 0x24;
            glowAlpha = 0x1F / 255.0f;
        }

        var bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        using (var fb = bmp.Lock())
        {
            var basePtr = (byte*)fb.Address;
            var stride = fb.RowBytes;
            var invH = height > 1 ? 1.0f / (height - 1) : 0.0f;
            var invW = width > 1 ? 1.0f / (width - 1) : 0.0f;
            const float invRx = 1.0f / 0.48f;
            const float invRy = 1.0f / 0.64f;

            for (var y = 0; y < height; y++)
            {
                var ty = y * invH;
                var baseR = topR + (botR - topR) * ty;
                var baseG = topG + (botG - topG) * ty;
                var baseB = topB + (botB - topB) * ty;
                var ny = ty * invRy;
                var ny2 = ny * ny;
                var row = basePtr + y * stride;

                for (var x = 0; x < width; x++)
                {
                    var tx = x * invW;
                    var nx = (1.0f - tx) * invRx;
                    var dist2 = nx * nx + ny2;

                    float r = baseR;
                    float g = baseG;
                    float b = baseB;

                    if (dist2 < 1.0f)
                    {
                        // Smooth cubic Hermite falloff eliminates the sharp r=1.0 Mach band ring
                        var d = MathF.Sqrt(dist2);
                        var t = 1.0f - d;
                        var falloff = t * t * (3.0f - 2.0f * t);
                        var a = glowAlpha * falloff;
                        r += (glowR - r) * a;
                        g += (glowG - g) * a;
                        b += (glowB - b) * a;
                    }

                    // Interleaved Gradient Noise (IGN) TPDF dither in (-1.0, +1.0) LSB:
                    // blue-noise-like high-frequency distribution eliminates 100% of 8-bit banding cleanly.
                    var n1 = Ign(x, y);
                    var n2 = Ign(x + 17, y + 31);
                    var dither = n1 - n2;

                    var qb = (int)MathF.Round(b + dither);
                    var qg = (int)MathF.Round(g + dither);
                    var qr = (int)MathF.Round(r + dither);

                    var p = x * 4;
                    row[p] = (byte)(qb < 0 ? 0 : (qb > 255 ? 255 : qb));
                    row[p + 1] = (byte)(qg < 0 ? 0 : (qg > 255 ? 255 : qg));
                    row[p + 2] = (byte)(qr < 0 ? 0 : (qr > 255 ? 255 : qr));
                    row[p + 3] = 255;
                }
            }
        }

        _cache = bmp;
        _cacheW = width;
        _cacheH = height;
        _cacheTheme = theme;
    }

    private static float Ign(int x, int y)
    {
        var v = 52.9829189f * Fract(0.06711056f * x + 0.00583715f * y);
        return Fract(v);
    }

    private static float Fract(float x) => x - MathF.Floor(x);

    private void DisposeCache()
    {
        _cache?.Dispose();
        _cache = null;
        _cacheW = 0;
        _cacheH = 0;
        _cacheTheme = null;
    }
}
