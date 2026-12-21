using System.Diagnostics;
using System.Threading.Channels;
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
    private bool preserveDualChannelAfterStop;
    private volatile bool isRecording;
    private int disposeRequested;
    private int segmentLimitNotified;

    public bool IsRecording => isRecording;
    public event Action<float>? LevelUpdated;
    public event Action<AudioSignalChannel, float>? SourceLevelUpdated;
    public event Action<AudioCaptureFault>? CaptureFaulted;
    public event Action? SegmentLimitReached;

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
            preserveDualChannelAfterStop = options?.PreserveDualChannel == true;
            temporaryMixPaths.Clear();
            Interlocked.Exchange(ref segmentLimitNotified, 0);

            var maxSegmentBytes = ResolveMaxSegmentBytes(options?.MaxSegmentBytes);
            var startTimestamp = Stopwatch.GetTimestamp();

            try
            {
                switch (source)
                {
                    case AudioSource.Microphone:
                        sessions.Add(StartMicrophone(outputPath, options, startTimestamp, maxSegmentBytes));
                        break;
                    case AudioSource.System:
                        sessions.Add(StartSystemLoopback(outputPath, options, startTimestamp, maxSegmentBytes));
                        break;
                    case AudioSource.MicAndSystem:
                        StartMicAndSystem(outputPath, options, startTimestamp, maxSegmentBytes);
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
            var shouldPreserveDualChannel = preserveDualChannelAfterStop;
            var finalOutputPath = outputPath;
            var mixPaths = temporaryMixPaths.ToList();
            var stopTimestamp = Stopwatch.GetTimestamp();
            var stopFailures = new List<(AudioSignalChannel Channel, Exception Error)>();
            foreach (var session in sessions)
            {
                try
                {
                    await session.StopAsync(stopTimestamp).ConfigureAwait(false);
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

                    await Task.Run(() =>
                    {
                        if (shouldPreserveDualChannel && mixPaths.Count == 2)
                        {
                            WaveAudioTools.CombineDualChannelToWave(mixPaths[0], mixPaths[1], finalOutputPath);
                        }
                        else
                        {
                            WaveAudioTools.MixToWave(mixPaths, finalOutputPath);
                        }
                    }).ConfigureAwait(false);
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
            Interlocked.Exchange(ref segmentLimitNotified, 0);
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

        if (!isRecording && sessions.Count == 0)
        {
            lifecycleGate.Dispose();
            return;
        }

        try
        {
            Task.Run(() => StopAsync(CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            PublishFault(new AudioCaptureFault(
                AudioCaptureFaultKind.FinalizationError,
                null,
                "Audio capture could not be fully finalized while the recorder was closing.",
                ex));
        }
        finally
        {
            lifecycleGate.Dispose();
        }
    }

    private void StartMicAndSystem(
        string outputPath,
        AudioCaptureOptions? options,
        long startTimestamp,
        long maxSegmentBytes)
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
                microphoneSession = StartMicrophone(microphonePath, options, startTimestamp, maxSegmentBytes);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Could not start microphone capture: {ex.Message}", ex);
            }

            try
            {
                systemSession = StartSystemLoopback(systemPath, options, startTimestamp, maxSegmentBytes);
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

    private CaptureSession StartMicrophone(
        string path,
        AudioCaptureOptions? options,
        long startTimestamp,
        long maxSegmentBytes)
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

        return StartCapture(
            path,
            capture,
            AudioSignalChannel.Microphone,
            ownedDevice,
            startTimestamp,
            alignSilenceToClock: false,
            maxSegmentBytes);
    }

    private CaptureSession StartSystemLoopback(
        string path,
        AudioCaptureOptions? options,
        long startTimestamp,
        long maxSegmentBytes)
    {
        IWaveIn? capture = null;
        IDisposable? ownedDevice = null;

        var targetPid = options?.TargetProcessId;
        if ((!targetPid.HasValue || targetPid.Value <= 0) && !string.IsNullOrWhiteSpace(options?.TargetProcessName))
        {
            targetPid = AudioAppProcessCatalog.ResolveProcessId(options.TargetProcessName);
        }

        if (targetPid is int resolvedPid && resolvedPid > 0 && ProcessLoopbackWaveIn.IsSupportedOnCurrentOs())
        {
            try
            {
                capture = new ProcessLoopbackWaveIn(resolvedPid);
            }
            catch
            {
                capture = null;
            }
        }

        if (capture is null)
        {
            if (!string.IsNullOrWhiteSpace(options?.SystemDeviceId))
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(options.SystemDeviceId);
                ownedDevice = device;
                capture = new WasapiLoopbackCapture(device);
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                ownedDevice = device;
                capture = new WasapiLoopbackCapture(device);
            }
        }

        return StartCapture(
            path,
            capture,
            AudioSignalChannel.System,
            ownedDevice,
            startTimestamp,
            alignSilenceToClock: true,
            maxSegmentBytes);
    }

    private CaptureSession StartCapture(
        string path,
        IWaveIn capture,
        AudioSignalChannel channel,
        IDisposable? ownedDevice,
        long startTimestamp,
        bool alignSilenceToClock,
        long maxSegmentBytes)
    {
        CaptureSession? session = null;
        try
        {
            session = new CaptureSession(
                path,
                capture,
                channel,
                ownedDevice,
                startTimestamp,
                alignSilenceToClock,
                maxSegmentBytes);
            session.LevelUpdated += PublishLevel;
            session.Faulted += OnSessionFaulted;
            session.SegmentLimitReached += OnSessionSegmentLimitReached;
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
        // Do NOT stop autonomously behind RecordingSessionCoordinator's back.
        // Publish the fault so the coordinator owns segment sealing, recovery
        // preservation, and UI state transitions atomically without racing.
        var channelName = ChannelName(session.Channel);
        var message = kind == AudioCaptureFaultKind.DeviceStopped
            ? $"{channelName} capture stopped unexpectedly. Recording is being stopped so it is not silently saved with a missing channel."
            : $"{channelName} capture failed. Recording is being stopped so the available audio can be finalized.";
        PublishFault(new AudioCaptureFault(kind, session.Channel, message, exception));
    }

    private void OnSessionSegmentLimitReached()
    {
        if (!isRecording || Interlocked.Exchange(ref segmentLimitNotified, 1) != 0)
        {
            return;
        }

        var handlers = SegmentLimitReached;
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch
            {
                // Keep writer thread isolated from subscriber errors.
            }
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
            session.StopAsync(Stopwatch.GetTimestamp()).GetAwaiter().GetResult();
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

    private static long ResolveMaxSegmentBytes(long? requested)
    {
        // Always stay well below int.MaxValue (~2.14 GB) so NAudio's WaveFileWriter
        // can never throw "WAV file too large" even while draining buffered packets.
        const long hardUpperBound = 1_800_000_000L;
        if (requested is null or <= 0)
        {
            return AudioCaptureOptions.DefaultMaxSegmentBytes;
        }

        return Math.Min(requested.Value, hardUpperBound);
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

    private readonly record struct AudioWriteItem(byte[]? Pcm16Bytes, long SilencePrefixFrames);

    private sealed class CaptureSession : IDisposable
    {
        private static readonly long FlushIntervalTicks = Stopwatch.Frequency * 2;
        private static readonly long LevelIntervalTicks = Stopwatch.Frequency * 75 / 1000;
        private const int SilenceWriteChunkBytes = 65_536;
        private const int MaxBufferedPackets = 1024;

        private readonly IWaveIn capture;
        private readonly WaveFileWriter writer;
        private readonly Pcm16CaptureConverter converter;
        private readonly LoopbackSilenceAligner? silenceAligner;
        private readonly IDisposable? ownedDevice;
        private readonly Channel<AudioWriteItem> writeQueue;
        private readonly Task writerTask;
        private readonly TaskCompletionSource recordingStoppedSignal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly long maxSegmentBytes;
        private readonly object gate = new();
        private bool disposed;
        private bool expectedStop;
        private bool stopRequested;
        private bool captureStopped;
        private bool faultReported;
        private bool limitReached;
        private long lastLevelTimestamp;
        private long bytesWritten;
        private Exception? fault;

        public CaptureSession(
            string path,
            IWaveIn capture,
            AudioSignalChannel channel,
            IDisposable? ownedDevice,
            long startTimestamp,
            bool alignSilenceToClock,
            long maxSegmentBytes)
        {
            this.capture = capture;
            this.ownedDevice = ownedDevice;
            this.maxSegmentBytes = maxSegmentBytes;
            Channel = channel;
            converter = new Pcm16CaptureConverter(capture.WaveFormat);
            if (alignSilenceToClock)
            {
                silenceAligner = new LoopbackSilenceAligner(
                    converter.OutputFormat.SampleRate,
                    startTimestamp,
                    Stopwatch.Frequency);
            }

            writer = new WaveFileWriter(path, converter.OutputFormat);
            writeQueue = System.Threading.Channels.Channel.CreateBounded<AudioWriteItem>(new BoundedChannelOptions(MaxBufferedPackets)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            writerTask = Task.Run(RunDiskWriterAsync);

            try
            {
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
            }
            catch
            {
                capture.DataAvailable -= OnDataAvailable;
                writeQueue.Writer.TryComplete();
                try { writerTask.GetAwaiter().GetResult(); } catch { }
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
        public event Action? SegmentLimitReached;

        public async Task StopAsync(long stopTimestamp)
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
                    // Wait briefly for WASAPI to deliver any final buffered DataAvailable
                    // callbacks before detaching and draining the background disk writer.
                    await Task.WhenAny(
                            recordingStoppedSignal.Task,
                            Task.Delay(TimeSpan.FromSeconds(2)))
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                stopFailure = ex;
            }

            // Pad trailing loopback silence up to stopTimestamp so quiet endings
            // match the microphone track duration cleanly.
            if (silenceAligner is not null)
            {
                long trailingFrames;
                lock (gate)
                {
                    trailingFrames = disposed ? 0 : silenceAligner.ComputeTrailingSilenceFrames(stopTimestamp);
                }

                if (trailingFrames > 0)
                {
                    writeQueue.Writer.TryWrite(new AudioWriteItem(null, trailingFrames));
                }
            }

            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                stopFailure = stopFailure is null ? ex : new AggregateException(stopFailure, ex);
            }

            if (stopFailure is not null)
            {
                throw new InvalidOperationException(
                    $"Could not completely stop {ChannelName(Channel).ToLowerInvariant()} capture.",
                    stopFailure);
            }
        }

        public void Dispose()
        {
            DisposeCoreAsync().GetAwaiter().GetResult();
        }

        private async Task DisposeCoreAsync()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                expectedStop = true;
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

            writeQueue.Writer.TryComplete();
            try
            {
                await writerTask.ConfigureAwait(false);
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

            recordingStoppedSignal.TrySetResult();

            if (unexpected)
            {
                ReportFault(
                    AudioCaptureFaultKind.DeviceStopped,
                    args.Exception ?? new InvalidOperationException($"{ChannelName(Channel)} device stopped without a stop request."));
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs args)
        {
            if (args.BytesRecorded <= 0)
            {
                return;
            }

            float? level = null;
            AudioWriteItem writeItem;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                var (pcm16Bytes, frameCount, peak) = converter.Convert(args.Buffer, args.BytesRecorded);
                if (frameCount <= 0)
                {
                    return;
                }

                var silencePrefixFrames = silenceAligner?.ComputeSilencePrefixFrames(now, frameCount) ?? 0;
                writeItem = new AudioWriteItem(pcm16Bytes, silencePrefixFrames);

                if (now - lastLevelTimestamp >= LevelIntervalTicks)
                {
                    level = peak;
                    lastLevelTimestamp = now;
                }
            }

            // Enqueue off-callback so disk flushes or AV scans never stall WASAPI.
            if (!writeQueue.Writer.TryWrite(writeItem))
            {
                // Bounded queue backpressure: only block briefly if disk stalled for >10s.
                try
                {
                    if (!writeQueue.Writer.WaitToWriteAsync().AsTask().Wait(TimeSpan.FromSeconds(2)) ||
                        !writeQueue.Writer.TryWrite(writeItem))
                    {
                        ReportFault(
                            AudioCaptureFaultKind.CaptureError,
                            new IOException("Audio disk writer queue overflowed because the storage drive did not keep up."));
                        return;
                    }
                }
                catch (Exception ex)
                {
                    ReportFault(AudioCaptureFaultKind.CaptureError, ex);
                    return;
                }
            }

            if (level is not null)
            {
                LevelUpdated?.Invoke(Channel, level.Value);
            }
        }

        private async Task RunDiskWriterAsync()
        {
            var lastFlushTimestamp = Stopwatch.GetTimestamp();
            var zeroBuffer = new byte[SilenceWriteChunkBytes];
            var frameBytes = converter.OutputFrameBytes;

            try
            {
                await foreach (var item in writeQueue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (item.SilencePrefixFrames > 0)
                    {
                        var remainingBytes = checked(item.SilencePrefixFrames * frameBytes);
                        while (remainingBytes > 0)
                        {
                            var chunk = (int)Math.Min(zeroBuffer.Length, remainingBytes);
                            chunk -= chunk % frameBytes;
                            if (chunk <= 0)
                            {
                                break;
                            }

                            writer.Write(zeroBuffer, 0, chunk);
                            bytesWritten += chunk;
                            remainingBytes -= chunk;
                        }
                    }

                    if (item.Pcm16Bytes is { Length: > 0 } payload)
                    {
                        writer.Write(payload, 0, payload.Length);
                        bytesWritten += payload.Length;
                    }

                    var now = Stopwatch.GetTimestamp();
                    if (now - lastFlushTimestamp >= FlushIntervalTicks)
                    {
                        writer.Flush();
                        lastFlushTimestamp = now;
                    }

                    if (!limitReached && bytesWritten >= maxSegmentBytes)
                    {
                        limitReached = true;
                        SegmentLimitReached?.Invoke();
                    }
                }

                writer.Flush();
            }
            catch (Exception ex)
            {
                ReportFault(AudioCaptureFaultKind.CaptureError, ex);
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
}
