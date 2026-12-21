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
    /// <summary>
    /// Default ~1 GB per-segment byte ceiling to stay safely below the 2 GB
    /// NAudio WaveFileWriter limit on multi-hour recordings.
    /// </summary>
    public const long DefaultMaxSegmentBytes = 1_000_000_000L;

    public string? MicrophoneDeviceId { get; init; }
    public string? SystemDeviceId { get; init; }
    public string? MicrophoneTrackPath { get; init; }
    public string? SystemTrackPath { get; init; }
    public long? MaxSegmentBytes { get; init; }
    public bool PreserveDualChannel { get; init; }
    public string? TargetProcessName { get; init; }
    public int? TargetProcessId { get; init; }
}

public sealed record AudioDeviceReadiness(bool CanRecord, string Message, bool IsWarning = false)
{
    public static AudioDeviceReadiness Ready { get; } = new(true, "Devices ready");
}

public interface IAudioDeviceCatalog
{
    IReadOnlyList<AudioCaptureDevice> GetMicrophones();
    IReadOnlyList<AudioCaptureDevice> GetSystemOutputs();
    AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId);
}
