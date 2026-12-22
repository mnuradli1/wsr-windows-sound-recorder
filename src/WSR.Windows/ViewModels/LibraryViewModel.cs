using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Windows.Threading;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Library;
using WSR.Windows.Services;

namespace WSR.Windows.ViewModels;

public enum LibraryQuickFilter
{
    All,
    Favorites,
    Transcribed,
    DualChannel
}

/// <summary>
/// Bindable presentation state for a recording library. Persistence and
/// transcript indexing remain owned by <see cref="RecordingLibraryWorkspace"/>;
/// this adapter owns only selection, filtering, UI dispatch, and watcher
/// lifecycle.
/// </summary>
public partial class LibraryViewModel : ObservableObject, IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan DefaultSearchDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DefaultWatcherDebounce = TimeSpan.FromMilliseconds(600);

    private readonly RecordingLibraryWorkspace workspace;
    private readonly Action<Action> dispatch;
    private readonly BulkObservableCollection<RecordingItem> recordingItems;
    private readonly TimeSpan searchDebounce;
    private readonly TimeSpan watcherDebounce;
    private readonly object lifecycleGate = new();
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private CancellationTokenSource? filterCancellation;
    private CancellationTokenSource? watcherCancellation;
    private FileSystemWatcher? libraryWatcher;
    private Task filterTask = Task.CompletedTask;
    private Task watcherTask = Task.CompletedTask;
    private long filterVersion;
    private int disposeStarted;

    [ObservableProperty]
    private RecordingItem? selectedRecording;

    [ObservableProperty]
    private string searchText = "";

    [ObservableProperty]
    private RecordingSortOption selectedSort = RecordingSortOption.NewestFirst;

    [ObservableProperty]
    private LibraryQuickFilter selectedQuickFilter = LibraryQuickFilter.All;

    [ObservableProperty]
    private string selectedFolderFilter = NoteMarkdownHelper.AllFoldersFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool isMutating;

    [ObservableProperty]
    private bool isWatching;

    [ObservableProperty]
    private string statusText = LocalizationService.Current.Get("LibraryReady");

    [ObservableProperty]
    private string lastErrorMessage = "";

    public LibraryViewModel(
        RecordingLibraryWorkspace workspace,
        Action<Action>? dispatch = null,
        TimeSpan? searchDebounce = null,
        TimeSpan? watcherDebounce = null,
        bool watchFileSystem = true)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.dispatch = dispatch ?? CreateSynchronizationContextDispatch(SynchronizationContext.Current);
        this.searchDebounce = ValidateDelay(searchDebounce ?? DefaultSearchDebounce, nameof(searchDebounce));
        this.watcherDebounce = ValidateDelay(watcherDebounce ?? DefaultWatcherDebounce, nameof(watcherDebounce));

        SortOptions = Enum.GetValues<RecordingSortOption>();
        recordingItems = new BulkObservableCollection<RecordingItem>(workspace.Query(sort: SelectedSort));
        Recordings = recordingItems;
        selectedRecording = Recordings.FirstOrDefault();

        if (watchFileSystem)
        {
            StartWatching();
        }
    }

    public LibraryViewModel(
        RecordingLibraryWorkspace workspace,
        SynchronizationContext synchronizationContext,
        TimeSpan? searchDebounce = null,
        TimeSpan? watcherDebounce = null,
        bool watchFileSystem = true)
        : this(
            workspace,
            CreateSynchronizationContextDispatch(
                synchronizationContext ?? throw new ArgumentNullException(nameof(synchronizationContext))),
            searchDebounce,
            watcherDebounce,
            watchFileSystem)
    {
    }

    public LibraryViewModel(
        RecordingLibraryWorkspace workspace,
        Dispatcher dispatcher,
        TimeSpan? searchDebounce = null,
        TimeSpan? watcherDebounce = null,
        bool watchFileSystem = true)
        : this(
            workspace,
            CreateDispatcherDispatch(dispatcher ?? throw new ArgumentNullException(nameof(dispatcher))),
            searchDebounce,
            watcherDebounce,
            watchFileSystem)
    {
    }

    /// <summary>
    /// Raised after selection changes. UI-originated setters raise on the
    /// caller thread; background refresh selections raise on the configured
    /// presentation dispatcher.
    /// </summary>
    public event EventHandler<LibrarySelectionChangedEventArgs>? SelectionChanged;

    /// <summary>
    /// Raised on the configured presentation dispatcher for meaningful
    /// refresh and mutation status changes.
    /// </summary>
    public event EventHandler<LibraryStatusChangedEventArgs>? StatusChanged;

    /// <summary>
    /// Raised on the configured presentation dispatcher when a background or
    /// persistence operation fails. Public mutation methods also rethrow.
    /// </summary>
    public event EventHandler<LibraryErrorEventArgs>? ErrorOccurred;

    public ObservableCollection<RecordingItem> Recordings { get; }
    public ObservableCollection<string> AvailableFolders { get; } = new([NoteMarkdownHelper.AllFoldersFilter, .. NoteMarkdownHelper.DefaultFolders]);
    public IReadOnlyList<RecordingSortOption> SortOptions { get; }
    public IReadOnlyList<RecordingItem> AllRecordings => workspace.Recordings;
    public string FolderPath => workspace.FolderPath;
    public bool IsBusy => IsSearching || IsRefreshing || IsMutating;
    public bool HasRecordings => Recordings.Count > 0;
    public bool IsAllFoldersSelected =>
        string.IsNullOrWhiteSpace(SelectedFolderFilter) ||
        string.Equals(SelectedFolderFilter, NoteMarkdownHelper.AllFoldersFilter, StringComparison.OrdinalIgnoreCase);
    public bool HasLibraryFilter =>
        !string.IsNullOrWhiteSpace(SearchText) ||
        SelectedQuickFilter != LibraryQuickFilter.All ||
        !IsAllFoldersSelected;
    public int VisibleRecordingCount => Recordings.Count;

    partial void OnSelectedRecordingChanged(RecordingItem? oldValue, RecordingItem? newValue)
    {
        RaiseSelectionChanged(new LibrarySelectionChangedEventArgs(oldValue, newValue));
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasLibraryFilter));
        _ = ScheduleFilter(
            debounce: true,
            refresh: false,
            preferredSelectionId: SelectedRecording?.Id,
            successMessage: null,
            CancellationToken.None);
    }

    partial void OnSelectedSortChanged(RecordingSortOption value)
    {
        _ = ScheduleFilter(
            debounce: false,
            refresh: false,
            preferredSelectionId: SelectedRecording?.Id,
            successMessage: null,
            CancellationToken.None);
    }

    partial void OnSelectedQuickFilterChanged(LibraryQuickFilter value)
    {
        OnPropertyChanged(nameof(HasLibraryFilter));
        OnPropertyChanged(nameof(IsAllQuickFilter));
        OnPropertyChanged(nameof(IsFavoritesQuickFilter));
        OnPropertyChanged(nameof(IsTranscribedQuickFilter));
        OnPropertyChanged(nameof(IsDualChannelQuickFilter));
        _ = ScheduleFilter(
            debounce: false,
            refresh: false,
            preferredSelectionId: SelectedRecording?.Id,
            successMessage: null,
            CancellationToken.None);
    }

    partial void OnSelectedFolderFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsAllFoldersSelected));
        OnPropertyChanged(nameof(HasLibraryFilter));
        _ = ScheduleFilter(
            debounce: false,
            refresh: false,
            preferredSelectionId: SelectedRecording?.Id,
            successMessage: null,
            CancellationToken.None);
    }

    public bool IsAllQuickFilter => SelectedQuickFilter == LibraryQuickFilter.All;
    public bool IsFavoritesQuickFilter => SelectedQuickFilter == LibraryQuickFilter.Favorites;
    public bool IsTranscribedQuickFilter => SelectedQuickFilter == LibraryQuickFilter.Transcribed;
    public bool IsDualChannelQuickFilter => SelectedQuickFilter == LibraryQuickFilter.DualChannel;

    [RelayCommand]
    private void SetQuickFilter(string? filterName)
    {
        if (Enum.TryParse<LibraryQuickFilter>(filterName, ignoreCase: true, out var parsed))
        {
            SelectedQuickFilter = parsed;
        }
    }

    /// <summary>
    /// Re-runs the current filter, optionally bypassing the debounce delay.
    /// </summary>
    public Task ApplyFilterAsync(
        bool debounce = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return ScheduleFilter(
            debounce,
            refresh: false,
            preferredSelectionId: SelectedRecording?.Id,
            successMessage: null,
            cancellationToken);
    }

    /// <summary>
    /// Reloads the durable library snapshot and reapplies the current search
    /// and sort without blocking the presentation thread on file I/O.
    /// </summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return ScheduleFilter(
            debounce: false,
            refresh: true,
            preferredSelectionId: SelectedRecording?.Id,
            successMessage: L("LibraryRefreshed"),
            cancellationToken);
    }

    public async Task<RecordingItem> ImportAudioAsync(
        string sourcePath,
        string? requestedName = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            SetMutationState(true);
            var imported = await workspace.ImportAudioAsync(
                    sourcePath,
                    requestedName,
                    refreshAfterImport: true,
                    cancellationToken)
                .ConfigureAwait(false);
            workspace.InvalidateTranscriptCache(imported.Id);
            await ScheduleFilter(
                    debounce: false,
                    refresh: false,
                    preferredSelectionId: imported.Id,
                    successMessage: F("ImportedRecording", imported.DisplayName),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return imported;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            PublishErrorOnDispatcher(L("AudioImportFailed"), exception);
            throw;
        }
        finally
        {
            SetMutationState(false);
            mutationGate.Release();
        }
    }

    public Task<RecordingItem> RenameSelectedAsync(
        string requestedName,
        CancellationToken cancellationToken = default)
    {
        var recording = SelectedRecording ?? throw new InvalidOperationException(L("NoRecordingIsSelected"));
        return RenameAsync(recording, requestedName, cancellationToken);
    }

    public async Task<RecordingItem> RenameAsync(
        RecordingItem recording,
        string requestedName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedName);

        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            SetMutationState(true);
            var renamed = await workspace.RenameAsync(recording, requestedName, cancellationToken)
                .ConfigureAwait(false);
            await ScheduleFilter(
                    debounce: false,
                    refresh: false,
                    preferredSelectionId: renamed.Id,
                    successMessage: F("RenamedRecording", renamed.DisplayName),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return renamed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            PublishErrorOnDispatcher(L("RecordingRenameFailed"), exception);
            throw;
        }
        finally
        {
            SetMutationState(false);
            mutationGate.Release();
        }
    }

    public Task DeleteSelectedAsync(CancellationToken cancellationToken = default)
    {
        var recording = SelectedRecording ?? throw new InvalidOperationException(L("NoRecordingIsSelected"));
        return DeleteAsync(recording, cancellationToken);
    }

    public async Task DeleteAsync(
        RecordingItem recording,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(recording);

        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            SetMutationState(true);
            var preferredSelectionId = FindSelectionAfterDelete(recording.Id);
            await workspace.DeleteAsync(recording, cancellationToken).ConfigureAwait(false);
            await ScheduleFilter(
                    debounce: false,
                    refresh: false,
                    preferredSelectionId,
                    successMessage: F("DeletedRecording", recording.DisplayName),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            PublishErrorOnDispatcher(L("RecordingDeleteFailed"), exception);
            throw;
        }
        finally
        {
            SetMutationState(false);
            mutationGate.Release();
        }
    }

    public void InvalidateTranscriptCache(Guid recordingId, bool reapplyFilter = true)
    {
        ThrowIfDisposed();
        workspace.InvalidateTranscriptCache(recordingId);
        if (reapplyFilter && HasLibraryFilter)
        {
            _ = ApplyFilterAsync();
        }
    }

    public void InvalidateTranscriptCache(bool reapplyFilter = true)
    {
        ThrowIfDisposed();
        workspace.InvalidateTranscriptCache();
        if (reapplyFilter && HasLibraryFilter)
        {
            _ = ApplyFilterAsync();
        }
    }

    /// <summary>
    /// Starts watching durable library files. Repeated file notifications are
    /// coalesced before a refresh; hidden transaction files are ignored.
    /// </summary>
    public bool StartWatching()
    {
        ThrowIfDisposed();
        StopWatchingCore(updateState: false);

        FileSystemWatcher? watcher = null;
        try
        {
            Directory.CreateDirectory(FolderPath);
            watcher = new FileSystemWatcher(FolderPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName |
                               NotifyFilters.LastWrite |
                               NotifyFilters.Size |
                               NotifyFilters.CreationTime
            };
            watcher.Created += OnLibraryFolderChanged;
            watcher.Changed += OnLibraryFolderChanged;
            watcher.Deleted += OnLibraryFolderChanged;
            watcher.Renamed += OnLibraryFolderChanged;
            watcher.Error += OnLibraryWatcherError;
            libraryWatcher = watcher;
            watcher.EnableRaisingEvents = true;
            DispatchState(() => IsWatching = true);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            InvalidOperationException or
            NotSupportedException)
        {
            if (ReferenceEquals(libraryWatcher, watcher))
            {
                libraryWatcher = null;
            }

            watcher?.Dispose();
            PublishErrorOnDispatcher(L("AutomaticLibraryRefreshUnavailable"), exception);
            DispatchState(() => IsWatching = false);
            return false;
        }
    }

    public void StopWatching()
    {
        ThrowIfDisposed();
        StopWatchingCore(updateState: true);
    }

    public void RefreshLocalization()
    {
        if (string.IsNullOrWhiteSpace(LastErrorMessage))
        {
            StatusText = L("LibraryReady");
        }

        CollectionViewSource.GetDefaultView(SortOptions)?.Refresh();
    }

    /// <summary>
    /// Waits until the currently scheduled filter and watcher debounce work is
    /// complete. Presentation dispatch callbacks may still be queued when a
    /// deliberately asynchronous test dispatcher is supplied.
    /// </summary>
    public async Task WhenIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task observedFilter;
            Task observedWatcher;
            lock (lifecycleGate)
            {
                observedFilter = filterTask;
                observedWatcher = watcherTask;
            }

            await Task.WhenAll(observedFilter, observedWatcher)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            lock (lifecycleGate)
            {
                if (ReferenceEquals(observedFilter, filterTask) &&
                    ReferenceEquals(observedWatcher, watcherTask))
                {
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        _ = BeginDispose();
        CompleteDispose();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        var tasks = BeginDispose();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Scheduled presentation work handles and reports its own failures.
        }

        CompleteDispose();
        GC.SuppressFinalize(this);
    }

    private Task ScheduleFilter(
        bool debounce,
        bool refresh,
        Guid? preferredSelectionId,
        string? successMessage,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource nextCancellation;
        CancellationTokenSource? previousCancellation;
        Task nextTask;
        long version;
        string search;
        RecordingSortOption sort;

        lock (lifecycleGate)
        {
            if (disposeStarted != 0)
            {
                return Task.CompletedTask;
            }

            version = ++filterVersion;
            search = SearchText;
            sort = SelectedSort;
            nextCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                lifetimeCancellation.Token,
                cancellationToken);
            previousCancellation = filterCancellation;
            filterCancellation = nextCancellation;
            nextTask = RunFilterAsync(
                version,
                search,
                sort,
                debounce,
                refresh,
                preferredSelectionId,
                successMessage,
                nextCancellation.Token);
            filterTask = nextTask;
        }

        previousCancellation?.Cancel();
        previousCancellation?.Dispose();
        return nextTask;
    }

    private async Task RunFilterAsync(
        long version,
        string search,
        RecordingSortOption sort,
        bool debounce,
        bool refresh,
        Guid? preferredSelectionId,
        string? successMessage,
        CancellationToken cancellationToken)
    {
        SetFilterState(version, active: true, refresh);
        try
        {
            if (debounce && searchDebounce > TimeSpan.Zero)
            {
                await Task.Delay(searchDebounce, cancellationToken).ConfigureAwait(false);
            }

            var quickFilter = SelectedQuickFilter;
            var folderFilter = SelectedFolderFilter;
            IReadOnlyList<RecordingItem> results;
            Dictionary<Guid, RecordingSearchHit>? searchHits = null;
            var trimmedSearch = search?.Trim() ?? "";
            if (trimmedSearch.StartsWith('#') && trimmedSearch.Length > 1)
            {
                var tagNeedle = trimmedSearch[1..].Trim();
                var all = await workspace.QueryAsync(null, sort, refresh, cancellationToken).ConfigureAwait(false);
                results = all.Where(r => r.Metadata.Tags?.Any(t =>
                    t.TrimStart('#').Contains(tagNeedle, StringComparison.OrdinalIgnoreCase)) == true).ToList();
            }
            else
            {
                results = await workspace.QueryAsync(search, sort, refresh, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(trimmedSearch))
                {
                    try
                    {
                        var hits = workspace.SearchIndex.Search(trimmedSearch);
                        searchHits = hits.ToDictionary(h => h.RecordingId);
                    }
                    catch
                    {
                    }
                }
            }

            results = ApplyQuickFilter(results, quickFilter, folderFilter);
            foreach (var item in results)
            {
                if (searchHits is not null && searchHits.TryGetValue(item.Id, out var hit))
                {
                    item.SearchMatchSnippet = hit.Snippet;
                    item.SearchMatchTimestampSeconds = hit.MatchedTimestampSeconds;
                }
                else
                {
                    item.SearchMatchSnippet = null;
                    item.SearchMatchTimestampSeconds = null;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (version != Volatile.Read(ref filterVersion))
            {
                return;
            }

            DispatchState(() =>
            {
                if (disposeStarted != 0 || version != Volatile.Read(ref filterVersion))
                {
                    return;
                }

                ApplyRecordings(results, preferredSelectionId);
                LastErrorMessage = "";
                if (!string.IsNullOrWhiteSpace(successMessage))
                {
                    PublishStatus(successMessage);
                }
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (version == Volatile.Read(ref filterVersion) &&
                !cancellationToken.IsCancellationRequested)
            {
                PublishErrorOnDispatcher(L("LibrarySearchFailed"), exception);
            }
        }
        finally
        {
            SetFilterState(version, active: false, refresh: false);
        }
    }

    private void ApplyRecordings(
        IReadOnlyList<RecordingItem> results,
        Guid? preferredSelectionId)
    {
        var previousSelectionId = SelectedRecording?.Id;
        ReconcileRecordings(results);

        var selectionId = preferredSelectionId ?? previousSelectionId;
        var nextSelection = selectionId is { } id
            ? Recordings.FirstOrDefault(recording => recording.Id == id) ?? Recordings.FirstOrDefault()
            : Recordings.FirstOrDefault();
        if (!ReferenceEquals(SelectedRecording, nextSelection))
        {
            SelectedRecording = nextSelection;
        }

        OnPropertyChanged(nameof(HasRecordings));
        OnPropertyChanged(nameof(VisibleRecordingCount));
        OnPropertyChanged(nameof(AllRecordings));
        RefreshAvailableFolders();
    }

    private void RefreshAvailableFolders()
    {
        var desired = new List<string> { NoteMarkdownHelper.AllFoldersFilter };
        desired.AddRange(NoteMarkdownHelper.DefaultFolders);
        foreach (var folder in workspace.Recordings
                     .Select(r => r.FolderName)
                     .Where(f => !string.IsNullOrWhiteSpace(f))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!desired.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                desired.Add(folder);
            }
        }

        if (desired.SequenceEqual(AvailableFolders, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var current = SelectedFolderFilter;
        AvailableFolders.Clear();
        foreach (var entry in desired)
        {
            AvailableFolders.Add(entry);
        }

        if (!AvailableFolders.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            SelectedFolderFilter = NoteMarkdownHelper.AllFoldersFilter;
        }
    }

    private void ReconcileRecordings(IReadOnlyList<RecordingItem> results)
    {
        var existingById = new Dictionary<Guid, RecordingItem>();
        foreach (var existing in Recordings)
        {
            existingById.TryAdd(existing.Id, existing);
        }

        var next = new List<RecordingItem>(results.Count);
        foreach (var target in results)
        {
            next.Add(existingById.TryGetValue(target.Id, out var existing) &&
                     RecordingSnapshotsEqual(existing, target)
                ? existing
                : target);
        }

        if (Recordings.Count == next.Count)
        {
            var sameOrder = true;
            for (var index = 0; index < next.Count; index++)
            {
                if (Recordings[index].Id != next[index].Id)
                {
                    sameOrder = false;
                    break;
                }
            }

            if (sameOrder)
            {
                for (var index = 0; index < next.Count; index++)
                {
                    if (!ReferenceEquals(Recordings[index], next[index]))
                    {
                        Recordings[index] = next[index];
                    }
                }

                return;
            }
        }

        if (next.Count >= 256)
        {
            recordingItems.ReplaceAll(next);
            return;
        }

        // For the normal small/medium library keep fine-grained move events so
        // keyboard selection and realized containers stay intact. The keyed map
        // removes the nested linear search from the old reconciler. Very large
        // reorder operations use one Reset above to keep apply time bounded.
        var indexById = new Dictionary<Guid, int>();
        for (var index = 0; index < Recordings.Count; index++)
        {
            indexById[Recordings[index].Id] = index;
        }

        for (var targetIndex = 0; targetIndex < next.Count; targetIndex++)
        {
            var target = next[targetIndex];
            if (targetIndex < Recordings.Count && Recordings[targetIndex].Id == target.Id)
            {
                if (!ReferenceEquals(Recordings[targetIndex], target))
                {
                    Recordings[targetIndex] = target;
                }

                continue;
            }

            if (indexById.TryGetValue(target.Id, out var existingIndex))
            {
                Recordings.Move(existingIndex, targetIndex);
                var rangeStart = Math.Min(existingIndex, targetIndex);
                var rangeEnd = Math.Max(existingIndex, targetIndex);
                for (var index = rangeStart; index <= rangeEnd; index++)
                {
                    indexById[Recordings[index].Id] = index;
                }

                if (!ReferenceEquals(Recordings[targetIndex], target))
                {
                    Recordings[targetIndex] = target;
                }
            }
            else
            {
                Recordings.Insert(targetIndex, target);
                for (var index = targetIndex; index < Recordings.Count; index++)
                {
                    indexById[Recordings[index].Id] = index;
                }
            }
        }

        while (Recordings.Count > next.Count)
        {
            indexById.Remove(Recordings[^1].Id);
            Recordings.RemoveAt(Recordings.Count - 1);
        }
    }

    private static bool RecordingSnapshotsEqual(RecordingItem left, RecordingItem right)
    {
        var a = left.Metadata;
        var b = right.Metadata;
        return string.Equals(left.FolderPath, right.FolderPath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.Schema, b.Schema, StringComparison.Ordinal) &&
               a.SchemaVersion == b.SchemaVersion &&
               a.Id == b.Id &&
               string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal) &&
               a.Source == b.Source &&
               string.Equals(a.AudioFileName, b.AudioFileName, StringComparison.Ordinal) &&
               a.StartedAt == b.StartedAt &&
               a.EndedAt == b.EndedAt &&
               a.DurationSeconds.Equals(b.DurationSeconds) &&
               a.CreatedAt == b.CreatedAt &&
               a.UpdatedAt == b.UpdatedAt &&
               a.RecoveredAt == b.RecoveredAt &&
               string.Equals(a.RecoveryNote, b.RecoveryNote, StringComparison.Ordinal) &&
               a.SegmentCount == b.SegmentCount &&
               a.ImportedAt == b.ImportedAt &&
               left.HasTranscript == right.HasTranscript &&
               left.HasTranscriptSegments == right.HasTranscriptSegments &&
               left.HasSummary == right.HasSummary &&
               left.HasLocalAudio == right.HasLocalAudio &&
               a.IsFavorite == b.IsFavorite &&
               a.IsPinned == b.IsPinned &&
               a.IsNoteOnly == b.IsNoteOnly &&
               string.Equals(a.FolderName, b.FolderName, StringComparison.Ordinal) &&
               string.Equals(a.ManualNotes, b.ManualNotes, StringComparison.Ordinal) &&
               a.CloudSyncStatus == b.CloudSyncStatus &&
               a.IsAudioOffloaded == b.IsAudioOffloaded &&
               string.Equals(left.TagsDisplay, right.TagsDisplay, StringComparison.Ordinal) &&
               string.Equals(left.SearchMatchSnippet, right.SearchMatchSnippet, StringComparison.Ordinal);
    }

    private static IReadOnlyList<RecordingItem> ApplyQuickFilter(
        IReadOnlyList<RecordingItem> items,
        LibraryQuickFilter filter,
        string? folderFilter)
    {
        IEnumerable<RecordingItem> filtered = filter switch
        {
            LibraryQuickFilter.Favorites => items.Where(r => r.Metadata.IsFavorite),
            LibraryQuickFilter.Transcribed => items.Where(r => r.HasTranscript || r.IsNoteOnly || r.HasManualNotes),
            LibraryQuickFilter.DualChannel => items.Where(r => r.IsDualChannel),
            _ => items
        };

        if (!string.IsNullOrWhiteSpace(folderFilter) &&
            !string.Equals(folderFilter, NoteMarkdownHelper.AllFoldersFilter, StringComparison.OrdinalIgnoreCase))
        {
            var needle = folderFilter.Trim();
            filtered = filtered.Where(r => string.Equals(r.FolderName, needle, StringComparison.OrdinalIgnoreCase));
        }

        return filtered
            .OrderByDescending(r => r.IsPinned)
            .ToList();
    }

    private Guid? FindSelectionAfterDelete(Guid recordingId)
    {
        if (SelectedRecording?.Id != recordingId)
        {
            return SelectedRecording?.Id;
        }

        var deletedIndex = -1;
        for (var index = 0; index < Recordings.Count; index++)
        {
            if (Recordings[index].Id == recordingId)
            {
                deletedIndex = index;
                break;
            }
        }

        if (deletedIndex < 0)
        {
            return null;
        }

        if (deletedIndex + 1 < Recordings.Count)
        {
            return Recordings[deletedIndex + 1].Id;
        }

        return deletedIndex > 0
            ? Recordings[deletedIndex - 1].Id
            : null;
    }

    private void OnLibraryFolderChanged(object sender, FileSystemEventArgs args)
    {
        if (ShouldRefreshLibraryForPath(args.FullPath))
        {
            ScheduleWatcherRefresh();
        }
    }

    private void OnLibraryWatcherError(object sender, ErrorEventArgs args)
    {
        PublishErrorOnDispatcher(
            L("AutomaticLibraryRefreshError"),
            args.GetException());
        ScheduleWatcherRefresh();
    }

    private void ScheduleWatcherRefresh()
    {
        CancellationTokenSource nextCancellation;
        CancellationTokenSource? previousCancellation;
        Task nextTask;

        lock (lifecycleGate)
        {
            if (disposeStarted != 0)
            {
                return;
            }

            nextCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
            previousCancellation = watcherCancellation;
            watcherCancellation = nextCancellation;
            nextTask = RefreshAfterWatcherDelayAsync(nextCancellation.Token);
            watcherTask = nextTask;
        }

        previousCancellation?.Cancel();
        previousCancellation?.Dispose();
    }

    private async Task RefreshAfterWatcherDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            // ScheduleWatcherRefresh creates this task while holding the
            // lifecycle lock; always yield before ScheduleFilter reacquires it.
            await Task.Yield();
            if (watcherDebounce > TimeSpan.Zero)
            {
                await Task.Delay(watcherDebounce, cancellationToken).ConfigureAwait(false);
            }

            await ScheduleFilter(
                    debounce: false,
                    refresh: true,
                    preferredSelectionId: SelectedRecording?.Id,
                    successMessage: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            PublishErrorOnDispatcher(L("AutomaticLibraryRefreshFailed"), exception);
        }
    }

    private static bool ShouldRefreshLibraryForPath(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith(".", StringComparison.Ordinal))
        {
            return false;
        }

        return Path.GetExtension(path).ToLowerInvariant() is
            ".json" or ".wav" or ".mp3" or ".m4a" or ".txt" or
            ".md" or ".srt" or ".vtt" or ".docx";
    }

    private void SetFilterState(long version, bool active, bool refresh)
    {
        DispatchState(() =>
        {
            if (disposeStarted != 0 || version != Volatile.Read(ref filterVersion))
            {
                return;
            }

            IsSearching = active;
            IsRefreshing = active && refresh;
        });
    }

    private void SetMutationState(bool active)
    {
        DispatchState(() =>
        {
            if (disposeStarted == 0)
            {
                IsMutating = active;
            }
        });
    }

    private void PublishStatus(string message)
    {
        StatusText = message;
        RaiseStatusChanged(new LibraryStatusChangedEventArgs(message));
    }

    private void PublishErrorOnDispatcher(string context, Exception exception)
    {
        DispatchState(() =>
        {
            if (disposeStarted != 0)
            {
                return;
            }

            var message = string.IsNullOrWhiteSpace(exception.Message)
                ? context
                : F("ContextWithError", context, exception.Message);
            LastErrorMessage = message;
            StatusText = message;
            RaiseErrorOccurred(new LibraryErrorEventArgs(message, exception));
            RaiseStatusChanged(new LibraryStatusChangedEventArgs(message, isError: true));
        });
    }

    private void RaiseSelectionChanged(LibrarySelectionChangedEventArgs args)
    {
        foreach (var callback in SelectionChanged?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler<LibrarySelectionChangedEventArgs>)callback)(this, args);
            }
            catch
            {
                // Presentation observers must not affect library state.
            }
        }
    }

    private void RaiseStatusChanged(LibraryStatusChangedEventArgs args)
    {
        foreach (var callback in StatusChanged?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler<LibraryStatusChangedEventArgs>)callback)(this, args);
            }
            catch
            {
                // Presentation observers must not affect library state.
            }
        }
    }

    private void RaiseErrorOccurred(LibraryErrorEventArgs args)
    {
        foreach (var callback in ErrorOccurred?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler<LibraryErrorEventArgs>)callback)(this, args);
            }
            catch
            {
                // Presentation observers must not affect library state.
            }
        }
    }

    private void DispatchState(Action action)
    {
        try
        {
            dispatch(action);
        }
        catch
        {
            // Durable operations must never depend on a dispatcher that is
            // already shutting down.
        }
    }

    private void StopWatchingCore(bool updateState)
    {
        var watcher = Interlocked.Exchange(ref libraryWatcher, null);
        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnLibraryFolderChanged;
            watcher.Changed -= OnLibraryFolderChanged;
            watcher.Deleted -= OnLibraryFolderChanged;
            watcher.Renamed -= OnLibraryFolderChanged;
            watcher.Error -= OnLibraryWatcherError;
            watcher.Dispose();
        }

        CancellationTokenSource? cancellation;
        lock (lifecycleGate)
        {
            cancellation = watcherCancellation;
            watcherCancellation = null;
        }

        cancellation?.Cancel();
        cancellation?.Dispose();
        if (updateState)
        {
            DispatchState(() => IsWatching = false);
        }
    }

    private Task[] BeginDispose()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
        {
            return [];
        }

        lifetimeCancellation.Cancel();
        StopWatchingCore(updateState: false);

        CancellationTokenSource? filter;
        Task[] tasks;
        lock (lifecycleGate)
        {
            filter = filterCancellation;
            filterCancellation = null;
            tasks = [filterTask, watcherTask];
        }

        filter?.Cancel();
        filter?.Dispose();
        return tasks;
    }

    private void CompleteDispose()
    {
        lifetimeCancellation.Dispose();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposeStarted != 0, this);
    }

    private static TimeSpan ValidateDelay(TimeSpan value, string parameterName)
    {
        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Debounce delays cannot be negative.");
        }

        return value;
    }

    private static string L(string key) => LocalizationService.Current.Get(key);

    private static string F(string key, params object?[] arguments) =>
        LocalizationService.Current.Format(key, arguments);

    private static Action<Action> CreateSynchronizationContextDispatch(SynchronizationContext? context)
    {
        if (context is null)
        {
            return action => action();
        }

        return action =>
        {
            if (ReferenceEquals(SynchronizationContext.Current, context))
            {
                action();
            }
            else
            {
                context.Post(static state => ((Action)state!).Invoke(), action);
            }
        };
    }

    private static Action<Action> CreateDispatcherDispatch(Dispatcher dispatcher)
    {
        return action =>
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _ = dispatcher.BeginInvoke(action, DispatcherPriority.Background);
            }
        };
    }
}

internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public BulkObservableCollection(IEnumerable<T> items)
        : base(items)
    {
    }

    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed class LibrarySelectionChangedEventArgs(
    RecordingItem? previousSelection,
    RecordingItem? selection) : EventArgs
{
    public RecordingItem? PreviousSelection { get; } = previousSelection;
    public RecordingItem? Selection { get; } = selection;
}

public sealed class LibraryStatusChangedEventArgs(string message, bool isError = false) : EventArgs
{
    public string Message { get; } = message;
    public bool IsError { get; } = isError;
}

public sealed class LibraryErrorEventArgs(string message, Exception exception) : EventArgs
{
    public string Message { get; } = message;
    public Exception Exception { get; } = exception;
}
