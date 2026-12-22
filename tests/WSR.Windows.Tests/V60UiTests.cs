using System.Globalization;
using System.IO;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Library;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;
using Xunit;

namespace WSR.Windows.Tests;

public sealed class V60UiTests : IDisposable
{
    private readonly string tempDir;

    public V60UiTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"wsr-v60-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task LibraryViewModel_PinsToTopAndFiltersByFolder()
    {
        var library = new RecordingLibrary(tempDir);
        var older = library.CreateStandaloneNote("Older Work Note", "Work", "alpha");
        older.Metadata.StartedAt = DateTimeOffset.UtcNow.AddDays(-2);
        older.Metadata.IsPinned = true;
        older = library.UpdateMetadata(older);

        var newer = library.CreateStandaloneNote("Newer Work Note", "Work", "beta");
        newer.Metadata.StartedAt = DateTimeOffset.UtcNow;
        newer = library.UpdateMetadata(newer);

        var personal = library.CreateStandaloneNote("Personal Idea", "Personal", "gamma");
        personal.Metadata.StartedAt = DateTimeOffset.UtcNow.AddHours(-1);
        personal = library.UpdateMetadata(personal);

        var workspace = new RecordingLibraryWorkspace(library, loadImmediately: true);
        using var vm = new LibraryViewModel(workspace, dispatch: action => action(), watchFileSystem: false);
        await vm.RefreshAsync();

        // Pinned note must sort first despite being older
        Assert.Equal(older.Id, vm.Recordings[0].Id);
        Assert.Contains("Work", vm.AvailableFolders);
        Assert.Contains("Personal", vm.AvailableFolders);

        vm.SelectedFolderFilter = "Personal";
        await vm.ApplyFilterAsync();
        Assert.Single(vm.Recordings);
        Assert.Equal(personal.Id, vm.Recordings[0].Id);

        vm.SelectedFolderFilter = NoteMarkdownHelper.AllFoldersFilter;
        await vm.ApplyFilterAsync();
        Assert.Equal(3, vm.Recordings.Count);
    }

    [Fact]
    public async Task MainViewModel_StandaloneNotePinFolderZenCheckboxesAndWikiLinks_Work()
    {
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            RecordingsFolderPath = tempDir,
            EnableMeetingAutoDetect = false,
            EnableAutoCheckUpdates = false
        });
        using var vm = new MainViewModel(
            new FakeRecorder(),
            new FakeAIService(),
            new FakeDeviceCatalog(),
            settingsStore,
            new FakeCredentialStore(),
            playbackEngine: new FakePlaybackEngine());
        await vm.InitializeAsync();

        // 1. Create Standalone Note
        await vm.CreateNewNoteCommand.ExecuteAsync(null);
        Assert.NotNull(vm.SelectedRecording);
        Assert.True(vm.SelectedRecordingIsNoteOnly);
        Assert.True(vm.CanRecordIntoSelectedNote);
        var firstNote = vm.SelectedRecording!;

        // 2. Toggle Pin + Move Folder
        await vm.TogglePinSelectedCommand.ExecuteAsync(null);
        Assert.True(vm.IsSelectedRecordingPinned);
        await vm.MoveSelectedToFolderAsync("Clients");
        Assert.Equal("Clients", vm.SelectedRecording!.FolderName);

        // 3. Quick Capture to Daily Note + WikiLink back to firstNote
        var daily = await vm.QuickCaptureNoteAsync($"Follow up on [[{firstNote.DisplayName}]]\n- [ ] Call client", "Inbox", "#sales", appendToDailyNote: true);
        Assert.NotNull(daily);
        Assert.True(vm.HasSelectedNoteCheckboxes);
        Assert.Single(vm.SelectedOutgoingLinks);
        Assert.Equal(firstNote.Id, vm.SelectedOutgoingLinks[0].RecordingId);

        // 4. Interactive Checkbox Toggle
        var cb = vm.SelectedNoteCheckboxes[0];
        Assert.False(cb.IsCompleted);
        vm.ToggleNoteCheckboxCommand.Execute(cb);
        Assert.True(vm.SelectedNoteCheckboxes[0].IsCompleted);
        Assert.Contains("- [x] Call client", vm.SelectedRecordingNotes);

        // 5. Navigate via Outgoing Wiki-Link & verify Backlink
        vm.OpenLinkedNoteCommand.Execute(vm.SelectedOutgoingLinks[0]);
        Assert.Equal(firstNote.Id, vm.SelectedRecording!.Id);
        Assert.True(vm.HasSelectedBacklinks);
        Assert.Contains(vm.SelectedBacklinks, b => b.RecordingId == daily!.Id);

        // 6. Zen Mode & Split View toggles
        Assert.False(vm.IsZenFocusMode);
        vm.ToggleZenFocusModeCommand.Execute(null);
        Assert.True(vm.IsZenFocusMode);
        Assert.True(vm.IsNoteSplitViewEnabled);
        vm.ToggleNoteSplitViewCommand.Execute(null);
        Assert.False(vm.IsNoteSplitViewEnabled);
    }

    [Fact]
    public void Localization_V60KeysExistInEnglishAndIndonesian()
    {
        string[] keys =
        [
            "NewNoteLabel",
            "PeopleLabel",
            "NoteBadgeLabel",
            "RecordIntoNoteLabel",
            "PinUnpinLabel",
            "MoveToFolderLabel",
            "TwoWaySyncVaultLabel",
            "AiActionsLabel",
            "AutoTimestampLabel",
            "WikiLinksLabel",
            "BacklinksLabel",
            "OpenPreviousLabel",
            "QuickNoteLabel",
            "FolderFilterTooltip"
        ];

        var rm = new System.Resources.ResourceManager("WSR.Windows.Resources.Strings", typeof(LocalizationService).Assembly);
        var en = CultureInfo.GetCultureInfo("en-US");
        var id = CultureInfo.GetCultureInfo("id-ID");

        foreach (var key in keys)
        {
            var enVal = rm.GetString(key, en);
            var idVal = rm.GetString(key, id);
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"Missing EN key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(idVal), $"Missing ID key: {key}");
            Assert.NotEqual($"[{key}]", enVal);
            Assert.NotEqual($"[{key}]", idVal);
        }
    }

    private sealed class InMemorySettingsStore(AppSettings settings) : IAppSettingsStore
    {
        private AppSettings current = settings;
        public AppSettings Load() => current;
        public void Save(AppSettings value) => current = value;
    }

    private sealed class FakeCredentialStore : IApiCredentialStore
    {
        private readonly Dictionary<string, string> secrets = new(StringComparer.OrdinalIgnoreCase);
        public string? ReadApiKey(AIProvider provider) => secrets.TryGetValue(provider.ToString(), out var v) ? v : null;
        public void WriteApiKey(AIProvider provider, string apiKey) => secrets[provider.ToString()] = apiKey;
        public void DeleteApiKey(AIProvider provider) => secrets.Remove(provider.ToString());
        public string? ReadNamed(string secretName) => secrets.TryGetValue(secretName, out var v) ? v : null;
        public void WriteNamed(string secretName, string secretValue) => secrets[secretName] = secretValue;
        public void DeleteNamed(string secretName) => secrets.Remove(secretName);
    }

    private sealed class FakeDeviceCatalog : IAudioDeviceCatalog
    {
        public IReadOnlyList<AudioCaptureDevice> GetMicrophones() =>
            [new AudioCaptureDevice { Id = "mic-1", Name = "Default microphone", Channel = AudioSignalChannel.Microphone }];
        public IReadOnlyList<AudioCaptureDevice> GetSystemOutputs() =>
            [new AudioCaptureDevice { Id = "sys-1", Name = "Default system output", Channel = AudioSignalChannel.System }];
        public AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId) => AudioDeviceReadiness.Ready;
    }

    private sealed class FakeRecorder : IAudioRecorder
    {
        public bool IsRecording { get; private set; }
        public event Action<float>? LevelUpdated { add { } remove { } }
        public event Action<AudioSignalChannel, float>? SourceLevelUpdated { add { } remove { } }
        public event Action<AudioCaptureFault>? CaptureFaulted { add { } remove { } }
        public Task StartAsync(AudioSource source, string outputPath, AudioCaptureOptions? options = null, CancellationToken cancellationToken = default)
        {
            IsRecording = true;
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            IsRecording = false;
            return Task.CompletedTask;
        }
    }

    private sealed class FakePlaybackEngine : IAudioPlaybackEngine
    {
        public TimeSpan Position { get; set; }
        public double SpeedRatio { get; set; } = 1.0;
        public string? OpenedPath { get; private set; }
        public event EventHandler? MediaOpened { add { } remove { } }
        public event EventHandler? MediaEnded { add { } remove { } }
        public event EventHandler<string>? MediaFailed { add { } remove { } }
        public void Open(string audioPath) => OpenedPath = audioPath;
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void Close() => OpenedPath = null;
        public void Dispose() { }
    }

    private sealed class FakeAIService : IAIService
    {
        public Task<TranscribeResponse> TranscribeAsync(string audioPath, AIProvider provider, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TranscribeResponse { Text = "Stub transcript" });
        public Task<SummarizeResponse> SummarizeAsync(string transcript, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SummarizeResponse { Markdown = "## Summary\nStub" });
        public Task<string> GenerateTitleAsync(string transcript, AIProvider provider, CancellationToken cancellationToken = default) =>
            Task.FromResult("Stub Title");
    }
}
