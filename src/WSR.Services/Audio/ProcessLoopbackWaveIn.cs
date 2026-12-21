using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WSR.Services.Audio;

public sealed record RunningAudioAppInfo(string ProcessName, string DisplayName, int ProcessId)
{
    public static RunningAudioAppInfo AllSystemAudio { get; } = new("", "All System Audio (Default)", 0);
    public override string ToString() => DisplayName;
}

public static class AudioAppProcessCatalog
{
    private static readonly HashSet<string> PriorityMeetingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Zoom", "ms-teams", "Teams", "chrome", "msedge", "firefox", "brave", "Discord", "slack", "CiscoCollabHost", "webexmta", "obs64", "Spotify"
    };

    public static IReadOnlyList<RunningAudioAppInfo> GetRunningAudioApps()
    {
        var results = new List<RunningAudioAppInfo> { RunningAudioAppInfo.AllSystemAudio };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var candidates = new List<(string ProcessName, string Display, int Pid, bool IsPriority)>();
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var name = process.ProcessName;
                    if (string.IsNullOrWhiteSpace(name) ||
                        name.Equals("WSR.Windows", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("WSR.Worker", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isPriority = PriorityMeetingProcesses.Contains(name);
                    var hasWindow = process.MainWindowHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(process.MainWindowTitle);
                    if (!isPriority && !hasWindow)
                    {
                        continue;
                    }

                    if (!seen.Add(name))
                    {
                        continue;
                    }

                    var friendly = FriendlyAppName(name, process.MainWindowTitle);
                    candidates.Add((name, friendly, process.Id, isPriority));
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }

            foreach (var item in candidates
                         .OrderByDescending(c => c.IsPriority)
                         .ThenBy(c => c.Display, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new RunningAudioAppInfo(item.ProcessName, item.Display, item.Pid));
            }
        }
        catch
        {
        }

        return results;
    }

    public static int? ResolveProcessId(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        try
        {
            var matches = Process.GetProcessesByName(processName.Trim());
            try
            {
                // Prefer the root/windowed process in the tree so INCLUDE_TARGET_PROCESS_TREE captures child audio renderers too.
                var preferred = matches
                    .OrderByDescending(p => p.MainWindowHandle != IntPtr.Zero)
                    .ThenBy(p => p.Id)
                    .FirstOrDefault();
                return preferred?.Id;
            }
            finally
            {
                foreach (var p in matches)
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            return null;
        }
    }

    private static string FriendlyAppName(string processName, string windowTitle) => processName.ToLowerInvariant() switch
    {
        "zoom" => "Zoom",
        "ms-teams" or "teams" => "Microsoft Teams",
        "chrome" => "Google Chrome",
        "msedge" => "Microsoft Edge",
        "firefox" => "Mozilla Firefox",
        "brave" => "Brave Browser",
        "discord" => "Discord",
        "slack" => "Slack",
        "spotify" => "Spotify",
        _ => string.IsNullOrWhiteSpace(windowTitle)
            ? processName
            : $"{processName} ({(windowTitle.Length > 32 ? windowTitle[..32] + "…" : windowTitle)})"
    };
}

/// <summary>
/// Windows 10 2004+ (Build 20348+) / Windows 11 WASAPI Process Loopback capture
/// implementing NAudio's IWaveIn. Captures audio exclusively from the target
/// process tree (e.g. Zoom, Teams, Chrome) while ignoring all other Windows
/// notifications, music players, and system pings.
/// </summary>
public sealed class ProcessLoopbackWaveIn : IWaveIn
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const int AudioClientActivationTypeProcessLoopback = 1;
    private const int ProcessLoopbackModeIncludeTargetProcessTree = 0;
    private const uint AudClntStreamFlagsLoopback = 0x00020000;
    private const uint AudClntStreamFlagsAutoConvertPcm = 0x80000000;
    private const uint AudClntStreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint AudClntBufferFlagsSilent = 0x00000002;
    private const int AudClntShareModeShared = 0;
    private const int VtBlob = 65;

    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private readonly int targetProcessId;
    private readonly CancellationTokenSource stopCts = new();
    private Thread? captureThread;
    private volatile bool isRecording;
    private bool disposed;

    public ProcessLoopbackWaveIn(int targetProcessId, WaveFormat? format = null)
    {
        if (targetProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetProcessId));
        }

        if (!IsSupportedOnCurrentOs())
        {
            throw new PlatformNotSupportedException("Per-app WASAPI process loopback requires Windows 10 Build 20348 or Windows 11.");
        }

        this.targetProcessId = targetProcessId;
        WaveFormat = format ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    }

    public static bool IsSupportedOnCurrentOs() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public WaveFormat WaveFormat { get; set; }

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (isRecording)
        {
            throw new InvalidOperationException("Process loopback capture is already running.");
        }

        using var ready = new ManualResetEventSlim(false);
        Exception? startupError = null;
        isRecording = true;

        captureThread = new Thread(() => CaptureLoop(ready, ref startupError))
        {
            IsBackground = true,
            Name = $"WSR-ProcessLoopback-{targetProcessId}"
        };
        captureThread.SetApartmentState(ApartmentState.MTA);
        captureThread.Start();

        if (!ready.Wait(TimeSpan.FromSeconds(5)))
        {
            stopCts.Cancel();
            isRecording = false;
            throw new TimeoutException("Timed out initializing per-app WASAPI process loopback.");
        }

        if (startupError is not null)
        {
            isRecording = false;
            throw new InvalidOperationException($"Per-app audio capture initialization failed: {startupError.Message}", startupError);
        }
    }

    public void StopRecording()
    {
        isRecording = false;
        try
        {
            stopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        StopRecording();
        try
        {
            captureThread?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        stopCts.Dispose();
    }

    private void CaptureLoop(ManualResetEventSlim ready, ref Exception? startupError)
    {
        IAudioClientNative? audioClient = null;
        IAudioCaptureClientNative? captureClient = null;
        Exception? stopException = null;
        var started = false;

        try
        {
            audioClient = ActivateProcessLoopbackClient(targetProcessId);

            var format = WaveFormat;
            var formatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatExtensibleRaw>());
            try
            {
                var raw = WaveFormatExtensibleRaw.FromWaveFormat(format);
                Marshal.StructureToPtr(raw, formatPtr, false);
                var flags = AudClntStreamFlagsLoopback | AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality;
                var hr = audioClient.Initialize(
                    AudClntShareModeShared,
                    flags,
                    bufferDuration100Ns: 1_000_000, // 100 ms
                    periodicity100Ns: 0,
                    formatPtr,
                    Guid.Empty);
                Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(formatPtr);
            }

            var capIid = IidIAudioCaptureClient;
            Marshal.ThrowExceptionForHR(audioClient.GetService(ref capIid, out var capObj));
            captureClient = (IAudioCaptureClientNative)capObj;

            Marshal.ThrowExceptionForHR(audioClient.Start());
            started = true;
            ready.Set();

            var bytesPerFrame = WaveFormat.BlockAlign;
            var silenceBuffer = new byte[WaveFormat.AverageBytesPerSecond / 20];
            while (!stopCts.IsCancellationRequested && isRecording)
            {
                var hrNext = captureClient.GetNextPacketSize(out var packetFrames);
                if (hrNext < 0)
                {
                    Marshal.ThrowExceptionForHR(hrNext);
                }

                if (packetFrames == 0)
                {
                    Thread.Sleep(10);
                    continue;
                }

                while (packetFrames > 0 && !stopCts.IsCancellationRequested && isRecording)
                {
                    var hrGet = captureClient.GetBuffer(
                        out var dataPtr,
                        out var numFrames,
                        out var flags,
                        out _,
                        out _);
                    if (hrGet < 0)
                    {
                        Marshal.ThrowExceptionForHR(hrGet);
                    }

                    try
                    {
                        var byteCount = checked((int)numFrames * bytesPerFrame);
                        if (byteCount > 0)
                        {
                            byte[] managed;
                            if ((flags & AudClntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero)
                            {
                                managed = byteCount <= silenceBuffer.Length ? silenceBuffer : new byte[byteCount];
                                Array.Clear(managed, 0, byteCount);
                            }
                            else
                            {
                                managed = new byte[byteCount];
                                Marshal.Copy(dataPtr, managed, 0, byteCount);
                            }

                            DataAvailable?.Invoke(this, new WaveInEventArgs(managed, byteCount));
                        }
                    }
                    finally
                    {
                        _ = captureClient.ReleaseBuffer(numFrames);
                    }

                    hrNext = captureClient.GetNextPacketSize(out packetFrames);
                    if (hrNext < 0)
                    {
                        Marshal.ThrowExceptionForHR(hrNext);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!started)
            {
                startupError = ex;
                ready.Set();
                return;
            }

            stopException = ex;
        }
        finally
        {
            isRecording = false;
            if (started && audioClient is not null)
            {
                try { _ = audioClient.Stop(); } catch { }
            }

            if (captureClient is not null)
            {
                try { Marshal.ReleaseComObject(captureClient); } catch { }
            }

            if (audioClient is not null)
            {
                try { Marshal.ReleaseComObject(audioClient); } catch { }
            }

            if (started)
            {
                RecordingStopped?.Invoke(this, new StoppedEventArgs(stopException));
            }
        }
    }

    private static IAudioClientNative ActivateProcessLoopbackClient(int processId)
    {
        var activation = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = ProcessLoopbackModeIncludeTargetProcessTree
            }
        };

        var blobSize = Marshal.SizeOf<AudioClientActivationParams>();
        var blobPtr = Marshal.AllocHGlobal(blobSize);
        try
        {
            Marshal.StructureToPtr(activation, blobPtr, false);
            var propVariant = new PropVariantBlob
            {
                Vt = VtBlob,
                Size = (uint)blobSize,
                Data = blobPtr
            };

            var handler = new ActivateCompletionHandler();
            var iid = IidIAudioClient;
            var hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iid,
                ref propVariant,
                handler,
                out var operation);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                return handler.WaitForClient(TimeSpan.FromSeconds(4));
            }
            finally
            {
                if (operation is not null)
                {
                    Marshal.ReleaseComObject(operation);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PropVariantBlob activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        [MarshalAs(UnmanagedType.IUnknown)] out object? activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint Size;
        [FieldOffset(16)] public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensibleRaw
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;

        public static WaveFormatExtensibleRaw FromWaveFormat(WaveFormat fmt) => new()
        {
            FormatTag = (ushort)fmt.Encoding,
            Channels = (ushort)fmt.Channels,
            SamplesPerSec = (uint)fmt.SampleRate,
            AvgBytesPerSec = (uint)fmt.AverageBytesPerSecond,
            BlockAlign = (ushort)fmt.BlockAlign,
            BitsPerSample = (ushort)fmt.BitsPerSample,
            ExtraSize = 0
        };
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClientNative
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long bufferDuration100Ns, long periodicity100Ns, IntPtr format, [In] Guid audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClientNative
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint numFramesToRead, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);
        [PreserveSig]
        int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivateCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly ManualResetEventSlim done = new(false);
        private int resultHr;
        private object? activated;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                _ = activateOperation.GetActivateResult(out resultHr, out activated);
            }
            catch (Exception ex)
            {
                resultHr = ex.HResult;
            }
            finally
            {
                done.Set();
            }

            return 0;
        }

        public IAudioClientNative WaitForClient(TimeSpan timeout)
        {
            if (!done.Wait(timeout))
            {
                throw new TimeoutException("ActivateAudioInterfaceAsync did not complete in time.");
            }

            Marshal.ThrowExceptionForHR(resultHr);
            return activated as IAudioClientNative
                ?? throw new InvalidOperationException("Activated audio interface did not implement IAudioClient.");
        }
    }
}
