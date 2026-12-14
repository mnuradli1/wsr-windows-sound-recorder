using NAudio.CoreAudioApi;
using NAudio.Wave;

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
    private DualChannelMonitorMode monitorMode = DualChannelMonitorMode.OriginalStereo;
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
        set { lock (gate) { speedRatio = Math.Clamp(value, 0.25, 4.0); } }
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
                output = new WasapiOut(AudioClientShareMode.Shared, latency: 100);
                output.PlaybackStopped += OnOutputPlaybackStopped;
                output.Init(monitorProvider);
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
            output = new WasapiOut(AudioClientShareMode.Shared, latency: 100);
            output.PlaybackStopped += OnOutputPlaybackStopped;
            output.Init(monitorProvider);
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
}
