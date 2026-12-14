using System.Windows.Media;

namespace WSR.Windows.Services;

/// <summary>
/// Abstraction over the audio playback backend so presentation logic and tests
/// are decoupled from WPF MediaPlayer thread affinity and ready for future
/// WASAPI/DSP playback engines (v4.3).
/// </summary>
public interface IAudioPlaybackEngine : IDisposable
{
    TimeSpan Position { get; set; }
    double SpeedRatio { get; set; }
    string? OpenedPath { get; }

    event EventHandler? MediaOpened;
    event EventHandler? MediaEnded;
    event EventHandler<string>? MediaFailed;

    void Open(string audioPath);
    void Play();
    void Pause();
    void Stop();
    void Close();
}

/// <summary>
/// Hardened WPF MediaPlayer playback engine. Stages Position, SpeedRatio, and
/// Play requests that arrive before the asynchronous MediaOpened callback so
/// seeking immediately after Open() is never lost.
/// </summary>
public sealed class MediaPlayerPlaybackEngine : IAudioPlaybackEngine
{
    private readonly MediaPlayer mediaPlayer = new();
    private string? openedPath;
    private bool isMediaOpened;
    private TimeSpan? pendingPosition;
    private double speedRatio = 1;
    private bool pendingPlay;
    private bool disposed;

    public MediaPlayerPlaybackEngine()
    {
        mediaPlayer.MediaOpened += OnMediaOpened;
        mediaPlayer.MediaEnded += OnMediaEnded;
        mediaPlayer.MediaFailed += OnMediaFailed;
    }

    public string? OpenedPath => openedPath;

    public TimeSpan Position
    {
        get => pendingPosition ?? mediaPlayer.Position;
        set
        {
            var clamped = value < TimeSpan.Zero ? TimeSpan.Zero : value;
            if (!isMediaOpened)
            {
                pendingPosition = clamped;
                return;
            }

            pendingPosition = null;
            mediaPlayer.Position = clamped;
        }
    }

    public double SpeedRatio
    {
        get => speedRatio;
        set
        {
            speedRatio = value;
            if (isMediaOpened)
            {
                mediaPlayer.SpeedRatio = value;
            }
        }
    }

    public event EventHandler? MediaOpened;
    public event EventHandler? MediaEnded;
    public event EventHandler<string>? MediaFailed;

    public void Open(string audioPath)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        mediaPlayer.Close();
        openedPath = audioPath;
        isMediaOpened = false;
        pendingPosition = null;
        pendingPlay = false;
        mediaPlayer.Open(new Uri(audioPath, UriKind.Absolute));
    }

    public void Play()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!isMediaOpened)
        {
            pendingPlay = true;
            return;
        }

        mediaPlayer.SpeedRatio = speedRatio;
        mediaPlayer.Play();
    }

    public void Pause()
    {
        if (disposed)
        {
            return;
        }

        pendingPlay = false;
        if (isMediaOpened)
        {
            mediaPlayer.Pause();
        }
    }

    public void Stop()
    {
        if (disposed)
        {
            return;
        }

        pendingPlay = false;
        pendingPosition = null;
        mediaPlayer.Stop();
    }

    public void Close()
    {
        if (disposed)
        {
            return;
        }

        pendingPlay = false;
        pendingPosition = null;
        isMediaOpened = false;
        openedPath = null;
        mediaPlayer.Close();
    }

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        isMediaOpened = true;
        mediaPlayer.SpeedRatio = speedRatio;
        if (pendingPosition is { } target)
        {
            pendingPosition = null;
            mediaPlayer.Position = target;
        }

        if (pendingPlay)
        {
            pendingPlay = false;
            mediaPlayer.Play();
        }

        MediaOpened?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        if (!disposed)
        {
            MediaEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnMediaFailed(object? sender, ExceptionEventArgs e)
    {
        if (!disposed)
        {
            pendingPlay = false;
            isMediaOpened = false;
            MediaFailed?.Invoke(this, e.ErrorException?.Message ?? "Audio file could not be played.");
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        mediaPlayer.MediaOpened -= OnMediaOpened;
        mediaPlayer.MediaEnded -= OnMediaEnded;
        mediaPlayer.MediaFailed -= OnMediaFailed;
        mediaPlayer.Stop();
        mediaPlayer.Close();
    }
}
