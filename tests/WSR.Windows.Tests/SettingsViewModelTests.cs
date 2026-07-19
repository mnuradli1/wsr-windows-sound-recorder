using System.IO;
using System.Text.Json;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class SettingsViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-settings-view-model-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Constructor_ProjectsSettingsDevicesAppearanceAndRememberedCredential()
    {
        var settings = ValidSettings();
        settings.ThemePreference = AppThemePreference.Dark;
        settings.LanguagePreference = AppLanguagePreference.Indonesian;
        settings.Provider = AIProvider.OpenAI;
        settings.SelectedSource = AudioSource.MicAndSystem;
        settings.RememberApiKeys = true;
        settings.MicrophoneDeviceId = "mic-2";
        settings.SystemDeviceId = "system-2";
        var store = new FakeSettingsStore(settings);
        var credentials = new FakeCredentialStore();
        credentials.Keys[AIProvider.OpenAI] = "remembered-secret";
        var environment = new FakeApiKeyEnvironment();
        var appearance = new FakeAppearanceService();

        var viewModel = CreateViewModel(store, credentials, environment, appearance);

        Assert.Equal(AppThemePreference.Dark, viewModel.SelectedTheme);
        Assert.Equal(AppLanguagePreference.Indonesian, viewModel.SelectedLanguage);
        Assert.Equal(AIProvider.OpenAI, viewModel.SelectedProvider);
        Assert.Equal(AudioSource.MicAndSystem, viewModel.SelectedSource);
        Assert.Equal("mic-2", viewModel.SelectedMicrophoneDevice?.Id);
        Assert.Equal("system-2", viewModel.SelectedSystemDevice?.Id);
        Assert.Equal("remembered-secret", environment.ReadApiKey(AIProvider.OpenAI));
        Assert.True(viewModel.HasApiKeyForSelectedProvider);
        Assert.Equal("", viewModel.ApiKeyDraft);
        Assert.Equal(AppThemePreference.Dark, Assert.Single(appearance.ThemeCalls));
        Assert.Equal(AppLanguagePreference.Indonesian, Assert.Single(appearance.LanguageCalls));
        Assert.Equal(0, store.SaveCount);
        Assert.DoesNotContain(
            "remembered-secret",
            JsonSerializer.Serialize(store.Load()),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeferredDeviceLoad_UsesSafeDefaultsThenEnumeratesOffConstructorPath()
    {
        var catalog = new FakeAudioDeviceCatalog();
        var viewModel = new SettingsViewModel(
            new FakeSettingsStore(ValidSettings()),
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            new FakeAppearanceService(),
            catalog,
            () => Path.Combine(root, "default library"),
            deferAudioDeviceLoad: true);

        Assert.Equal(0, catalog.MicrophoneQueryCount);
        Assert.Equal(0, catalog.SystemOutputQueryCount);
        Assert.Equal(0, catalog.ReadinessQueryCount);
        Assert.False(viewModel.IsAudioDevicesInitialized);
        Assert.False(viewModel.CanRecordSelectedSource);
        Assert.Equal("", Assert.Single(viewModel.MicrophoneDevices).Id);
        Assert.Equal("", Assert.Single(viewModel.SystemDevices).Id);

        await viewModel.InitializeAudioDevicesAsync();

        Assert.True(viewModel.IsAudioDevicesInitialized);
        Assert.False(viewModel.IsAudioDevicesInitializing);
        Assert.Equal(1, catalog.MicrophoneQueryCount);
        Assert.Equal(1, catalog.SystemOutputQueryCount);
        Assert.Equal(1, catalog.ReadinessQueryCount);
        Assert.Equal("mic-1", viewModel.SelectedMicrophoneDevice?.Id);
        Assert.Equal("system-1", viewModel.SelectedSystemDevice?.Id);
        Assert.True(viewModel.CanRecordSelectedSource);
    }

    [Fact]
    public void SettingChanges_ArePersistedAndRuntimeAppearanceIsApplied()
    {
        var store = new FakeSettingsStore(ValidSettings());
        var appearance = new FakeAppearanceService();
        var viewModel = CreateViewModel(
            store,
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            appearance);

        viewModel.SelectedTheme = AppThemePreference.Dark;
        viewModel.SelectedLanguage = AppLanguagePreference.Indonesian;
        viewModel.SelectedProvider = AIProvider.OpenAI;
        viewModel.SelectedSource = AudioSource.MicAndSystem;
        viewModel.SelectedMicrophoneDevice = viewModel.MicrophoneDevices.Single(device => device.Id == "mic-2");
        viewModel.SelectedSystemDevice = viewModel.SystemDevices.Single(device => device.Id == "system-2");
        viewModel.EnableSilenceDetection = true;
        viewModel.CompressAudioBeforeUpload = false;
        viewModel.AutoNameRecordings = false;
        viewModel.EnableGlobalHotkey = false;
        viewModel.MinimizeToTray = false;

        var persisted = Assert.IsType<AppSettings>(store.LastSaved);
        Assert.Equal(AppThemePreference.Dark, persisted.ThemePreference);
        Assert.Equal(AppLanguagePreference.Indonesian, persisted.LanguagePreference);
        Assert.Equal(AIProvider.OpenAI, persisted.Provider);
        Assert.Equal(AudioSource.MicAndSystem, persisted.SelectedSource);
        Assert.Equal("mic-2", persisted.MicrophoneDeviceId);
        Assert.Equal("system-2", persisted.SystemDeviceId);
        Assert.True(persisted.EnableSilenceDetection);
        Assert.False(persisted.CompressAudioBeforeUpload);
        Assert.False(persisted.AutoNameRecordings);
        Assert.False(persisted.EnableGlobalHotkey);
        Assert.False(persisted.MinimizeToTray);
        Assert.Equal(AppThemePreference.Dark, appearance.ThemeCalls[^1]);
        Assert.Equal(AppLanguagePreference.Indonesian, appearance.LanguageCalls[^1]);
        Assert.True(store.SaveCount >= 11);
    }

    [Fact]
    public void ApplyAndRemember_AreSessionScopedUntilRememberIsEnabled()
    {
        var store = new FakeSettingsStore(ValidSettings());
        var credentials = new FakeCredentialStore();
        var environment = new FakeApiKeyEnvironment();
        var viewModel = CreateViewModel(store, credentials, environment, new FakeAppearanceService());
        const string secret = "session-only-secret";

        viewModel.ApiKeyDraft = secret;
        Assert.True(viewModel.ApplySessionKeyCommand.CanExecute(null));
        viewModel.ApplySessionKeyCommand.Execute(null);

        Assert.Equal(secret, environment.ReadApiKey(AIProvider.ElevenLabs));
        Assert.False(credentials.Keys.ContainsKey(AIProvider.ElevenLabs));
        Assert.Contains(AIProvider.ElevenLabs, credentials.Deletes);
        Assert.Equal("", viewModel.ApiKeyDraft);
        Assert.True(viewModel.HasApiKeyForSelectedProvider);

        viewModel.RememberApiKeys = true;
        Assert.Equal(secret, credentials.Keys[AIProvider.ElevenLabs]);

        viewModel.RememberApiKeys = false;
        Assert.False(credentials.Keys.ContainsKey(AIProvider.ElevenLabs));
        Assert.Equal(secret, environment.ReadApiKey(AIProvider.ElevenLabs));
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(store.LastSaved), StringComparison.Ordinal);
    }

    [Fact]
    public void RememberApiKeys_CredentialFailureRollsBackToggleAndPersistentSetting()
    {
        var store = new FakeSettingsStore(ValidSettings());
        var credentials = new FakeCredentialStore();
        var environment = new FakeApiKeyEnvironment();
        var viewModel = CreateViewModel(store, credentials, environment, new FakeAppearanceService());
        viewModel.ApiKeyDraft = "session-secret";
        viewModel.ApplySessionKeyCommand.Execute(null);
        credentials.FailWrites.Add(AIProvider.ElevenLabs);

        viewModel.RememberApiKeys = true;

        Assert.False(viewModel.RememberApiKeys);
        Assert.False(store.LastSaved?.RememberApiKeys ?? false);
        Assert.False(credentials.Keys.ContainsKey(AIProvider.ElevenLabs));
        Assert.Equal("session-secret", environment.ReadApiKey(AIProvider.ElevenLabs));
        Assert.True(viewModel.HasError);
    }

    [Fact]
    public void ApplySessionKey_CredentialWriteFailureLeavesPreviousSessionAndCredentialUntouched()
    {
        var settings = ValidSettings();
        settings.RememberApiKeys = true;
        var credentials = new FakeCredentialStore();
        credentials.Keys[AIProvider.ElevenLabs] = "previous-secret";
        var environment = new FakeApiKeyEnvironment();
        var viewModel = CreateViewModel(
            new FakeSettingsStore(settings),
            credentials,
            environment,
            new FakeAppearanceService());
        credentials.FailWrites.Add(AIProvider.ElevenLabs);
        viewModel.ApiKeyDraft = "replacement-secret";

        viewModel.ApplySessionKeyCommand.Execute(null);

        Assert.Equal("previous-secret", credentials.Keys[AIProvider.ElevenLabs]);
        Assert.Equal("previous-secret", environment.ReadApiKey(AIProvider.ElevenLabs));
        Assert.True(viewModel.HasError);
    }

    [Fact]
    public void ApplySessionKey_CredentialDeleteFailureDoesNotReplaceSessionKey()
    {
        var credentials = new FakeCredentialStore();
        credentials.Keys[AIProvider.ElevenLabs] = "remembered-secret";
        var environment = new FakeApiKeyEnvironment();
        environment.SetApiKey(AIProvider.ElevenLabs, "previous-session-secret");
        var viewModel = CreateViewModel(
            new FakeSettingsStore(ValidSettings()),
            credentials,
            environment,
            new FakeAppearanceService());
        credentials.FailDeletes.Add(AIProvider.ElevenLabs);
        viewModel.ApiKeyDraft = "replacement-secret";

        viewModel.ApplySessionKeyCommand.Execute(null);

        Assert.Equal("remembered-secret", credentials.Keys[AIProvider.ElevenLabs]);
        Assert.Equal("previous-session-secret", environment.ReadApiKey(AIProvider.ElevenLabs));
        Assert.True(viewModel.HasError);
    }

    [Fact]
    public void ApplySessionKey_RuntimeActivationFailureRestoresPreviousCredentialAndSession()
    {
        var settings = ValidSettings();
        settings.RememberApiKeys = true;
        var credentials = new FakeCredentialStore();
        credentials.Keys[AIProvider.ElevenLabs] = "previous-secret";
        var environment = new FakeApiKeyEnvironment();
        var viewModel = CreateViewModel(
            new FakeSettingsStore(settings),
            credentials,
            environment,
            new FakeAppearanceService());
        environment.FailingValue = "replacement-secret";
        viewModel.ApiKeyDraft = "replacement-secret";

        viewModel.ApplySessionKeyCommand.Execute(null);

        Assert.Equal("previous-secret", credentials.Keys[AIProvider.ElevenLabs]);
        Assert.Equal("previous-secret", environment.ReadApiKey(AIProvider.ElevenLabs));
        Assert.True(viewModel.HasError);
    }

    [Fact]
    public void ForgetSelectedProviderKey_ClearsCredentialAndSessionCopies()
    {
        var settings = ValidSettings();
        settings.RememberApiKeys = true;
        settings.Provider = AIProvider.OpenAI;
        var credentials = new FakeCredentialStore();
        credentials.Keys[AIProvider.OpenAI] = "secret";
        var environment = new FakeApiKeyEnvironment();
        var viewModel = CreateViewModel(
            new FakeSettingsStore(settings),
            credentials,
            environment,
            new FakeAppearanceService());

        Assert.True(viewModel.HasApiKeyForSelectedProvider);
        viewModel.ForgetSelectedProviderKeyCommand.Execute(null);

        Assert.Null(environment.ReadApiKey(AIProvider.OpenAI));
        Assert.False(credentials.Keys.ContainsKey(AIProvider.OpenAI));
        Assert.False(viewModel.HasApiKeyForSelectedProvider);
        Assert.Equal("OpenAI key removed", viewModel.StatusMessage);
    }

    [Fact]
    public void FolderChange_IsRequestedThenCommittedOnlyAfterCoordinatorSuccess()
    {
        var store = new FakeSettingsStore(ValidSettings());
        var viewModel = CreateViewModel(
            store,
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            new FakeAppearanceService());
        var original = viewModel.RecordingsFolderPath;
        RecordingsFolderChangeRequestedEventArgs? request = null;
        viewModel.RecordingsFolderChangeRequested += (_, args) => request = args;

        viewModel.RequestRecordingsFolderChangeCommand.Execute(null);

        Assert.NotNull(request);
        Assert.Equal(original, request.CurrentFolderPath);
        Assert.Equal(original, viewModel.RecordingsFolderPath);
        Assert.Equal(0, store.SaveCount);

        var replacement = Path.Combine(root, "replacement library");
        viewModel.CommitRecordingsFolderChange(replacement);

        Assert.Equal(Path.GetFullPath(replacement), viewModel.RecordingsFolderPath);
        Assert.Equal(Path.GetFullPath(replacement), store.LastSaved?.RecordingsFolderPath);
        Assert.Equal(1, store.SaveCount);
    }

    [Fact]
    public void ApiKey_IsNeverWrittenToRealSettingsFile()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json");
        var store = new AppSettingsStore(path);
        store.Save(ValidSettings());
        var viewModel = CreateViewModel(
            store,
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            new FakeAppearanceService());
        const string secret = "do-not-persist-this-secret";

        viewModel.ApiKeyDraft = secret;
        viewModel.ApplySessionKeyCommand.Execute(null);
        viewModel.EnableGlobalHotkey = false;

        Assert.DoesNotContain(secret, File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidSourceAndMissingDevices_AreRepairedBeforePersistence()
    {
        var settings = ValidSettings();
        settings.SelectedSource = (AudioSource)999;
        settings.MicrophoneDeviceId = "disconnected-mic";
        settings.SystemDeviceId = "disconnected-output";
        var store = new FakeSettingsStore(settings);

        var viewModel = CreateViewModel(
            store,
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            new FakeAppearanceService());

        Assert.Equal(AudioSource.Microphone, viewModel.SelectedSource);
        Assert.Equal("mic-1", viewModel.SelectedMicrophoneDevice?.Id);
        Assert.Equal("system-1", viewModel.SelectedSystemDevice?.Id);
        Assert.Equal(AudioSource.Microphone, store.LastSaved?.SelectedSource);
        Assert.Equal("mic-1", store.LastSaved?.MicrophoneDeviceId);
        Assert.Equal("system-1", store.LastSaved?.SystemDeviceId);
        Assert.Equal(1, store.SaveCount);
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private SettingsViewModel CreateViewModel(
        IAppSettingsStore store,
        IApiCredentialStore credentials,
        IApiKeyEnvironment environment,
        ISettingsAppearanceService appearance)
    {
        return new SettingsViewModel(
            store,
            credentials,
            environment,
            appearance,
            new FakeAudioDeviceCatalog(),
            () => Path.Combine(root, "default library"));
    }

    private AppSettings ValidSettings()
    {
        return new AppSettings
        {
            RecordingsFolderPath = Path.Combine(root, "library"),
            SelectedSource = AudioSource.Microphone,
            MicrophoneDeviceId = "mic-1",
            SystemDeviceId = "system-1"
        };
    }

    private sealed class FakeSettingsStore(AppSettings settings) : IAppSettingsStore
    {
        private readonly AppSettings settings = Enum.IsDefined(settings.SelectedSource)
            ? Clone(settings)
            : settings;

        public int SaveCount { get; private set; }
        public AppSettings? LastSaved { get; private set; }

        public AppSettings Load() => Enum.IsDefined(settings.SelectedSource)
            ? Clone(settings)
            : settings;

        public void Save(AppSettings value)
        {
            SaveCount++;
            LastSaved = Clone(value);
        }

        private static AppSettings Clone(AppSettings value)
        {
            var json = JsonSerializer.Serialize(value);
            return JsonSerializer.Deserialize<AppSettings>(json)!;
        }
    }

    private sealed class FakeCredentialStore : IApiCredentialStore
    {
        public Dictionary<AIProvider, string> Keys { get; } = [];
        public List<AIProvider> Deletes { get; } = [];
        public HashSet<AIProvider> FailWrites { get; } = [];
        public HashSet<AIProvider> FailDeletes { get; } = [];

        public string? ReadApiKey(AIProvider provider)
        {
            return Keys.GetValueOrDefault(provider);
        }

        public void WriteApiKey(AIProvider provider, string apiKey)
        {
            if (FailWrites.Contains(provider))
            {
                throw new InvalidOperationException("Simulated credential write failure.");
            }

            Keys[provider] = apiKey;
        }

        public void DeleteApiKey(AIProvider provider)
        {
            if (FailDeletes.Contains(provider))
            {
                throw new InvalidOperationException("Simulated credential delete failure.");
            }

            Keys.Remove(provider);
            Deletes.Add(provider);
        }
    }

    private sealed class FakeApiKeyEnvironment : IApiKeyEnvironment
    {
        private readonly Dictionary<AIProvider, string> keys = [];
        public string? FailingValue { get; set; }

        public string? ReadApiKey(AIProvider provider)
        {
            return keys.GetValueOrDefault(provider);
        }

        public void SetApiKey(AIProvider provider, string? apiKey)
        {
            if (FailingValue is not null &&
                string.Equals(apiKey, FailingValue, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Simulated session activation failure.");
            }

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                keys.Remove(provider);
            }
            else
            {
                keys[provider] = apiKey;
            }
        }
    }

    private sealed class FakeAppearanceService : ISettingsAppearanceService
    {
        public List<AppThemePreference> ThemeCalls { get; } = [];
        public List<AppLanguagePreference> LanguageCalls { get; } = [];

        public void ApplyTheme(AppThemePreference preference)
        {
            ThemeCalls.Add(preference);
        }

        public void ApplyLanguage(AppLanguagePreference preference)
        {
            LanguageCalls.Add(preference);
        }
    }

    private sealed class FakeAudioDeviceCatalog : IAudioDeviceCatalog
    {
        private static readonly IReadOnlyList<AudioCaptureDevice> Microphones =
        [
            Device("mic-1", "Microphone one", AudioSignalChannel.Microphone),
            Device("mic-2", "Microphone two", AudioSignalChannel.Microphone)
        ];

        private static readonly IReadOnlyList<AudioCaptureDevice> SystemOutputs =
        [
            Device("system-1", "System one", AudioSignalChannel.System),
            Device("system-2", "System two", AudioSignalChannel.System)
        ];

        public int MicrophoneQueryCount { get; private set; }
        public int SystemOutputQueryCount { get; private set; }
        public int ReadinessQueryCount { get; private set; }

        public IReadOnlyList<AudioCaptureDevice> GetMicrophones()
        {
            MicrophoneQueryCount++;
            return Microphones;
        }

        public IReadOnlyList<AudioCaptureDevice> GetSystemOutputs()
        {
            SystemOutputQueryCount++;
            return SystemOutputs;
        }

        public AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId)
        {
            ReadinessQueryCount++;
            return AudioDeviceReadiness.Ready;
        }

        private static AudioCaptureDevice Device(
            string id,
            string name,
            AudioSignalChannel channel)
        {
            return new AudioCaptureDevice
            {
                Id = id,
                Name = name,
                Channel = channel
            };
        }
    }
}
