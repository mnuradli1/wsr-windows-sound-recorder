using System.IO;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class V53UiTests
{
    [Fact]
    public void CommandPaletteWindow_FilterItems_MatchesMultiTokenQueriesAndPrioritizesTitlePrefix()
    {
        IReadOnlyList<CommandPaletteItem> items =
        [
            new("Open Settings", "Configure WSR preferences", "Settings", "", () => { }),
            new("Toggle Light / Dark Theme", "Switch theme", "Appearance", "", () => { }, "dark obsidian"),
            new("Q4 Roadmap Planning", "Meeting on Dec 21", "Meeting", "", () => { }, "#product #client")
        ];

        var byTag = CommandPaletteWindow.FilterItems(items, "roadmap #client");
        Assert.Single(byTag);
        Assert.Equal("Q4 Roadmap Planning", byTag[0].Title);

        var byTheme = CommandPaletteWindow.FilterItems(items, "obsidian");
        Assert.Single(byTheme);
        Assert.Equal("Toggle Light / Dark Theme", byTheme[0].Title);
    }

    [Fact]
    public void WindowsStartupService_BuildStartupCommand_IncludesMinimizedFlagWhenRequested()
    {
        var normal = WindowsStartupService.BuildStartupCommand(@"C:\Apps\WSR.Windows.exe", startMinimized: false);
        Assert.Equal("\"C:\\Apps\\WSR.Windows.exe\"", normal);

        var minimized = WindowsStartupService.BuildStartupCommand(@"C:\Apps\WSR.Windows.exe", startMinimized: true);
        Assert.Equal("\"C:\\Apps\\WSR.Windows.exe\" --minimized", minimized);
    }

    [Fact]
    public void SettingsViewModel_CustomSummaryTemplatesAndStartupToggle_PersistCleanly()
    {
        var store = new InMemorySettingsStore();
        var startup = new FakeStartupService();
        var vm = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeApiKeyEnvironment(),
            new FakeAppearanceService(),
            new FakeDeviceCatalog(),
            defaultRecordingsFolderPath: () => Path.GetTempPath(),
            deferAudioDeviceLoad: true,
            startupService: startup);

        vm.AutoStartWithWindows = true;
        vm.StartMinimizedToTray = true;
        Assert.True(startup.Enabled);
        Assert.True(startup.StartMinimized);

        vm.CustomTemplateNameDraft = "Client Weekly";
        vm.CustomTemplatePromptDraft = "Summarize client updates and blockers.";
        vm.SaveCustomSummaryTemplateCommand.Execute(null);

        Assert.Equal(SummaryTemplateKind.Custom, vm.SelectedSummaryTemplate);
        Assert.Contains(vm.CustomSummaryTemplates, t => t.Name == "Client Weekly");
        Assert.Contains(store.LastSaved.CustomSummaryTemplates, t => t.Name == "Client Weekly");
    }

    private sealed class InMemorySettingsStore : IAppSettingsStore
    {
        public AppSettings LastSaved { get; private set; } = new();
        public AppSettings Load() => LastSaved;
        public void Save(AppSettings settings) => LastSaved = settings;
    }

    private sealed class FakeStartupService : IWindowsStartupService
    {
        public bool Enabled { get; private set; }
        public bool StartMinimized { get; private set; }
        public bool IsEnabled() => Enabled;
        public void SetEnabled(bool enabled, bool startMinimized)
        {
            Enabled = enabled;
            StartMinimized = startMinimized;
        }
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
