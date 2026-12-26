using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VSScope.Core;

namespace VSScope.App.Controls;

/// <summary>
/// Compact hardware-accelerated vector histogram scope (Luma or All-Planes YUV/RGB, Linear or Log scale)
/// with Limited-Range (16..235) guide rails and clipping region shading.
/// </summary>
public sealed class HistogramOverlay : Control
{
    private static readonly IBrush PlotBgBrush = new SolidColorBrush(Color.FromArgb(200, 14, 17, 22));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), 1.0);
    private static readonly IPen LegalRailPen = new Pen(new SolidColorBrush(Color.FromArgb(115, 255, 213, 79)), 1.0, DashStyle.Dash);
    private static readonly IBrush IllegalZoneBrush = new SolidColorBrush(Color.FromArgb(32, 255, 82, 82));

    private static readonly IBrush LumaFill = new SolidColorBrush(Color.FromArgb(88, 232, 238, 245));
    private static readonly IPen LumaStroke = new Pen(new SolidColorBrush(Color.FromArgb(230, 242, 246, 250)), 1.2);

    private static readonly IBrush ChromaUFill = new SolidColorBrush(Color.FromArgb(64, 79, 195, 247));
    private static readonly IPen ChromaUStroke = new Pen(new SolidColorBrush(Color.FromArgb(215, 79, 195, 247)), 1.15);

    private static readonly IBrush ChromaVFill = new SolidColorBrush(Color.FromArgb(64, 255, 107, 139));
    private static readonly IPen ChromaVStroke = new Pen(new SolidColorBrush(Color.FromArgb(215, 255, 107, 139)), 1.15);

    private static readonly IBrush RedFill = new SolidColorBrush(Color.FromArgb(68, 255, 82, 82));
    private static readonly IPen RedStroke = new Pen(new SolidColorBrush(Color.FromArgb(225, 255, 92, 92)), 1.15);

    private static readonly IBrush GreenFill = new SolidColorBrush(Color.FromArgb(68, 105, 240, 174));
    private static readonly IPen GreenStroke = new Pen(new SolidColorBrush(Color.FromArgb(225, 105, 240, 174)), 1.15);

    private static readonly IBrush BlueFill = new SolidColorBrush(Color.FromArgb(68, 68, 138, 255));
    private static readonly IPen BlueStroke = new Pen(new SolidColorBrush(Color.FromArgb(225, 92, 160, 255)), 1.15);

    private FrameHistogramData? _data;
    private bool _showAllPlanes = true;
    private bool _logScale;

    public HistogramOverlay()
    {
        IsHitTestVisible = false;
    }

    public bool ShowAllPlanes => _showAllPlanes;
    public bool LogScale => _logScale;

    public void UpdateData(FrameHistogramData? data, bool showAllPlanes, bool logScale)
    {
        _data = data;
        _showAllPlanes = showAllPlanes;
        _logScale = logScale;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 4 || h <= 4) return;

        var plotRect = new Rect(0, 0, w, h);
        context.FillRectangle(PlotBgBrush, plotRect, 3.0f);

        // Subtle horizontal & vertical quarter gridlines
        for (var i = 1; i <= 3; i++)
        {
            var gx = w * (i / 4.0);
            context.DrawLine(GridPen, new Point(gx, 0), new Point(gx, h));
            var gy = h * (i / 4.0);
            context.DrawLine(GridPen, new Point(0, gy), new Point(w, gy));
        }

        if (_data is null || _data.BinsP0 is not { Length: 256 }) return;

        // Limited-range legal guides (16 and 235) for integer TV-range clips only
        if (!_data.IsFullRange && !_data.IsFloat)
        {
            var x16 = (16.0 / 255.0) * w;
            var x235 = (235.0 / 255.0) * w;
            if (_data.UnderLegalPct >= 0.05f)
            {
                context.FillRectangle(IllegalZoneBrush, new Rect(0, 0, x16, h));
            }
            if (_data.OverLegalPct >= 0.05f)
            {
                context.FillRectangle(IllegalZoneBrush, new Rect(x235, 0, Math.Max(0, w - x235), h));
            }
            context.DrawLine(LegalRailPen, new Point(x16, 0), new Point(x16, h));
            context.DrawLine(LegalRailPen, new Point(x235, 0), new Point(x235, h));
        }

        var hasChromaOrGb = !_data.IsGray
            && _data.BinsP1 is { Length: 256 }
            && _data.BinsP2 is { Length: 256 };

        if (_data.IsRgb && hasChromaOrGb)
        {
            var peak = FindSharedPeak(_data.BinsP0, _data.BinsP1!, _data.BinsP2!, _logScale);
            if (_showAllPlanes)
            {
                DrawSeries(context, _data.BinsP2!, peak, w, h, BlueFill, BlueStroke);
                DrawSeries(context, _data.BinsP1!, peak, w, h, GreenFill, GreenStroke);
                DrawSeries(context, _data.BinsP0, peak, w, h, RedFill, RedStroke);
            }
            else
            {
                // Single-curve RGB mode: render combined RGB envelope in neutral white
                var combined = new uint[256];
                for (var i = 0; i < 256; i++)
                {
                    combined[i] = (_data.BinsP0[i] + _data.BinsP1![i] + _data.BinsP2![i]) / 3u;
                }
                var cPeak = FindPeak(combined, _logScale);
                DrawSeries(context, combined, cPeak, w, h, LumaFill, LumaStroke);
            }
        }
        else
        {
            if (_showAllPlanes && hasChromaOrGb)
            {
                var peakC = Math.Max(FindPeak(_data.BinsP1!, _logScale), FindPeak(_data.BinsP2!, _logScale));
                DrawSeries(context, _data.BinsP1!, peakC, w, h, ChromaUFill, ChromaUStroke);
                DrawSeries(context, _data.BinsP2!, peakC, w, h, ChromaVFill, ChromaVStroke);
            }
            var peakY = FindPeak(_data.BinsP0, _logScale);
            DrawSeries(context, _data.BinsP0, peakY, w, h, LumaFill, LumaStroke);
        }
    }

    private void DrawSeries(
        DrawingContext context,
        uint[] bins,
        double peak,
        double w,
        double h,
        IBrush fill,
        IPen stroke)
    {
        if (peak <= 0.0) return;

        var fillGeo = new StreamGeometry();
        var strokeGeo = new StreamGeometry();
        using (var fg = fillGeo.Open())
        using (var sg = strokeGeo.Open())
        {
            fg.BeginFigure(new Point(0, h), isFilled: true);
            for (var i = 0; i < 256; i++)
            {
                var x = (i / 255.0) * w;
                var val = _logScale ? Math.Log(1.0 + bins[i]) : bins[i];
                var norm = Math.Clamp(val / peak, 0.0, 1.0);
                var y = h - norm * (h - 2.0);
                var pt = new Point(x, y);
                fg.LineTo(pt);
                if (i == 0) sg.BeginFigure(pt, isFilled: false);
                else sg.LineTo(pt);
            }
            fg.LineTo(new Point(w, h));
            fg.EndFigure(isClosed: true);
            sg.EndFigure(isClosed: false);
        }

        context.DrawGeometry(fill, null, fillGeo);
        context.DrawGeometry(null, stroke, strokeGeo);
    }

    private static double FindPeak(uint[] bins, bool logScale)
    {
        // Ignore extreme 0 / 255 single-bin spike dominance slightly? No — keep true peak
        // so users can accurately see clipping spikes; log mode handles dynamic range cleanly.
        uint max = 0;
        for (var i = 0; i < bins.Length; i++)
        {
            if (bins[i] > max) max = bins[i];
        }
        return logScale ? Math.Log(1.0 + max) : max;
    }

    private static double FindSharedPeak(uint[] a, uint[] b, uint[] c, bool logScale)
    {
        uint max = 0;
        for (var i = 0; i < 256; i++)
        {
            if (a[i] > max) max = a[i];
            if (b[i] > max) max = b[i];
            if (c[i] > max) max = c[i];
        }
        return logScale ? Math.Log(1.0 + max) : max;
    }
}
