namespace WSR.Core.Models;

/// <summary>
/// A normalized, end-exclusive range within an audio recording.
/// </summary>
public readonly record struct AudioTrimRange(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds
    {
        get
        {
            var value = EndSeconds - StartSeconds;
            return double.IsFinite(value) ? Math.Max(0, value) : 0;
        }
    }

    public bool IsEmpty => DurationSeconds <= 0;

    public static AudioTrimRange Full(double totalDurationSeconds)
    {
        var duration = NormalizeDuration(totalDurationSeconds);
        return new AudioTrimRange(0, duration);
    }

    /// <summary>
    /// Clamps a user-entered range to the recording. A non-positive or non-finite
    /// end value means "through the end", matching the audio trimming pipeline.
    /// If the start overtakes the end, the end follows the start and the result
    /// is intentionally empty rather than silently selecting different audio.
    /// </summary>
    public static AudioTrimRange Normalize(
        double startSeconds,
        double endSeconds,
        double totalDurationSeconds)
    {
        var duration = NormalizeDuration(totalDurationSeconds);
        var start = double.IsFinite(startSeconds)
            ? Math.Clamp(startSeconds, 0, duration)
            : 0;
        var end = double.IsFinite(endSeconds) && endSeconds > 0
            ? Math.Clamp(endSeconds, 0, duration)
            : duration;

        if (end < start)
        {
            end = start;
        }

        return new AudioTrimRange(start, end);
    }

    public bool IsActive(
        double totalDurationSeconds,
        double startToleranceSeconds = 0.01,
        double endToleranceSeconds = 0.1)
    {
        var full = Full(totalDurationSeconds);
        if (full.IsEmpty)
        {
            return false;
        }

        return StartSeconds > Math.Max(0, startToleranceSeconds)
            || EndSeconds < full.EndSeconds - Math.Max(0, endToleranceSeconds);
    }

    private static double NormalizeDuration(double value)
    {
        return double.IsFinite(value) ? Math.Max(0, value) : 0;
    }
}
