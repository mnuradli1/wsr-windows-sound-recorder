using System.IO;
using System.Collections.Specialized;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Library;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class LibraryViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-library-view-model-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task SearchAndSort_ProjectWorkspaceWithoutBlockingCallerThread()
    {
        var context = CreateContext();
        var older = context.AddRecording("Zulu", DateTimeOffset.UtcNow.AddMinutes(-2));
        var matching = context.AddRecording("Alpha", DateTimeOffset.UtcNow.AddMinutes(-1));
        context.Library.WriteTranscript("The Pineapple launch was approved.", matching);

        await using var viewModel = context.CreateViewModel();

        viewModel.SearchText = "pineapple";
        await viewModel.WhenIdleAsync();

        Assert.Equal(matching.Id, Assert.Single(viewModel.Recordings).Id);
        Assert.Equal(2, viewModel.AllRecordings.Count);
        Assert.True(viewModel.HasLibraryFilter);

        viewModel.SearchText = "";
        viewModel.SelectedSort = RecordingSortOption.NameDescending;
        await viewModel.WhenIdleAsync();

        Assert.Equal([older.Id, matching.Id], viewModel.Recordings.Select(item => item.Id));
        Assert.False(viewModel.HasLibraryFilter);
    }

    [Fact]
    public async Task Sort_ReusesItemsAndNeverResetsTheWholeCollection()
    {
        var context = CreateContext();
        var alpha = context.AddRecording("Alpha", DateTimeOffset.UtcNow.AddMinutes(-2));
        _ = context.AddRecording("Zulu", DateTimeOffset.UtcNow.AddMinutes(-1));
        await using var viewModel = context.CreateViewModel();
        var selected = viewModel.Recordings.Single(item => item.Id == alpha.Id);
        viewModel.SelectedRecording = selected;
        var changes = new List<NotifyCollectionChangedAction>();
        viewModel.Recordings.CollectionChanged += (_, args) => changes.Add(args.Action);

        viewModel.SelectedSort = RecordingSortOption.NameAscending;
        await viewModel.WhenIdleAsync();

        Assert.Same(selected, viewModel.SelectedRecording);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, changes);
    }

    [Fact]
    public async Task DebouncedSearch_DiscardsSupersededTranscriptResult()
    {
        var context = CreateContext();
        var alpha = context.AddRecording("First", DateTimeOffset.UtcNow.AddMinutes(-1));
        var bravo = context.AddRecording("Second", DateTimeOffset.UtcNow);
        context.Library.WriteTranscript("alpha only", alpha);
        context.Library.WriteTranscript("bravo only", bravo);

        await using var viewModel = context.CreateViewModel(searchDebounce: TimeSpan.FromMilliseconds(30));

        viewModel.SearchText = "alpha";
        viewModel.SearchText = "bravo";
        await viewModel.WhenIdleAsync();

        Assert.Equal(bravo.Id, Assert.Single(viewModel.Recordings).Id);
    }

    [Fact]
    public async Task Refresh_AppliesCollectionMutationOnlyThroughSuppliedDispatcher()
    {
        var context = CreateContext();
        _ = context.AddRecording("Existing", DateTimeOffset.UtcNow.AddMinutes(-1));
        context.Workspace.Refresh();
        var pendingDispatches = new Queue<Action>();
        await using var viewModel = new LibraryViewModel(
            context.Workspace,
            action => pendingDispatches.Enqueue(action),
            searchDebounce: TimeSpan.Zero,
            watcherDebounce: TimeSpan.Zero,
            watchFileSystem: false);
        _ = context.AddRecording("External", DateTimeOffset.UtcNow);

        await viewModel.RefreshAsync();

        Assert.Single(viewModel.Recordings);
        Assert.NotEmpty(pendingDispatches);
        while (pendingDispatches.TryDequeue(out var apply))
        {
            apply();
        }

        Assert.Equal(2, viewModel.Recordings.Count);
        Assert.Equal("Library refreshed", viewModel.StatusText);
    }

    [Fact]
    public async Task RenameAndDelete_KeepPersistenceInWorkspaceAndPreserveSelection()
    {
        var context = CreateContext();
        var original = context.AddRecording("Original", DateTimeOffset.UtcNow);
        context.Library.WriteTranscript("durable transcript", original);
        await using var viewModel = context.CreateViewModel();
        var statuses = new List<string>();
        viewModel.StatusChanged += (_, _) => throw new InvalidOperationException("observer failure");
        viewModel.StatusChanged += (_, args) => statuses.Add(args.Message);
        var oldAudioPath = original.AudioPath;
        var oldTranscriptPath = original.TranscriptPath;

        var renamed = await viewModel.RenameSelectedAsync("Renamed interview");

        Assert.Equal(original.Id, renamed.Id);
        Assert.Equal("Renamed interview", renamed.DisplayName);
        Assert.Equal(renamed.Id, viewModel.SelectedRecording?.Id);
        Assert.Equal(oldAudioPath, renamed.AudioPath);
        Assert.Equal(oldTranscriptPath, renamed.TranscriptPath);
        Assert.True(File.Exists(oldAudioPath));
        Assert.True(File.Exists(oldTranscriptPath));
        Assert.True(File.Exists(renamed.AudioPath));
        Assert.True(File.Exists(renamed.TranscriptPath));
        Assert.Contains("Renamed to Renamed interview", statuses);

        var persistedPaths = new[]
        {
            renamed.AudioPath,
            renamed.TranscriptPath,
            renamed.MetadataPath
        };
        await viewModel.DeleteSelectedAsync();

        Assert.Empty(viewModel.Recordings);
        Assert.Null(viewModel.SelectedRecording);
        Assert.All(persistedPaths, path => Assert.False(File.Exists(path)));
        Assert.Contains("Deleted Renamed interview", statuses);
    }

    [Fact]
    public async Task DeleteSelected_SelectsTheNextVisibleRecording()
    {
        var context = CreateContext();
        var newest = context.AddRecording("Newest", DateTimeOffset.UtcNow);
        var middle = context.AddRecording("Middle", DateTimeOffset.UtcNow.AddMinutes(-1));
        var oldest = context.AddRecording("Oldest", DateTimeOffset.UtcNow.AddMinutes(-2));
        await using var viewModel = context.CreateViewModel();
        viewModel.SelectedRecording = viewModel.Recordings.Single(item => item.Id == middle.Id);
        var selectedIndex = viewModel.Recordings.IndexOf(viewModel.SelectedRecording);
        var expectedSelectionId = selectedIndex + 1 < viewModel.Recordings.Count
            ? viewModel.Recordings[selectedIndex + 1].Id
            : viewModel.Recordings[selectedIndex - 1].Id;

        await viewModel.DeleteSelectedAsync();

        Assert.Equal(expectedSelectionId, viewModel.SelectedRecording?.Id);
        Assert.Equal(2, viewModel.Recordings.Count);
        Assert.Contains(viewModel.Recordings, item => item.Id == newest.Id);
        Assert.Contains(viewModel.Recordings, item => item.Id == oldest.Id);
    }

    [Fact]
    public async Task ImportFailure_IsReportedAndRethrown()
    {
        var context = CreateContext();
        var unsupportedPath = Path.Combine(root, "notes.txt");
        Directory.CreateDirectory(root);
        File.WriteAllText(unsupportedPath, "not audio");
        await using var viewModel = context.CreateViewModel();
        LibraryErrorEventArgs? reported = null;
        viewModel.ErrorOccurred += (_, args) => reported = args;

        await Assert.ThrowsAsync<NotSupportedException>(
            () => viewModel.ImportAudioAsync(unsupportedPath));

        Assert.NotNull(reported);
        Assert.Contains("Audio import failed", reported.Message);
        Assert.Equal(reported.Message, viewModel.LastErrorMessage);
        Assert.False(viewModel.IsMutating);
    }

    [Fact]
    public async Task Watcher_DebouncesExternalLibraryPublication()
    {
        var context = CreateContext();
        await using var viewModel = context.CreateViewModel(
            watcherDebounce: TimeSpan.FromMilliseconds(30),
            watchFileSystem: true);

        var added = context.AddRecording("Watched", DateTimeOffset.UtcNow);

        await WaitUntilAsync(
            () => viewModel.Recordings.Any(item => item.Id == added.Id),
            TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsWatching);
        Assert.Equal(added.Id, Assert.Single(viewModel.Recordings).Id);
        viewModel.StopWatching();
        Assert.False(viewModel.IsWatching);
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

    private TestContext CreateContext()
    {
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"), "library");
        Directory.CreateDirectory(folder);
        return new TestContext(folder);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (!condition())
        {
            await Task.Delay(20, cancellation.Token);
        }
    }

    private sealed class TestContext(string folder)
    {
        private int sourceIndex;

        public RecordingLibrary Library { get; } = new(folder);
        public RecordingLibraryWorkspace Workspace { get; } = new(new RecordingLibrary(folder));

        public RecordingItem AddRecording(string name, DateTimeOffset startedAt)
        {
            var importFolder = Path.Combine(Path.GetDirectoryName(folder)!, "imports");
            Directory.CreateDirectory(importFolder);
            var source = Path.Combine(
                importFolder,
                $"source-{Interlocked.Increment(ref sourceIndex)}.mp3");
            File.WriteAllBytes(source, [1, 2, 3, 4]);
            var recording = Library.ImportAudio(source, name, durationSeconds: 30);
            recording.Metadata.StartedAt = startedAt;
            return recording;
        }

        public LibraryViewModel CreateViewModel(
            TimeSpan? searchDebounce = null,
            TimeSpan? watcherDebounce = null,
            bool watchFileSystem = false)
        {
            Workspace.Refresh();
            return new LibraryViewModel(
                Workspace,
                action => action(),
                searchDebounce ?? TimeSpan.FromMilliseconds(5),
                watcherDebounce ?? TimeSpan.FromMilliseconds(20),
                watchFileSystem);
        }
    }
}
