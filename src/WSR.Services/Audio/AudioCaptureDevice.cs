namespace WSR.Services.Audio;

public sealed class AudioCaptureDevice
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public AudioSignalChannel Channel { get; init; }
    public int? WaveInDeviceNumber { get; init; }
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Default" : Name;

    public override string ToString() => DisplayName;
}

public sealed class AudioCaptureOptions
{
    public string? MicrophoneDeviceId { get; init; }
    public string? SystemDeviceId { get; init; }
    public string? MicrophoneTrackPath { get; init; }
    public string? SystemTrackPath { get; init; }
}

public sealed record AudioDeviceReadiness(bool CanRecord, string Message)
{
    public static AudioDeviceReadiness Ready { get; } = new(true, "Devices ready");
}

public interface IAudioDeviceCatalog
{
    IReadOnlyList<AudioCaptureDevice> GetMicrophones();
    IReadOnlyList<AudioCaptureDevice> GetSystemOutputs();
    AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId);
}
