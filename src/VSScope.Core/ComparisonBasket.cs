namespace VSScope.Core;

public sealed record BasketItem(uint FrameNumber, string Timecode)
{
    public string Label => $"#{FrameNumber}  {Timecode}";
}

public sealed class ComparisonBasket
{
    private readonly List<BasketItem> _items = [];

    public IReadOnlyList<BasketItem> Items => _items;

    public bool Add(uint frameNumber, string timecode)
    {
        if (_items.Any(i => i.FrameNumber == frameNumber)) return false;
        _items.Add(new BasketItem(frameNumber, timecode));
        _items.Sort((a, b) => a.FrameNumber.CompareTo(b.FrameNumber));
        return true;
    }

    public bool Remove(uint frameNumber) => _items.RemoveAll(i => i.FrameNumber == frameNumber) > 0;

    public void Clear() => _items.Clear();
}
