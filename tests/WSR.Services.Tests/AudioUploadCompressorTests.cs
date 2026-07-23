using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;

namespace WSR.Services.Tests;

public sealed class AudioUploadCompressorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-compression-tests-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(".m4a")]
    [InlineData(".mp3")]
    public void Prepare_PassesExistingCompressedAudioThroughWithoutOwningIt(string extension)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"existing{extension}");
        File.WriteAllBytes(path, [1, 2, 3, 4]);

        using (var prepared = AudioUploadCompressor.Prepare(path, _root))
        {
            Assert.Equal(Path.GetFullPath(path), prepared.FilePath);
            Assert.False(prepared.IsTemporary);
            Assert.False(prepared.WasCompressed);
            Assert.Equal(4, prepared.OriginalLength);
            Assert.Equal(4, prepared.UploadLength);
            Assert.Null(prepared.EncodedBitRate);
        }

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Prepare_CompressesWaveToTemporaryM4aAndDisposeRemovesIt()
    {
        Directory.CreateDirectory(_root);
        var inputPath = Path.Combine(_root, "meeting.wav");
        CreateToneWave(inputPath, seconds: 2);

        var prepared = AudioUploadCompressor.Prepare(inputPath, _root);
        var outputPath = prepared.FilePath;
        try
        {
            Assert.True(prepared.IsTemporary);
            Assert.True(prepared.WasCompressed);
            Assert.Equal(".m4a", Path.GetExtension(outputPath), ignoreCase: true);
            Assert.True(File.Exists(outputPath));
            Assert.True(File.Exists(inputPath));
            Assert.Equal(new FileInfo(inputPath).Length, prepared.OriginalLength);
            Assert.Equal(new FileInfo(outputPath).Length, prepared.UploadLength);
            Assert.True(prepared.UploadLength < prepared.OriginalLength);
            Assert.InRange(prepared.EncodedBitRate ?? 0, 16_000, 320_000);

            var header = File.ReadAllBytes(outputPath).AsSpan(0, 8);
            Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(header[4..8]));
        }
        finally
        {
            prepared.Dispose();
            prepared.Dispose();
        }

        Assert.False(File.Exists(outputPath));
        Assert.True(File.Exists(inputPath));
    }

    [Fact]
    public async Task PrepareAsync_HonorsAlreadyCancelledTokenBeforeEncoding()
    {
        Directory.CreateDirectory(_root);
        var inputPath = Path.Combine(_root, "cancelled.wav");
        CreateToneWave(inputPath, seconds: 0.1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AudioUploadCompressor.PrepareAsync(inputPath, _root, cancellationToken: cancellation.Token));

        Assert.Empty(Directory.EnumerateFiles(_root, "*.m4a"));
    }

    [Fact]
    public void Prepare_RejectsUnsupportedInputAndUnsafeBitRate()
    {
        Directory.CreateDirectory(_root);
        var unsupportedPath = Path.Combine(_root, "meeting.flac");
        File.WriteAllBytes(unsupportedPath, [1, 2, 3, 4]);

        Assert.Throws<NotSupportedException>(() => AudioUploadCompressor.Prepare(unsupportedPath, _root));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AudioUploadCompressor.Prepare(unsupportedPath, _root, desiredBitRate: 8_000));
    }

    [Fact]
    public async Task TranscriptionPreparer_CompressionSettingCanPassWaveThrough()
    {
        Directory.CreateDirectory(_root);
        var sourcePath = Path.Combine(_root, "source.wav");
        CreateToneWave(sourcePath, seconds: 0.2);
        var library = new RecordingLibrary(Path.Combine(_root, "library"));
        var recording = library.ImportAudio(sourcePath, "Uncompressed upload", 0.2);
        var job = TranscriptionJob.Queue(recording, AIProvider.OpenAI, false);
        var preparer = new TranscriptionAudioPreparer(
            Path.Combine(_root, "temporary"),
            shouldCompress: () => false);

        using var prepared = await preparer.PrepareAsync(recording, job);

        Assert.Equal(recording.AudioPath, prepared.FilePath);
        Assert.False(prepared.WasCompressed);
        Assert.Null(prepared.CompressionWarning);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.m4a", SearchOption.AllDirectories));
    }

    private static void CreateToneWave(string path, double seconds)
    {
        var format = new WaveFormat(16_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var sampleCount = (int)(format.SampleRate * seconds);
        for (var sample = 0; sample < sampleCount; sample++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * sample / format.SampleRate) * short.MaxValue * 0.25);
            writer.WriteByte((byte)(value & 0xff));
            writer.WriteByte((byte)((value >> 8) & 0xff));
        }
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
