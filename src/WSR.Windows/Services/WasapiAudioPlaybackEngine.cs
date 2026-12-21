using NAudio.CoreAudioApi;
using NAudio.Wave;
using WSR.Services.Audio;

namespace WSR.Windows.Services;

public enum DualChannelMonitorMode
{
    OriginalStereo,
    CenteredMono,
    SoloLeftMe,
    SoloRightRemote
}

/// <summary>
/// NAudio WASAPI playback engine implementing IAudioPlaybackEngine with
/// centered L+R mono downmix (so Dual-Channel L=Me / R=Remote recordings play
/// comfortably centered in headphones), optional Me/Remote solo monitoring,
/// clean file-handle release, and automatic output device rebinding on stop/hot-swap.
/// </summary>
public sealed class WasapiAudioPlaybackEngine : IAudioPlaybackEngine
{
    private readonly object gate = new();
    private AudioFileReader? reader;
    private WasapiOut? output;
    private ChannelMonitorSampleProvider? monitorProvider;
    private VoiceClaritySampleProvider? voiceClarityProvider;
    private SmartPlaybackSampleProvider? smartProvider;
    private TimeScaleSampleProvider? timeScaleProvider;
    private DualChannelMonitorMode monitorMode = DualChannelMonitorMode.OriginalStereo;
    private bool enableVoiceClarity;
    private bool enableSmartSpeedSkipSilence;
    private bool enableLoudnessNormalization = true;
    private string? openedPath;
    private double speedRatio = 1.0;
    private bool expectedStop;
    private bool disposed;

    public string? OpenedPath
    {
        get { lock (gate) { return openedPath; } }
    }

    public DualChannelMonitorMode MonitorMode
    {
        get { lock (gate) { return monitorMode; } }
        set
        {
            lock (gate)
            {
                monitorMode = value;
                if (monitorProvider is not null)
                {
                    monitorProvider.Mode = value;
                }
            }
        }
    }

    public bool EnableVoiceClarity
    {
        get { lock (gate) { return enableVoiceClarity; } }
        set
        {
            lock (gate)
            {
                enableVoiceClarity = value;
                if (voiceClarityProvider is not null)
                {
                    voiceClarityProvider.Enabled = value;
                }
            }
        }
    }

    public bool EnableSmartSpeedSkipSilence
    {
        get { lock (gate) { return enableSmartSpeedSkipSilence; } }
        set
        {
            lock (gate)
            {
                enableSmartSpeedSkipSilence = value;
                if (smartProvider is not null)
                {
                    smartProvider.EnableSkipSilence = value;
                }
            }
        }
    }

    public bool EnableLoudnessNormalization
    {
        get { lock (gate) { return enableLoudnessNormalization; } }
        set
        {
            lock (gate)
            {
                enableLoudnessNormalization = value;
                if (smartProvider is not null)
                {
                    smartProvider.EnableLoudnessNormalization = value;
                }
            }
        }
    }

    public double SilenceSkippedSeconds
    {
        get { lock (gate) { return smartProvider?.SilenceSkippedSeconds ?? 0; } }
    }

    public TimeSpan Position
    {
        get
        {
            lock (gate)
            {
                return reader?.CurrentTime ?? TimeSpan.Zero;
            }
        }
        set
        {
            lock (gate)
            {
                if (reader is null)
                {
                    return;
                }

                var clamped = value < TimeSpan.Zero
                    ? TimeSpan.Zero
                    : value > reader.TotalTime ? reader.TotalTime : value;
                reader.CurrentTime = clamped;
            }
        }
    }

    public double SpeedRatio
    {
        get { lock (gate) { return speedRatio; } }
        set
        {
            lock (gate)
            {
                speedRatio = Math.Clamp(value, 0.5, 2.5);
                if (timeScaleProvider is not null)
                {
                    timeScaleProvider.SpeedRatio = speedRatio;
                }
            }
        }
    }

    public event EventHandler? MediaOpened;
    public event EventHandler? MediaEnded;
    public event EventHandler<string>? MediaFailed;

    public void Open(string audioPath)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            CloseLocked();

            try
            {
                reader = new AudioFileReader(audioPath);
                monitorProvider = new ChannelMonitorSampleProvider(reader) { Mode = monitorMode };
                voiceClarityProvider = new VoiceClaritySampleProvider(monitorProvider) { Enabled = enableVoiceClarity };
                smartProvider = new SmartPlaybackSampleProvider(voiceClarityProvider)
                {
                    EnableSkipSilence = enableSmartSpeedSkipSilence,
                    EnableLoudnessNormalization = enableLoudnessNormalization
                };
                timeScaleProvider = new TimeScaleSampleProvider(smartProvider) { SpeedRatio = speedRatio };
                output = new WasapiOut(AudioClientShareMode.Shared, latency: 100);
                output.PlaybackStopped += OnOutputPlaybackStopped;
                output.Init(timeScaleProvider);
                openedPath = audioPath;
            }
            catch (Exception ex)
            {
                CloseLocked();
                MediaFailed?.Invoke(this, ex.Message);
                return;
            }
        }

        MediaOpened?.Invoke(this, EventArgs.Empty);
    }

    public void Play()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            expectedStop = false;
            output?.Play();
        }
    }

    public void Pause()
    {
        lock (gate)
        {
            expectedStop = true;
            output?.Pause();
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            expectedStop = true;
            output?.Stop();
            if (reader is not null)
            {
                reader.CurrentTime = TimeSpan.Zero;
            }
        }
    }

    public void Close()
    {
        lock (gate)
        {
            CloseLocked();
        }
    }

    private void OnOutputPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        var shouldRaiseEnded = false;
        string? errorMessage = null;
        lock (gate)
        {
            if (disposed || expectedStop)
            {
                return;
            }

            if (e.Exception is not null)
            {
                // Output device hot-swap recovery: try rebinding once if file is still open.
                var resumePath = openedPath;
                var resumePosition = reader?.CurrentTime ?? TimeSpan.Zero;
                if (!string.IsNullOrWhiteSpace(resumePath) && TryRebindOutputLocked(resumePath, resumePosition))
                {
                    return;
                }

                errorMessage = e.Exception.Message;
            }
            else if (reader is not null && reader.Position >= reader.Length - reader.WaveFormat.BlockAlign * 4)
            {
                shouldRaiseEnded = true;
            }
        }

        if (errorMessage is not null)
        {
            MediaFailed?.Invoke(this, errorMessage);
        }
        else if (shouldRaiseEnded)
        {
            MediaEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool TryRebindOutputLocked(string path, TimeSpan resumePosition)
    {
        try
        {
            CloseLocked();
            reader = new AudioFileReader(path);
            if (resumePosition > TimeSpan.Zero && resumePosition < reader.TotalTime)
            {
                reader.CurrentTime = resumePosition;
            }

            monitorProvider = new ChannelMonitorSampleProvider(reader) { Mode = monitorMode };
            voiceClarityProvider = new VoiceClaritySampleProvider(monitorProvider) { Enabled = enableVoiceClarity };
            smartProvider = new SmartPlaybackSampleProvider(voiceClarityProvider)
            {
                EnableSkipSilence = enableSmartSpeedSkipSilence,
                EnableLoudnessNormalization = enableLoudnessNormalization
            };
            timeScaleProvider = new TimeScaleSampleProvider(smartProvider) { SpeedRatio = speedRatio };
            output = new WasapiOut(AudioClientShareMode.Shared, latency: 100);
            output.PlaybackStopped += OnOutputPlaybackStopped;
            output.Init(timeScaleProvider);
            openedPath = path;
            expectedStop = false;
            output.Play();
            return true;
        }
        catch
        {
            CloseLocked();
            return false;
        }
    }

    private void CloseLocked()
    {
        expectedStop = true;
        if (output is not null)
        {
            output.PlaybackStopped -= OnOutputPlaybackStopped;
            try { output.Stop(); } catch { }
            output.Dispose();
            output = null;
        }

        reader?.Dispose();
        reader = null;
        monitorProvider = null;
        voiceClarityProvider = null;
        smartProvider = null;
        timeScaleProvider = null;
        openedPath = null;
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
            CloseLocked();
        }
    }

    /// <summary>
    /// Routes stereo Dual-Channel (L=Me, R=Remote) audio into CenteredMono,
    /// SoloLeftMe, SoloRightRemote, or OriginalStereo without altering the file on disk.
    /// </summary>
    public sealed class ChannelMonitorSampleProvider(ISampleProvider source) : ISampleProvider
    {
        public DualChannelMonitorMode Mode { get; set; } = DualChannelMonitorMode.OriginalStereo;

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = source.Read(buffer, offset, count);
            if (WaveFormat.Channels != 2 || Mode == DualChannelMonitorMode.OriginalStereo)
            {
                return read;
            }

            var mode = Mode;
            for (var index = offset; index + 1 < offset + read; index += 2)
            {
                var left = buffer[index];
                var right = buffer[index + 1];
                var mixed = mode switch
                {
                    DualChannelMonitorMode.CenteredMono => Math.Clamp((left + right) * 0.7071f, -1f, 1f),
                    DualChannelMonitorMode.SoloLeftMe => left,
                    DualChannelMonitorMode.SoloRightRemote => right,
                    _ => left
                };
                buffer[index] = mixed;
                buffer[index + 1] = mixed;
            }

            return read;
        }
    }

    /// <summary>
    /// Non-destructive playback DSP providing:
    /// (1) Loudness Normalization (smooth RMS AGC + soft-knee limiter so quiet
    /// remote participants and louder local microphones play at balanced volume).
    /// (2) Smart Speed (Skip Silence) that skips sustained dead air (&lt; -42 dBFS
    /// for &gt; 450 ms) during review without modifying the underlying audio file.
    /// </summary>
    public sealed class SmartPlaybackSampleProvider(ISampleProvider source) : ISampleProvider
    {
        private const float SilenceRmsThreshold = 0.008f; // ~ -42 dBFS
        private const float TargetRms = 0.14f;
        private const float MaxGain = 3.5f;
        private const float MinGain = 0.4f;
        private const double SilenceGraceSeconds = 0.45;
        private const int MaxConsecutiveSkipReads = 12;

        private float currentGain = 1.0f;
        private double consecutiveSilentSeconds;
        private double silenceSkippedSeconds;

        public bool EnableSkipSilence { get; set; }
        public bool EnableLoudnessNormalization { get; set; } = true;
        public double SilenceSkippedSeconds => Volatile.Read(ref silenceSkippedSeconds);

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var sampleRate = Math.Max(8000, WaveFormat.SampleRate);
            var channels = Math.Max(1, WaveFormat.Channels);
            var read = source.Read(buffer, offset, count);

            if (EnableSkipSilence && read > 0)
            {
                var skippedReads = 0;
                while (read > 0 && skippedReads < MaxConsecutiveSkipReads)
                {
                    var chunkRms = ComputeRms(buffer, offset, read);
                    var chunkDuration = (double)read / (sampleRate * channels);
                    if (chunkRms < SilenceRmsThreshold)
                    {
                        consecutiveSilentSeconds += chunkDuration;
                        if (consecutiveSilentSeconds >= SilenceGraceSeconds)
                        {
                            silenceSkippedSeconds += chunkDuration;
                            skippedReads++;
                            read = source.Read(buffer, offset, count);
                            continue;
                        }
                    }
                    else
                    {
                        consecutiveSilentSeconds = 0;
                    }

                    break;
                }
            }
            else
            {
                consecutiveSilentSeconds = 0;
            }

            if (EnableLoudnessNormalization && read > 0)
            {
                var rms = ComputeRms(buffer, offset, read);
                var desiredGain = rms > 0.003f
                    ? Math.Clamp(TargetRms / rms, MinGain, MaxGain)
                    : 1.0f;
                // Smooth gain transitions so background noise never pumps harshly.
                currentGain = currentGain * 0.85f + desiredGain * 0.15f;
                for (var i = offset; i < offset + read; i++)
                {
                    var scaled = buffer[i] * currentGain;
                    // Soft-knee limiter preventing harsh digital clipping
                    buffer[i] = MathF.Abs(scaled) > 0.85f
                        ? MathF.Tanh(scaled)
                        : scaled;
                }
            }

            return read;
        }

        private static float ComputeRms(float[] buffer, int offset, int count)
        {
            double sumSquares = 0;
            for (var i = offset; i < offset + count; i++)
            {
                var s = buffer[i];
                sumSquares += s * s;
            }

            return count > 0 ? (float)Math.Sqrt(sumSquares / count) : 0f;
        }
    }

    /// <summary>
    /// Pitch-preserving overlap-add (OLA / WSOLA-lite) time-scale sample provider
    /// enabling smooth 0.75x, 1.25x, 1.5x, and 2.0x speech review on WASAPI without
    /// chipmunk pitch distortion. Passes through zero-copy at 1.0x.
    /// </summary>
    public sealed class TimeScaleSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly int channels;
        private readonly int frameSamples;
        private readonly int overlapSamples;
        private readonly float[] inputQueue;
        private int inputCount;
        private readonly float[] outputQueue;
        private int outputReadPos;
        private int outputCount;
        private readonly float[] prevTail;
        private readonly float[] readScratch;
        private bool hasPrevTail;
        private bool endOfStream;
        private double speedRatio = 1.0;

        public TimeScaleSampleProvider(ISampleProvider source)
        {
            this.source = source ?? throw new ArgumentNullException(nameof(source));
            channels = Math.Max(1, source.WaveFormat.Channels);
            var sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
            // 32 ms synthesis window with 8 ms Hann crossfade overlap works cleanly for speech.
            frameSamples = (int)(sampleRate * 0.032);
            overlapSamples = Math.Max(64, frameSamples / 4);
            inputQueue = new float[frameSamples * 6 * channels];
            outputQueue = new float[frameSamples * 6 * channels];
            prevTail = new float[overlapSamples * channels];
            readScratch = new float[frameSamples * 2 * channels];
        }

        public WaveFormat WaveFormat => source.WaveFormat;

        public double SpeedRatio
        {
            get => Volatile.Read(ref speedRatio);
            set => Volatile.Write(ref speedRatio, Math.Clamp(value, 0.5, 2.5));
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var speed = SpeedRatio;
            if (Math.Abs(speed - 1.0) < 0.01 && outputCount == 0 && inputCount == 0)
            {
                hasPrevTail = false;
                return source.Read(buffer, offset, count);
            }

            var written = 0;
            while (written < count)
            {
                if (outputCount > 0)
                {
                    var toCopy = Math.Min(count - written, outputCount);
                    Array.Copy(outputQueue, outputReadPos, buffer, offset + written, toCopy);
                    outputReadPos += toCopy;
                    outputCount -= toCopy;
                    written += toCopy;
                    if (outputCount == 0)
                    {
                        outputReadPos = 0;
                    }

                    continue;
                }

                if (!SynthesizeNextFrame(speed))
                {
                    break;
                }
            }

            return written;
        }

        private bool SynthesizeNextFrame(double speed)
        {
            var synthesisHop = frameSamples - overlapSamples;
            var analysisHop = Math.Max(32, (int)Math.Round(synthesisHop * speed));
            var neededFrames = Math.Max(frameSamples, analysisHop + overlapSamples);
            var neededSamples = neededFrames * channels;

            while (inputCount < neededSamples && !endOfStream)
            {
                var free = inputQueue.Length - inputCount;
                if (free <= 0)
                {
                    break;
                }

                var toRead = Math.Min(readScratch.Length, free);
                var read = source.Read(readScratch, 0, toRead);
                if (read <= 0)
                {
                    endOfStream = true;
                    break;
                }

                Array.Copy(readScratch, 0, inputQueue, inputCount, read);
                inputCount += read;
            }

            var frameTotalSamples = frameSamples * channels;
            if (inputCount < frameTotalSamples)
            {
                if (inputCount == 0)
                {
                    return false;
                }

                Array.Copy(inputQueue, 0, outputQueue, 0, inputCount);
                outputReadPos = 0;
                outputCount = inputCount;
                inputCount = 0;
                hasPrevTail = false;
                return true;
            }

            var synthesisSamples = synthesisHop * channels;
            var overlapTotalSamples = overlapSamples * channels;

            if (hasPrevTail)
            {
                for (var f = 0; f < overlapSamples; f++)
                {
                    var alpha = (float)f / overlapSamples;
                    var oneMinus = 1f - alpha;
                    var baseIdx = f * channels;
                    for (var ch = 0; ch < channels; ch++)
                    {
                        outputQueue[baseIdx + ch] = prevTail[baseIdx + ch] * oneMinus + inputQueue[baseIdx + ch] * alpha;
                    }
                }
            }
            else
            {
                Array.Copy(inputQueue, 0, outputQueue, 0, overlapTotalSamples);
            }

            var middleSamples = synthesisSamples - overlapTotalSamples;
            if (middleSamples > 0)
            {
                Array.Copy(inputQueue, overlapTotalSamples, outputQueue, overlapTotalSamples, middleSamples);
            }

            Array.Copy(inputQueue, synthesisSamples, prevTail, 0, overlapTotalSamples);
            hasPrevTail = true;

            outputReadPos = 0;
            outputCount = synthesisSamples;

            var advanceSamples = Math.Min(inputCount, analysisHop * channels);
            var remaining = inputCount - advanceSamples;
            if (remaining > 0)
            {
                Array.Copy(inputQueue, advanceSamples, inputQueue, 0, remaining);
            }

            inputCount = remaining;
            return true;
        }
    }
}
