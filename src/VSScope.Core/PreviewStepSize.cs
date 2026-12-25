namespace VSScope.Core;

/// <summary>
/// Manages independent Frame vs Seconds step values (aligned with FE PreviewStepSize).
/// </summary>
public sealed class PreviewStepSize
{
    public const int MinFrames = 1;
    public const int MaxFrames = 10000;
    public const double MinSeconds = 0.1;
    public const double MaxSeconds = 3600.0;

    public bool IsTimeMode { get; set; }
    public int Frames { get; private set; } = 1;
    public double Seconds { get; private set; } = 5.0;

    public void SetFrames(int frames) =>
        Frames = Math.Clamp(frames, MinFrames, MaxFrames);

    public void SetSeconds(double seconds) =>
        Seconds = double.IsFinite(seconds)
            ? Math.Clamp(Math.Round(seconds, 2), MinSeconds, MaxSeconds)
            : 5.0;

    public double ActiveValue => IsTimeMode ? Seconds : Frames;

    public void SetActiveValue(double value)
    {
        if (IsTimeMode) SetSeconds(value);
        else SetFrames(double.IsFinite(value) ? (int)Math.Clamp(Math.Round(value), MinFrames, MaxFrames) : MinFrames);
    }

    public int ResolveFrameStep(double fps)
    {
        if (!IsTimeMode) return Frames;
        var safeFps = double.IsFinite(fps) && fps > 0.01 ? fps : 24.0;
        var step = Math.Round(Seconds * safeFps);
        return double.IsFinite(step) ? (int)Math.Clamp(step, 1.0, int.MaxValue) : 1;
    }
}
