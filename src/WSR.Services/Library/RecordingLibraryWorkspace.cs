using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;

namespace WSR.Services.Library;

/// <summary>
/// Provides a queryable, refreshable view over one <see cref="RecordingLibrary"/>.
/// The wrapped library remains responsible for all recording persistence.
/// </summary>
public sealed class RecordingLibraryWorkspace
{
    private const int MaximumCachedTranscripts = 128;
    private const int MaximumCachedTranscriptCharacters = 4_000_000;
    private const int MaximumSingleCachedTranscriptCharacters = 1_000_000;

    private readonly RecordingLibrary library;
    private readonly RecordingSearchIndex searchIndex;
    private readonly object stateGate = new();
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly Dictionary<Guid, TranscriptSearchEntry> transcriptSearchCache = [];
    private List<RecordingItem> recordings = [];
    private long transcriptCacheAccessSequence;
    private int cachedTranscriptCharacters;

    public RecordingLibraryWorkspace(string folderPath, bool loadImmediately = true)
        : this(new RecordingLibrary(folderPath), loadImmediately)
    {
    }

    public RecordingLibraryWorkspace(
        RecordingLibrary library,
        bool loadImmediately = true,
        RecordingSearchIndex? searchIndex = null)
    {
        this.library = library ?? throw new ArgumentNullException(nameof(library));
        this.searchIndex = searchIndex ?? new RecordingSearchIndex(library.FolderPath);
        if (loadImmediately)
        {
            ReplaceSnapshot(library.LoadRecordings());
        }
    }

    public RecordingSearchIndex SearchIndex => searchIndex;

    public string FolderPath => library.FolderPath;

    /// <summary>
    /// Gets a stable copy of the latest workspace snapshot.
    /// </summary>
    public IReadOnlyList<RecordingItem> Recordings
    {
        get
        {
            lock (stateGate)
            {
                return recordings.ToArray();
            }
        }
    }

    /// <summary>
    /// Reloads recordings that are currently published by the backing library.
    /// </summary>
    public IReadOnlyList<RecordingItem> Refresh()
    {
        operationGate.Wait();
        try
        {
            return ReloadSnapshot();
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Reloads recordings without blocking the caller's thread on file-system work.
    /// </summary>
    public async Task<IReadOnlyList<RecordingItem>> RefreshAsync(
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                    () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return ReloadSnapshot();
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Searches display names, source labels, and transcript text, then applies
    /// the selected library sort. Set <paramref name="refresh"/> to include
    /// external file changes before querying.
    /// </summary>
    public IReadOnlyList<RecordingItem> Query(
        string? searchText = null,
        RecordingSortOption sort = RecordingSortOption.NewestFirst,
        bool refresh = false)
    {
        var snapshot = refresh ? Refresh() : Recordings;
        var search = searchText?.Trim();
        if (string.IsNullOrEmpty(search))
        {
            return Sort(snapshot, sort).ToList();
        }

        var matchedIds = TrySearchIndex(snapshot, search);
        IEnumerable<RecordingItem> query = matchedIds is not null
            ? snapshot.Where(recording => matchedIds.Contains(recording.Id))
            : snapshot.Where(recording =>
                recording.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                recording.Source.ToDisplayName().Contains(search, StringComparison.OrdinalIgnoreCase) ||
                TranscriptContains(recording, search));

        return Sort(query, sort).ToList();
    }

    /// <summary>
    /// Runs transcript-backed filtering away from the caller thread. Uses the
    /// rebuildable SQLite FTS5 index in %LocalAppData%\WSR\Index so searches
    /// stay fast past 128 recordings and include summaries + speaker names.
    /// </summary>
    public Task<IReadOnlyList<RecordingItem>> QueryAsync(
        string? searchText = null,
        RecordingSortOption sort = RecordingSortOption.NewestFirst,
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<RecordingItem>>(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = refresh ? Refresh() : Recordings;
                var search = searchText?.Trim();
                if (string.IsNullOrEmpty(search))
                {
                    return Sort(snapshot, sort).ToList();
                }

                var matchedIds = TrySearchIndex(snapshot, search);
                if (matchedIds is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Sort(snapshot.Where(r => matchedIds.Contains(r.Id)), sort).ToList();
                }

                var matches = new List<RecordingItem>();
                foreach (var recording in snapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (recording.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        recording.Source.ToDisplayName().Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        TranscriptContains(recording, search))
                    {
                        matches.Add(recording);
                    }
                }

                return Sort(matches, sort).ToList();
            },
            cancellationToken);
    }

    private HashSet<Guid>? TrySearchIndex(IReadOnlyList<RecordingItem> snapshot, string search)
    {
        try
        {
            searchIndex.Sync(snapshot);
            var hits = searchIndex.Search(search, Math.Max(200, snapshot.Count));
            return hits.Select(hit => hit.RecordingId).ToHashSet();
        }
        catch
        {
            // Fall back cleanly to direct file scanning if SQLite is unavailable.
            return null;
        }
    }

    /// <summary>
    /// Detects duration and imports a supported external audio file on a worker
    /// thread. The caller's source file is copied, never moved, by RecordingLibrary.
    /// </summary>
    public async Task<RecordingItem> ImportAudioAsync(
        string sourcePath,
        string? requestedName = null,
        bool refreshAfterImport = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var normalizedSourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(normalizedSourcePath))
        {
            throw new FileNotFoundException("The audio file to import was not found.", normalizedSourcePath);
        }

        var extension = Path.GetExtension(normalizedSourcePath);
        if (!extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Only WAV, MP3, and M4A audio files can be imported.");
        }

        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                    () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var durationSeconds = WaveAudioTools.ReadDurationSeconds(normalizedSourcePath);
                        cancellationToken.ThrowIfCancellationRequested();
                        var imported = library.ImportAudio(normalizedSourcePath, requestedName, durationSeconds);

                        if (refreshAfterImport)
                        {
                            ReloadSnapshot();
                        }
                        else
                        {
                            AddOrReplaceInSnapshot(imported);
                        }

                        return imported;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Renames a recording through the backing library and updates this
    /// workspace's snapshot only after persistence succeeds.
    /// </summary>
    public async Task<RecordingItem> RenameAsync(
        RecordingItem recording,
        string requestedName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedName);

        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                    () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var renamed = library.Rename(recording, requestedName);
                        InvalidateTranscriptCache(recording.Id);
                        AddOrReplaceInSnapshot(renamed);
                        return renamed;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Deletes a recording through the backing library and removes it from
    /// this workspace's snapshot only after persistence succeeds.
    /// </summary>
    public async Task DeleteAsync(
        RecordingItem recording,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);

        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(
                    () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        library.Delete(recording);
                        RemoveFromSnapshot(recording.Id);
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public void InvalidateTranscriptCache(Guid recordingId)
    {
        lock (stateGate)
        {
            RemoveTranscriptCacheLocked(recordingId);
        }

        searchIndex.Invalidate(recordingId);
    }

    public void InvalidateTranscriptCache()
    {
        lock (stateGate)
        {
            transcriptSearchCache.Clear();
            cachedTranscriptCharacters = 0;
        }

        searchIndex.Clear();
    }

    private IReadOnlyList<RecordingItem> ReloadSnapshot()
    {
        var loaded = library.LoadRecordings();
        ReplaceSnapshot(loaded);
        return Recordings;
    }

    private void ReplaceSnapshot(IReadOnlyList<RecordingItem> loaded)
    {
        var next = loaded.ToList();
        var currentIds = next.Select(item => item.Id).ToHashSet();
        lock (stateGate)
        {
            recordings = next;
            foreach (var cachedId in transcriptSearchCache.Keys.Where(id => !currentIds.Contains(id)).ToList())
            {
                RemoveTranscriptCacheLocked(cachedId);
            }
        }
    }

    private void AddOrReplaceInSnapshot(RecordingItem recording)
    {
        lock (stateGate)
        {
            recordings.RemoveAll(item => item.Id == recording.Id);
            recordings.Add(recording);
        }
    }

    private void RemoveFromSnapshot(Guid recordingId)
    {
        lock (stateGate)
        {
            recordings.RemoveAll(item => item.Id == recordingId);
            RemoveTranscriptCacheLocked(recordingId);
        }
    }

    private bool TranscriptContains(RecordingItem recording, string search)
    {
        try
        {
            var path = Path.GetFullPath(recording.TranscriptPath);
            var beforeRead = TranscriptFileStamp.TryCreate(path);
            if (beforeRead is null)
            {
                InvalidateTranscriptCache(recording.Id);
                return false;
            }

            lock (stateGate)
            {
                if (transcriptSearchCache.TryGetValue(recording.Id, out var cached) &&
                    cached.Stamp == beforeRead)
                {
                    transcriptSearchCache[recording.Id] = cached with
                    {
                        LastAccess = ++transcriptCacheAccessSequence
                    };
                    return cached.Text.Contains(search, StringComparison.OrdinalIgnoreCase);
                }
            }

            var text = File.ReadAllText(path);
            var afterRead = TranscriptFileStamp.TryCreate(path);
            if (afterRead is not null && afterRead == beforeRead)
            {
                lock (stateGate)
                {
                    CacheTranscriptLocked(recording.Id, afterRead, text);
                }
            }
            else
            {
                InvalidateTranscriptCache(recording.Id);
            }

            return text.Contains(search, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            NotSupportedException)
        {
            InvalidateTranscriptCache(recording.Id);
            return false;
        }
    }

    private void CacheTranscriptLocked(Guid recordingId, TranscriptFileStamp stamp, string text)
    {
        RemoveTranscriptCacheLocked(recordingId);
        if (text.Length > MaximumSingleCachedTranscriptCharacters)
        {
            return;
        }

        transcriptSearchCache[recordingId] = new TranscriptSearchEntry(
            stamp,
            text,
            ++transcriptCacheAccessSequence);
        cachedTranscriptCharacters += text.Length;

        while (transcriptSearchCache.Count > MaximumCachedTranscripts ||
               cachedTranscriptCharacters > MaximumCachedTranscriptCharacters)
        {
            var leastRecentlyUsed = transcriptSearchCache.MinBy(pair => pair.Value.LastAccess);
            if (leastRecentlyUsed.Key == Guid.Empty || !RemoveTranscriptCacheLocked(leastRecentlyUsed.Key))
            {
                break;
            }
        }
    }

    private bool RemoveTranscriptCacheLocked(Guid recordingId)
    {
        if (!transcriptSearchCache.Remove(recordingId, out var removed))
        {
            return false;
        }

        cachedTranscriptCharacters = Math.Max(0, cachedTranscriptCharacters - removed.Text.Length);
        return true;
    }

    private static IOrderedEnumerable<RecordingItem> Sort(
        IEnumerable<RecordingItem> source,
        RecordingSortOption sort)
    {
        var names = StringComparer.CurrentCultureIgnoreCase;
        return sort switch
        {
            RecordingSortOption.OldestFirst => source
                .OrderBy(item => item.StartedAt)
                .ThenBy(item => item.DisplayName, names)
                .ThenBy(item => item.Id),
            RecordingSortOption.NameAscending => source
                .OrderBy(item => item.DisplayName, names)
                .ThenByDescending(item => item.StartedAt)
                .ThenBy(item => item.Id),
            RecordingSortOption.NameDescending => source
                .OrderByDescending(item => item.DisplayName, names)
                .ThenByDescending(item => item.StartedAt)
                .ThenBy(item => item.Id),
            RecordingSortOption.DurationLongest => source
                .OrderByDescending(item => item.DurationSeconds)
                .ThenByDescending(item => item.StartedAt)
                .ThenBy(item => item.Id),
            RecordingSortOption.DurationShortest => source
                .OrderBy(item => item.DurationSeconds)
                .ThenByDescending(item => item.StartedAt)
                .ThenBy(item => item.Id),
            _ => source
                .OrderByDescending(item => item.StartedAt)
                .ThenBy(item => item.DisplayName, names)
                .ThenBy(item => item.Id)
        };
    }

    private sealed record TranscriptSearchEntry(TranscriptFileStamp Stamp, string Text, long LastAccess);

    private sealed record TranscriptFileStamp(string Path, DateTime LastWriteTimeUtc, long Length)
    {
        public static TranscriptFileStamp? TryCreate(string path)
        {
            var file = new FileInfo(path);
            file.Refresh();
            return file.Exists
                ? new TranscriptFileStamp(file.FullName, file.LastWriteTimeUtc, file.Length)
                : null;
        }
    }
}
