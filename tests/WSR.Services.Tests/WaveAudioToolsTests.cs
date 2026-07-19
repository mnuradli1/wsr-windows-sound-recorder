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
