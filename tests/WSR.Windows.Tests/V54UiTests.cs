using System.IO;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class V54UiTests
{
    [Fact]
    public void SettingsViewModel_V54Properties_PersistVocabularyPerAppAndWebhookCleanly()
    {
        var store = new InMemorySettingsStore();
        var vm = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            new FakeAppearanceService(),
            new FakeDeviceCatalog(),
            defaultRecordingsFolderPath: () => Path.GetTempPath(),
            deferAudioDeviceLoad: true);

        vm.CustomVocabulary = "Cloudflare R2, Antigravity, Budi";
        vm.TargetCaptureProcessName = "Zoom";
        vm.SummaryWebhookUrl = "https://hooks.example.com/wsr";
        vm.AutoSendSummaryWebhook = true;

        Assert.Equal("Cloudflare R2, Antigravity, Budi", store.LastSaved.CustomVocabulary);
        Assert.Equal("Zoom", store.LastSaved.TargetCaptureProcessName);
        Assert.Equal("https://hooks.example.com/wsr", store.LastSaved.SummaryWebhookUrl);
        Assert.True(store.LastSaved.AutoSendSummaryWebhook);
        Assert.NotEmpty(vm.RunningAudioApps);
        Assert.Equal("", vm.RunningAudioApps[0].ProcessName);
    }

    [Fact]
    public void LocalizationService_ResolvesAllV54KeysInEnglishAndIndonesian()
    {
        var keys = new[]
        {
            "SettingsTabGeneral",
            "SettingsTabAudio",
            "SettingsTabAiPrivacy",
            "SettingsTabStorageCloud",
            "SettingsDone",
            "HybridNotesTitle",
            "HybridNotesHint",
            "LiveScratchpadTitle",
            "SaveNotes",
            "CopyForChat",
            "EmailDraft",
            "SendWebhook",
            "ExportClipLabel",
            "VoiceClarityLabel",
            "RegenerateSummaryLabel",
            "CustomVocabularyTitle",
            "CustomVocabularyHint",
            "PerAppCaptureTitle",
            "PerAppCaptureHint",
            "WebhookAutomationTitle",
            "CalendarIntegrationTitle",
            "TestConnectionLabel",
            "SyncNowLabel",
            "RefreshAppsLabel"
        };

        LocalizationService.Current.Apply(AppLanguagePreference.English);
        foreach (var key in keys)
        {
            var en = LocalizationService.Current.Get(key);
            Assert.False(string.IsNullOrWhiteSpace(en), $"EN key '{key}' is empty");
            Assert.DoesNotContain($"[{key}]", en, StringComparison.Ordinal);
        }

        LocalizationService.Current.Apply(AppLanguagePreference.Indonesian);
        foreach (var key in keys)
        {
            var id = LocalizationService.Current.Get(key);
            Assert.False(string.IsNullOrWhiteSpace(id), $"ID key '{key}' is empty");
            Assert.DoesNotContain($"[{key}]", id, StringComparison.Ordinal);
        }

        LocalizationService.Current.Apply(AppLanguagePreference.System);
    }

    private sealed class InMemorySettingsStore : IAppSettingsStore
    {
        public AppSettings LastSaved { get; private set; } = new();
        public AppSettings Load() => LastSaved;
        public void Save(AppSettings settings) => LastSaved = settings;
    }

    private sealed class FakeCredentialStore : IApiCredentialStore
    {
        public string? ReadApiKey(AIProvider provider) => null;
        public void WriteApiKey(AIProvider provider, string apiKey) { }
        public void DeleteApiKey(AIProvider provider) { }
    }

    private sealed class FakeApiKeyEnvironment : IApiKeyEnvironment
    {
        public string? ReadApiKey(AIProvider provider) => null;
        public void SetApiKey(AIProvider provider, string? apiKey) { }
    }

    private sealed class FakeAppearanceService : ISettingsAppearanceService
    {
        public void ApplyTheme(AppThemePreference preference) { }
        public void ApplyLanguage(AppLanguagePreference preference) { }
    }

    private sealed class FakeDeviceCatalog : IAudioDeviceCatalog
    {
        public IReadOnlyList<AudioCaptureDevice> GetMicrophones() => [];
        public IReadOnlyList<AudioCaptureDevice> GetSystemOutputs() => [];
        public AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId) => new(true, "Ready");
    }
}
