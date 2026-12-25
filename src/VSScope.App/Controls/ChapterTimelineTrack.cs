using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VSScope.Core;

namespace VSScope.App.Controls;

public sealed class ChapterTimelineTrack : Control
{
    private const double HorizontalInset = 10.0;

    private static readonly IBrush SceneRangeFillBrush = new SolidColorBrush(Color.FromArgb(88, 0x26, 0xC6, 0xDA));
    private static readonly IBrush SceneRangeEdgeBrush = new SolidColorBrush(Color.FromArgb(200, 0x4D, 0xD0, 0xE1));

    private IReadOnlyList<ChapterEntry> _chapters = [];
    private IReadOnlyList<SceneRange> _sceneRanges = [];
    private uint _maxFrame;
    private uint _currentFrame;
    private bool _hadMarkers;
    private IBrush _normalChapterBrush = Brushes.Goldenrod;
    private IBrush _activeChapterBrush = Brushes.Orange;

    public ChapterTimelineTrack()
    {
        IsHitTestVisible = false;
        ActualThemeVariantChanged += (_, _) =>
        {
            RefreshThemeBrushes();
            if (_hadMarkers) InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RefreshThemeBrushes();
    }

    private void RefreshThemeBrushes()
    {
        _normalChapterBrush = this.FindResource("ChapterTickBrush") as IBrush ?? Brushes.Goldenrod;
        _activeChapterBrush = this.FindResource("ChapterTickActiveBrush") as IBrush ?? Brushes.Orange;
    }

    public void UpdateState(IReadOnlyList<ChapterEntry> chapters, IReadOnlyList<SceneRange> sceneRanges, uint maxFrame, uint currentFrame)
    {
        var hasMarkers = maxFrame > 0 && (chapters.Count > 0 || sceneRanges.Count > 0);
        var wasEmpty = !_hadMarkers;
        _chapters = chapters;
        _sceneRanges = sceneRanges;
        _maxFrame = maxFrame;
        _currentFrame = currentFrame;
        _hadMarkers = hasMarkers;
        if (!hasMarkers && wasEmpty) return;
        InvalidateVisual();
    }

    public bool TryHitTestChapter(double pointerX, double tolerancePx, out uint chapterFrame)
    {
        chapterFrame = 0;
        if (_chapters.Count == 0 || _maxFrame == 0) return false;
        var trackWidth = Bounds.Width - HorizontalInset * 2.0;
        if (trackWidth <= 4.0) return false;

        var bestDist = double.MaxValue;
        var found = false;
        foreach (var ch in _chapters)
        {
            var ratio = Math.Clamp((double)ch.FrameNumber / _maxFrame, 0.0, 1.0);
            var x = HorizontalInset + ratio * trackWidth;
            var dist = Math.Abs(pointerX - x);
            if (dist <= tolerancePx && dist < bestDist)
            {
                bestDist = dist;
                chapterFrame = ch.FrameNumber;
                found = true;
            }
        }
        return found;
    }

    public override void Render(DrawingContext context)
    {
        if (_maxFrame == 0 || (_chapters.Count == 0 && _sceneRanges.Count == 0)) return;

        var trackWidth = Bounds.Width - HorizontalInset * 2.0;
        if (trackWidth <= 4.0) return;

        // 1. Cyan Scening range spans along the track
        if (_sceneRanges.Count > 0)
        {
            var spanTop = Bounds.Height * 0.28;
            var spanHeight = Math.Max(4.0, Bounds.Height * 0.44);
            foreach (var r in _sceneRanges)
            {
                var r0 = Math.Clamp((double)r.StartFrame / _maxFrame, 0.0, 1.0);
                var r1 = Math.Clamp((double)r.EndFrame / _maxFrame, 0.0, 1.0);
                var x0 = HorizontalInset + r0 * trackWidth;
                var x1 = HorizontalInset + r1 * trackWidth;
                var w = Math.Max(3.0, x1 - x0);
                context.FillRectangle(SceneRangeFillBrush, new Rect(x0, spanTop, w, spanHeight), 2);
                context.FillRectangle(SceneRangeEdgeBrush, new Rect(x0, spanTop, w, 1.5));
            }
        }

        // 2. Gold Chapter ticks on top
        if (_chapters.Count == 0) return;
        var normalBrush = _normalChapterBrush;
        var activeBrush = _activeChapterBrush;

        ChapterEntry? activeChapter = null;
        foreach (var ch in _chapters)
        {
            if (ch.FrameNumber <= _currentFrame)
            {
                activeChapter = ch;
            }
        }

        var topY = Math.Max(0.0, Bounds.Height * 0.12);
        var height = Math.Max(6.0, Bounds.Height * 0.76);

        foreach (var ch in _chapters)
        {
            var ratio = Math.Clamp((double)ch.FrameNumber / _maxFrame, 0.0, 1.0);
            var x = HorizontalInset + ratio * trackWidth;
            var isActive = ReferenceEquals(ch, activeChapter);
            var w = isActive ? 2.5 : 1.5;
            context.FillRectangle(isActive ? activeBrush : normalBrush, new Rect(x - w * 0.5, topY, w, height));
        }
    }
}
