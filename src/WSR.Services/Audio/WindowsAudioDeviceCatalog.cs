using NAudio.CoreAudioApi;
using NAudio.Wave;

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
                Name = "Default microphone",
                Channel = AudioSignalChannel.Microphone
            }
        };

        for (var index = 0; index < WaveInEvent.DeviceCount; index++)
        {
            var capabilities = WaveInEvent.GetCapabilities(index);
            devices.Add(new AudioCaptureDevice
            {
                Id = index.ToString(),
                Name = capabilities.ProductName,
                Channel = AudioSignalChannel.Microphone,
                WaveInDeviceNumber = index
            });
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
                Name = "Default system output",
                Channel = AudioSignalChannel.System
            }
        };

        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            devices.Add(new AudioCaptureDevice
            {
                Id = device.ID,
                Name = device.FriendlyName,
                Channel = AudioSignalChannel.System
            });
        }

        return devices;
    }
}
