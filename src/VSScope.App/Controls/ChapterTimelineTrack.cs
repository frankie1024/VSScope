using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VSScope.Core;

namespace VSScope.App.Controls;

public sealed class ChapterTimelineTrack : Control
{
    private IReadOnlyList<ChapterEntry> _chapters = [];
    private uint _maxFrame;
    private uint _currentFrame;

    public ChapterTimelineTrack()
    {
        IsHitTestVisible = false;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public void UpdateState(IReadOnlyList<ChapterEntry> chapters, uint maxFrame, uint currentFrame)
    {
        _chapters = chapters;
        _maxFrame = maxFrame;
        _currentFrame = currentFrame;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_chapters.Count == 0 || _maxFrame == 0) return;

        const double horizontalInset = 10.0;
        var trackWidth = Bounds.Width - horizontalInset * 2.0;
        if (trackWidth <= 4.0) return;

        var normalBrush = this.FindResource("ChapterTickBrush") as IBrush ?? Brushes.Goldenrod;
        var activeBrush = this.FindResource("ChapterTickActiveBrush") as IBrush ?? Brushes.Orange;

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
            var x = horizontalInset + ratio * trackWidth;
            var isActive = ReferenceEquals(ch, activeChapter);
            var w = isActive ? 2.5 : 1.5;
            context.FillRectangle(isActive ? activeBrush : normalBrush, new Rect(x - w * 0.5, topY, w, height));
        }
    }
}
