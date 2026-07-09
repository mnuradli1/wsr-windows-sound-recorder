using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.CoreAudioApi;
using WSR.Core.Models;

namespace WSR.Services.Audio;

public sealed class WindowsAudioRecorder : IAudioRecorder, IDisposable
{
    private readonly List<CaptureSession> sessions = [];
    private readonly List<string> temporaryMixPaths = [];
    private string? outputPath;
    private bool mixAfterStop;

    public bool IsRecording { get; private set; }
    public event Action<float>? LevelUpdated;
    public event Action<AudioSignalChannel, float>? SourceLevelUpdated;

    public Task StartAsync(AudioSource source, string outputPath, AudioCaptureOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (IsRecording)
        {
            throw new InvalidOperationException("A recording is already running.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        DeleteIfExists(outputPath);
        this.outputPath = outputPath;
        mixAfterStop = false;
        temporaryMixPaths.Clear();

        switch (source)
        {
            case AudioSource.Microphone:
                sessions.Add(StartMicrophone(outputPath, options));
                break;
            case AudioSource.System:
                sessions.Add(StartSystemLoopback(outputPath, options));
                break;
            case AudioSource.MicAndSystem:
                StartMicAndSystem(outputPath, options);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(source), source, null);
        }

        IsRecording = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRecording)
        {
            return Task.CompletedTask;
        }

        foreach (var session in sessions)
        {
            session.Stop();
        }

        sessions.Clear();

        if (mixAfterStop && outputPath is not null)
        {
            MixToSingleWave(temporaryMixPaths, outputPath);
            foreach (var path in temporaryMixPaths)
            {
                DeleteIfExists(path);
            }
        }

        IsRecording = false;
        LevelUpdated?.Invoke(0);
        SourceLevelUpdated?.Invoke(AudioSignalChannel.Microphone, 0);
        SourceLevelUpdated?.Invoke(AudioSignalChannel.System, 0);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var session in sessions)
        {
            session.Dispose();
        }

        sessions.Clear();
    }

    private void StartMicAndSystem(string outputPath, AudioCaptureOptions? options)
    {
        mixAfterStop = true;
        var baseName = Path.GetFileNameWithoutExtension(outputPath);
        var folder = Path.GetDirectoryName(outputPath) ?? ".";
        var micPath = Path.Combine(folder, $".{baseName}-mic-{Guid.NewGuid():N}.wav");
        var systemPath = Path.Combine(folder, $".{baseName}-system-{Guid.NewGuid():N}.wav");
        var failures = new List<Exception>();

        TryStartCapture(() => StartSystemLoopback(systemPath, options), systemPath, failures);
        TryStartCapture(() => StartMicrophone(micPath, options), micPath, failures);

        if (temporaryMixPaths.Count == 0)
        {
            throw new InvalidOperationException(
                $"Could not start microphone or system recording: {string.Join("; ", failures.Select(failure => failure.Message))}");
        }
    }

    private void TryStartCapture(Func<CaptureSession> startCapture, string path, List<Exception> failures)
    {
        try
        {
            sessions.Add(startCapture());
            temporaryMixPaths.Add(path);
        }
        catch (Exception ex)
        {
            DeleteIfExists(path);
            failures.Add(ex);
        }
    }

    private CaptureSession StartMicrophone(string path, AudioCaptureOptions? options)
    {
        var capture = new WaveInEvent
        {
            WaveFormat = new WaveFormat(48000, 16, 1)
        };
        if (int.TryParse(options?.MicrophoneDeviceId, out var deviceNumber))
        {
            capture.DeviceNumber = deviceNumber;
        }

        var session = new CaptureSession(path, capture, AudioSignalChannel.Microphone);
        session.LevelUpdated += PublishLevel;
        try
        {
            capture.StartRecording();
        }
        catch
        {
            session.Dispose();
            throw;
        }

        return session;
    }

    private CaptureSession StartSystemLoopback(string path, AudioCaptureOptions? options)
    {
        WasapiLoopbackCapture capture;
        if (!string.IsNullOrWhiteSpace(options?.SystemDeviceId))
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(options.SystemDeviceId);
            capture = new WasapiLoopbackCapture(device);
        }
        else
        {
            capture = new WasapiLoopbackCapture();
        }

        var session = new CaptureSession(path, capture, AudioSignalChannel.System);
        session.LevelUpdated += PublishLevel;
        try
        {
            capture.StartRecording();
        }
        catch
        {
            session.Dispose();
            throw;
        }

        return session;
    }

    private void PublishLevel(AudioSignalChannel channel, float level)
    {
        LevelUpdated?.Invoke(level);
        SourceLevelUpdated?.Invoke(channel, level);
    }

    private static void MixToSingleWave(IReadOnlyList<string> inputs, string outputPath)
    {
        var readers = new List<AudioFileReader>();
        try
        {
            foreach (var input in inputs.Where(File.Exists))
            {
                readers.Add(new AudioFileReader(input));
            }

            if (readers.Count == 0)
            {
                throw new InvalidOperationException("No captured audio tracks were available to mix.");
            }

            var sampleRate = readers.Max(reader => reader.WaveFormat.SampleRate);
            var providers = readers
                .Select(reader => ToStereoSampleProvider(reader, sampleRate))
                .ToList();
            var mixer = new MixingSampleProvider(providers)
            {
                ReadFully = false
            };
            DeleteIfExists(outputPath);
            WaveFileWriter.CreateWaveFile16(outputPath, mixer);
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }
        }
    }

    private static ISampleProvider ToStereoSampleProvider(AudioFileReader reader, int sampleRate)
    {
        ISampleProvider provider = reader;
        if (provider.WaveFormat.Channels == 1)
        {
            provider = new MonoToStereoSampleProvider(provider);
        }
        else if (provider.WaveFormat.Channels > 2)
        {
            provider = new MultiplexingSampleProvider([provider], 2);
        }

        if (provider.WaveFormat.SampleRate != sampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, sampleRate);
        }

        return provider;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed class CaptureSession : IDisposable
    {
        private readonly IWaveIn capture;
        private readonly WaveFileWriter writer;
        private readonly object gate = new();
        private readonly AudioSignalChannel channel;
        private bool disposed;

        public CaptureSession(string path, IWaveIn capture, AudioSignalChannel channel)
        {
            this.capture = capture;
            this.channel = channel;
            writer = new WaveFileWriter(path, capture.WaveFormat);
            capture.DataAvailable += OnDataAvailable;
        }

        public event Action<AudioSignalChannel, float>? LevelUpdated;

        public void Stop()
        {
            capture.StopRecording();
            Dispose();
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
                capture.DataAvailable -= OnDataAvailable;
                capture.Dispose();
                writer.Dispose();
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs args)
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                writer.Write(args.Buffer, 0, args.BytesRecorded);
                writer.Flush();
            }

            LevelUpdated?.Invoke(channel, NormalizedLevel(args.Buffer, args.BytesRecorded, writer.WaveFormat));
        }
    }

    private static float NormalizedLevel(byte[] buffer, int bytesRecorded, WaveFormat waveFormat)
    {
        if (bytesRecorded <= 0)
        {
            return 0;
        }

        if (waveFormat.Encoding == WaveFormatEncoding.IeeeFloat && waveFormat.BitsPerSample == 32)
        {
            var max = 0f;
            for (var index = 0; index + 3 < bytesRecorded; index += 4)
            {
                max = Math.Max(max, Math.Abs(BitConverter.ToSingle(buffer, index)));
            }

            return Math.Clamp(max, 0, 1);
        }

        if (waveFormat.BitsPerSample == 16)
        {
            var max = 0f;
            for (var index = 0; index + 1 < bytesRecorded; index += 2)
            {
                var sample = BitConverter.ToInt16(buffer, index) / 32768f;
                max = Math.Max(max, Math.Abs(sample));
            }

            return Math.Clamp(max, 0, 1);
        }

        return 0;
    }
}
