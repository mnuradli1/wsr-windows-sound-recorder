using NAudio.CoreAudioApi;

namespace WSR.Services.Audio;

public sealed class WindowsAudioDeviceCatalog : IAudioDeviceCatalog
{
    public IReadOnlyList<AudioCaptureDevice> GetMicrophones()
    {
        var devices = new List<AudioCaptureDevice>
        {
            new()
            {
                Id = "",
                Name = "",
                Channel = AudioSignalChannel.Microphone
            }
        };

        using var enumerator = new MMDeviceEnumerator();
        var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        foreach (var device in endpoints)
        {
            using (device)
            {
                devices.Add(new AudioCaptureDevice
                {
                    Id = device.ID,
                    Name = device.FriendlyName,
                    Channel = AudioSignalChannel.Microphone
                });
            }
        }

        return devices;
    }

    public IReadOnlyList<AudioCaptureDevice> GetSystemOutputs()
    {
        var devices = new List<AudioCaptureDevice>
        {
            new()
            {
                Id = "",
                Name = "",
                Channel = AudioSignalChannel.System
            }
        };

        using var enumerator = new MMDeviceEnumerator();
        var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        foreach (var device in endpoints)
        {
            using (device)
            {
                devices.Add(new AudioCaptureDevice
                {
                    Id = device.ID,
                    Name = device.FriendlyName,
                    Channel = AudioSignalChannel.System
                });
            }
        }

        return devices;
    }

    public AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId)
    {
        return GetMicrophoneReadinessCore(microphoneDeviceId);
    }

    internal static AudioDeviceReadiness GetDefaultMicrophoneReadiness()
    {
        return GetMicrophoneReadinessCore(null);
    }

    internal static AudioDeviceReadiness GetMicrophoneReadinessCore(string? microphoneDeviceId)
    {
        try
        {
            // Numeric IDs were persisted by WSR versions that used WaveIn. Keep
            // accepting them for a painless migration, but all newly enumerated
            // devices use stable Core Audio endpoint IDs.
            if (int.TryParse(microphoneDeviceId, out var legacyDeviceNumber))
            {
                return legacyDeviceNumber >= 0 && legacyDeviceNumber < NAudio.Wave.WaveInEvent.DeviceCount
                    ? AudioDeviceReadiness.Ready
                    : MicrophoneUnavailable();
            }

            using var enumerator = new MMDeviceEnumerator();
            using var device = string.IsNullOrWhiteSpace(microphoneDeviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                : enumerator.GetDevice(microphoneDeviceId);
            if (device.State != DeviceState.Active)
            {
                return MicrophoneUnavailable();
            }

            try
            {
                if (device.AudioEndpointVolume.Mute || device.AudioEndpointVolume.MasterVolumeLevelScalar <= 0.001f)
                {
                    // Surface an actionable warning instead of hard-blocking recording,
                    // because users often unmute right after pressing Record.
                    return new AudioDeviceReadiness(
                        CanRecord: true,
                        Message: "The selected microphone is muted in Windows. Unmute it in Settings > System > Sound > Input, then try again.",
                        IsWarning: true);
                }
            }
            catch
            {
                // Some audio drivers do not expose endpoint volume. An active
                // endpoint is still worth trying rather than blocking capture.
            }

            return AudioDeviceReadiness.Ready;
        }
        catch
        {
            return MicrophoneUnavailable();
        }
    }

    private static AudioDeviceReadiness MicrophoneUnavailable()
    {
        return new AudioDeviceReadiness(
            false,
            "The selected microphone is not available in Windows. Reconnect or enable it in Settings > System > Sound > Input, then select it again.");
    }
}
