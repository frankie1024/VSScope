using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.Styling;

namespace VSScope.App.Controls;

/// <summary>
/// Renders FlowEncode's exact 2-layer atmospheric editor backdrop:
///   radial-gradient(circle at top right, var(--accent-soft), transparent 34%),
///   linear-gradient(180deg, var(--surface) 0%, var(--background) 100%)
/// using independent per-channel R/G/B perturbed-threshold serpentine Floyd-Steinberg
/// error diffusion at exact physical display pixels (1:1 DPI, no bilinear blur) so
/// 8-bit banding is completely eliminated even under extreme contrast inspection.
/// </summary>
public sealed class DitheredEditorBackdrop : Control
{
    private static readonly RenderOptions NearestBitmapOptions = new()
    {
        BitmapInterpolationMode = BitmapInterpolationMode.None
    };

    private static readonly TimeSpan ResizeRebuildDelay = TimeSpan.FromMilliseconds(60);

    private WriteableBitmap? _cache;
    private int _cacheW;
    private int _cacheH;
    private double _cacheScale;
    private ThemeVariant? _cacheTheme;

    private float[]? _errR0, _errG0, _errB0;
    private float[]? _errR1, _errG1, _errB1;
    private DispatcherTimer? _resizeTimer;
    private bool _forceExactRebuild;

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
        StopResizeTimer();
        DisposeCache();
        _errR0 = _errG0 = _errB0 = _errR1 = _errG1 = _errB1 = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _cacheTheme = null;
        _forceExactRebuild = true;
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

        var mustRebuildNow = _cache is null
            || _forceExactRebuild
            || Math.Abs(_cacheScale - scale) > 0.001
            || !Equals(_cacheTheme, theme);

        if (mustRebuildNow)
        {
            StopResizeTimer();
            _forceExactRebuild = false;
            if (_cache is null
                || _cacheW != pxW
                || _cacheH != pxH
                || Math.Abs(_cacheScale - scale) > 0.001
                || !Equals(_cacheTheme, theme))
            {
                RebuildBitmap(pxW, pxH, scale, theme);
            }
        }
        else if (_cacheW != pxW || _cacheH != pxH)
        {
            // During live window drag-resize, stretch the existing backdrop at 0 ms cost and
            // snap to an exact 1:1 physical-pixel dithered bitmap 60 ms after resizing settles.
            ScheduleResizeRebuild();
        }

        if (_cache is not null)
        {
            var srcRect = new Rect(0, 0, _cacheW, _cacheH);
            var dstRect = new Rect(bounds.Size);
            if (_cacheW == pxW && _cacheH == pxH)
            {
                using (context.PushRenderOptions(NearestBitmapOptions))
                {
                    context.DrawImage(_cache, srcRect, dstRect);
                }
            }
            else
            {
                context.DrawImage(_cache, srcRect, dstRect);
            }
        }
    }

    private void ScheduleResizeRebuild()
    {
        if (_resizeTimer is null)
        {
            _resizeTimer = new DispatcherTimer { Interval = ResizeRebuildDelay };
            _resizeTimer.Tick += OnResizeTimerTick;
        }
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void OnResizeTimerTick(object? sender, EventArgs e)
    {
        _resizeTimer?.Stop();
        _forceExactRebuild = true;
        InvalidateVisual();
    }

    private void StopResizeTimer()
    {
        if (_resizeTimer is not null)
        {
            _resizeTimer.Stop();
            _resizeTimer.Tick -= OnResizeTimerTick;
            _resizeTimer = null;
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

        // Created at 96 DPI so sourceRect (0, 0, width, height) maps 100% of physical pixels
        // without Avalonia's HiDPI Size/PixelSize cropping bug.
        var bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        // CSS `radial-gradient(circle at top right, var(--accent-soft), transparent 34%)`:
        // Default CSS radial size is `farthest-corner` = hypot(width, height).
        // Use 38% radius with smoothstep falloff so the warm glow matches FE visually with zero edge ring.
        var diag = MathF.Sqrt((float)width * width + (float)height * height);
        var radius = MathF.Max(1.0f, diag * 0.38f);
        var radius2 = radius * radius;
        var invRadius = 1.0f / radius;
        var invH = height > 1 ? 1.0f / (height - 1) : 0.0f;

        // Reuse per-channel Floyd-Steinberg error buffers across rebuilds (width + 2 padding)
        var bufLen = width + 2;
        if (_errR0 is null || _errR0.Length < bufLen)
        {
            _errR0 = new float[bufLen];
            _errG0 = new float[bufLen];
            _errB0 = new float[bufLen];
            _errR1 = new float[bufLen];
            _errG1 = new float[bufLen];
            _errB1 = new float[bufLen];
        }
        var errR0 = _errR0;
        var errG0 = _errG0!;
        var errB0 = _errB0!;
        var errR1 = _errR1!;
        var errG1 = _errG1!;
        var errB1 = _errB1!;
        Array.Clear(errR0, 0, bufLen);
        Array.Clear(errG0, 0, bufLen);
        Array.Clear(errB0, 0, bufLen);

        const float JitterScale = 0.25f / 1023.0f;
        const float JitterBias = 0.125f;

        using (var fb = bmp.Lock())
        {
            var basePtr = (byte*)fb.Address;
            var stride = fb.RowBytes;

            for (var y = 0; y < height; y++)
            {
                Array.Clear(errR1, 0, bufLen);
                Array.Clear(errG1, 0, bufLen);
                Array.Clear(errB1, 0, bufLen);

                var ty = y * invH;
                var baseR = topR + (botR - topR) * ty;
                var baseG = topG + (botG - topG) * ty;
                var baseB = topB + (botB - topB) * ty;
                var dy = (float)y;
                var dy2 = dy * dy;
                var rowInGlowY = dy < radius;
                var row = basePtr + y * stride;
                var yh = (uint)y * 668265263u;

                var leftToRight = (y & 1) == 0;
                var xStart = leftToRight ? 0 : width - 1;
                var xEnd = leftToRight ? width : -1;
                var xStep = leftToRight ? 1 : -1;

                for (var x = xStart; x != xEnd; x += xStep)
                {
                    float r = baseR;
                    float g = baseG;
                    float b = baseB;

                    if (rowInGlowY)
                    {
                        var dx = (float)(width - 1 - x);
                        var dist2 = dx * dx + dy2;
                        if (dist2 < radius2)
                        {
                            var t = 1.0f - MathF.Sqrt(dist2) * invRadius;
                            // Smoothstep tail eliminates any Mach-band crease at outer radius
                            var falloff = t * t * (3.0f - 2.0f * t);
                            var a = glowAlpha * falloff;
                            r += (glowR - r) * a;
                            g += (glowG - g) * a;
                            b += (glowB - b) * a;
                        }
                    }

                    // Single fast spatial hash unpacked into 3 independent 10-bit threshold jitters
                    // in (-0.125, +0.125) LSB to break Floyd-Steinberg limit-cycle worms.
                    var h = ((uint)x * 374761393u) ^ yh ^ 0x9E3779B9u;
                    h = (h ^ (h >> 13)) * 1274126177u;
                    h ^= h >> 16;

                    var jr = (h & 0x3FFu) * JitterScale - JitterBias;
                    var jg = ((h >> 10) & 0x3FFu) * JitterScale - JitterBias;
                    var jb = ((h >> 20) & 0x3FFu) * JitterScale - JitterBias;

                    var idx = x + 1;
                    var vr = r + errR0[idx];
                    var vg = g + errG0[idx];
                    var vb = b + errB0[idx];

                    var qr = Math.Clamp((int)MathF.Round(vr + jr), 0, 255);
                    var qg = Math.Clamp((int)MathF.Round(vg + jg), 0, 255);
                    var qb = Math.Clamp((int)MathF.Round(vb + jb), 0, 255);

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
