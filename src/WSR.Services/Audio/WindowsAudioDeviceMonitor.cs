using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace WSR.Services.Audio;

public enum AudioDeviceTopologyChangeKind
{
    DefaultDeviceChanged,
    DeviceAdded,
    DeviceRemoved,
    DeviceStateChanged
}

public sealed record AudioDeviceTopologyChange(
    AudioDeviceTopologyChangeKind Kind,
    DataFlow? Flow = null,
    string? DeviceId = null);

public interface IAudioDeviceMonitor : IDisposable
{
    event Action<AudioDeviceTopologyChange>? DeviceTopologyChanged;
}

/// <summary>
/// Watches Windows Core Audio device topology changes (USB hot-plug, Bluetooth
/// HFP/A2DP profile switches, default endpoint changes) and debounces bursts
/// off the COM notification thread so callers never deadlock Core Audio.
/// </summary>
public sealed class WindowsAudioDeviceMonitor : IAudioDeviceMonitor
{
    private readonly TimeSpan debounceWindow;
    private readonly object gate = new();
    private readonly MMDeviceEnumerator? enumerator;
    private readonly NotificationClient? client;
    private CancellationTokenSource? pendingDebounce;
    private AudioDeviceTopologyChange? pendingChange;
    private bool disposed;

    public WindowsAudioDeviceMonitor(TimeSpan? debounceWindow = null)
    {
        this.debounceWindow = debounceWindow ?? TimeSpan.FromMilliseconds(750);
        try
        {
            enumerator = new MMDeviceEnumerator();
            client = new NotificationClient(OnRawNotification);
            enumerator.RegisterEndpointNotificationCallback(client);
        }
        catch
        {
            enumerator?.Dispose();
            enumerator = null;
            client = null;
        }
    }

    public event Action<AudioDeviceTopologyChange>? DeviceTopologyChanged;

    private void OnRawNotification(AudioDeviceTopologyChange change)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource next;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            pendingChange = change;
            previous = pendingDebounce;
            next = new CancellationTokenSource();
            pendingDebounce = next;
        }

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        CancellationToken token;
        try
        {
            token = next.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(debounceWindow, token).ConfigureAwait(false);
                AudioDeviceTopologyChange? toPublish;
                lock (gate)
                {
                    if (disposed || !ReferenceEquals(pendingDebounce, next))
                    {
                        return;
                    }

                    toPublish = pendingChange;
                    pendingChange = null;
                    pendingDebounce = null;
                }

                if (toPublish is not null)
                {
                    PublishSafely(toPublish);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch
            {
            }
            finally
            {
                try
                {
                    next.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        });
    }

    private void PublishSafely(AudioDeviceTopologyChange change)
    {
        var handlers = DeviceTopologyChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<AudioDeviceTopologyChange> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(change);
            }
            catch
            {
                // Keep COM notification dispatch resilient.
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? debounceToCancel;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            debounceToCancel = pendingDebounce;
            pendingDebounce = null;
            pendingChange = null;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();

        if (enumerator is not null && client is not null)
        {
            try
            {
                enumerator.UnregisterEndpointNotificationCallback(client);
            }
            catch
            {
            }
        }

        enumerator?.Dispose();
    }

    private sealed class NotificationClient(Action<AudioDeviceTopologyChange> notify) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            notify(new AudioDeviceTopologyChange(AudioDeviceTopologyChangeKind.DeviceStateChanged, DeviceId: deviceId));
        }

        public void OnDeviceAdded(string pwstrDeviceId)
        {
            notify(new AudioDeviceTopologyChange(AudioDeviceTopologyChangeKind.DeviceAdded, DeviceId: pwstrDeviceId));
        }

        public void OnDeviceRemoved(string deviceId)
        {
            notify(new AudioDeviceTopologyChange(AudioDeviceTopologyChangeKind.DeviceRemoved, DeviceId: deviceId));
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role is Role.Multimedia or Role.Console or Role.Communications)
            {
                notify(new AudioDeviceTopologyChange(AudioDeviceTopologyChangeKind.DefaultDeviceChanged, flow, defaultDeviceId));
            }
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            // Ignore noisy property churn; state/default/add/remove cover hot-plug & HFP switches.
        }
    }
}
