namespace VSScope.Core;

public sealed record BasketItem(uint FrameNumber, string Timecode, string? Tag = null)
{
    public string Label => string.IsNullOrWhiteSpace(Tag)
        ? $"#{FrameNumber}  {Timecode}"
        : $"#{FrameNumber}  {Timecode}  [{Tag}]";
}

public sealed class ComparisonBasket
{
    private readonly List<BasketItem> _items = [];

    public IReadOnlyList<BasketItem> Items => _items;

    public bool Add(uint frameNumber, string timecode, string? tag = null)
    {
        var idx = _items.FindIndex(i => i.FrameNumber == frameNumber);
        if (idx >= 0)
        {
            if (!string.IsNullOrWhiteSpace(tag) && !string.Equals(_items[idx].Tag, tag, StringComparison.Ordinal))
            {
                _items[idx] = _items[idx] with { Tag = tag };
            }
            return false;
        }
        _items.Add(new BasketItem(frameNumber, timecode, tag));
        _items.Sort((a, b) => a.FrameNumber.CompareTo(b.FrameNumber));
        return true;
    }

    public bool Remove(uint frameNumber) => _items.RemoveAll(i => i.FrameNumber == frameNumber) > 0;

    public void Clear() => _items.Clear();
}
