using System.Text;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.Audio;

public enum ArchivalStatus
{
    Archived,
    AlreadyCompressed,
    SkippedUnsupported
}

public sealed record ArchivalResult(
    ArchivalStatus Status,
    RecordingItem Recording,
    long OriginalBytes,
    long ArchivedBytes,
    string? Note = null);

/// <summary>
/// Post-stop atomic M4A (AAC-LC) archival service. Converts finished WAV
/// recordings to 96 kbps mono (single-source) or >=128 kbps discrete stereo
/// (DualMeRemote, preserving L/R isolation), verifies container readability,
/// commits metadata atomically, and only then removes the source WAV.
/// </summary>
public sealed class PostStopArchivalService
{
    public const int SingleSourceBitRate = 96_000;
    public const int DualChannelStereoBitRate = 128_000;

    public async Task<ArchivalResult> ArchiveRecordingAsync(
        RecordingLibrary library,
        RecordingItem recording,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(recording);
        cancellationToken.ThrowIfCancellationRequested();

        var sourcePath = recording.AudioPath;
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Recording audio file not found for archival.", sourcePath);
        }

        var originalLength = new FileInfo(sourcePath).Length;
        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (extension is ".m4a" or ".mp3")
        {
            return new ArchivalResult(ArchivalStatus.AlreadyCompressed, recording, originalLength, originalLength);
        }

        if (extension != ".wav")
        {
            return new ArchivalResult(ArchivalStatus.SkippedUnsupported, recording, originalLength, originalLength, "Only WAV recordings are archived to M4A.");
        }

        var targetChannels = recording.Metadata.ChannelLayout == RecordingChannelLayout.DualMeRemote ? 2 : 1;
        var desiredBitRate = targetChannels == 2 ? DualChannelStereoBitRate : SingleSourceBitRate;
        var m4aFileName = $"{recording.StorageKey}.m4a";
        var destinationPath = Path.Combine(recording.FolderPath, m4aFileName);
        var encodingTempPath = Path.Combine(recording.FolderPath, $".{recording.StorageKey}.{Guid.NewGuid():N}.encoding.mp4");

        try
        {
            await Task.Run(
                () => EncodeAndValidate(sourcePath, encodingTempPath, targetChannels, desiredBitRate),
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(encodingTempPath, destinationPath, overwrite: true);
            ValidateM4a(destinationPath);

            var archivedLength = new FileInfo(destinationPath).Length;
            recording.Metadata.AudioFileName = m4aFileName;
            recording.Metadata.UpdatedAt = DateTimeOffset.UtcNow;

            // Atomically persist updated metadata pointing to .m4a before deleting .wav.
            var metadataJson = System.Text.Json.JsonSerializer.Serialize(recording.Metadata, JsonDefaults.Options);
            var tempMeta = $"{recording.MetadataPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempMeta, metadataJson, new UTF8Encoding(false));
            File.Move(tempMeta, recording.MetadataPath, overwrite: true);

            try
            {
                if (!string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase) && File.Exists(sourcePath))
                {
                    File.Delete(sourcePath);
                }
            }
            catch
            {
                // Original WAV cleanup is best-effort; metadata already points to verified M4A.
            }

            var updatedItem = new RecordingItem(recording.Metadata, recording.FolderPath);
            return new ArchivalResult(ArchivalStatus.Archived, updatedItem, originalLength, archivedLength);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
        {
            TryDelete(encodingTempPath);
            return new ArchivalResult(ArchivalStatus.SkippedUnsupported, recording, originalLength, originalLength, ex.Message);
        }
        finally
        {
            TryDelete(encodingTempPath);
        }
    }

    private static void EncodeAndValidate(string inputWav, string outputMp4, int targetChannels, int desiredBitRate)
    {
        const int targetSampleRate = 48_000;
        using var reader = new AudioFileReader(inputWav);
        if (reader.TotalTime <= TimeSpan.Zero)
        {
            throw new InvalidDataException("WAV contains no audio frames.");
        }

        ISampleProvider samples = reader;
        if (targetChannels == 1 && samples.WaveFormat.Channels > 1)
        {
            samples = new StereoToMonoSampleProvider(samples.WaveFormat.Channels == 2
                ? samples
                : new MultiplexingSampleProvider([samples], 2));
        }
        else if (targetChannels == 2 && samples.WaveFormat.Channels == 1)
        {
            samples = new MonoToStereoSampleProvider(samples);
        }

        if (samples.WaveFormat.SampleRate != targetSampleRate)
        {
            samples = new WdlResamplingSampleProvider(samples, targetSampleRate);
        }

        var available = MediaFoundationEncoder.GetEncodeBitrates(
            AudioSubtypes.MFAudioFormat_AAC,
            targetSampleRate,
            targetChannels);
        if (available.Length == 0)
        {
            throw new PlatformNotSupportedException($"Windows Media Foundation does not expose a {targetChannels}-channel AAC encoder.");
        }

        var chosen = available
            .OrderBy(br => Math.Abs((long)br - desiredBitRate))
            .First();
        if (targetChannels == 2)
        {
            // Keep >= 128 kbps for DualMeRemote to prevent aggressive joint-stereo L/R crosstalk.
            var highBitrates = available.Where(br => br >= desiredBitRate).OrderBy(br => br).ToArray();
            if (highBitrates.Length > 0)
            {
                chosen = highBitrates[0];
            }
        }

        MediaFoundationEncoder.EncodeToAac(samples.ToWaveProvider16(), outputMp4, chosen);
        ValidateM4a(outputMp4);
    }

    private static void ValidateM4a(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 32)
        {
            throw new InvalidDataException("Encoded M4A file is empty or truncated.");
        }

        Span<byte> header = stackalloc byte[12];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.ReadExactly(header);
        }

        if (!header[4..8].SequenceEqual("ftyp"u8))
        {
            throw new InvalidDataException("Encoded file is missing MPEG-4 ftyp container header.");
        }

        using var verifyReader = new MediaFoundationReader(path);
        if (verifyReader.TotalTime <= TimeSpan.Zero)
        {
            throw new InvalidDataException("Encoded M4A could not be decoded for verification.");
        }
    }

    private static void TryDelete(string path)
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
        }
    }
}
