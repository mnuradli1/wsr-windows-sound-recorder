using System.Text;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WSR.Services.Audio;

public sealed class PreparedAudioUpload : IDisposable
{
    private int disposed;

    internal PreparedAudioUpload(
        string filePath,
        bool isTemporary,
        long originalLength,
        long uploadLength,
        int? encodedBitRate)
    {
        FilePath = filePath;
        IsTemporary = isTemporary;
        OriginalLength = originalLength;
        UploadLength = uploadLength;
        EncodedBitRate = encodedBitRate;
    }

    public string FilePath { get; }
    public bool IsTemporary { get; }
    public bool WasCompressed => IsTemporary;
    public long OriginalLength { get; }
    public long UploadLength { get; }
    public int? EncodedBitRate { get; }

    public void Dispose()
    {
        if (!IsTemporary || Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        AudioUploadCompressor.TryDelete(FilePath);
    }
}

public static class AudioUploadCompressor
{
    public const int DefaultSpeechBitRate = 96_000;

    public static async Task<PreparedAudioUpload> PrepareAsync(
        string inputPath,
        string? temporaryDirectory = null,
        int desiredBitRate = DefaultSpeechBitRate,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Media Foundation's synchronous encoder cannot be interrupted safely.
        // Run it off the UI thread, then honor cancellation and remove the result.
        var prepared = await Task.Run(
                () => Prepare(inputPath, temporaryDirectory, desiredBitRate),
                CancellationToken.None)
            .ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested)
        {
            return prepared;
        }

        prepared.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        return prepared;
    }

    public static PreparedAudioUpload Prepare(
        string inputPath,
        string? temporaryDirectory = null,
        int desiredBitRate = DefaultSpeechBitRate)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException("An audio input path is required.", nameof(inputPath));
        }

        if (desiredBitRate is < 16_000 or > 320_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(desiredBitRate),
                "AAC bitrate must be between 16 and 320 kbps.");
        }

        var fullInputPath = Path.GetFullPath(inputPath);
        var inputFile = new FileInfo(fullInputPath);
        if (!inputFile.Exists || inputFile.Length == 0)
        {
            throw new FileNotFoundException("The audio file does not exist or is empty.", fullInputPath);
        }

        var extension = Path.GetExtension(fullInputPath).ToLowerInvariant();
        if (extension is ".m4a" or ".mp3")
        {
            return new PreparedAudioUpload(
                fullInputPath,
                isTemporary: false,
                inputFile.Length,
                inputFile.Length,
                encodedBitRate: null);
        }

        if (extension != ".wav")
        {
            throw new NotSupportedException(
                $"Upload compression supports WAV input and passes existing M4A/MP3 files through unchanged; '{extension}' is not supported.");
        }

        var outputDirectory = string.IsNullOrWhiteSpace(temporaryDirectory)
            ? Path.GetTempPath()
            : Path.GetFullPath(temporaryDirectory);
        Directory.CreateDirectory(outputDirectory);
        var stem = $"wsr-upload-{Guid.NewGuid():N}";
        var encodingPath = Path.Combine(outputDirectory, $"{stem}.encoding.mp4");
        var outputPath = Path.Combine(outputDirectory, $"{stem}.m4a");
        var completed = false;
        try
        {
            var selectedBitRate = EncodeWaveToAac(fullInputPath, encodingPath, desiredBitRate);
            ValidateMpeg4Audio(encodingPath);
            File.Move(encodingPath, outputPath);
            ValidateMpeg4Audio(outputPath);

            var outputLength = new FileInfo(outputPath).Length;
            completed = true;
            return new PreparedAudioUpload(
                outputPath,
                isTemporary: true,
                inputFile.Length,
                outputLength,
                selectedBitRate);
        }
        catch (Exception ex) when (ex is not ArgumentException and not NotSupportedException)
        {
            throw new InvalidOperationException(
                "Windows Media Foundation could not compress this WAV file to AAC/M4A. Ensure the Windows Media Foundation AAC encoder is installed and the input WAV is readable.",
                ex);
        }
        finally
        {
            TryDelete(encodingPath);
            if (!completed)
            {
                TryDelete(outputPath);
            }
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Upload temp cleanup is best-effort and must never mask the result.
        }
    }

    private static int EncodeWaveToAac(string inputPath, string outputPath, int desiredBitRate)
    {
        using var reader = new AudioFileReader(inputPath);
        if (reader.TotalTime <= TimeSpan.Zero)
        {
            throw new InvalidDataException("The input WAV does not contain audio samples.");
        }

        const int targetSampleRate = 48_000;
        ISampleProvider samples = reader;
        if (samples.WaveFormat.Channels != 1)
        {
            samples = new AverageToMonoSampleProvider(samples);
        }

        if (samples.WaveFormat.SampleRate != targetSampleRate)
        {
            samples = new WdlResamplingSampleProvider(samples, targetSampleRate);
        }

        var availableBitRates = MediaFoundationEncoder.GetEncodeBitrates(
            AudioSubtypes.MFAudioFormat_AAC,
            targetSampleRate,
            channels: 1);
        if (availableBitRates.Length == 0)
        {
            throw new PlatformNotSupportedException(
                "Windows Media Foundation does not expose a 48 kHz mono AAC encoder on this system.");
        }

        var selectedBitRate = availableBitRates
            .OrderBy(bitRate => Math.Abs((long)bitRate - desiredBitRate))
            .First();
        var pcm16 = samples.ToWaveProvider16();
        MediaFoundationEncoder.EncodeToAac(pcm16, outputPath, selectedBitRate);
        return selectedBitRate;
    }

    private static void ValidateMpeg4Audio(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 32)
        {
            throw new InvalidDataException("The AAC encoder produced an empty or incomplete output file.");
        }

        Span<byte> header = stackalloc byte[12];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            stream.ReadExactly(header);
        }

        if (!header[4..8].SequenceEqual(Encoding.ASCII.GetBytes("ftyp")))
        {
            throw new InvalidDataException("The AAC encoder did not produce an MPEG-4 audio container.");
        }

        using var reader = new MediaFoundationReader(path);
        if (reader.TotalTime <= TimeSpan.Zero || reader.WaveFormat.SampleRate <= 0 || reader.WaveFormat.Channels <= 0)
        {
            throw new InvalidDataException("The encoded M4A file could not be decoded for validation.");
        }
    }

    private sealed class AverageToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly int sourceChannels;
        private float[] sourceBuffer = [];

        public AverageToMonoSampleProvider(ISampleProvider source)
        {
            this.source = source;
            sourceChannels = source.WaveFormat.Channels;
            if (sourceChannels < 2)
            {
                throw new ArgumentException("The source must contain at least two channels.", nameof(source));
            }

            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var requiredSourceSamples = checked(count * sourceChannels);
            if (sourceBuffer.Length < requiredSourceSamples)
            {
                sourceBuffer = new float[requiredSourceSamples];
            }

            var sourceSamplesRead = source.Read(sourceBuffer, 0, requiredSourceSamples);
            var framesRead = sourceSamplesRead / sourceChannels;
            for (var frame = 0; frame < framesRead; frame++)
            {
                var sum = 0f;
                var sourceOffset = frame * sourceChannels;
                for (var channel = 0; channel < sourceChannels; channel++)
                {
                    sum += sourceBuffer[sourceOffset + channel];
                }

                buffer[offset + frame] = Math.Clamp(sum / sourceChannels, -1f, 1f);
            }

            return framesRead;
        }
    }
}
