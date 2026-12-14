using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace WSR.Services.Audio;

public sealed record MeetingDetectionEvent(string AppDisplayName, string ProcessName, DateTimeOffset DetectedAt);

/// <summary>
/// Polls active Windows audio sessions and known meeting applications (Zoom,
/// Microsoft Teams, Discord, Webex, Slack, browser calls) while WSR is idle so
/// the user receives a gentle, cooldown-throttled prompt to start recording.
/// </summary>
public sealed class MeetingAutoDetectService : IDisposable
{
    private static readonly Dictionary<string, string> KnownMeetingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zoom"] = "Zoom",
        ["cpthost"] = "Zoom",
        ["ms-teams"] = "Microsoft Teams",
        ["teams"] = "Microsoft Teams",
        ["discord"] = "Discord",
        ["atmgr"] = "Cisco Webex",
        ["ciscocollabhost"] = "Cisco Webex",
        ["webex"] = "Cisco Webex",
        ["slack"] = "Slack Huddle",
        ["skype"] = "Skype"
    };

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi"
    };

    private readonly Func<bool> isEnabled;
    private readonly Func<bool> isRecording;
    private readonly TimeSpan pollInterval;
    private readonly TimeSpan cooldown;
    private readonly Dictionary<string, DateTimeOffset> lastNotifiedByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private Timer? timer;
    private bool disposed;

    public MeetingAutoDetectService(
        Func<bool> isEnabled,
        Func<bool> isRecording,
        TimeSpan? pollInterval = null,
        TimeSpan? cooldown = null)
    {
        this.isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
        this.isRecording = isRecording ?? throw new ArgumentNullException(nameof(isRecording));
        this.pollInterval = pollInterval ?? TimeSpan.FromSeconds(6);
        this.cooldown = cooldown ?? TimeSpan.FromMinutes(15);
    }

    public event Action<MeetingDetectionEvent>? MeetingDetected;

    public void Start()
    {
        lock (gate)
        {
            if (disposed || timer is not null)
            {
                return;
            }

            timer = new Timer(_ => PollSafe(), null, TimeSpan.FromSeconds(5), pollInterval);
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            timer?.Dispose();
            timer = null;
        }
    }

    public MeetingDetectionEvent? ProbeOnce(DateTimeOffset? nowOverride = null)
    {
        if (!isEnabled() || isRecording())
        {
            return null;
        }

        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var active = DetectActiveMeetingApp();
        if (active is null)
        {
            return null;
        }

        lock (gate)
        {
            if (lastNotifiedByApp.TryGetValue(active.AppDisplayName, out var previous) &&
                now - previous < cooldown)
            {
                return null;
            }

            lastNotifiedByApp[active.AppDisplayName] = now;
        }

        return active;
    }

    private void PollSafe()
    {
        try
        {
            var detected = ProbeOnce();
            if (detected is not null)
            {
                MeetingDetected?.Invoke(detected);
            }
        }
        catch
        {
            // Never crash UI/recording on locked-down Core Audio environments.
        }
    }

    private static MeetingDetectionEvent? DetectActiveMeetingApp()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var defaultCapture = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            var sessions = defaultCapture.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.State != AudioSessionState.AudioSessionStateActive)
                {
                    continue;
                }

                var pid = (int)session.GetProcessID;
                if (pid <= 0 || pid == Environment.ProcessId)
                {
                    continue;
                }

                var processName = TryGetProcessName(pid);
                if (string.IsNullOrWhiteSpace(processName))
                {
                    continue;
                }

                if (KnownMeetingProcesses.TryGetValue(processName, out var displayName))
                {
                    return new MeetingDetectionEvent(displayName, processName, DateTimeOffset.UtcNow);
                }

                if (BrowserProcesses.Contains(processName))
                {
                    return new MeetingDetectionEvent("Browser Meeting (Meet / Zoom / Teams)", processName, DateTimeOffset.UtcNow);
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? TryGetProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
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
            timer?.Dispose();
            timer = null;
        }
    }
}

/// <summary>
/// "Lupa-Stop Guard": tracks continuous dual-channel silence (both Microphone
/// and System audio below threshold) during active recording and triggers once
/// the configured timeout elapses so forgotten recordings pause cleanly.
/// </summary>
public sealed class SilenceAutoPauseTracker
{
    private readonly float silenceThreshold;
    private DateTimeOffset? silenceStartedAt;
    private bool triggeredForCurrentSpan;

    public SilenceAutoPauseTracker(float silenceThreshold = 0.015f)
    {
        this.silenceThreshold = Math.Clamp(silenceThreshold, 0.001f, 0.25f);
    }

    public void Reset()
    {
        silenceStartedAt = null;
        triggeredForCurrentSpan = false;
    }

    public bool Update(
        float microphoneLevel,
        float systemLevel,
        TimeSpan autoPauseAfter,
        DateTimeOffset now,
        out TimeSpan continuousSilenceDuration)
    {
        continuousSilenceDuration = TimeSpan.Zero;
        if (autoPauseAfter <= TimeSpan.Zero)
        {
            Reset();
            return false;
        }

        var peak = Math.Max(microphoneLevel, systemLevel);
        if (peak >= silenceThreshold)
        {
            Reset();
            return false;
        }

        silenceStartedAt ??= now;
        continuousSilenceDuration = now - silenceStartedAt.Value;
        if (!triggeredForCurrentSpan && continuousSilenceDuration >= autoPauseAfter)
        {
            triggeredForCurrentSpan = true;
            return true;
        }

        return false;
    }
}
