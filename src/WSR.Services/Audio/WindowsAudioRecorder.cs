using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using WSR.Core.Models;

namespace WSR.Services.Audio;

public sealed class WindowsAudioRecorder : IAudioRecorder, IDisposable
{
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly List<CaptureSession> sessions = [];
    private readonly List<string> temporaryMixPaths = [];
    private string? outputPath;
    private bool mixAfterStop;
    private volatile bool isRecording;
    private int disposeRequested;
    private int faultStopScheduled;

    public bool IsRecording => isRecording;
    public event Action<float>? LevelUpdated;
    public event Action<AudioSignalChannel, float>? SourceLevelUpdated;
    public event Action<AudioCaptureFault>? CaptureFaulted;

    public async Task StartAsync(
        AudioSource source,
        string outputPath,
        AudioCaptureOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (isRecording || sessions.Count > 0)
            {
                throw new InvalidOperationException("A recording is already running.");
            }

            if (source is AudioSource.Microphone or AudioSource.MicAndSystem)
            {
                var readiness = WindowsAudioDeviceCatalog.GetMicrophoneReadinessCore(options?.MicrophoneDeviceId);
                if (!readiness.CanRecord)
                {
                    throw new InvalidOperationException(readiness.Message);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            DeleteIfExists(outputPath);
            this.outputPath = outputPath;
            mixAfterStop = false;
            temporaryMixPaths.Clear();
            Interlocked.Exchange(ref faultStopScheduled, 0);

            try
            {
                switch (source)
                {
                    case AudioSource.Microphone:
                        sessions.Add(StartMicrophone(outputPath, options));
                        break;
                    case AudioSource.System:
                        sessions.Add(StartSystemLoopback(outputPath, options));
                        break;
                    case AudioSource.MicAndSystem:
                        StartMicAndSystem(outputPath, options);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(source), source, null);
                }

                isRecording = true;
                var startupFault = sessions.Select(session => session.Fault).FirstOrDefault(fault => fault is not null);
                if (startupFault is not null)
                {
                    throw new InvalidOperationException("An audio device stopped while recording was starting.", startupFault);
                }
            }
            catch
            {
                CleanupFailedStart(outputPath);
                throw;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // Once capture has started, stopping and closing the WAV headers must not
        // be abandoned halfway through. The token remains on the public contract
        // for compatibility, but finalization is intentionally non-cancellable.
        _ = cancellationToken;
        await lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!isRecording && sessions.Count == 0)
            {
                return;
            }

            isRecording = false;
            var shouldMix = mixAfterStop;
            var finalOutputPath = outputPath;
            var mixPaths = temporaryMixPaths.ToList();
            var stopFailures = new List<(AudioSignalChannel Channel, Exception Error)>();
            foreach (var session in sessions)
            {
                try
                {
                    session.Stop();
                }
                catch (Exception ex)
                {
                    stopFailures.Add((session.Channel, ex));
                }
            }

            sessions.Clear();
            foreach (var failure in stopFailures)
            {
                PublishFault(new AudioCaptureFault(
                    AudioCaptureFaultKind.CaptureError,
                    failure.Channel,
                    $"{ChannelName(failure.Channel)} capture reported an error while stopping. The available audio was still finalized.",
                    failure.Error));
            }

            Exception? finalizationFailure = null;
            if (shouldMix && finalOutputPath is not null)
            {
                try
                {
                    foreach (var path in mixPaths.Where(File.Exists))
                    {
                        _ = WaveAudioTools.TryRepairWaveHeader(path);
                    }

                    await Task.Run(() => WaveAudioTools.MixToWave(mixPaths, finalOutputPath)).ConfigureAwait(false);
                    foreach (var path in mixPaths)
                    {
                        TryDeleteIfExists(path);
                    }
                }
                catch (Exception ex)
                {
                    // Keep the channel tracks on disk. They are the recovery
                    // source if mixing cannot be completed now.
                    finalizationFailure = ex;
                }
            }
            else if (finalOutputPath is not null && stopFailures.Count > 0 && File.Exists(finalOutputPath))
            {
                _ = WaveAudioTools.TryRepairWaveHeader(finalOutputPath);
            }

            if (finalizationFailure is not null)
            {
                var message = "The recording stopped, but its microphone/system tracks could not be combined. The source tracks were preserved for recovery.";
                PublishFault(new AudioCaptureFault(
                    AudioCaptureFaultKind.FinalizationError,
                    null,
                    message,
                    finalizationFailure));
                throw new InvalidOperationException(message, finalizationFailure);
            }
        }
        finally
        {
            isRecording = false;
            sessions.Clear();
            temporaryMixPaths.Clear();
            outputPath = null;
            mixAfterStop = false;
            Interlocked.Exchange(ref faultStopScheduled, 0);
            PublishZeroLevels();
            lifecycleGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeRequested, 1) != 0)
        {
            return;
        }

        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            PublishFault(new AudioCaptureFault(
                AudioCaptureFaultKind.FinalizationError,
                null,
                "Audio capture could not be fully finalized while the recorder was closing.",
                ex));
        }
    }

    private void StartMicAndSystem(string outputPath, AudioCaptureOptions? options)
    {
        var baseName = Path.GetFileNameWithoutExtension(outputPath);
        var folder = Path.GetDirectoryName(outputPath) ?? ".";
        var microphonePath = ResolveTrackPath(
            options?.MicrophoneTrackPath,
            folder,
            $".{baseName}-mic-{Guid.NewGuid():N}.wav");
        var systemPath = ResolveTrackPath(
            options?.SystemTrackPath,
            folder,
            $".{baseName}-system-{Guid.NewGuid():N}.wav");

        if (PathsEqual(microphonePath, systemPath) ||
            PathsEqual(microphonePath, outputPath) ||
            PathsEqual(systemPath, outputPath))
        {
            throw new InvalidOperationException("Microphone, system, and combined output paths must be different files.");
        }

        PrepareCapturePath(microphonePath);
        PrepareCapturePath(systemPath);
        CaptureSession? microphoneSession = null;
        CaptureSession? systemSession = null;
        try
        {
            try
            {
                microphoneSession = StartMicrophone(microphonePath, options);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Could not start microphone capture: {ex.Message}", ex);
            }

            try
            {
                systemSession = StartSystemLoopback(systemPath, options);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Could not start system-audio capture: {ex.Message}", ex);
            }

            // Mic + System is an explicit contract: both channels must start.
            // Never silently downgrade the requested source to one channel.
            sessions.Add(microphoneSession);
            sessions.Add(systemSession);
            temporaryMixPaths.Add(microphonePath);
            temporaryMixPaths.Add(systemPath);
            mixAfterStop = true;
        }
        catch (Exception ex)
        {
            StopSessionBestEffort(systemSession);
            StopSessionBestEffort(microphoneSession);
            TryDeleteIfExists(microphonePath);
            TryDeleteIfExists(systemPath);
            throw new InvalidOperationException(
                "Mic + System recording requires both audio sources. No recording was started because one source was unavailable. " + ex.Message,
                ex);
        }
    }

    private CaptureSession StartMicrophone(string path, AudioCaptureOptions? options)
    {
        IWaveIn capture;
        IDisposable? ownedDevice = null;
        if (int.TryParse(options?.MicrophoneDeviceId, out var legacyDeviceNumber))
        {
            capture = new WaveInEvent
            {
                DeviceNumber = legacyDeviceNumber,
                WaveFormat = new WaveFormat(48000, 16, 1)
            };
        }
        else if (!string.IsNullOrWhiteSpace(options?.MicrophoneDeviceId))
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(options.MicrophoneDeviceId);
            ownedDevice = device;
            capture = new WasapiCapture(device);
        }
        else
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            ownedDevice = device;
            capture = new WasapiCapture(device);
        }

        return StartCapture(path, capture, AudioSignalChannel.Microphone, ownedDevice);
    }

    private CaptureSession StartSystemLoopback(string path, AudioCaptureOptions? options)
    {
        WasapiLoopbackCapture capture;
        IDisposable? ownedDevice = null;
        if (!string.IsNullOrWhiteSpace(options?.SystemDeviceId))
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(options.SystemDeviceId);
            ownedDevice = device;
            capture = new WasapiLoopbackCapture(device);
        }
        else
        {
            capture = new WasapiLoopbackCapture();
        }

        return StartCapture(path, capture, AudioSignalChannel.System, ownedDevice);
    }

    private CaptureSession StartCapture(
        string path,
        IWaveIn capture,
        AudioSignalChannel channel,
        IDisposable? ownedDevice)
    {
        CaptureSession? session = null;
        try
        {
            session = new CaptureSession(path, capture, channel, ownedDevice);
            session.LevelUpdated += PublishLevel;
            session.Faulted += OnSessionFaulted;
            capture.StartRecording();
            return session;
        }
        catch (Exception startFailure)
        {
            Exception? cleanupFailure = null;
            if (session is not null)
            {
                try
                {
                    session.Dispose();
                }
                catch (Exception ex)
                {
                    cleanupFailure = ex;
                }
            }
            else
            {
                try
                {
                    capture.Dispose();
                    ownedDevice?.Dispose();
                }
                catch (Exception ex)
                {
                    cleanupFailure = ex;
                }
            }

            if (cleanupFailure is not null)
            {
                throw new AggregateException("Audio capture failed to start and its resources could not be completely released.", startFailure, cleanupFailure);
            }

            throw;
        }
    }

    private void OnSessionFaulted(CaptureSession session, AudioCaptureFaultKind kind, Exception exception)
    {
        var channelName = ChannelName(session.Channel);
        var message = kind == AudioCaptureFaultKind.DeviceStopped
            ? $"{channelName} capture stopped unexpectedly. Recording is being stopped so it is not silently saved with a missing channel."
            : $"{channelName} capture failed. Recording is being stopped so the available audio can be finalized.";
        PublishFault(new AudioCaptureFault(kind, session.Channel, message, exception));

        if (!isRecording || Interlocked.Exchange(ref faultStopScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(StopAfterFaultAsync);
    }

    private async Task StopAfterFaultAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // StopAsync already publishes a FinalizationError with the retained
            // recovery-track information. Observe the task without duplicating it.
        }
    }

    private void PublishLevel(AudioSignalChannel channel, float level)
    {
        InvokeSafely(LevelUpdated, level);
        var handlers = SourceLevelUpdated;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<AudioSignalChannel, float> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(channel, level);
            }
            catch
            {
                // A UI subscriber must not be able to terminate an audio callback.
            }
        }
    }

    private void PublishFault(AudioCaptureFault fault)
    {
        InvokeSafely(CaptureFaulted, fault);
    }

    private void PublishZeroLevels()
    {
        InvokeSafely(LevelUpdated, 0);
        PublishSourceLevelSafely(AudioSignalChannel.Microphone, 0);
        PublishSourceLevelSafely(AudioSignalChannel.System, 0);
    }

    private void PublishSourceLevelSafely(AudioSignalChannel channel, float level)
    {
        var handlers = SourceLevelUpdated;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<AudioSignalChannel, float> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(channel, level);
            }
            catch
            {
                // Best-effort notification during shutdown/fault handling.
            }
        }
    }

    private static void InvokeSafely<T>(Action<T>? handlers, T value)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (Action<T> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(value);
            }
            catch
            {
                // Event subscribers are isolated from capture and finalization.
            }
        }
    }

    private void CleanupFailedStart(string failedOutputPath)
    {
        foreach (var session in sessions)
        {
            StopSessionBestEffort(session);
        }

        sessions.Clear();
        foreach (var path in temporaryMixPaths)
        {
            TryDeleteIfExists(path);
        }

        temporaryMixPaths.Clear();
        TryDeleteIfExists(failedOutputPath);
        outputPath = null;
        mixAfterStop = false;
        isRecording = false;
        PublishZeroLevels();
    }

    private static void StopSessionBestEffort(CaptureSession? session)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            session.Stop();
        }
        catch
        {
            try
            {
                session.Dispose();
            }
            catch
            {
                // This path is already handling a failed start.
            }
        }
    }

    private static string ResolveTrackPath(string? requestedPath, string folder, string fallbackFileName)
    {
        return string.IsNullOrWhiteSpace(requestedPath)
            ? Path.Combine(folder, fallbackFileName)
            : Path.GetFullPath(requestedPath);
    }

    private static void PrepareCapturePath(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        DeleteIfExists(path);
    }

    private static bool PathsEqual(string first, string second)
    {
        return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
    }

    private static string ChannelName(AudioSignalChannel channel)
    {
        return channel == AudioSignalChannel.Microphone ? "Microphone" : "System audio";
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposeRequested) != 0)
        {
            throw new ObjectDisposedException(nameof(WindowsAudioRecorder));
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void TryDeleteIfExists(string path)
    {
        try
        {
            DeleteIfExists(path);
        }
        catch
        {
            // Cleanup must not hide a more useful capture/finalization result.
        }
    }

    private sealed class CaptureSession : IDisposable
    {
        private static readonly long FlushIntervalTicks = Stopwatch.Frequency * 2;
        private static readonly long LevelIntervalTicks = Stopwatch.Frequency * 75 / 1000;

        private readonly IWaveIn capture;
        private readonly WaveFileWriter writer;
        private readonly IDisposable? ownedDevice;
        private readonly object gate = new();
        private bool disposed;
        private bool expectedStop;
        private bool stopRequested;
        private bool captureStopped;
        private bool faultReported;
        private long lastFlushTimestamp = Stopwatch.GetTimestamp();
        private long lastLevelTimestamp;
        private Exception? fault;

        public CaptureSession(string path, IWaveIn capture, AudioSignalChannel channel, IDisposable? ownedDevice)
        {
            this.capture = capture;
            this.ownedDevice = ownedDevice;
            Channel = channel;
            writer = new WaveFileWriter(path, capture.WaveFormat);
            try
            {
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
            }
            catch
            {
                capture.DataAvailable -= OnDataAvailable;
                writer.Dispose();
                throw;
            }
        }

        public AudioSignalChannel Channel { get; }

        public Exception? Fault
        {
            get
            {
                lock (gate)
                {
                    return fault;
                }
            }
        }

        public event Action<AudioSignalChannel, float>? LevelUpdated;
        public event Action<CaptureSession, AudioCaptureFaultKind, Exception>? Faulted;

        public void Stop()
        {
            var shouldRequestStop = false;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                expectedStop = true;
                if (!captureStopped && !stopRequested)
                {
                    stopRequested = true;
                    shouldRequestStop = true;
                }
            }

            Exception? stopFailure = null;
            try
            {
                if (shouldRequestStop)
                {
                    capture.StopRecording();
                }
            }
            catch (Exception ex)
            {
                stopFailure = ex;
            }

            try
            {
                Dispose();
            }
            catch (Exception ex)
            {
                stopFailure = stopFailure is null ? ex : new AggregateException(stopFailure, ex);
            }

            if (stopFailure is not null)
            {
                throw new InvalidOperationException($"Could not completely stop {ChannelName(Channel).ToLowerInvariant()} capture.", stopFailure);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                capture.DataAvailable -= OnDataAvailable;
                capture.RecordingStopped -= OnRecordingStopped;
            }

            List<Exception>? failures = null;
            try
            {
                capture.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }

            try
            {
                writer.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }

            try
            {
                ownedDevice?.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }

            if (failures is not null)
            {
                throw new AggregateException(failures);
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs args)
        {
            var unexpected = false;
            lock (gate)
            {
                captureStopped = true;
                unexpected = !disposed && !expectedStop;
            }

            if (unexpected)
            {
                ReportFault(
                    AudioCaptureFaultKind.DeviceStopped,
                    args.Exception ?? new InvalidOperationException($"{ChannelName(Channel)} device stopped without a stop request."));
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs args)
        {
            Exception? writeFailure = null;
            float? level = null;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                try
                {
                    writer.Write(args.Buffer, 0, args.BytesRecorded);
                    var now = Stopwatch.GetTimestamp();
                    if (now - lastFlushTimestamp >= FlushIntervalTicks)
                    {
                        writer.Flush();
                        lastFlushTimestamp = now;
                    }

                    if (now - lastLevelTimestamp >= LevelIntervalTicks)
                    {
                        level = NormalizedLevel(args.Buffer, args.BytesRecorded, writer.WaveFormat);
                        lastLevelTimestamp = now;
                    }
                }
                catch (Exception ex)
                {
                    writeFailure = ex;
                }
            }

            if (writeFailure is not null)
            {
                ReportFault(AudioCaptureFaultKind.CaptureError, writeFailure);
            }
            else if (level is not null)
            {
                LevelUpdated?.Invoke(Channel, level.Value);
            }
        }

        private void ReportFault(AudioCaptureFaultKind kind, Exception exception)
        {
            lock (gate)
            {
                if (faultReported || disposed)
                {
                    return;
                }

                faultReported = true;
                fault = exception;
            }

            Faulted?.Invoke(this, kind, exception);
        }
    }

    private static float NormalizedLevel(byte[] buffer, int bytesRecorded, WaveFormat waveFormat)
    {
        if (bytesRecorded <= 0)
        {
            return 0;
        }

        var sampleFormat = waveFormat;
        if (waveFormat is WaveFormatExtensible extensible)
        {
            try
            {
                sampleFormat = extensible.ToStandardWaveFormat();
            }
            catch
            {
                // Fall back to the exposed bit depth for unusual drivers.
            }
        }

        if (sampleFormat.Encoding == WaveFormatEncoding.IeeeFloat && sampleFormat.BitsPerSample == 32)
        {
            var max = 0f;
            for (var index = 0; index + 3 < bytesRecorded; index += 4)
            {
                max = Math.Max(max, Math.Abs(BitConverter.ToSingle(buffer, index)));
            }

            return Math.Clamp(max, 0, 1);
        }

        if (sampleFormat.BitsPerSample == 8)
        {
            var max = 0f;
            for (var index = 0; index < bytesRecorded; index++)
            {
                max = Math.Max(max, Math.Abs((buffer[index] - 128) / 128f));
            }

            return Math.Clamp(max, 0, 1);
        }

        if (sampleFormat.BitsPerSample == 16)
        {
            var max = 0f;
            for (var index = 0; index + 1 < bytesRecorded; index += 2)
            {
                var sample = BitConverter.ToInt16(buffer, index) / 32768f;
                max = Math.Max(max, Math.Abs(sample));
            }

            return Math.Clamp(max, 0, 1);
        }

        if (sampleFormat.BitsPerSample == 24)
        {
            var max = 0f;
            for (var index = 0; index + 2 < bytesRecorded; index += 3)
            {
                var raw = buffer[index] | buffer[index + 1] << 8 | buffer[index + 2] << 16;
                if ((raw & 0x800000) != 0)
                {
                    raw |= unchecked((int)0xFF000000);
                }

                max = Math.Max(max, Math.Abs(raw / 8388608f));
            }

            return Math.Clamp(max, 0, 1);
        }

        if (sampleFormat.BitsPerSample == 32)
        {
            var max = 0f;
            for (var index = 0; index + 3 < bytesRecorded; index += 4)
            {
                max = Math.Max(max, Math.Abs(BitConverter.ToInt32(buffer, index) / 2147483648f));
            }

            return Math.Clamp(max, 0, 1);
        }

        return 0;
    }
}
