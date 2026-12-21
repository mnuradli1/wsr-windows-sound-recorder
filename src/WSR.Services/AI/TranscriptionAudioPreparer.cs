using WSR.Core.Models;
using WSR.Services.Audio;

namespace WSR.Services.AI;

/// <summary>
/// A per-job audio artifact. Disposing it removes every temporary trim and
/// compressed upload file created while preparing the job.
/// </summary>
public interface IPreparedTranscriptionAudio : IDisposable
{
    string FilePath { get; }
    bool WasTrimmed { get; }
    bool WasCompressed { get; }
    string? CompressionWarning { get; }
}

public interface ITranscriptionAudioPreparer
{
    Task<IPreparedTranscriptionAudio> PrepareAsync(
        RecordingItem recording,
        TranscriptionJob job,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies a job's trim range and, when possible, creates a compact AAC/M4A
/// upload. Missing Media Foundation support is treated as a compression warning
/// rather than a failed transcription; the WAV is still usable by providers.
/// </summary>
public sealed class TranscriptionAudioPreparer : ITranscriptionAudioPreparer
{
    private readonly string temporaryDirectory;
    private readonly Func<bool> shouldCompress;
    private readonly Func<bool> shouldApplyVoiceClarity;

    public TranscriptionAudioPreparer(
        string? temporaryDirectory = null,
        Func<bool>? shouldCompress = null,
        Func<bool>? shouldApplyVoiceClarity = null)
    {
        this.temporaryDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(temporaryDirectory)
                ? DefaultTemporaryDirectory()
                : temporaryDirectory);
        this.shouldCompress = shouldCompress ?? (() => true);
        this.shouldApplyVoiceClarity = shouldApplyVoiceClarity ?? (() => false);
    }

    public static string DefaultTemporaryDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "WSR")
            : Path.Combine(localAppData, "WSR", "Temp");
    }

    public async Task<IPreparedTranscriptionAudio> PrepareAsync(
        RecordingItem recording,
        TranscriptionJob job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(temporaryDirectory);
        string? trimPath = null;
        string? clarityPath = null;
        PreparedAudioUpload? upload = null;
        try
        {
            var inputPath = recording.AudioPath;
            var trimStart = Math.Clamp(job.TrimStartSeconds ?? 0, 0, recording.DurationSeconds);
            var trimEnd = Math.Clamp(
                job.TrimEndSeconds ?? recording.DurationSeconds,
                trimStart,
                recording.DurationSeconds);
            var requiresTrim = trimStart > 0 || trimEnd < recording.DurationSeconds - 0.1;
            if (requiresTrim)
            {
                trimPath = Path.Combine(
                    temporaryDirectory,
                    $"wsr-trim-{recording.Id:N}-{job.Id:N}.wav");
                var pathToTrim = trimPath;
                await Task.Run(
                        () => WaveAudioTools.TrimToWave(inputPath, pathToTrim, trimStart, trimEnd),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                inputPath = trimPath;
            }

            if (ShouldApplyVoiceClarity())
            {
                clarityPath = Path.Combine(
                    temporaryDirectory,
                    $"wsr-clarity-{recording.Id:N}-{job.Id:N}.wav");
                var claritySource = inputPath;
                var clarityTarget = clarityPath;
                await Task.Run(
                        () => WaveAudioTools.ApplyVoiceClarityToWave(claritySource, clarityTarget),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                inputPath = clarityPath;
            }

            string? compressionWarning = null;
            if (ShouldCompress())
            {
                try
                {
                    upload = await AudioUploadCompressor.PrepareAsync(
                            inputPath,
                            temporaryDirectory,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or
                    NotSupportedException or
                    PlatformNotSupportedException)
                {
                    // Compression is an optimization. WAV upload remains a valid,
                    // lossless fallback on Windows editions without the AAC codec.
                    compressionWarning = exception.Message;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedTranscriptionAudio(
                upload?.FilePath ?? inputPath,
                trimPath,
                clarityPath,
                upload,
                requiresTrim,
                compressionWarning);
        }
        catch
        {
            upload?.Dispose();
            TryDelete(clarityPath);
            TryDelete(trimPath);
            throw;
        }
    }

    private bool ShouldApplyVoiceClarity()
    {
        try
        {
            return shouldApplyVoiceClarity();
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldCompress()
    {
        try
        {
            return shouldCompress();
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class PreparedTranscriptionAudio(
        string filePath,
        string? trimPath,
        string? clarityPath,
        PreparedAudioUpload? upload,
        bool wasTrimmed,
        string? compressionWarning) : IPreparedTranscriptionAudio
    {
        private int disposed;

        public string FilePath { get; } = filePath;
        public bool WasTrimmed { get; } = wasTrimmed;
        public bool WasCompressed => upload?.WasCompressed == true;
        public string? CompressionWarning { get; } = compressionWarning;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            upload?.Dispose();
            TryDelete(clarityPath);
            TryDelete(trimPath);
        }
    }
}
