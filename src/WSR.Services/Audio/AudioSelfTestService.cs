using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace WSR.Services.Audio;

public sealed record AudioSelfTestReport(
    bool MicrophoneOk,
    string MicrophoneDetail,
    bool LoopbackOk,
    string LoopbackDetail,
    bool MediaFoundationAacOk,
    string MediaFoundationDetail,
    long? FreeDiskBytes)
{
    public bool AllCoreChecksPassed => MicrophoneOk && LoopbackOk;
}

/// <summary>
/// Fast, side-effect-free audio readiness self-test (microphone endpoint,
/// WASAPI loopback render endpoint, Media Foundation AAC support, and disk space)
/// so users verify capture health before joining an important meeting.
/// </summary>
public sealed class AudioSelfTestService
{
    private readonly IAudioDeviceCatalog deviceCatalog;

    public AudioSelfTestService(IAudioDeviceCatalog? deviceCatalog = null)
    {
        this.deviceCatalog = deviceCatalog ?? new WindowsAudioDeviceCatalog();
    }

    public Task<AudioSelfTestReport> RunAsync(
        string? microphoneDeviceId,
        string? systemDeviceId,
        string? recordingsFolderPath,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => RunCore(microphoneDeviceId, systemDeviceId, recordingsFolderPath), cancellationToken);
    }

    private AudioSelfTestReport RunCore(
        string? microphoneDeviceId,
        string? systemDeviceId,
        string? recordingsFolderPath)
    {
        var micReadiness = deviceCatalog.GetMicrophoneReadiness(microphoneDeviceId);
        var micOk = micReadiness.CanRecord && !micReadiness.IsWarning;
        var micDetail = micReadiness.Message;

        bool loopbackOk;
        string loopbackDetail;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = string.IsNullOrWhiteSpace(systemDeviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.GetDevice(systemDeviceId);
            loopbackOk = device.State == DeviceState.Active;
            loopbackDetail = loopbackOk
                ? $"System output ready ({device.FriendlyName})."
                : "Selected system output is inactive.";
        }
        catch (Exception ex)
        {
            loopbackOk = false;
            loopbackDetail = $"System loopback unavailable: {ex.Message}";
        }

        bool mfOk;
        string mfDetail;
        try
        {
            var bitrates = MediaFoundationEncoder.GetEncodeBitrates(
                AudioSubtypes.MFAudioFormat_AAC,
                48_000,
                channels: 1);
            mfOk = bitrates.Length > 0;
            mfDetail = mfOk
                ? "Windows Media Foundation AAC encoder ready (M4A compression & archival supported)."
                : "AAC encoder not exposed; WSR will safely fall back to lossless WAV.";
        }
        catch (Exception ex)
        {
            mfOk = false;
            mfDetail = $"Media Foundation AAC unavailable ({ex.Message}); WAV fallback active.";
        }

        long? freeDisk = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(recordingsFolderPath))
            {
                var root = Path.GetPathRoot(Path.GetFullPath(recordingsFolderPath));
                if (!string.IsNullOrWhiteSpace(root))
                {
                    freeDisk = new DriveInfo(root).AvailableFreeSpace;
                }
            }
        }
        catch
        {
        }

        return new AudioSelfTestReport(
            micOk,
            micDetail,
            loopbackOk,
            loopbackDetail,
            mfOk,
            mfDetail,
            freeDisk);
    }
}
