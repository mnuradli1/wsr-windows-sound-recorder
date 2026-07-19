using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class AudioUploadEstimatorTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-upload-estimator-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Estimate_CompressedRangeUsesNinetySixKilobitsPerSecond()
    {
        var recording = CreateRecording(fileLength: 12_000_000, durationSeconds: 100);

        var estimate = AudioUploadEstimator.Estimate(
            recording,
            new AudioTrimRange(25, 75),
            compressionEnabled: true);

        Assert.Equal(600_000, estimate.EstimatedBytes);
        Assert.Equal(TimeSpan.FromSeconds(50), estimate.SelectedDuration);
        Assert.True(estimate.IsCompressed);
        Assert.False(estimate.UsedFallback);
    }

    [Fact]
    public void Estimate_UncompressedRangeUsesActualFileLengthProportion()
    {
        var recording = CreateRecording(fileLength: 1_001, durationSeconds: 100);

        var estimate = AudioUploadEstimator.Estimate(
            recording,
            new AudioTrimRange(25, 75),
            compressionEnabled: false);

        Assert.Equal(501, estimate.EstimatedBytes);
        Assert.Equal(TimeSpan.FromSeconds(50), estimate.SelectedDuration);
        Assert.False(estimate.IsCompressed);
        Assert.False(estimate.UsedFallback);
    }

    [Fact]
    public void Estimate_ClampsRangeToRecordingDuration()
    {
        var recording = CreateRecording(fileLength: 10_000, durationSeconds: 100);

        var estimate = AudioUploadEstimator.Estimate(
            recording,
            new AudioTrimRange(90, 200),
            compressionEnabled: false);

        Assert.Equal(1_000, estimate.EstimatedBytes);
        Assert.Equal(TimeSpan.FromSeconds(10), estimate.SelectedDuration);
    }

    [Fact]
    public void Estimate_UncompressedUnknownDurationFallsBackToWholeFile()
    {
        var recording = CreateRecording(fileLength: 4_096, durationSeconds: double.NaN);

        var estimate = AudioUploadEstimator.Estimate(
            recording,
            new AudioTrimRange(10, 20),
            compressionEnabled: false);

        Assert.Equal(4_096, estimate.EstimatedBytes);
        Assert.Equal(TimeSpan.FromSeconds(10), estimate.SelectedDuration);
        Assert.True(estimate.UsedFallback);
    }

    [Fact]
    public void Estimate_MissingUncompressedFileReturnsSafeFallback()
    {
        var recording = CreateRecording(
            fileLength: null,
            durationSeconds: 60);

        var estimate = AudioUploadEstimator.Estimate(
            recording,
            AudioTrimRange.Full(60),
            compressionEnabled: false);

        Assert.Equal(0, estimate.EstimatedBytes);
        Assert.Equal(TimeSpan.FromMinutes(1), estimate.SelectedDuration);
        Assert.True(estimate.UsedFallback);
    }

    [Fact]
    public void Estimate_InvalidCompressedDurationCannotOverflow()
    {
        var recording = CreateRecording(fileLength: null, durationSeconds: double.PositiveInfinity);

        var estimate = AudioUploadEstimator.Estimate(
            recording,
            new AudioTrimRange(double.NegativeInfinity, double.PositiveInfinity),
            compressionEnabled: true);

        Assert.Equal(0, estimate.EstimatedBytes);
        Assert.Equal(TimeSpan.Zero, estimate.SelectedDuration);
        Assert.True(estimate.UsedFallback);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private RecordingItem CreateRecording(long? fileLength, double durationSeconds)
    {
        Directory.CreateDirectory(root);
        var audioFileName = $"audio-{Guid.NewGuid():N}.wav";
        if (fileLength.HasValue)
        {
            using var stream = new FileStream(
                Path.Combine(root, audioFileName),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
            stream.SetLength(fileLength.Value);
        }

        return new RecordingItem(
            new RecordingMetadata
            {
                DisplayName = "Upload estimate",
                AudioFileName = audioFileName,
                DurationSeconds = durationSeconds
            },
            root);
    }
}
