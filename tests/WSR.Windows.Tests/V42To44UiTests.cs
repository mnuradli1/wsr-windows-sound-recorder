using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Documents;
using System.Xml.Linq;
using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class V42To44UiTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"wsr-ui-v44-tests-{Guid.NewGuid():N}");

    [Fact]
    public void MarkdownFlowDocumentBuilder_RendersHeadingsListsAndBoldWithoutWebView2()
    {
        var markdown = "# Meeting Summary\n\n## Action Items\n- **Adli** to verify `R2` backup\n- Ship v4.4";
        FlowDocument? doc = null;

        var sta = new Thread(() => doc = MarkdownFlowDocumentBuilder.Build(markdown));
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Assert.NotNull(doc);
        Assert.True(doc!.Blocks.Count >= 3);
        Assert.IsType<Paragraph>(doc.Blocks.FirstBlock);
        Assert.Contains(doc.Blocks, b => b is List);
    }

    [Fact]
    public void DistributionChannelService_DistinguishesPortableFromManagedInstaller()
    {
        var portableDir = Path.Combine(root, "portable");
        var velopackRoot = Path.Combine(root, "velopack");
        var velopackCurrent = Path.Combine(velopackRoot, "current");
        Directory.CreateDirectory(portableDir);
        Directory.CreateDirectory(velopackCurrent);

        File.WriteAllText(Path.Combine(portableDir, ".wsr-portable"), "portable");
        File.WriteAllText(Path.Combine(velopackRoot, "Update.exe"), "stub");

        Assert.Equal(AppDistributionChannel.PortableOrWinget, DistributionChannelService.Detect(portableDir));
        Assert.False(DistributionChannelService.CanSelfUpdate(portableDir));

        Assert.Equal(AppDistributionChannel.ManagedInstaller, DistributionChannelService.Detect(velopackCurrent));
        Assert.True(DistributionChannelService.CanSelfUpdate(velopackCurrent));
    }

    [Fact]
    public void WasapiChannelMonitor_DownmixesDualChannelToCenteredMonoAndSupportsSolo()
    {
        var source = new StereoTestProvider([0.8f, 0.0f, 0.0f, 0.6f]);
        var monitor = new WasapiAudioPlaybackEngine.ChannelMonitorSampleProvider(source)
        {
            Mode = DualChannelMonitorMode.CenteredMono
        };
        var outBuf = new float[4];
        var read = monitor.Read(outBuf, 0, 4);

        Assert.Equal(4, read);
        Assert.Equal(outBuf[0], outBuf[1], precision: 4); // Frame 0 centered in both ears!
        Assert.True(outBuf[0] > 0.5f);
        Assert.Equal(outBuf[2], outBuf[3], precision: 4); // Frame 1 centered in both ears!
        Assert.True(outBuf[2] > 0.4f);

        source.Reset();
        monitor.Mode = DualChannelMonitorMode.SoloRightRemote;
        monitor.Read(outBuf, 0, 4);
        Assert.Equal(0f, outBuf[0]);
        Assert.Equal(0f, outBuf[1]);
        Assert.Equal(0.6f, outBuf[2], precision: 4);
        Assert.Equal(0.6f, outBuf[3], precision: 4);
    }

    [Fact]
    public void MainViewModel_CloudflareR2SecretsAndValidation_RespectLocalOnlyMode()
    {
        Directory.CreateDirectory(root);
        var creds = new InMemoryCredentialStore();
        using var viewModel = CreateTestMainViewModel(root, creds);

        Assert.False(viewModel.HasCloudflareR2Credentials);
        viewModel.Settings.CloudflareR2AccountId = "acc-123";
        viewModel.Settings.CloudflareR2BucketName = "wsr-backups";
        viewModel.SaveCloudflareR2Secrets("ak-test", "sk-test", "pass-123");

        Assert.True(viewModel.HasCloudflareR2Credentials);
        Assert.Equal("ak-test", creds.ReadSecret("cloudflare-r2-access-key-id"));
        Assert.Equal("sk-test", creds.ReadSecret("cloudflare-r2-secret-access-key"));
        Assert.Equal("pass-123", creds.ReadSecret("cloudflare-r2-encryption-passphrase"));

        viewModel.Settings.LocalOnlyMode = true;
#pragma warning disable xUnit1031 // Preserve WPF MediaPlayer thread affinity on the creating thread.
        viewModel.TestCloudflareR2ConnectionCommand.ExecuteAsync(null).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
        Assert.Contains("Local-Only Mode", viewModel.CloudBackupStatusText, StringComparison.OrdinalIgnoreCase);

        viewModel.ForgetCloudflareR2SecretsCommand.Execute(null);
        Assert.False(viewModel.HasCloudflareR2Credentials);
        Assert.Null(creds.ReadSecret("cloudflare-r2-access-key-id"));
    }

    [Fact]
    public void MainViewModel_WhisperModelDownloadAndDelete_UpdatesProgressAndInstallState()
    {
        Directory.CreateDirectory(root);
        var modelsDir = Path.Combine(root, "models");
        var payload = new byte[4096];
        Array.Fill(payload, (byte)0x5A);
        using var http = new HttpClient(new StubHttpHandler(payload));
        using var viewModel = CreateTestMainViewModel(root, new InMemoryCredentialStore());
        viewModel.WhisperModels = new WhisperModelManager(modelsDir, http);
        viewModel.Settings.LocalWhisperModel = "tiny";
        viewModel.RefreshWhisperModelState();

        Assert.False(viewModel.IsSelectedWhisperModelInstalled);

        viewModel.Settings.LocalOnlyMode = true;
#pragma warning disable xUnit1031 // Preserve WPF MediaPlayer thread affinity on the creating thread.
        viewModel.DownloadSelectedWhisperModelCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Assert.False(viewModel.IsSelectedWhisperModelInstalled);
        Assert.Contains("Local-Only Mode", viewModel.WhisperModelStatusText, StringComparison.OrdinalIgnoreCase);

        viewModel.Settings.LocalOnlyMode = false;
        viewModel.DownloadSelectedWhisperModelCommand.ExecuteAsync(null).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
        Assert.True(viewModel.IsSelectedWhisperModelInstalled);
        Assert.Equal(100, viewModel.WhisperDownloadProgressPercent);
        Assert.True(File.Exists(viewModel.WhisperModels.GetModelPath("tiny")));

        viewModel.DeleteSelectedWhisperModelCommand.Execute(null);
        Assert.False(viewModel.IsSelectedWhisperModelInstalled);
        Assert.False(File.Exists(viewModel.WhisperModels.GetModelPath("tiny")));
    }

    [Fact]
    public void SettingsAndMainWindowXaml_ExposeInteractiveCloudAndWhisperControls()
    {
        var repoRoot = FindRepoRoot();
        var settingsXaml = XDocument.Load(Path.Combine(repoRoot, "src", "WSR.Windows", "SettingsWindow.xaml"));
        var mainXaml = XDocument.Load(Path.Combine(repoRoot, "src", "WSR.Windows", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var settingsNames = settingsXaml.Descendants().Attributes(x + "Name").Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("WhisperModelComboBox", settingsNames);
        Assert.Contains("WhisperDownloadProgressBar", settingsNames);
        Assert.Contains("DownloadWhisperModelButton", settingsNames);
        Assert.Contains("R2AccessKeyBox", settingsNames);
        Assert.Contains("R2SecretKeyBox", settingsNames);
        Assert.Contains("R2PassphraseBox", settingsNames);
        Assert.Contains("SaveR2CredentialsButton", settingsNames);
        Assert.Contains("TestR2ConnectionButton", settingsNames);
        Assert.Contains("SyncR2NowButton", settingsNames);
        Assert.Contains("RestoreR2MissingButton", settingsNames);

        var mainNames = mainXaml.Descendants().Attributes(x + "Name").Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("AdvancedSettingsButton", mainNames);
        Assert.Contains("CaptureBookmarkButton", mainNames);

        var settingsText = File.ReadAllText(Path.Combine(repoRoot, "src", "WSR.Windows", "SettingsWindow.xaml"));
        Assert.Contains("TranscriptionProviderComboBox", settingsText, StringComparison.Ordinal);

        var mainText = File.ReadAllText(Path.Combine(repoRoot, "src", "WSR.Windows", "MainWindow.xaml"));
        Assert.Contains("RequestRenameSelectedCommand", mainText, StringComparison.Ordinal);
        Assert.Contains("Assets/wsr-icon.png", mainText, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalWhisper_DoesNotRequireApiKey_AndOpenAICompatibleAllowsLocalSummarize()
    {
        Directory.CreateDirectory(root);
        using var viewModel = CreateTestMainViewModel(root, new InMemoryCredentialStore());

        viewModel.Settings.SelectedProvider = AIProvider.LocalWhisper;
        Assert.True(viewModel.Settings.HasApiKeyForSelectedProvider);

        viewModel.Settings.SelectedTextProvider = TextAIProvider.OpenAICompatible;
        viewModel.Settings.CustomLlmEndpoint = "http://localhost:11434/v1";
        viewModel.Settings.CustomLlmModel = "llama3.2";
        Assert.True(viewModel.HasSummaryProviderReady);
    }

    [Fact]
    public void SmartPlaybackSampleProvider_BoostsQuietAudioAndSkipsSustainedSilence()
    {
        // Build 2 seconds of quiet speech (0.04) + 1.5 seconds of dead silence (0.0) + 0.5s speech
        var sr = 16000;
        var samples = new float[sr * 4];
        for (var i = 0; i < sr * 2; i++) samples[i] = 0.04f * MathF.Sin(2 * MathF.PI * 440 * i / sr);
        for (var i = sr * 3 + sr / 2; i < sr * 4; i++) samples[i] = 0.05f * MathF.Sin(2 * MathF.PI * 440 * i / sr);

        var monoSource = new MonoTestProvider(samples, sr);
        var smart = new WasapiAudioPlaybackEngine.SmartPlaybackSampleProvider(monoSource)
        {
            EnableLoudnessNormalization = true,
            EnableSkipSilence = true
        };

        var buf = new float[1600]; // 100ms chunks
        float maxOutputPeak = 0;
        while (true)
        {
            var read = smart.Read(buf, 0, buf.Length);
            if (read == 0) break;
            for (var i = 0; i < read; i++) maxOutputPeak = Math.Max(maxOutputPeak, MathF.Abs(buf[i]));
        }

        Assert.True(maxOutputPeak > 0.08f, $"Expected loudness normalization to boost quiet 0.04 signal, got {maxOutputPeak}");
        Assert.True(smart.SilenceSkippedSeconds >= 0.8, $"Expected silence skipping >= 0.8s, got {smart.SilenceSkippedSeconds}");
    }

    [Fact]
    public void SpeakerBadgeBrushConverter_AssignsDistinctColorsPerSpeaker()
    {
        var converter = new SpeakerBadgeBrushConverter();
        var me = converter.Convert("Me", typeof(System.Windows.Media.Brush), null!, System.Globalization.CultureInfo.InvariantCulture);
        var remote = converter.Convert("Remote", typeof(System.Windows.Media.Brush), null!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotNull(me);
        Assert.NotNull(remote);
        Assert.NotEqual(me, remote);
    }

    [Fact]
    public void TimeScaleSampleProvider_AcceleratesAudioAt2xAndSlowsAt075x()
    {
        var sr = 16000;
        var input = new float[sr * 2]; // 2 seconds mono
        for (var i = 0; i < input.Length; i++) input[i] = 0.4f * MathF.Sin(2 * MathF.PI * 300 * i / sr);

        var fast = new WasapiAudioPlaybackEngine.TimeScaleSampleProvider(new MonoTestProvider(input, sr)) { SpeedRatio = 2.0 };
        var fastTotal = DrainSamples(fast);
        Assert.InRange(fastTotal, sr * 0.85, sr * 1.15);

        var slow = new WasapiAudioPlaybackEngine.TimeScaleSampleProvider(new MonoTestProvider(input, sr)) { SpeedRatio = 0.75 };
        var slowTotal = DrainSamples(slow);
        Assert.InRange(slowTotal, sr * 2.4, sr * 2.9);
    }

    private static int DrainSamples(ISampleProvider provider)
    {
        var buf = new float[1024];
        var total = 0;
        while (true)
        {
            var read = provider.Read(buf, 0, buf.Length);
            if (read == 0) break;
            total += read;
        }

        return total;
    }

    private sealed class MonoTestProvider(float[] data, int sampleRate) : ISampleProvider
    {
        private int offset;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);

        public int Read(float[] buffer, int destOffset, int count)
        {
            var available = Math.Min(count, data.Length - offset);
            Array.Copy(data, offset, buffer, destOffset, available);
            offset += available;
            return available;
        }
    }

    private static MainViewModel CreateTestMainViewModel(string folder, InMemoryCredentialStore creds)
    {
        var settings = new AppSettings { RecordingsFolderPath = folder };
        return new MainViewModel(
            new StubRecorder(),
            new StubAIService(),
            new StubDeviceCatalog(),
            new InMemorySettingsStore(settings),
            creds);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "wsr-windows-sound-recorder.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed class StubHttpHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class InMemorySettingsStore(AppSettings settings) : IAppSettingsStore
    {
        public AppSettings Load() => settings;
        public void Save(AppSettings value) => settings = value;
    }

    private sealed class InMemoryCredentialStore : IApiCredentialStore
    {
        private readonly Dictionary<AIProvider, string> keys = [];
        private readonly Dictionary<string, string> secrets = new(StringComparer.OrdinalIgnoreCase);

        public string? ReadApiKey(AIProvider provider) => keys.TryGetValue(provider, out var v) ? v : null;
        public void WriteApiKey(AIProvider provider, string apiKey) => keys[provider] = apiKey;
        public void DeleteApiKey(AIProvider provider) => keys.Remove(provider);
        public string? ReadSecret(string secretName) => secrets.TryGetValue(secretName, out var v) ? v : null;
        public void WriteSecret(string secretName, string secretValue) => secrets[secretName] = secretValue;
        public void DeleteSecret(string secretName) => secrets.Remove(secretName);
    }

    private sealed class StubDeviceCatalog : IAudioDeviceCatalog
    {
        public IReadOnlyList<AudioCaptureDevice> GetMicrophones() =>
            [new AudioCaptureDevice { Id = "", Name = "Default Mic", Channel = AudioSignalChannel.Microphone }];

        public IReadOnlyList<AudioCaptureDevice> GetSystemOutputs() =>
            [new AudioCaptureDevice { Id = "", Name = "Default Speaker", Channel = AudioSignalChannel.System }];

        public AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId) => AudioDeviceReadiness.Ready;
    }

    private sealed class StubRecorder : IAudioRecorder
    {
        public bool IsRecording => false;
        public event Action<float>? LevelUpdated { add { } remove { } }
        public event Action<AudioSignalChannel, float>? SourceLevelUpdated { add { } remove { } }
        public event Action<AudioCaptureFault>? CaptureFaulted { add { } remove { } }
        public Task StartAsync(AudioSource source, string outputPath, AudioCaptureOptions? options = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubAIService : IAIService
    {
        public Task<TranscribeResponse> TranscribeAsync(string audioPath, AIProvider provider, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<SummarizeResponse> SummarizeAsync(string transcript, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> GenerateTitleAsync(string transcript, AIProvider provider, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class StereoTestProvider(float[] data) : ISampleProvider
    {
        private int offset;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);

        public void Reset() => offset = 0;

        public int Read(float[] buffer, int destOffset, int count)
        {
            var available = Math.Min(count, data.Length - offset);
            Array.Copy(data, offset, buffer, destOffset, available);
            offset += available;
            return available;
        }
    }
}
