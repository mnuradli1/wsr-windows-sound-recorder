using System.Text;
using NAudio.Wave;
using WSR.Services.Audio;

namespace WSR.Services.Tests;

public sealed class WaveAudioToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-audio-tests-{Guid.NewGuid():N}");

    [Fact]
    public void MixToWave_MixesTracksWithHeadroomIntoValidStereoWave()
    {
        Directory.CreateDirectory(_root);
        var firstPath = Path.Combine(_root, "first.wav");
        var secondPath = Path.Combine(_root, "second.wav");
        var outputPath = Path.Combine(_root, "mixed.wav");
        CreateToneWave(firstPath, amplitude: 0.8, seconds: 0.2);
        CreateToneWave(secondPath, amplitude: 0.8, seconds: 0.2);

        WaveAudioTools.MixToWave([firstPath, secondPath], outputPath);

        Assert.True(File.Exists(outputPath));
        using var reader = new AudioFileReader(outputPath);
        Assert.Equal(16_000, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.19, 0.21);

        var buffer = new float[4096];
        var peak = 0f;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var index = 0; index < read; index++)
            {
                peak = Math.Max(peak, Math.Abs(buffer[index]));
            }
        }

        Assert.InRange(peak, 0.75f, 0.81f);
    }

    [Fact]
    public void TryRepairWaveHeader_RepairsZeroRiffAndDataSizes()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "interrupted.wav");
        CreateToneWave(path, amplitude: 0.25, seconds: 0.1);
        var bytes = File.ReadAllBytes(path);
        var dataChunkOffset = FindFourCc(bytes, "data");
        Assert.True(dataChunkOffset >= 12);
        Array.Clear(bytes, 4, sizeof(uint));
        Array.Clear(bytes, dataChunkOffset + 4, sizeof(uint));
        File.WriteAllBytes(path, bytes);

        var repaired = WaveAudioTools.TryRepairWaveHeader(path);

        Assert.True(repaired);
        var repairedBytes = File.ReadAllBytes(path);
        Assert.Equal((uint)(repairedBytes.Length - 8), BitConverter.ToUInt32(repairedBytes, 4));
        Assert.Equal(
            (uint)(repairedBytes.Length - dataChunkOffset - 8),
            BitConverter.ToUInt32(repairedBytes, dataChunkOffset + 4));
        using var reader = new WaveFileReader(path);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.09, 0.11);
    }

    [Fact]
    public void TryRepairWaveHeader_ExpandsStaleNonZeroDataSizeToAlignedEof()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "partially-flushed.wav");
        CreateToneWave(path, amplitude: 0.25, seconds: 0.2);
        var bytes = File.ReadAllBytes(path);
        var dataChunkOffset = FindFourCc(bytes, "data");
        Assert.True(dataChunkOffset >= 12);
        var completeDataSize = BitConverter.ToUInt32(bytes, dataChunkOffset + 4);
        var staleDataSize = completeDataSize / 2;
        staleDataSize -= staleDataSize % 2;
        BitConverter.GetBytes(staleDataSize).CopyTo(bytes, dataChunkOffset + 4);
        BitConverter.GetBytes((uint)(dataChunkOffset + staleDataSize)).CopyTo(bytes, 4);
        File.WriteAllBytes(path, bytes);

        var repaired = WaveAudioTools.TryRepairWaveHeader(path);

        Assert.True(repaired);
        var repairedBytes = File.ReadAllBytes(path);
        Assert.Equal(completeDataSize, BitConverter.ToUInt32(repairedBytes, dataChunkOffset + 4));
        Assert.Equal((uint)(repairedBytes.Length - 8), BitConverter.ToUInt32(repairedBytes, 4));
        using var reader = new WaveFileReader(path);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.19, 0.21);
    }

    [Fact]
    public void TryRepairWaveHeader_PreservesRecognizedTrailingMetadataChunk()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "wave-with-list.wav");
        CreateToneWave(path, amplitude: 0.25, seconds: 0.1);
        var originalBytes = File.ReadAllBytes(path);
        var dataChunkOffset = FindFourCc(originalBytes, "data");
        var originalDataSize = BitConverter.ToUInt32(originalBytes, dataChunkOffset + 4);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false))
        {
            writer.Write(Encoding.ASCII.GetBytes("LIST"));
            writer.Write((uint)4);
            writer.Write(Encoding.ASCII.GetBytes("INFO"));
        }

        var withMetadata = File.ReadAllBytes(path);
        BitConverter.GetBytes((uint)(withMetadata.Length - 8)).CopyTo(withMetadata, 4);
        File.WriteAllBytes(path, withMetadata);

        Assert.True(WaveAudioTools.TryRepairWaveHeader(path));

        var repairedBytes = File.ReadAllBytes(path);
        Assert.Equal(originalDataSize, BitConverter.ToUInt32(repairedBytes, dataChunkOffset + 4));
        Assert.Equal((uint)(repairedBytes.Length - 8), BitConverter.ToUInt32(repairedBytes, 4));
    }

    [Fact]
    public void TryRepairWaveHeader_RejectsNonWaveFileWithoutChangingIt()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "not-wave.wav");
        var original = Encoding.UTF8.GetBytes("not a wave file");
        File.WriteAllBytes(path, original);

        Assert.False(WaveAudioTools.TryRepairWaveHeader(path));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Pcm16CaptureConverter_ConvertsFloat32Surround71ToStereoPcm16PreservingCenterSpeech()
    {
        var sourceFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 8);
        var converter = new Pcm16CaptureConverter(sourceFormat);
        Assert.Equal(16, converter.OutputFormat.BitsPerSample);
        Assert.Equal(2, converter.OutputFormat.Channels);
        Assert.Equal(48_000, converter.OutputFormat.SampleRate);

        // Put speech signal exclusively on the Center channel (index 2) of a 7.1 frame.
        var samples = new float[8 * 10];
        for (var frame = 0; frame < 10; frame++)
        {
            samples[frame * 8 + 2] = 0.8f;
        }

        var rawBytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, rawBytes, 0, rawBytes.Length);

        var (pcm16, frameCount, peak) = converter.Convert(rawBytes, rawBytes.Length);

        Assert.Equal(10, frameCount);
        Assert.Equal(10 * 2 * sizeof(short), pcm16.Length);
        Assert.True(peak > 0.1f, $"Expected Center channel speech to survive downmix, got peak={peak}");
        var leftSample = BitConverter.ToInt16(pcm16, 0);
        var rightSample = BitConverter.ToInt16(pcm16, 2);
        Assert.Equal(leftSample, rightSample);
        Assert.True(leftSample > 3000);
    }

    [Fact]
    public void LoopbackSilenceAligner_FillsMultiMinuteSilentGapsAndIgnoresSmallJitter()
    {
        const long freq = 10_000_000L; // 10 MHz (1 tick = 100 ns)
        var aligner = new LoopbackSilenceAligner(sampleRate: 48_000, startTimestamp: 0, timestampFrequency: freq, gapThresholdMilliseconds: 25);

        // First packet arrives at t = 5 minutes (300 s) with 480 frames (10 ms).
        var silenceBeforeFirst = aligner.ComputeSilencePrefixFrames(nowTimestamp: 300L * freq, incomingFrames: 480);
        Assert.Equal(300L * 48_000 - 480, silenceBeforeFirst);
        Assert.Equal(300L * 48_000, aligner.FramesWritten);

        // Next packet arrives 15 ms later (within 25 ms jitter threshold) -> zero silence inserted.
        var silenceForJitter = aligner.ComputeSilencePrefixFrames(
            nowTimestamp: 300L * freq + freq * 15 / 1000,
            incomingFrames: 480);
        Assert.Equal(0, silenceForJitter);

        // Stop arrives 2 seconds later while quiet -> trailing silence pads up to 302 s.
        var trailing = aligner.ComputeTrailingSilenceFrames(stopTimestamp: 302L * freq);
        Assert.Equal(302L * 48_000 - (300L * 48_000 + 480), trailing);
        Assert.Equal(302L * 48_000, aligner.FramesWritten);
    }

    [Fact]
    public void ConcatenateToWave_OutputsCompactPcm16AndHandlesMultiChannelSegments()
    {
        Directory.CreateDirectory(_root);
        var firstPath = Path.Combine(_root, "seg1.wav");
        var secondPath = Path.Combine(_root, "seg2-51.wav");
        var outputPath = Path.Combine(_root, "combined.wav");
        CreateToneWave(firstPath, amplitude: 0.4, seconds: 0.1);

        // Create a 6-channel (5.1) float WAV with energy on Center channel (index 2).
        var format51 = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 6);
        using (var writer = new WaveFileWriter(secondPath, format51))
        {
            var frameCount = 1600;
            var samples = new float[frameCount * 6];
            for (var frame = 0; frame < frameCount; frame++)
            {
                samples[frame * 6 + 2] = 0.6f * (float)Math.Sin(2 * Math.PI * 440 * frame / 16_000.0);
            }

            writer.WriteSamples(samples, 0, samples.Length);
        }

        WaveAudioTools.ConcatenateToWave([firstPath, secondPath], outputPath);

        using var reader = new WaveFileReader(outputPath);
        Assert.Equal(16, reader.WaveFormat.BitsPerSample);
        Assert.Equal(WaveFormatEncoding.Pcm, reader.WaveFormat.Encoding);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.19, 0.21);
    }

    private static void CreateToneWave(string path, double amplitude, double seconds)
    {
        var format = new WaveFormat(16_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var sampleCount = (int)(format.SampleRate * seconds);
        for (var sample = 0; sample < sampleCount; sample++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * sample / format.SampleRate) * short.MaxValue * amplitude);
            writer.WriteByte((byte)(value & 0xff));
            writer.WriteByte((byte)((value >> 8) & 0xff));
        }
    }

    private static int FindFourCc(byte[] bytes, string value)
    {
        var expected = Encoding.ASCII.GetBytes(value);
        for (var offset = 12; offset <= bytes.Length - expected.Length; offset++)
        {
            if (bytes.AsSpan(offset, expected.Length).SequenceEqual(expected))
            {
                return offset;
            }
        }

        return -1;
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
