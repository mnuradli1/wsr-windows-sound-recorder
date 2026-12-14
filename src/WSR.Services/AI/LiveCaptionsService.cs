using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WSR.Services.AI;

/// <summary>
/// Optional real-time captioner that periodically snapshots the latest ~6 seconds
/// of the active recording WAV segment (opened with FileShare.ReadWrite so live
/// capture is never interrupted) and runs the isolated WSR.Worker.exe process
/// with a fast local Whisper model (tiny/base).
/// </summary>
public sealed class LiveCaptionsService : IDisposable
{
    private readonly LocalWhisperWorkerClient workerClient;
    private readonly WhisperModelManager modelManager;
    private readonly Func<string?> activeAudioPathProvider;
    private readonly Func<string> modelIdProvider;
    private readonly TimeSpan windowDuration;
    private readonly TimeSpan interval;
    private readonly SemaphoreSlim runGate = new(1, 1);
    private CancellationTokenSource? cts;
    private Task? loopTask;
    private long lastProcessedLength;
    private bool disposed;

    public LiveCaptionsService(
        Func<string?> activeAudioPathProvider,
        Func<string> modelIdProvider,
        LocalWhisperWorkerClient? workerClient = null,
        WhisperModelManager? modelManager = null,
        TimeSpan? windowDuration = null,
        TimeSpan? interval = null)
    {
        this.activeAudioPathProvider = activeAudioPathProvider ?? throw new ArgumentNullException(nameof(activeAudioPathProvider));
        this.modelIdProvider = modelIdProvider ?? throw new ArgumentNullException(nameof(modelIdProvider));
        this.workerClient = workerClient ?? new LocalWhisperWorkerClient();
        this.modelManager = modelManager ?? new WhisperModelManager();
        this.windowDuration = windowDuration ?? TimeSpan.FromSeconds(6);
        this.interval = interval ?? TimeSpan.FromSeconds(6);
    }

    public event Action<string>? CaptionUpdated;

    public void Start()
    {
        Stop();
        lastProcessedLength = 0;
        cts = new CancellationTokenSource();
        var token = cts.Token;
        loopTask = Task.Run(() => RunLoopAsync(token), token);
    }

    public void Stop()
    {
        var current = Interlocked.Exchange(ref cts, null);
        if (current is not null)
        {
            try { current.Cancel(); } catch { }
            current.Dispose();
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                await CaptureAndTranscribeTailAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Live captions are best-effort; never interrupt active recording.
            }
        }
    }

    public async Task<string?> CaptureAndTranscribeTailAsync(CancellationToken cancellationToken = default)
    {
        if (!await runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string? chunkPath = null;
        try
        {
            var audioPath = activeAudioPathProvider();
            if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            {
                return null;
            }

            var modelId = ResolveFastCaptionModelId(modelIdProvider());
            if (modelId is null)
            {
                return null;
            }

            var modelPath = modelManager.GetModelPath(modelId);
            chunkPath = ExtractTailWavChunk(audioPath, windowDuration, ref lastProcessedLength);
            if (chunkPath is null)
            {
                return null;
            }

            var response = await workerClient.TranscribeAsync(
                chunkPath,
                modelPath,
                dualChannel: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var text = response.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                CaptionUpdated?.Invoke(text);
                return text;
            }

            return null;
        }
        finally
        {
            if (chunkPath is not null && File.Exists(chunkPath))
            {
                try { File.Delete(chunkPath); } catch { }
            }

            runGate.Release();
        }
    }

    private string? ResolveFastCaptionModelId(string preferred)
    {
        if (modelManager.IsModelInstalled("tiny"))
        {
            return "tiny";
        }

        if (modelManager.IsModelInstalled("base"))
        {
            return "base";
        }

        if (!string.IsNullOrWhiteSpace(preferred) && modelManager.IsModelInstalled(preferred))
        {
            return preferred;
        }

        return null;
    }

    private static string? ExtractTailWavChunk(string wavPath, TimeSpan window, ref long lastLength)
    {
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < 4096 || fs.Length <= lastLength + 16000)
        {
            return null;
        }

        lastLength = fs.Length;
        using var reader = new WaveFileReader(fs);
        var format = reader.WaveFormat;
        var bytesPerSecond = Math.Max(1, format.AverageBytesPerSecond);
        var windowBytes = (long)(bytesPerSecond * window.TotalSeconds);
        var blockAlign = Math.Max(1, format.BlockAlign);
        var startByte = Math.Max(0, reader.Length - windowBytes);
        startByte -= startByte % blockAlign;
        reader.Position = startByte;

        var tempDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WSR",
            "Temp");
        Directory.CreateDirectory(tempDir);
        var outputPath = Path.Combine(tempDir, $"live-caption-{Guid.NewGuid():N}.wav");

        ISampleProvider sampleProvider = reader.ToSampleProvider();
        if (sampleProvider.WaveFormat.Channels > 1)
        {
            sampleProvider = new StereoToMonoSampleProvider(sampleProvider);
        }

        if (sampleProvider.WaveFormat.SampleRate != 16_000)
        {
            sampleProvider = new WdlResamplingSampleProvider(sampleProvider, 16_000);
        }

        WaveFileWriter.CreateWaveFile16(outputPath, sampleProvider);
        return outputPath;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Stop();
        runGate.Dispose();
    }
}
