using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using FluentAvalonia.Styling;

namespace VSScope.App.Controls;

/// <summary>
/// Renders FlowEncode's exact 2-layer atmospheric editor backdrop:
///   radial-gradient(circle at top right, var(--accent-soft), transparent 34%),
///   linear-gradient(180deg, var(--surface) 0%, var(--background) 100%)
/// using independent per-channel R/G/B serpentine Floyd-Steinberg error diffusion
/// at exact physical display pixels (1:1 DPI, no bilinear blur) so 8-bit banding is eliminated.
/// </summary>
public sealed class DitheredEditorBackdrop : Control
{
    private static readonly RenderOptions NearestBitmapOptions = new()
    {
        BitmapInterpolationMode = BitmapInterpolationMode.None
    };

    private WriteableBitmap? _cache;
    private int _cacheW;
    private int _cacheH;
    private double _cacheScale;
    private ThemeVariant? _cacheTheme;

    public DitheredEditorBackdrop()
    {
        IsHitTestVisible = false;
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
        if (scale <= 0 || !double.IsFinite(scale)) scale = 1.0;
        var pxW = Math.Clamp((int)Math.Round(bounds.Width * scale), 1, 4096);
        var pxH = Math.Clamp((int)Math.Round(bounds.Height * scale), 1, 2560);

        if (_cache is null
            || _cacheW != pxW
            || _cacheH != pxH
            || Math.Abs(_cacheScale - scale) > 0.001
            || !Equals(_cacheTheme, theme))
        {
            RebuildBitmap(pxW, pxH, scale, theme);
        }

        if (_cache is not null)
        {
            using (context.PushRenderOptions(NearestBitmapOptions))
            {
                // Bitmap is created at 96 DPI so sourceRect (0, 0, _cacheW, _cacheH) always covers
                // 100% of the physical pixels without Avalonia's HiDPI Size/PixelSize cropping bug,
                // while destRect (bounds.Size) maps 1:1 onto the scaled physical display pixels.
                context.DrawImage(_cache, new Rect(0, 0, _cacheW, _cacheH), new Rect(bounds.Size));
            }
        }
    }

    private unsafe void RebuildBitmap(int width, int height, double scale, ThemeVariant theme)
    {
        DisposeCache();

        var isDark = Equals(theme, ThemeVariant.Dark);

        // Exact FlowEncode editor.css palette
        float topR, topG, topB;
        float botR, botG, botB;
        float glowR, glowG, glowB, glowAlpha;

        if (isDark)
        {
            // --surface: #182026, --background: #14181b, --accent-soft: rgba(239, 132, 81, 0.14)
            topR = 0x18; topG = 0x20; topB = 0x26;
            botR = 0x14; botG = 0x18; botB = 0x1B;
            glowR = 0xEF; glowG = 0x84; glowB = 0x51;
            glowAlpha = 0.14f;
        }
        else
        {
            // --surface: #fbf9f5, --background: #f6f3ee, --accent-soft: rgba(183, 97, 36, 0.12)
            topR = 0xFB; topG = 0xF9; topB = 0xF5;
            botR = 0xF6; botG = 0xF3; botB = 0xEE;
            glowR = 0xB7; glowG = 0x61; glowB = 0x24;
            glowAlpha = 0.12f;
        }

        var bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        // CSS `radial-gradient(circle at top right, var(--accent-soft), transparent 34%)`:
        // Default CSS radial size is `farthest-corner` = hypot(width, height).
        // Use 38% radius with a smooth cubic-blended falloff so the warm top-right glow matches FE visually with zero edge ring.
        var diag = MathF.Sqrt((float)width * width + (float)height * height);
        var radius = MathF.Max(1.0f, diag * 0.38f);
        var invRadius = 1.0f / radius;
        var invH = height > 1 ? 1.0f / (height - 1) : 0.0f;

        // Per-channel Floyd-Steinberg error buffers (width + 2 padding to avoid bounds checks)
        var bufLen = width + 2;
        var errR0 = new float[bufLen];
        var errG0 = new float[bufLen];
        var errB0 = new float[bufLen];
        var errR1 = new float[bufLen];
        var errG1 = new float[bufLen];
        var errB1 = new float[bufLen];

        using (var fb = bmp.Lock())
        {
            var basePtr = (byte*)fb.Address;
            var stride = fb.RowBytes;

            for (var y = 0; y < height; y++)
            {
                Array.Clear(errR1);
                Array.Clear(errG1);
                Array.Clear(errB1);

                var ty = y * invH;
                var baseR = topR + (botR - topR) * ty;
                var baseG = topG + (botG - topG) * ty;
                var baseB = topB + (botB - topB) * ty;
                var dy = (float)y;
                var dy2 = dy * dy;
                var row = basePtr + y * stride;

                var leftToRight = (y & 1) == 0;
                var xStart = leftToRight ? 0 : width - 1;
                var xEnd = leftToRight ? width : -1;
                var xStep = leftToRight ? 1 : -1;

                for (var x = xStart; x != xEnd; x += xStep)
                {
                    var dx = (float)(width - 1 - x);
                    var dist = MathF.Sqrt(dx * dx + dy2) * invRadius;

                    float r = baseR;
                    float g = baseG;
                    float b = baseB;

                    if (dist < 1.0f)
                    {
                        var t = 1.0f - dist;
                        // Gentle smoothstep tail prevents any Mach-band rim at 34% radius
                        var falloff = t * t * (3.0f - 2.0f * t);
                        var a = glowAlpha * falloff;
                        r += (glowR - r) * a;
                        g += (glowG - g) * a;
                        b += (glowB - b) * a;
                    }

                    // Perturbed-threshold serpentine Floyd-Steinberg error diffusion:
                    // tiny uncorrelated per-channel threshold jitter breaks FS limit-cycle worms
                    // while propagating exact unbiased quantization error (true = val - q).
                    var idx = x + 1;
                    var vr = r + errR0[idx];
                    var vg = g + errG0[idx];
                    var vb = b + errB0[idx];

                    var qr = Math.Clamp((int)MathF.Round(vr + HashJitter(x, y, 0x1F123BB5u)), 0, 255);
                    var qg = Math.Clamp((int)MathF.Round(vg + HashJitter(x, y, 0x5F356495u)), 0, 255);
                    var qb = Math.Clamp((int)MathF.Round(vb + HashJitter(x, y, 0x9E3779B9u)), 0, 255);

                    var p = x * 4;
                    row[p] = (byte)qb;
                    row[p + 1] = (byte)qg;
                    row[p + 2] = (byte)qr;
                    row[p + 3] = 255;

                    var er = vr - qr;
                    var eg = vg - qg;
                    var eb = vb - qb;

                    // Serpentine Floyd-Steinberg diffusion (7/16 forward, 3/16 back-down, 5/16 down, 1/16 fwd-down)
                    var fwd = idx + xStep;
                    var back = idx - xStep;

                    errR0[fwd] += er * (7.0f / 16.0f);
                    errG0[fwd] += eg * (7.0f / 16.0f);
                    errB0[fwd] += eb * (7.0f / 16.0f);

                    errR1[back] += er * (3.0f / 16.0f);
                    errG1[back] += eg * (3.0f / 16.0f);
                    errB1[back] += eb * (3.0f / 16.0f);

                    errR1[idx] += er * (5.0f / 16.0f);
                    errG1[idx] += eg * (5.0f / 16.0f);
                    errB1[idx] += eb * (5.0f / 16.0f);

                    errR1[fwd] += er * (1.0f / 16.0f);
                    errG1[fwd] += eg * (1.0f / 16.0f);
                    errB1[fwd] += eb * (1.0f / 16.0f);
                }

                (errR0, errR1) = (errR1, errR0);
                (errG0, errG1) = (errG1, errG0);
                (errB0, errB1) = (errB1, errB0);
            }
        }

        _cache = bmp;
        _cacheW = width;
        _cacheH = height;
        _cacheScale = scale;
        _cacheTheme = theme;
    }

    // Fast deterministic spatial hash in (-0.125, +0.125) LSB to break error-diffusion periodic textures
    private static float HashJitter(int x, int y, uint seed)
    {
        var h = ((uint)x * 374761393u) ^ ((uint)y * 668265263u) ^ seed;
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return ((h & 0xFFFFu) * (1.0f / 65535.0f) - 0.5f) * 0.25f;
    }

    private void DisposeCache()
    {
        _cache?.Dispose();
        _cache = null;
        _cacheW = 0;
        _cacheH = 0;
        _cacheScale = 0;
        _cacheTheme = null;
    }
}
