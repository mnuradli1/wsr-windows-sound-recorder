using WSR.Core.Models;

namespace WSR.Services.Audio;

public enum AudioSignalChannel
{
    Microphone,
    System
}

public enum AudioCaptureFaultKind
{
    DeviceStopped,
    CaptureError,
    FinalizationError
}

public sealed record AudioCaptureFault(
    AudioCaptureFaultKind Kind,
    AudioSignalChannel? Channel,
    string Message,
    Exception? Exception = null);

public interface IAudioRecorder
{
    bool IsRecording { get; }
    event Action<float>? LevelUpdated;
    event Action<AudioSignalChannel, float>? SourceLevelUpdated;
    event Action<AudioCaptureFault>? CaptureFaulted;
    event Action? SegmentLimitReached
    {
        add { }
        remove { }
    }

    Task StartAsync(AudioSource source, string outputPath, AudioCaptureOptions? options = null, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
