using NAudio.Wave;

namespace WSR.Services.Audio;

public static class WaveformAnalyzer
{
    // A waveform is a visual overview, not a sample-accurate edit source. Reading
    // a short window from the middle of every bucket keeps analysis cost stable
    // even when a recording is several hours long.
    private const int MaximumWindowSamples = 8_192;
    private const int WindowDivisor = 20; // Up to 50 ms per bucket.

    public static IReadOnlyList<double> ReadPeaks(
        string audioPath,
        int bucketCount = 96,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(audioPath) || bucketCount <= 0)
        {
            return [];
        }

        using var reader = new AudioFileReader(audioPath);
        var channels = Math.Max(1, reader.WaveFormat.Channels);
        var blockAlign = Math.Max(1, reader.WaveFormat.BlockAlign);
        var totalFrames = reader.Length / blockAlign;
        if (totalFrames <= 0)
        {
            return [];
        }

        var maximumWindowFrames = Math.Max(
            1,
            Math.Min(
                Math.Max(1, reader.WaveFormat.SampleRate / WindowDivisor),
                Math.Max(1, MaximumWindowSamples / channels)));
        var buffer = new float[MaximumWindowSamples];
        var peaks = new List<double>(bucketCount);

        for (var bucket = 0; bucket < bucketCount; bucket++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var bucketStartFrame = FrameAtBoundary(totalFrames, bucket, bucketCount);
            var bucketEndFrame = FrameAtBoundary(totalFrames, bucket + 1L, bucketCount);
            var bucketFrameCount = Math.Max(1, bucketEndFrame - bucketStartFrame);
            var windowFrames = Math.Min(bucketFrameCount, maximumWindowFrames);
            var windowStartFrame = Math.Min(
                totalFrames - 1,
                bucketStartFrame + Math.Max(0, (bucketFrameCount - windowFrames) / 2));
            var requestedSamples = checked((int)Math.Min(
                MaximumWindowSamples,
                windowFrames * channels));

            reader.Position = windowStartFrame * blockAlign;
            var peak = 0f;
            var samplesRead = 0;
            while (samplesRead < requestedSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = reader.Read(buffer, 0, Math.Min(buffer.Length, requestedSamples - samplesRead));
                if (read <= 0)
                {
                    break;
                }

                for (var index = 0; index < read; index++)
                {
                    peak = Math.Max(peak, Math.Abs(buffer[index]));
                }

                samplesRead += read;
            }

            peaks.Add(Math.Round(Math.Clamp(peak, 0, 1), 3));
        }

        return peaks;
    }

    private static long FrameAtBoundary(long totalFrames, long boundary, int bucketCount)
    {
        // Avoid overflowing totalFrames * boundary for very long recordings.
        var quotient = totalFrames / bucketCount;
        var remainder = totalFrames % bucketCount;
        return quotient * boundary + remainder * boundary / bucketCount;
    }
}
