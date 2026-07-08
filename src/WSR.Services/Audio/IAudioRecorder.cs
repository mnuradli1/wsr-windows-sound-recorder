using WSR.Core.Models;

namespace WSR.Services.Audio;

public enum AudioSignalChannel
{
    Microphone,
    System
}

public interface IAudioRecorder
{
    bool IsRecording { get; }
    event Action<float>? LevelUpdated;
    event Action<AudioSignalChannel, float>? SourceLevelUpdated;
    Task StartAsync(AudioSource source, string outputPath, AudioCaptureOptions? options = null, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
