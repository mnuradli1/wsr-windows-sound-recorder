using System.Text.Json;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class RecordingLibrary
{
    public RecordingLibrary(string folderPath)
    {
        FolderPath = StoragePath.NormalizeRoot(folderPath);
    }

    public string FolderPath { get; }

    public IReadOnlyList<RecordingItem> LoadRecordings()
    {
        EnsureFolderExists();
        ResumePendingDeletes();
        ResumePendingMigrations();
        ResumePendingPublications();

        var candidates = Directory
            .EnumerateFiles(FolderPath, "*.json", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal))
            .Where(IsRecordingMetadataCandidate)
            .Select(ReadRecordingOrNull)
            .OfType<RecordingItem>()
            .ToList();
        var duplicateIds = candidates
            .GroupBy(item => item.Id)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();

        // Reject every member of a duplicate-ID group. Choosing either copy could
        // attach one recording's sidecars or queued jobs to another recording.
        return candidates
            .Where(item => !duplicateIds.Contains(item.Id))
            .OrderByDescending(item => item.StartedAt)
            .ToList();
    }

    public RecordingItem FinishRecording(
        string temporaryAudioPath,
        string requestedName,
        AudioSource source,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        double? durationSecondsOverride = null,
        int? segmentCount = null,
        DateTimeOffset? recoveredAt = null,
        string? recoveryNote = null,
        Guid? recordingId = null)
    {
        EnsureFolderExists();
        var sourceAudioPath = Path.GetFullPath(temporaryAudioPath);
        if (!File.Exists(sourceAudioPath))
        {
            throw new FileNotFoundException("The completed recording audio file was not found.", sourceAudioPath);
        }

        var baseName = UniqueBaseName(FileNameSanitizer.SanitizedBaseName(requestedName));
        var id = recordingId is { } requestedId && requestedId != Guid.Empty
            ? requestedId
            : Guid.NewGuid();
        EnsureRecordingIdAvailable(id);
        var storageKey = StorageKeyFor(id);
        var extension = Path.GetExtension(sourceAudioPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".wav";
        }

        var destinationAudioPath = StoragePath.CombineContained(FolderPath, $"{storageKey}{extension}");
        var movedAudio = false;
        var now = DateTimeOffset.UtcNow;
        var metadata = new RecordingMetadata
        {
            Id = id,
            StorageKey = storageKey,
            DisplayName = baseName,
            Source = source,
            AudioFileName = Path.GetFileName(destinationAudioPath),
            StartedAt = startedAt,
            EndedAt = endedAt,
            DurationSeconds = Math.Max(0, durationSecondsOverride ?? (endedAt - startedAt).TotalSeconds),
            CreatedAt = now,
            UpdatedAt = now,
            SegmentCount = segmentCount,
            RecoveredAt = recoveredAt,
            RecoveryNote = string.IsNullOrWhiteSpace(recoveryNote) ? null : recoveryNote.Trim()
        };
        var item = new RecordingItem(metadata, FolderPath);
        EnsureOwnedAndValid(item);
        var publicationPath = WritePublicationJournal(metadata);
        try
        {
            if (!StoragePath.PathsEqual(sourceAudioPath, destinationAudioPath))
            {
                if (File.Exists(destinationAudioPath))
                {
                    throw new IOException($"A recording file named '{Path.GetFileName(destinationAudioPath)}' already exists.");
                }

                File.Move(sourceAudioPath, destinationAudioPath);
                movedAudio = true;
            }

            WriteMetadata(metadata, item.MetadataPath);
            StorageFile.Delete(publicationPath);
            return item;
        }
        catch
        {
            // If publishing metadata fails, put the source artifact back so the
            // caller can retry or recover it instead of leaving an untracked file.
            if (movedAudio && !File.Exists(sourceAudioPath) && File.Exists(destinationAudioPath))
            {
                try
                {
                    File.Move(destinationAudioPath, sourceAudioPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (!File.Exists(destinationAudioPath))
            {
                TryDelete(publicationPath);
            }

            throw;
        }
    }

    /// <summary>
    /// Creates a standalone note (no audio file required) so WSR works as a
    /// note-first workspace. Audio can be recorded and attached later via
    /// AttachAudioToNote without losing note content, tags, folder, or links.
    /// </summary>
    public RecordingItem CreateStandaloneNote(
        string requestedTitle,
        string? folderName = null,
        string? initialNotes = null,
        IReadOnlyList<string>? tags = null)
    {
        EnsureFolderExists();
        var baseName = UniqueBaseName(FileNameSanitizer.SanitizedBaseName(
            string.IsNullOrWhiteSpace(requestedTitle) ? $"Note {DateTime.Now:yyyy-MM-dd HH.mm}" : requestedTitle));
        var id = Guid.NewGuid();
        var storageKey = StorageKeyFor(id);
        var now = DateTimeOffset.UtcNow;
        var metadata = new RecordingMetadata
        {
            Id = id,
            StorageKey = storageKey,
            DisplayName = baseName,
            Source = AudioSource.Microphone,
            AudioFileName = $"{storageKey}.wav",
            StartedAt = now,
            EndedAt = now,
            DurationSeconds = 0,
            CreatedAt = now,
            UpdatedAt = now,
            IsNoteOnly = true,
            FolderName = string.IsNullOrWhiteSpace(folderName) ? null : folderName.Trim(),
            ManualNotes = string.IsNullOrWhiteSpace(initialNotes) ? null : initialNotes.Trim(),
            Tags = tags is { Count: > 0 }
                ? tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim().TrimStart('#')).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : null
        };
        var item = new RecordingItem(metadata, FolderPath);
        EnsureOwnedAndValid(item);
        WriteMetadata(metadata, item.MetadataPath);
        return new RecordingItem(metadata, FolderPath);
    }

    /// <summary>
    /// Attaches a newly captured audio recording directly onto an existing
    /// standalone note ("Record into this Note"), preserving its ID, notes,
    /// folder, tags, pinned state, and backlinks.
    /// </summary>
    public RecordingItem AttachAudioToNote(
        RecordingItem noteItem,
        string temporaryAudioPath,
        AudioSource source,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        double? durationSecondsOverride = null,
        int? segmentCount = null)
    {
        EnsureFolderExists();
        EnsureOwnedAndValid(noteItem);
        EnsureImmutableStorage(noteItem);

        var sourceAudioPath = Path.GetFullPath(temporaryAudioPath);
        if (!File.Exists(sourceAudioPath))
        {
            throw new FileNotFoundException("The completed recording audio file was not found.", sourceAudioPath);
        }

        var extension = Path.GetExtension(sourceAudioPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".wav";
        }

        var storageKey = noteItem.StorageKey;
        var destinationAudioPath = StoragePath.CombineContained(FolderPath, $"{storageKey}{extension}");
        if (!StoragePath.PathsEqual(sourceAudioPath, destinationAudioPath))
        {
            File.Move(sourceAudioPath, destinationAudioPath, overwrite: true);
        }

        noteItem.Metadata.Source = source;
        noteItem.Metadata.AudioFileName = Path.GetFileName(destinationAudioPath);
        noteItem.Metadata.StartedAt = startedAt;
        noteItem.Metadata.EndedAt = endedAt;
        noteItem.Metadata.DurationSeconds = Math.Max(0, durationSecondsOverride ?? (endedAt - startedAt).TotalSeconds);
        noteItem.Metadata.SegmentCount = segmentCount;
        noteItem.Metadata.IsNoteOnly = false;
        noteItem.Metadata.IsAudioOffloaded = false;
        noteItem.Metadata.UpdatedAt = DateTimeOffset.UtcNow;

        WriteMetadata(noteItem.Metadata, noteItem.MetadataPath);
        return new RecordingItem(noteItem.Metadata, FolderPath);
    }

    /// <summary>
    /// Appends a timestamped quick note entry into today's Daily Note (creating
    /// it automatically in the requested folder if it does not yet exist).
    /// </summary>
    public RecordingItem AppendToDailyNote(
        string noteText,
        DateTimeOffset? localNow = null,
        string? folderName = "Inbox",
        IReadOnlyList<string>? tags = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteText);
        var now = localNow ?? DateTimeOffset.Now;
        var dailyTitle = $"Daily Note {now:yyyy-MM-dd}";
        var existing = LoadRecordings().FirstOrDefault(
            r => string.Equals(r.DisplayName, dailyTitle, StringComparison.OrdinalIgnoreCase));

        var stampedEntry = $"- ({now:HH:mm}) {noteText.Trim()}";
        if (existing is null)
        {
            return CreateStandaloneNote(dailyTitle, folderName, stampedEntry, tags ?? ["daily"]);
        }

        var combined = string.IsNullOrWhiteSpace(existing.Metadata.ManualNotes)
            ? stampedEntry
            : $"{existing.Metadata.ManualNotes.TrimEnd()}\n{stampedEntry}";
        existing.Metadata.ManualNotes = combined;
        if (tags is { Count: > 0 })
        {
            existing.Metadata.Tags = (existing.Metadata.Tags ?? [])
                .Concat(tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim().TrimStart('#')))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return UpdateMetadata(existing);
    }

    public RecordingItem ImportAudio(
        string sourcePath,
        string? requestedName = null,
        double? durationSeconds = null)
    {
        EnsureFolderExists();
        var sourceAudioPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(sourceAudioPath))
        {
            throw new FileNotFoundException("The audio file to import was not found.", sourceAudioPath);
        }

        var extension = Path.GetExtension(sourceAudioPath);
        var normalizedExtension = extension.ToLowerInvariant();
        if (normalizedExtension is not (".wav" or ".mp3" or ".m4a"))
        {
            throw new NotSupportedException("Only WAV, MP3, and M4A audio files can be imported.");
        }

        var fallbackName = Path.GetFileNameWithoutExtension(sourceAudioPath);
        var baseName = UniqueBaseName(FileNameSanitizer.SanitizedBaseName(
            string.IsNullOrWhiteSpace(requestedName) ? fallbackName : requestedName));
        var id = Guid.NewGuid();
        var storageKey = StorageKeyFor(id);
        var destinationAudioPath = StoragePath.CombineContained(FolderPath, $"{storageKey}{extension}");
        var copiedAudio = false;
        var importedAt = DateTimeOffset.UtcNow;
        var normalizedDuration = Math.Max(0, durationSeconds ?? 0);
        var metadata = new RecordingMetadata
        {
            Id = id,
            StorageKey = storageKey,
            DisplayName = baseName,
            Source = AudioSource.Microphone,
            AudioFileName = Path.GetFileName(destinationAudioPath),
            StartedAt = importedAt,
            EndedAt = importedAt.AddSeconds(normalizedDuration),
            DurationSeconds = normalizedDuration,
            CreatedAt = importedAt,
            UpdatedAt = importedAt,
            ImportedAt = importedAt
        };
        var item = new RecordingItem(metadata, FolderPath);
        EnsureOwnedAndValid(item);
        var publicationPath = WritePublicationJournal(metadata);
        try
        {
            StorageFile.WriteNew(destinationAudioPath, destinationStream =>
            {
                using var sourceStream = new FileStream(
                    sourceAudioPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 81920,
                    FileOptions.SequentialScan);
                sourceStream.CopyTo(destinationStream);
            });
            copiedAudio = true;

            WriteMetadata(metadata, item.MetadataPath);
            StorageFile.Delete(publicationPath);
            return item;
        }
        catch
        {
            // Import is copy-only: the caller's source is never moved or deleted.
            // Remove only the destination we created if publishing metadata fails.
            if (copiedAudio)
            {
                TryDelete(destinationAudioPath);
            }

            if (!File.Exists(destinationAudioPath))
            {
                TryDelete(publicationPath);
            }

            throw;
        }
    }

    public RecordingItem Rename(RecordingItem recording, string requestedName)
    {
        EnsureFolderExists();
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);

        var baseName = UniqueBaseName(FileNameSanitizer.SanitizedBaseName(requestedName), recording.DisplayName);
        var oldDisplayName = recording.Metadata.DisplayName;
        var oldUpdatedAt = recording.Metadata.UpdatedAt;

        try
        {
            recording.Metadata.DisplayName = baseName;
            recording.Metadata.UpdatedAt = DateTimeOffset.UtcNow;
            var renamed = new RecordingItem(recording.Metadata, FolderPath);
            EnsureOwnedAndValid(renamed);
            WriteMetadata(recording.Metadata, renamed.MetadataPath);
            return renamed;
        }
        catch
        {
            recording.Metadata.DisplayName = oldDisplayName;
            recording.Metadata.UpdatedAt = oldUpdatedAt;
            throw;
        }
    }

    public void Delete(RecordingItem recording)
    {
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);
        var operation = new DeleteOperation
        {
            RecordingId = recording.Id,
            AudioFileName = Path.GetFileName(recording.AudioPath),
            Files = RecordingOwnedPaths(recording)
                .Select(path => Path.GetFileName(path)!)
                .ToList()
        };
        var journalPath = DeleteJournalPath(recording.Id);
        StorageFile.WriteJson(journalPath, operation);
        CompleteDelete(operation, journalPath);
    }

    public void WriteTranscript(string transcript, RecordingItem recording)
    {
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);
        StorageFile.WriteAllText(recording.TranscriptPath, transcript);
    }

    public void WriteTranscriptSegments(IReadOnlyList<TranscriptSegment> segments, RecordingItem recording)
    {
        ArgumentNullException.ThrowIfNull(segments);
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);
        StorageFile.WriteJson(recording.TranscriptSegmentsPath, segments);
    }

    public void WriteTranscriptBundle(
        string transcript,
        IReadOnlyList<TranscriptSegment> segments,
        RecordingItem recording)
    {
        ArgumentNullException.ThrowIfNull(segments);
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);
        var transcriptBefore = FileSnapshot.Capture(recording.TranscriptPath);
        var segmentsBefore = FileSnapshot.Capture(recording.TranscriptSegmentsPath);
        try
        {
            StorageFile.WriteAllText(recording.TranscriptPath, transcript);
            StorageFile.WriteJson(recording.TranscriptSegmentsPath, segments);
        }
        catch
        {
            transcriptBefore.Restore();
            segmentsBefore.Restore();
            throw;
        }
    }

    public IReadOnlyList<TranscriptSegment> LoadTranscriptSegments(RecordingItem recording)
    {
        EnsureOwnedAndValid(recording);
        return StorageFile.TryReadJson<List<TranscriptSegment>>(recording.TranscriptSegmentsPath, out var segments)
            ? segments!
            : [];
    }

    public void WriteSummary(string summary, RecordingItem recording)
    {
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);
        StorageFile.WriteAllText(recording.SummaryPath, summary);
    }

    public RecordingItem UpdateMetadata(RecordingItem recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        EnsureFolderExists();
        EnsureOwnedAndValid(recording);
        EnsureImmutableStorage(recording);
        recording.Metadata.UpdatedAt = DateTimeOffset.UtcNow;
        var updated = new RecordingItem(recording.Metadata, FolderPath);
        EnsureOwnedAndValid(updated);
        WriteMetadata(recording.Metadata, updated.MetadataPath);
        return updated;
    }

    private RecordingItem? ReadRecordingOrNull(string metadataPath)
    {
        var primaryKind = InspectMetadataKind(metadataPath);
        if (primaryKind == MetadataKind.Legacy)
        {
            return ReadLegacyRecordingOrNull(metadataPath);
        }

        var canRecoverOwnedBackup = primaryKind == MetadataKind.Malformed &&
                                    InspectMetadataKind(StorageFile.BackupPathFor(metadataPath)) == MetadataKind.Current;
        if (primaryKind != MetadataKind.Current && !canRecoverOwnedBackup)
        {
            return null;
        }

        bool IsValid(RecordingMetadata metadata) =>
            HasCurrentSchema(metadata) && IsValidMetadata(metadata, metadataPath);

        if (!StorageFile.TryReadJson<RecordingMetadata>(metadataPath, out var metadata, IsValid))
        {
            return null;
        }

        var item = new RecordingItem(metadata!, FolderPath);
        return File.Exists(item.AudioPath) || item.Metadata.IsAudioOffloaded || item.Metadata.IsNoteOnly ? item : null;
    }

    private RecordingItem? ReadLegacyRecordingOrNull(string metadataPath)
    {
        try
        {
            var json = File.ReadAllText(metadataPath);
            if (InspectMetadataJson(json) != MetadataKind.Legacy)
            {
                return null;
            }

            var metadata = JsonSerializer.Deserialize<RecordingMetadata>(json, JsonDefaults.Options);
            if (metadata is null)
            {
                return null;
            }

            // Legacy metadata is upgraded in memory. It is stamped on disk only
            // on the next explicit WSR write, so merely browsing a mixed folder
            // never mutates or quarantines an ambiguous user-owned JSON file.
            StampCurrentSchema(metadata);
            if (!IsValidMetadata(metadata, metadataPath))
            {
                return null;
            }

            var item = new RecordingItem(metadata, FolderPath);
            return File.Exists(item.AudioPath) ? item : null;
        }
        catch (Exception exception) when (
            exception is JsonException or
            IOException or
            UnauthorizedAccessException or
            NotSupportedException)
        {
            return null;
        }
    }

    private void EnsureImmutableStorage(RecordingItem recording)
    {
        if (recording.UsesImmutableStorage)
        {
            return;
        }

        var storageKey = StorageKeyFor(recording.Id);
        var migratedMetadata = CloneMetadata(recording.Metadata);
        migratedMetadata.StorageKey = storageKey;
        migratedMetadata.AudioFileName = $"{storageKey}{Path.GetExtension(recording.AudioPath)}";
        migratedMetadata.UpdatedAt = DateTimeOffset.UtcNow;
        StampCurrentSchema(migratedMetadata);
        var migrated = new RecordingItem(migratedMetadata, FolderPath);
        EnsureOwnedAndValid(migrated);

        var moves = new List<MigrationMove>
        {
            new() { SourceFileName = Path.GetFileName(recording.AudioPath), DestinationFileName = Path.GetFileName(migrated.AudioPath), Required = true },
            new() { SourceFileName = Path.GetFileName(recording.TranscriptPath), DestinationFileName = Path.GetFileName(migrated.TranscriptPath) },
            new() { SourceFileName = Path.GetFileName(recording.TranscriptSegmentsPath), DestinationFileName = Path.GetFileName(migrated.TranscriptSegmentsPath) },
            new() { SourceFileName = Path.GetFileName(recording.SummaryPath), DestinationFileName = Path.GetFileName(migrated.SummaryPath) },
            new() { SourceFileName = Path.GetFileName(StorageFile.BackupPathFor(recording.TranscriptPath)), DestinationFileName = Path.GetFileName(StorageFile.BackupPathFor(migrated.TranscriptPath)) },
            new() { SourceFileName = Path.GetFileName(StorageFile.BackupPathFor(recording.TranscriptSegmentsPath)), DestinationFileName = Path.GetFileName(StorageFile.BackupPathFor(migrated.TranscriptSegmentsPath)) },
            new() { SourceFileName = Path.GetFileName(StorageFile.BackupPathFor(recording.SummaryPath)), DestinationFileName = Path.GetFileName(StorageFile.BackupPathFor(migrated.SummaryPath)) }
        };
        var operation = new MigrationOperation
        {
            RecordingId = recording.Id,
            LegacyMetadataFileName = Path.GetFileName(recording.MetadataPath),
            LegacyAudioFileName = Path.GetFileName(recording.AudioPath),
            Metadata = migratedMetadata,
            Moves = moves
        };
        ValidateMigrationCanStart(operation);
        var journalPath = MigrationJournalPath(recording.Id);
        StorageFile.WriteJson(journalPath, operation);
        CompleteMigration(operation, journalPath);

        recording.Metadata.StorageKey = migratedMetadata.StorageKey;
        recording.Metadata.AudioFileName = migratedMetadata.AudioFileName;
        recording.Metadata.UpdatedAt = migratedMetadata.UpdatedAt;
        StampCurrentSchema(recording.Metadata);
    }

    private void ValidateMigrationCanStart(MigrationOperation operation)
    {
        foreach (var move in operation.Moves)
        {
            var source = StoragePath.CombineContained(FolderPath, move.SourceFileName);
            var destination = StoragePath.CombineContained(FolderPath, move.DestinationFileName);
            if (StoragePath.PathsEqual(source, destination))
            {
                continue;
            }

            if (move.Required && !File.Exists(source))
            {
                throw new FileNotFoundException("A required recording artifact is missing.", source);
            }

            if (File.Exists(source) && (File.Exists(destination) || Directory.Exists(destination)))
            {
                throw new IOException($"A migration target named '{move.DestinationFileName}' already exists.");
            }
        }
    }

    private void ResumePendingDeletes()
    {
        foreach (var journalPath in Directory.EnumerateFiles(FolderPath, ".delete-*.json", SearchOption.TopDirectoryOnly))
        {
            if (!TryParseJournalId(journalPath, ".delete-", out var id))
            {
                continue;
            }

            bool IsValid(DeleteOperation operation) =>
                operation.Schema == DeleteOperation.CurrentSchema &&
                operation.SchemaVersion == DeleteOperation.CurrentSchemaVersion &&
                operation.RecordingId == id &&
                operation.RecordingId != Guid.Empty &&
                IsValidDeleteFileSet(operation);
            if (StorageFile.TryReadJson<DeleteOperation>(journalPath, out var operation, IsValid))
            {
                CompleteDelete(operation!, journalPath);
            }
        }
    }

    private void CompleteDelete(DeleteOperation operation, string journalPath)
    {
        foreach (var fileName in operation.Files)
        {
            StorageFile.Delete(StoragePath.CombineContained(FolderPath, fileName));
        }

        // A durable delete tombstone wins over any older interrupted publication
        // or migration for the same identity, preventing startup from resurrecting
        // a recording the user already deleted.
        StorageFile.Delete(PublicationJournalPath(operation.RecordingId));
        StorageFile.Delete(MigrationJournalPath(operation.RecordingId));
        StorageFile.Delete(journalPath);
    }

    private static bool IsValidDeleteFileSet(DeleteOperation operation)
    {
        var storageKey = StorageKeyFor(operation.RecordingId);
        if (!StoragePath.IsSimpleName(operation.AudioFileName) ||
            !string.Equals(
                Path.GetFileNameWithoutExtension(operation.AudioFileName),
                storageKey,
                StringComparison.OrdinalIgnoreCase) ||
            operation.Files is not { Count: 5 } ||
            operation.Files.Any(file => !StoragePath.IsSimpleName(file)))
        {
            return false;
        }

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            operation.AudioFileName,
            $"{storageKey}.json",
            $"{storageKey}.transcript.txt",
            $"{storageKey}.transcript.segments.json",
            $"{storageKey}.summary.md"
        };
        return expected.SetEquals(operation.Files);
    }

    private void ResumePendingMigrations()
    {
        foreach (var journalPath in Directory.EnumerateFiles(FolderPath, ".migrate-*.json", SearchOption.TopDirectoryOnly))
        {
            if (!TryParseJournalId(journalPath, ".migrate-", out var id))
            {
                continue;
            }

            bool IsValid(MigrationOperation operation) => IsValidMigration(operation, id);
            if (StorageFile.TryReadJson<MigrationOperation>(journalPath, out var operation, IsValid))
            {
                CompleteMigration(operation!, journalPath);
            }
        }
    }

    private bool IsValidMigration(MigrationOperation operation, Guid expectedId)
    {
        if (operation.Schema != MigrationOperation.CurrentSchema ||
            operation.SchemaVersion != MigrationOperation.CurrentSchemaVersion ||
            expectedId == Guid.Empty ||
            operation.RecordingId != expectedId ||
            operation.Metadata is null ||
            operation.Metadata.Id != expectedId ||
            !StoragePath.IsSimpleName(operation.LegacyMetadataFileName) ||
            !StoragePath.IsSimpleName(operation.LegacyAudioFileName) ||
            operation.Moves is not { Count: 7 } ||
            operation.Moves.Any(move =>
                !StoragePath.IsSimpleName(move.SourceFileName) ||
                !StoragePath.IsSimpleName(move.DestinationFileName)))
        {
            return false;
        }

        var migrated = new RecordingItem(operation.Metadata, FolderPath);
        return IsValidMetadata(operation.Metadata, migrated.MetadataPath) &&
               HasExpectedMigrationMoves(operation, migrated);
    }

    private static bool HasExpectedMigrationMoves(MigrationOperation operation, RecordingItem migrated)
    {
        var legacyBase = Path.GetFileNameWithoutExtension(operation.LegacyMetadataFileName);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            MigrationMoveKey(operation.LegacyAudioFileName, Path.GetFileName(migrated.AudioPath)!),
            MigrationMoveKey($"{legacyBase}.transcript.txt", Path.GetFileName(migrated.TranscriptPath)!),
            MigrationMoveKey($"{legacyBase}.transcript.segments.json", Path.GetFileName(migrated.TranscriptSegmentsPath)!),
            MigrationMoveKey($"{legacyBase}.summary.md", Path.GetFileName(migrated.SummaryPath)!),
            MigrationMoveKey($"{legacyBase}.transcript.txt.bak", Path.GetFileName(StorageFile.BackupPathFor(migrated.TranscriptPath))!),
            MigrationMoveKey($"{legacyBase}.transcript.segments.json.bak", Path.GetFileName(StorageFile.BackupPathFor(migrated.TranscriptSegmentsPath))!),
            MigrationMoveKey($"{legacyBase}.summary.md.bak", Path.GetFileName(StorageFile.BackupPathFor(migrated.SummaryPath))!)
        };
        var actual = operation.Moves
            .Select(move => MigrationMoveKey(move.SourceFileName, move.DestinationFileName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return expected.SetEquals(actual) &&
               operation.Moves.Count(move => move.Required) == 1 &&
               operation.Moves.Single(move => move.Required).SourceFileName.Equals(
                   operation.LegacyAudioFileName,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string MigrationMoveKey(string source, string destination) =>
        $"{source}\n{destination}";

    private void CompleteMigration(MigrationOperation operation, string journalPath)
    {
        foreach (var move in operation.Moves)
        {
            var source = StoragePath.CombineContained(FolderPath, move.SourceFileName);
            var destination = StoragePath.CombineContained(FolderPath, move.DestinationFileName);
            if (StoragePath.PathsEqual(source, destination))
            {
                if (move.Required && !File.Exists(source))
                {
                    throw new FileNotFoundException("A required recording artifact is missing.", source);
                }

                continue;
            }

            if (File.Exists(source))
            {
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    throw new IOException($"A migration target named '{move.DestinationFileName}' already exists.");
                }

                File.Move(source, destination);
            }
            else if (move.Required && !File.Exists(destination))
            {
                throw new FileNotFoundException("A required recording artifact is missing.", source);
            }
        }

        var migrated = new RecordingItem(operation.Metadata, FolderPath);
        WriteMetadata(operation.Metadata, migrated.MetadataPath);
        var legacyMetadataPath = StoragePath.CombineContained(FolderPath, operation.LegacyMetadataFileName);
        if (!StoragePath.PathsEqual(legacyMetadataPath, migrated.MetadataPath))
        {
            StorageFile.Delete(legacyMetadataPath);
        }

        StorageFile.Delete(journalPath);
    }

    private string WritePublicationJournal(RecordingMetadata metadata)
    {
        var journalPath = PublicationJournalPath(metadata.Id);
        StorageFile.WriteJson(journalPath, new PublicationOperation
        {
            RecordingId = metadata.Id,
            Metadata = CloneMetadata(metadata)
        });
        return journalPath;
    }

    private void ResumePendingPublications()
    {
        foreach (var journalPath in Directory.EnumerateFiles(FolderPath, ".publish-*.json", SearchOption.TopDirectoryOnly))
        {
            if (!TryParseJournalId(journalPath, ".publish-", out var id))
            {
                continue;
            }

            bool IsValid(PublicationOperation operation)
            {
                if (operation.Schema != PublicationOperation.CurrentSchema ||
                    operation.SchemaVersion != PublicationOperation.CurrentSchemaVersion ||
                    operation.RecordingId != id ||
                    id == Guid.Empty ||
                    operation.Metadata is null ||
                    operation.Metadata.Id != id)
                {
                    return false;
                }

                var item = new RecordingItem(operation.Metadata, FolderPath);
                return IsValidMetadata(operation.Metadata, item.MetadataPath);
            }

            if (!StorageFile.TryReadJson<PublicationOperation>(journalPath, out var operation, IsValid))
            {
                continue;
            }

            var item = new RecordingItem(operation!.Metadata, FolderPath);
            if (!File.Exists(item.AudioPath))
            {
                // The publisher may still be copying/moving the audio on another
                // worker. Keep the small journal so a later load can retry rather
                // than opening a crash window by deleting it prematurely.
                continue;
            }

            if (File.Exists(item.MetadataPath))
            {
                var existing = ReadRecordingOrNull(item.MetadataPath);
                if (existing?.Id == item.Id)
                {
                    StorageFile.Delete(journalPath);
                }

                continue;
            }

            WriteMetadata(operation.Metadata, item.MetadataPath);
            StorageFile.Delete(journalPath);
        }
    }

    private static bool TryParseJournalId(string path, string prefix, out Guid id)
    {
        var fileName = Path.GetFileName(path);
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) ||
            !fileName.EndsWith(".json", StringComparison.Ordinal))
        {
            id = Guid.Empty;
            return false;
        }

        return Guid.TryParse(fileName[prefix.Length..^5], out id) && id != Guid.Empty;
    }

    private string DeleteJournalPath(Guid id) =>
        StoragePath.CombineContained(FolderPath, $".delete-{id:N}.json");

    private string MigrationJournalPath(Guid id) =>
        StoragePath.CombineContained(FolderPath, $".migrate-{id:N}.json");

    private string PublicationJournalPath(Guid id) =>
        StoragePath.CombineContained(FolderPath, $".publish-{id:N}.json");

    private static IReadOnlyList<string> RecordingOwnedPaths(RecordingItem recording) =>
    [
        recording.AudioPath,
        recording.TranscriptPath,
        recording.TranscriptSegmentsPath,
        recording.SummaryPath,
        recording.MetadataPath
    ];

    private static string StorageKeyFor(Guid id) => $"recording-{id:N}";

    private static RecordingMetadata CloneMetadata(RecordingMetadata metadata) =>
        JsonSerializer.Deserialize<RecordingMetadata>(
            JsonSerializer.Serialize(metadata, JsonDefaults.Options),
            JsonDefaults.Options)!;

    private sealed record FileSnapshot(string Path, byte[]? Content)
    {
        public static FileSnapshot Capture(string path) =>
            new(path, File.Exists(path) ? File.ReadAllBytes(path) : null);

        public void Restore()
        {
            try
            {
                if (Content is null)
                {
                    StorageFile.Delete(Path);
                    return;
                }

                StorageFile.Write(Path, stream => stream.Write(Content));
            }
            catch
            {
                // The original publication failure remains the primary error;
                // StorageFile backups still provide a recovery copy.
            }
        }
    }

    private static bool IsRecordingMetadataCandidate(string path)
    {
        var primaryKind = InspectMetadataKind(path);
        return primaryKind is MetadataKind.Current or MetadataKind.Legacy ||
               primaryKind == MetadataKind.Malformed &&
               InspectMetadataKind(StorageFile.BackupPathFor(path)) == MetadataKind.Current;
    }

    private static MetadataKind InspectMetadataKind(string path)
    {
        if (!File.Exists(path))
        {
            return MetadataKind.Missing;
        }

        try
        {
            return InspectMetadataJson(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return MetadataKind.Unavailable;
        }
        catch (UnauthorizedAccessException)
        {
            return MetadataKind.Unavailable;
        }
    }

    private static MetadataKind InspectMetadataJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return MetadataKind.Foreign;
            }

            if (root.TryGetProperty("schema", out var schema))
            {
                if (schema.ValueKind != JsonValueKind.String ||
                    !string.Equals(schema.GetString(), RecordingMetadata.CurrentSchema, StringComparison.Ordinal))
                {
                    return MetadataKind.Foreign;
                }

                return root.TryGetProperty("schemaVersion", out var version) &&
                       version.TryGetInt32(out var versionNumber) &&
                       versionNumber >= RecordingMetadata.MinimumSupportedSchemaVersion &&
                       versionNumber <= RecordingMetadata.CurrentSchemaVersion
                    ? MetadataKind.Current
                    : MetadataKind.UnsupportedWsr;
            }

            return HasLegacyRecordingMetadataSignature(root)
                ? MetadataKind.Legacy
                : MetadataKind.Foreign;
        }
        catch (JsonException)
        {
            // A unique explicit marker is sufficient to treat malformed content
            // as WSR-owned. Legacy field names are intentionally not sufficient:
            // they can occur in unrelated JSON and must never grant quarantine.
            return json.Contains("\"schema\"", StringComparison.Ordinal) &&
                   json.Contains($"\"{RecordingMetadata.CurrentSchema}\"", StringComparison.Ordinal)
                ? MetadataKind.Current
                : MetadataKind.Malformed;
        }
    }

    private static bool HasLegacyRecordingMetadataSignature(JsonElement value)
    {
        return value.TryGetProperty("id", out _) &&
               value.TryGetProperty("displayName", out _) &&
               value.TryGetProperty("audioFileName", out _) &&
               value.TryGetProperty("durationSeconds", out _) &&
               value.TryGetProperty("createdAt", out _);
    }

    private static bool HasCurrentSchema(RecordingMetadata metadata)
    {
        return string.Equals(metadata.Schema, RecordingMetadata.CurrentSchema, StringComparison.Ordinal) &&
               metadata.SchemaVersion >= RecordingMetadata.MinimumSupportedSchemaVersion &&
               metadata.SchemaVersion <= RecordingMetadata.CurrentSchemaVersion;
    }

    private bool IsValidMetadata(RecordingMetadata metadata, string expectedMetadataPath)
    {
        if (metadata.Id == Guid.Empty ||
            !StoragePath.IsSimpleName(metadata.DisplayName) ||
            !StoragePath.IsSimpleName(metadata.AudioFileName))
        {
            return false;
        }

        var usesImmutableStorage = !string.IsNullOrWhiteSpace(metadata.StorageKey);
        var storageKey = usesImmutableStorage ? metadata.StorageKey! : metadata.DisplayName;
        if (!StoragePath.IsSimpleName(storageKey) ||
            usesImmutableStorage &&
            (!string.Equals(storageKey, StorageKeyFor(metadata.Id), StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(
                 Path.GetFileNameWithoutExtension(metadata.AudioFileName),
                 storageKey,
                 StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        try
        {
            var audioPath = StoragePath.CombineContained(FolderPath, metadata.AudioFileName);
            var metadataPath = StoragePath.CombineContained(FolderPath, $"{storageKey}.json");
            var transcriptPath = StoragePath.CombineContained(FolderPath, $"{storageKey}.transcript.txt");
            var segmentsPath = StoragePath.CombineContained(FolderPath, $"{storageKey}.transcript.segments.json");
            var summaryPath = StoragePath.CombineContained(FolderPath, $"{storageKey}.summary.md");
            return StoragePath.IsContained(FolderPath, audioPath) &&
                   StoragePath.IsContained(FolderPath, transcriptPath) &&
                   StoragePath.IsContained(FolderPath, segmentsPath) &&
                   StoragePath.IsContained(FolderPath, summaryPath) &&
                   StoragePath.PathsEqual(metadataPath, expectedMetadataPath);
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            IOException or
            NotSupportedException)
        {
            return false;
        }
    }

    private void EnsureOwnedAndValid(RecordingItem recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (!StoragePath.PathsEqual(recording.FolderPath, FolderPath) ||
            !HasCurrentSchema(recording.Metadata) ||
            !IsValidMetadata(recording.Metadata, recording.MetadataPath))
        {
            throw new InvalidDataException("The recording does not belong to this recordings folder or contains an unsafe path.");
        }
    }

    private void EnsureFolderExists()
    {
        Directory.CreateDirectory(FolderPath);
    }

    private string UniqueBaseName(string requested, string? allowing = null)
    {
        var existingNames = Directory
            .EnumerateFiles(FolderPath, "*.json", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal))
            .Where(IsRecordingMetadataCandidate)
            .Select(ReadRecordingOrNull)
            .OfType<RecordingItem>()
            .Select(item => item.DisplayName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = requested;
        var index = 2;
        while (!string.Equals(candidate, allowing, StringComparison.OrdinalIgnoreCase) && existingNames.Contains(candidate))
        {
            candidate = $"{requested} {index}";
            index += 1;
        }

        return candidate;
    }

    private void EnsureRecordingIdAvailable(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new InvalidDataException("A recording must have a non-empty ID.");
        }

        var storageKey = StorageKeyFor(id);
        if (File.Exists(PublicationJournalPath(id)) ||
            File.Exists(MigrationJournalPath(id)) ||
            File.Exists(DeleteJournalPath(id)) ||
            Directory.EnumerateFiles(FolderPath, $"{storageKey}.*", SearchOption.TopDirectoryOnly).Any() ||
            Directory.EnumerateFiles(FolderPath, "*.json", SearchOption.TopDirectoryOnly)
                .Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal))
                .Where(IsRecordingMetadataCandidate)
                .Select(ReadRecordingOrNull)
                .OfType<RecordingItem>()
                .Any(item => item.Id == id))
        {
            throw new InvalidDataException($"A recording with ID '{id}' already exists.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            StorageFile.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void WriteMetadata(RecordingMetadata metadata, string path)
    {
        StampCurrentSchema(metadata);
        StorageFile.WriteJson(path, metadata);
    }

    private static void StampCurrentSchema(RecordingMetadata metadata)
    {
        metadata.Schema = RecordingMetadata.CurrentSchema;
        metadata.SchemaVersion = RecordingMetadata.CurrentSchemaVersion;
    }

    private sealed class DeleteOperation
    {
        public const string CurrentSchema = "wsr.recording-delete";
        public const int CurrentSchemaVersion = 1;

        public string Schema { get; set; } = CurrentSchema;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public Guid RecordingId { get; set; }
        public string AudioFileName { get; set; } = "";
        public List<string> Files { get; set; } = [];
    }

    private sealed class PublicationOperation
    {
        public const string CurrentSchema = "wsr.recording-publication";
        public const int CurrentSchemaVersion = 1;

        public string Schema { get; set; } = CurrentSchema;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public Guid RecordingId { get; set; }
        public RecordingMetadata Metadata { get; set; } = new();
    }

    private sealed class MigrationOperation
    {
        public const string CurrentSchema = "wsr.recording-migration";
        public const int CurrentSchemaVersion = 1;

        public string Schema { get; set; } = CurrentSchema;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public Guid RecordingId { get; set; }
        public string LegacyMetadataFileName { get; set; } = "";
        public string LegacyAudioFileName { get; set; } = "";
        public RecordingMetadata Metadata { get; set; } = new();
        public List<MigrationMove> Moves { get; set; } = [];
    }

    private sealed class MigrationMove
    {
        public string SourceFileName { get; set; } = "";
        public string DestinationFileName { get; set; } = "";
        public bool Required { get; set; }
    }

    private enum MetadataKind
    {
        Missing,
        Current,
        Legacy,
        UnsupportedWsr,
        Foreign,
        Malformed,
        Unavailable
    }
}
