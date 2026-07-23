using WSR.Core.Models;

namespace WSR.Core.Storage;

/// <summary>
/// A lightweight estimate that can be formatted by any UI without reading or
/// decoding the audio stream.
/// </summary>
public readonly record struct AudioUploadEstimate(
    long EstimatedBytes,
    TimeSpan SelectedDuration,
    bool IsCompressed,
    bool UsedFallback);

public static class AudioUploadEstimator
{
    public const int CompressedBitRate = 96_000;

    public static AudioUploadEstimate Estimate(
        RecordingItem recording,
        AudioTrimRange trimRange,
        bool compressionEnabled)
    {
        ArgumentNullException.ThrowIfNull(recording);

        var totalDurationSeconds = recording.DurationSeconds;
        var hasKnownDuration = double.IsFinite(totalDurationSeconds)
            && totalDurationSeconds > 0;
        var normalizedRange = hasKnownDuration
            ? AudioTrimRange.Normalize(
                trimRange.StartSeconds,
                trimRange.EndSeconds,
                totalDurationSeconds)
            : NormalizeWithoutKnownDuration(trimRange);
        var selectedDurationSeconds = normalizedRange.DurationSeconds;
        var selectedDuration = ToTimeSpan(selectedDurationSeconds);

        if (compressionEnabled)
        {
            return new AudioUploadEstimate(
                EstimateAtBitRate(selectedDurationSeconds, CompressedBitRate),
                selectedDuration,
                IsCompressed: true,
                UsedFallback: !hasKnownDuration);
        }

        var fileLength = TryGetFileLength(recording.AudioPath);
        if (!fileLength.HasValue)
        {
            return new AudioUploadEstimate(
                EstimatedBytes: 0,
                selectedDuration,
                IsCompressed: false,
                UsedFallback: true);
        }

        if (!hasKnownDuration)
        {
            // Without a trustworthy total duration there is no safe ratio to
            // apply. The whole file is a conservative upper-bound fallback.
            return new AudioUploadEstimate(
                fileLength.Value,
                selectedDuration,
                IsCompressed: false,
                UsedFallback: true);
        }

        var selectedProportion = Math.Clamp(
            selectedDurationSeconds / totalDurationSeconds,
            0,
            1);
        var estimatedBytes = CeilingToLong(fileLength.Value * selectedProportion);
        estimatedBytes = Math.Min(estimatedBytes, fileLength.Value);

        return new AudioUploadEstimate(
            estimatedBytes,
            selectedDuration,
            IsCompressed: false,
            UsedFallback: false);
    }

    private static AudioTrimRange NormalizeWithoutKnownDuration(AudioTrimRange trimRange)
    {
        var start = double.IsFinite(trimRange.StartSeconds)
            ? Math.Max(0, trimRange.StartSeconds)
            : 0;
        var end = double.IsFinite(trimRange.EndSeconds) && trimRange.EndSeconds > start
            ? trimRange.EndSeconds
            : start;

        return new AudioTrimRange(start, end);
    }

    private static long EstimateAtBitRate(double durationSeconds, int bitRate)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
        {
            return 0;
        }

        return CeilingToLong(durationSeconds * bitRate / 8d);
    }

    private static long? TryGetFileLength(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? Math.Max(0, file.Length) : null;
        }
        catch (Exception ex) when (ex is ArgumentException
                                   or NotSupportedException
                                   or PathTooLongException
                                   or UnauthorizedAccessException
                                   or IOException)
        {
            return null;
        }
    }

    private static long CeilingToLong(double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        return value >= long.MaxValue
            ? long.MaxValue
            : (long)Math.Ceiling(value);
    }

    private static TimeSpan ToTimeSpan(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            return TimeSpan.Zero;
        }

        return seconds >= TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.MaxValue
            : TimeSpan.FromSeconds(seconds);
    }
}
