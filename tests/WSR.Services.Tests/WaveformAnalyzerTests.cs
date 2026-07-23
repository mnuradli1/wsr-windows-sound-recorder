using System.Text;
using NAudio.Wave;
using WSR.Services.Audio;

namespace WSR.Services.Tests;

public sealed class WaveformAnalyzerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-waveform-tests-{Guid.NewGuid():N}");

    [Fact]
    public void ReadPeaks_SamplesEveryBucketAcrossTheFullRecording()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "levels.wav");
        double[] amplitudes = [0.1, 0.3, 0.6, 0.9];
        CreateLevelWave(path, amplitudes);

        var peaks = WaveformAnalyzer.ReadPeaks(path, amplitudes.Length);

        Assert.Equal(amplitudes.Length, peaks.Count);
        for (var index = 0; index < amplitudes.Length; index++)
        {
            Assert.InRange(peaks[index], amplitudes[index] - 0.01, amplitudes[index] + 0.01);
        }
    }

    [Fact]
    public void ReadPeaks_ReturnsRequestedTemporalBucketsForAShortRecording()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "short.wav");
        CreateLevelWave(path, [0.5], secondsPerLevel: 0.02);

        var peaks = WaveformAnalyzer.ReadPeaks(path);

        Assert.Equal(96, peaks.Count);
        Assert.All(peaks, peak => Assert.InRange(peak, 0.49, 0.51));
    }

    [Fact]
    public void ReadPeaks_UsesBoundedWorkingMemoryForALargeRecording()
    {
        Directory.CreateDirectory(_root);
        var warmupPath = Path.Combine(_root, "warmup.wav");
        CreateLevelWave(warmupPath, [0.25], secondsPerLevel: 0.05);
        _ = WaveformAnalyzer.ReadPeaks(warmupPath);

        var path = Path.Combine(_root, "long-sparse.wav");
        CreateSparsePcmWave(path, dataLength: 128L * 1024 * 1024);

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var peaks = WaveformAnalyzer.ReadPeaks(path);
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal(96, peaks.Count);
        Assert.True(
            allocatedBytes < 1_000_000,
            $"Waveform analysis allocated {allocatedBytes:N0} bytes for a sparse 128 MiB recording.");
    }

    [Fact]
    public void ReadPeaks_HonorsAnAlreadyCancelledTokenBeforeFileIo()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "cancelled.wav");
        CreateLevelWave(path, [0.5]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            WaveformAnalyzer.ReadPeaks(path, cancellationToken: cancellation.Token));
    }

    [Fact]
    public void ReadPeaks_ReturnsEmptyForMissingFileOrInvalidBucketCount()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "levels.wav");
        CreateLevelWave(path, [0.5]);

        Assert.Empty(WaveformAnalyzer.ReadPeaks(Path.Combine(_root, "missing.wav")));
        Assert.Empty(WaveformAnalyzer.ReadPeaks(path, bucketCount: 0));
    }

    private static void CreateLevelWave(
        string path,
        IReadOnlyList<double> amplitudes,
        double secondsPerLevel = 1)
    {
        var format = new WaveFormat(8_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var samplesPerLevel = Math.Max(1, (int)(format.SampleRate * secondsPerLevel));
        foreach (var amplitude in amplitudes)
        {
            var value = (short)Math.Round(Math.Clamp(amplitude, 0, 1) * short.MaxValue);
            for (var sample = 0; sample < samplesPerLevel; sample++)
            {
                writer.WriteByte((byte)(value & 0xff));
                writer.WriteByte((byte)((value >> 8) & 0xff));
            }
        }
    }

    private static void CreateSparsePcmWave(string path, long dataLength)
    {
        const int sampleRate = 16_000;
        const short channelCount = 1;
        const short bitsPerSample = 16;
        const short blockAlign = channelCount * (bitsPerSample / 8);
        const int byteRate = sampleRate * blockAlign;

        if (dataLength <= 0 || dataLength > uint.MaxValue - 36 || dataLength % blockAlign != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dataLength));
        }

        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(checked((uint)(dataLength + 36)));
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16u);
        writer.Write((short)WaveFormatEncoding.Pcm);
        writer.Write(channelCount);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(checked((uint)dataLength));
        writer.Flush();
        stream.SetLength(stream.Position + dataLength);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
