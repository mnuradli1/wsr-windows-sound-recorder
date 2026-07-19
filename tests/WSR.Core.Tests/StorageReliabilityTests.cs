using System.Text.Json;
using System.Text.Json.Nodes;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class StorageReliabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-core-tests-{Guid.NewGuid():N}");

    [Fact]
    public void RecordingMetadata_WriteIncludesExplicitSchemaAndVersion()
    {
        var recording = CreateRecording(new RecordingLibrary(_root), "Schema marker");

        using var document = JsonDocument.Parse(File.ReadAllText(recording.MetadataPath));

        Assert.Equal(
            RecordingMetadata.CurrentSchema,
            document.RootElement.GetProperty("schema").GetString());
        Assert.Equal(
            RecordingMetadata.CurrentSchemaVersion,
            document.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public void LibraryLoad_LegacyMetadataIsReadWithoutMutationAndStampedOnNextWrite()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Legacy");
        recording = ConvertToLegacyStorage(recording);
        var legacyJson = JsonNode.Parse(File.ReadAllText(recording.MetadataPath))!.AsObject();
        legacyJson.Remove("schema");
        legacyJson.Remove("schemaVersion");
        legacyJson.Remove("storageKey");
        File.WriteAllText(recording.MetadataPath, legacyJson.ToJsonString(JsonDefaults.Options));

        var loaded = Assert.Single(library.LoadRecordings());

        Assert.Equal(RecordingMetadata.CurrentSchema, loaded.Metadata.Schema);
        Assert.Equal(RecordingMetadata.CurrentSchemaVersion, loaded.Metadata.SchemaVersion);
        Assert.DoesNotContain("\"schema\"", File.ReadAllText(recording.MetadataPath), StringComparison.Ordinal);

        var migrated = library.Rename(loaded, "Legacy migrated");
        using var migratedDocument = JsonDocument.Parse(File.ReadAllText(migrated.MetadataPath));
        Assert.Equal(
            RecordingMetadata.CurrentSchema,
            migratedDocument.RootElement.GetProperty("schema").GetString());
        Assert.Equal(
            RecordingMetadata.CurrentSchemaVersion,
            migratedDocument.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal($"recording-{recording.Id:N}", migrated.Metadata.StorageKey);
        Assert.Equal("Legacy migrated", migrated.DisplayName);
        Assert.False(File.Exists(Path.Combine(_root, "Legacy.json")));
        Assert.True(File.Exists(migrated.AudioPath));
    }

    [Fact]
    public void Rename_ChangesOnlyDisplayNameAndKeepsImmutableArtifactPaths()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Original title");
        library.WriteTranscriptBundle(
            "hello",
            [new TranscriptSegment { Text = "hello" }],
            recording);
        library.WriteSummary("summary", recording);
        var pathsBefore = new[]
        {
            recording.AudioPath,
            recording.MetadataPath,
            recording.TranscriptPath,
            recording.TranscriptSegmentsPath,
            recording.SummaryPath
        };

        var renamed = library.Rename(recording, "A clearer title");

        Assert.Equal("A clearer title", renamed.DisplayName);
        Assert.Equal(pathsBefore, new[]
        {
            renamed.AudioPath,
            renamed.MetadataPath,
            renamed.TranscriptPath,
            renamed.TranscriptSegmentsPath,
            renamed.SummaryPath
        });
        Assert.All(pathsBefore, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void WriteTranscript_MigratesLegacyPhysicalNamesAndPreservesSidecars()
    {
        var library = new RecordingLibrary(_root);
        var legacy = ConvertToLegacyStorage(CreateRecording(library, "Legacy write"));
        File.WriteAllText(legacy.TranscriptPath, "old transcript");
        File.WriteAllText(legacy.SummaryPath, "old summary");
        var oldAudioPath = legacy.AudioPath;
        var oldMetadataPath = legacy.MetadataPath;

        library.WriteTranscript("new transcript", legacy);

        Assert.True(legacy.UsesImmutableStorage);
        Assert.Equal($"recording-{legacy.Id:N}", legacy.StorageKey);
        Assert.False(File.Exists(oldAudioPath));
        Assert.False(File.Exists(oldMetadataPath));
        Assert.Equal("new transcript", File.ReadAllText(legacy.TranscriptPath));
        Assert.Equal("old summary", File.ReadAllText(legacy.SummaryPath));
        using (var metadataDocument = JsonDocument.Parse(File.ReadAllText(legacy.MetadataPath)))
        {
            Assert.Equal(
                RecordingMetadata.CurrentSchemaVersion,
                metadataDocument.RootElement.GetProperty("schemaVersion").GetInt32());
        }
        Assert.Single(library.LoadRecordings());
    }

    [Fact]
    public void LibraryLoad_RejectsEveryMetadataFileWithADuplicateRecordingId()
    {
        var library = new RecordingLibrary(_root);
        var first = CreateRecording(library, "First identity");
        var duplicateAudioPath = Path.Combine(_root, "Duplicate identity.wav");
        var duplicateMetadataPath = Path.Combine(_root, "Duplicate identity.json");
        File.WriteAllBytes(duplicateAudioPath, [9, 8, 7]);
        var duplicate = CloneAsLegacy(first.Metadata);
        duplicate.DisplayName = "Duplicate identity";
        duplicate.AudioFileName = Path.GetFileName(duplicateAudioPath);
        File.WriteAllText(
            duplicateMetadataPath,
            JsonSerializer.Serialize(duplicate, JsonDefaults.Options));

        var recordings = library.LoadRecordings();

        Assert.Empty(recordings);
        Assert.True(File.Exists(first.AudioPath));
        Assert.True(File.Exists(duplicateAudioPath));
        Assert.True(File.Exists(first.MetadataPath));
        Assert.True(File.Exists(duplicateMetadataPath));
    }

    [Fact]
    public void FinishRecording_RejectsExistingIdBeforeMovingSourceArtifact()
    {
        var library = new RecordingLibrary(_root);
        var existing = CreateRecording(library, "Existing identity");
        var sourcePath = Path.Combine(_root, ".second-source.wav");
        File.WriteAllBytes(sourcePath, [4, 3, 2, 1]);

        Assert.Throws<InvalidDataException>(() => library.FinishRecording(
            sourcePath,
            "Conflicting identity",
            AudioSource.Microphone,
            DateTimeOffset.UtcNow.AddSeconds(-1),
            DateTimeOffset.UtcNow,
            recordingId: existing.Id));

        Assert.True(File.Exists(sourcePath));
        Assert.Single(library.LoadRecordings());
    }

    [Fact]
    public void LibraryLoad_CompletesInterruptedDeleteWithoutTouchingUserExport()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Delete me");
        library.WriteTranscript("transcript", recording);
        var exportPath = Path.Combine(_root, "Delete me exported.txt");
        var trimmedCopyPath = Path.Combine(_root, "Delete me trimmed.wav");
        File.WriteAllText(exportPath, "user-owned export");
        File.WriteAllBytes(trimmedCopyPath, [7, 7, 7]);
        var journalPath = Path.Combine(_root, $".delete-{recording.Id:N}.json");
        File.WriteAllText(
            journalPath,
            JsonSerializer.Serialize(
                new
                {
                    schema = "wsr.recording-delete",
                    schemaVersion = 1,
                    recordingId = recording.Id,
                    audioFileName = Path.GetFileName(recording.AudioPath),
                    files = new[]
                    {
                        Path.GetFileName(recording.AudioPath),
                        Path.GetFileName(recording.TranscriptPath),
                        Path.GetFileName(recording.TranscriptSegmentsPath),
                        Path.GetFileName(recording.SummaryPath),
                        Path.GetFileName(recording.MetadataPath)
                    }
                },
                JsonDefaults.Options));
        File.Delete(recording.AudioPath);

        var recordings = library.LoadRecordings();

        Assert.Empty(recordings);
        Assert.False(File.Exists(recording.TranscriptPath));
        Assert.False(File.Exists(recording.MetadataPath));
        Assert.False(File.Exists(journalPath));
        Assert.Equal("user-owned export", File.ReadAllText(exportPath));
        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(trimmedCopyPath));
    }

    [Fact]
    public void LibraryLoad_CompletesInterruptedPublicationWhenAudioWasCommitted()
    {
        Directory.CreateDirectory(_root);
        var id = Guid.NewGuid();
        var key = $"recording-{id:N}";
        var metadata = new RecordingMetadata
        {
            Id = id,
            StorageKey = key,
            DisplayName = "Interrupted publication",
            AudioFileName = $"{key}.wav",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            EndedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        File.WriteAllBytes(Path.Combine(_root, metadata.AudioFileName), [1, 2, 3]);
        var journalPath = Path.Combine(_root, $".publish-{id:N}.json");
        File.WriteAllText(
            journalPath,
            JsonSerializer.Serialize(
                new
                {
                    schema = "wsr.recording-publication",
                    schemaVersion = 1,
                    recordingId = id,
                    metadata
                },
                JsonDefaults.Options));

        var recovered = Assert.Single(new RecordingLibrary(_root).LoadRecordings());

        Assert.Equal(id, recovered.Id);
        Assert.True(File.Exists(recovered.MetadataPath));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void LibraryLoad_ResumesPartiallyCompletedLegacyMigration()
    {
        var legacy = ConvertToLegacyStorage(CreateRecording(new RecordingLibrary(_root), "Legacy crash"));
        File.WriteAllText(legacy.TranscriptPath, "preserved transcript");
        var key = $"recording-{legacy.Id:N}";
        var destinationAudioName = $"{key}.wav";
        var destinationAudioPath = Path.Combine(_root, destinationAudioName);
        File.Move(legacy.AudioPath, destinationAudioPath);
        var migratedMetadata = CloneAsLegacy(legacy.Metadata);
        migratedMetadata.StorageKey = key;
        migratedMetadata.AudioFileName = destinationAudioName;
        var journalPath = Path.Combine(_root, $".migrate-{legacy.Id:N}.json");
        var legacyBase = legacy.DisplayName;
        var moves = new[]
        {
            new { sourceFileName = Path.GetFileName(legacy.AudioPath), destinationFileName = destinationAudioName, required = true },
            new { sourceFileName = $"{legacyBase}.transcript.txt", destinationFileName = $"{key}.transcript.txt", required = false },
            new { sourceFileName = $"{legacyBase}.transcript.segments.json", destinationFileName = $"{key}.transcript.segments.json", required = false },
            new { sourceFileName = $"{legacyBase}.summary.md", destinationFileName = $"{key}.summary.md", required = false },
            new { sourceFileName = $"{legacyBase}.transcript.txt.bak", destinationFileName = $"{key}.transcript.txt.bak", required = false },
            new { sourceFileName = $"{legacyBase}.transcript.segments.json.bak", destinationFileName = $"{key}.transcript.segments.json.bak", required = false },
            new { sourceFileName = $"{legacyBase}.summary.md.bak", destinationFileName = $"{key}.summary.md.bak", required = false }
        };
        File.WriteAllText(
            journalPath,
            JsonSerializer.Serialize(
                new
                {
                    schema = "wsr.recording-migration",
                    schemaVersion = 1,
                    recordingId = legacy.Id,
                    legacyMetadataFileName = Path.GetFileName(legacy.MetadataPath),
                    legacyAudioFileName = Path.GetFileName(legacy.AudioPath),
                    metadata = migratedMetadata,
                    moves
                },
                JsonDefaults.Options));

        var resumed = Assert.Single(new RecordingLibrary(_root).LoadRecordings());

        Assert.Equal(key, resumed.StorageKey);
        Assert.Equal("preserved transcript", File.ReadAllText(resumed.TranscriptPath));
        Assert.False(File.Exists(legacy.MetadataPath));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void LibraryLoad_ForeignSchemaThatLooksLikeLegacyMetadataIsNeverQuarantined()
    {
        Directory.CreateDirectory(_root);
        var audioPath = Path.Combine(_root, "Foreign.wav");
        var metadataPath = Path.Combine(_root, "Foreign.json");
        File.WriteAllBytes(audioPath, [1, 2, 3]);
        File.WriteAllText(
            metadataPath,
            """
            {
              "schema": "another.application.recording",
              "schemaVersion": 1,
              "id": "00000000-0000-0000-0000-000000000001",
              "displayName": "Foreign",
              "audioFileName": "Foreign.wav",
              "durationSeconds": 10,
              "createdAt": "2026-07-14T07:00:00Z"
            }
            """);

        var recordings = new RecordingLibrary(_root).LoadRecordings();

        Assert.Empty(recordings);
        Assert.True(File.Exists(metadataPath));
        Assert.True(File.Exists(audioPath));
        Assert.False(Directory.Exists(Path.Combine(_root, ".corrupt")));
    }

    [Fact]
    public void LibraryLoad_MalformedForeignJsonWithLegacyFieldNamesIsNeverQuarantined()
    {
        Directory.CreateDirectory(_root);
        var metadataPath = Path.Combine(_root, "Foreign malformed.json");
        File.WriteAllText(
            metadataPath,
            "{ \"id\": 1, \"displayName\": \"Foreign\", \"audioFileName\": \"Foreign.wav\", " +
            "\"durationSeconds\": 10, \"createdAt\": \"2026-07-14T07:00:00Z\" ");

        var recordings = new RecordingLibrary(_root).LoadRecordings();

        Assert.Empty(recordings);
        Assert.True(File.Exists(metadataPath));
        Assert.False(Directory.Exists(Path.Combine(_root, ".corrupt")));
    }

    [Fact]
    public void LibraryLoad_UnsupportedFutureWsrSchemaIsLeftForANewerApp()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Future schema");
        var futureJson = JsonNode.Parse(File.ReadAllText(recording.MetadataPath))!.AsObject();
        futureJson["schemaVersion"] = RecordingMetadata.CurrentSchemaVersion + 1;
        File.WriteAllText(recording.MetadataPath, futureJson.ToJsonString(JsonDefaults.Options));

        var recordings = library.LoadRecordings();

        Assert.Empty(recordings);
        Assert.True(File.Exists(recording.MetadataPath));
        Assert.False(Directory.Exists(Path.Combine(_root, ".corrupt")));
    }

    [Fact]
    public void SettingsLoad_RecoversLastGoodBackupAndQuarantinesCorruptPrimary()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        var store = new AppSettingsStore(settingsPath);
        store.Save(new AppSettings
        {
            Provider = AIProvider.OpenAI,
            RememberApiKeys = true
        });
        store.Save(new AppSettings
        {
            Provider = AIProvider.ElevenLabs,
            RememberApiKeys = false
        });
        Assert.True(File.Exists($"{settingsPath}.bak"));
        File.WriteAllText(settingsPath, "{ definitely not valid json");

        var recovered = store.Load();

        Assert.Equal(AIProvider.OpenAI, recovered.Provider);
        Assert.True(recovered.RememberApiKeys);
        Assert.True(File.Exists(settingsPath));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, ".corrupt"), "settings.json.*.corrupt"));
    }

    [Fact]
    public void LibraryLoad_QuarantinesRelativeAndRootedMetadataPaths()
    {
        Directory.CreateDirectory(_root);
        var outsideAudioPath = Path.Combine(
            Path.GetDirectoryName(_root)!,
            $"outside-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(outsideAudioPath, [1, 2, 3]);
        try
        {
            var relativeMetadata = new RecordingMetadata
            {
                Id = Guid.NewGuid(),
                DisplayName = "UnsafeRelative",
                AudioFileName = Path.GetRelativePath(_root, outsideAudioPath),
                StartedAt = DateTimeOffset.UtcNow,
                EndedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            File.WriteAllText(
                Path.Combine(_root, "UnsafeRelative.json"),
                JsonSerializer.Serialize(relativeMetadata, JsonDefaults.Options));
            var rootedMetadata = new RecordingMetadata
            {
                Id = Guid.NewGuid(),
                DisplayName = "UnsafeRooted",
                AudioFileName = outsideAudioPath,
                StartedAt = DateTimeOffset.UtcNow,
                EndedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            File.WriteAllText(
                Path.Combine(_root, "UnsafeRooted.json"),
                JsonSerializer.Serialize(rootedMetadata, JsonDefaults.Options));

            var recordings = new RecordingLibrary(_root).LoadRecordings();

            Assert.Empty(recordings);
            Assert.True(File.Exists(outsideAudioPath));
            Assert.Equal(
                2,
                Directory.EnumerateFiles(Path.Combine(_root, ".corrupt"), "Unsafe*.json.*.corrupt").Count());
        }
        finally
        {
            File.Delete(outsideAudioPath);
        }
    }

    [Fact]
    public void LibraryLoad_LeavesTranscriptSegmentsAndUnrelatedJsonUntouched()
    {
        Directory.CreateDirectory(_root);
        var segmentsPath = Path.Combine(_root, "Meeting.transcript.segments.json");
        var unrelatedPath = Path.Combine(_root, "notes.json");
        File.WriteAllText(
            segmentsPath,
            JsonSerializer.Serialize(
                new[] { new TranscriptSegment { Speaker = "Alex", Text = "hello" } },
                JsonDefaults.Options));
        File.WriteAllText(unrelatedPath, "{\"kind\":\"user-owned\"}");

        var recordings = new RecordingLibrary(_root).LoadRecordings();

        Assert.Empty(recordings);
        Assert.True(File.Exists(segmentsPath));
        Assert.True(File.Exists(unrelatedPath));
        Assert.False(Directory.Exists(Path.Combine(_root, ".corrupt")));
    }

    [Fact]
    public void LibraryLoad_LeavesSameBasenameAudioAndUserJsonUntouched()
    {
        Directory.CreateDirectory(_root);
        var audioPath = Path.Combine(_root, "song.mp3");
        var userJsonPath = Path.Combine(_root, "song.json");
        File.WriteAllBytes(audioPath, [1, 2, 3]);
        File.WriteAllText(
            userJsonPath,
            """
            {
              "title": "User-owned music metadata",
              "startedAt": "2026-07-14T07:00:00Z"
            }
            """);

        var recordings = new RecordingLibrary(_root).LoadRecordings();

        Assert.Empty(recordings);
        Assert.True(File.Exists(audioPath));
        Assert.True(File.Exists(userJsonPath));
        Assert.False(Directory.Exists(Path.Combine(_root, ".corrupt")));
    }

    [Fact]
    public void LibraryDelete_RejectsRecordingOwnedByAnotherFolder()
    {
        var outsideRoot = Path.Combine(Path.GetTempPath(), $"wsr-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideRoot);
        var outsideAudioPath = Path.Combine(outsideRoot, "Outside.wav");
        File.WriteAllBytes(outsideAudioPath, [1, 2, 3]);
        try
        {
            var recording = new RecordingItem(
                new RecordingMetadata
                {
                    Id = Guid.NewGuid(),
                    DisplayName = "Outside",
                    AudioFileName = "Outside.wav"
                },
                outsideRoot);

            var library = new RecordingLibrary(_root);
            Assert.Throws<InvalidDataException>(() => library.Rename(recording, "Renamed"));
            Assert.Throws<InvalidDataException>(() => library.Delete(recording));
            Assert.True(File.Exists(outsideAudioPath));
        }
        finally
        {
            Directory.Delete(outsideRoot, recursive: true);
        }
    }

    [Fact]
    public void MetadataLoad_RecoversValidBackupAndQuarantinesCorruptPrimary()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Recoverable");
        File.Copy(recording.MetadataPath, $"{recording.MetadataPath}.bak");
        File.WriteAllText(recording.MetadataPath, "{ broken metadata");

        var recovered = Assert.Single(library.LoadRecordings());

        Assert.Equal(recording.Id, recovered.Id);
        Assert.True(File.Exists(recording.MetadataPath));
        Assert.True(File.Exists($"{recording.MetadataPath}.bak"));
        Assert.Single(Directory.EnumerateFiles(
            Path.Combine(_root, ".corrupt"),
            $"{Path.GetFileName(recording.MetadataPath)}.*.corrupt"));
    }

    [Fact]
    public void TranscriptSegmentsLoad_RecoversPreviousAtomicWrite()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Segments");
        library.WriteTranscriptSegments(
            [new TranscriptSegment { Speaker = "First", Text = "recover me" }],
            recording);
        library.WriteTranscriptSegments(
            [new TranscriptSegment { Speaker = "Second", Text = "newest" }],
            recording);
        Assert.True(File.Exists($"{recording.TranscriptSegmentsPath}.bak"));
        File.WriteAllText(recording.TranscriptSegmentsPath, "not json");

        var recovered = Assert.Single(library.LoadTranscriptSegments(recording));

        Assert.Equal("First", recovered.Speaker);
        Assert.Equal("recover me", recovered.Text);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, ".corrupt"), "*.segments.json.*.corrupt"));
    }

    [Fact]
    public void ManifestLoad_RecoversPreviousAtomicWrite()
    {
        var store = new RecordingSessionManifestStore(_root);
        var manifest = new RecordingSessionManifest
        {
            RequestedName = "Recovery",
            StartedAt = DateTimeOffset.UtcNow
        };
        manifest.StartActiveSegment("segment.wav", manifest.StartedAt);
        store.Save(manifest);
        manifest.RecoveryNote = "new value";
        store.Save(manifest);
        var path = store.PathFor(manifest.Id);
        Assert.True(File.Exists($"{path}.bak"));
        File.WriteAllText(path, "{ broken manifest");

        var recovered = Assert.Single(store.LoadAll());

        Assert.Equal(manifest.Id, recovered.Id);
        Assert.Null(recovered.RecoveryNote);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, ".corrupt"), ".session-*.json.*.corrupt"));
    }

    [Fact]
    public void ManifestLoad_RejectsFilenameIdMismatchAndEmptyManifestId()
    {
        Directory.CreateDirectory(_root);
        var store = new RecordingSessionManifestStore(_root);
        var expectedId = Guid.NewGuid();
        var mismatched = new RecordingSessionManifest
        {
            Id = Guid.NewGuid(),
            RequestedName = "Wrong identity",
            StartedAt = DateTimeOffset.UtcNow
        };
        File.WriteAllText(
            store.PathFor(expectedId),
            JsonSerializer.Serialize(mismatched, JsonDefaults.Options));
        var empty = new RecordingSessionManifest
        {
            Id = Guid.Empty,
            RequestedName = "Empty identity",
            StartedAt = DateTimeOffset.UtcNow
        };

        Assert.Throws<InvalidDataException>(() => store.Save(empty));
        Assert.Throws<ArgumentException>(() => store.PathFor(Guid.Empty));
        Assert.Empty(store.LoadAll());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, ".corrupt"), ".session-*.json.*.corrupt"));
    }

    [Fact]
    public void ManifestLoad_RejectsDuplicateSessionIdsAcrossFilenameFormats()
    {
        Directory.CreateDirectory(_root);
        var store = new RecordingSessionManifestStore(_root);
        var manifest = new RecordingSessionManifest
        {
            RequestedName = "Duplicate session",
            StartedAt = DateTimeOffset.UtcNow
        };
        store.Save(manifest);
        File.WriteAllText(
            Path.Combine(_root, $".session-{manifest.Id:N}.json"),
            JsonSerializer.Serialize(manifest, JsonDefaults.Options));

        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public void ImportAudio_CopiesSourceAndCreatesUniqueSanitizedRecordings()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"import-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(sourcePath, [1, 2, 3, 4]);
        try
        {
            var library = new RecordingLibrary(_root);

            var first = library.ImportAudio(sourcePath, "  Review   Q3... ", durationSeconds: 42);
            var second = library.ImportAudio(sourcePath, "  Review   Q3... ", durationSeconds: 42);

            Assert.True(File.Exists(sourcePath));
            Assert.Equal("Review Q3", first.DisplayName);
            Assert.Equal("Review Q3 2", second.DisplayName);
            Assert.Equal(AudioSource.Microphone, first.Source);
            Assert.NotNull(first.Metadata.ImportedAt);
            Assert.Equal(42, first.DurationSeconds);
            Assert.Equal(File.ReadAllBytes(sourcePath), File.ReadAllBytes(first.AudioPath));
        }
        finally
        {
            File.Delete(sourcePath);
        }
    }

    [Fact]
    public void ImportAudio_RejectsUnsupportedFileWithoutChangingSource()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"import-{Guid.NewGuid():N}.txt");
        File.WriteAllText(sourcePath, "not audio");
        try
        {
            var library = new RecordingLibrary(_root);

            Assert.Throws<NotSupportedException>(() => library.ImportAudio(sourcePath));
            Assert.True(File.Exists(sourcePath));
            Assert.Empty(library.LoadRecordings());
        }
        finally
        {
            File.Delete(sourcePath);
        }
    }

    [Fact]
    public void TextSidecarOverwrite_LeavesValidPrimaryAndBackup()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Transcript");
        library.WriteTranscript("first", recording);
        library.WriteTranscript("second", recording);

        Assert.Equal("second", File.ReadAllText(recording.TranscriptPath));
        Assert.Equal("first", File.ReadAllText($"{recording.TranscriptPath}.bak"));
    }

    [Fact]
    public void TranscriptBundle_WhenSegmentCommitFails_RestoresPreviousTranscript()
    {
        var library = new RecordingLibrary(_root);
        var recording = CreateRecording(library, "Bundle rollback");
        library.WriteTranscriptBundle(
            "previous transcript",
            [new TranscriptSegment { Speaker = "Speaker 1", Text = "previous" }],
            recording);
        File.Delete(recording.TranscriptSegmentsPath);
        Directory.CreateDirectory(recording.TranscriptSegmentsPath);

        Assert.ThrowsAny<Exception>(() => library.WriteTranscriptBundle(
            "partial replacement",
            [new TranscriptSegment { Speaker = "Speaker 1", Text = "replacement" }],
            recording));

        Assert.Equal("previous transcript", File.ReadAllText(recording.TranscriptPath));
    }

    private RecordingItem CreateRecording(RecordingLibrary library, string name)
    {
        Directory.CreateDirectory(_root);
        var temporaryPath = Path.Combine(_root, $".temporary-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(temporaryPath, [1, 2, 3, 4]);
        return library.FinishRecording(
            temporaryPath,
            name,
            AudioSource.Microphone,
            DateTimeOffset.UtcNow.AddSeconds(-1),
            DateTimeOffset.UtcNow,
            durationSecondsOverride: 1);
    }

    private RecordingItem ConvertToLegacyStorage(RecordingItem recording)
    {
        var legacyAudioPath = Path.Combine(_root, $"{recording.DisplayName}{Path.GetExtension(recording.AudioPath)}");
        var legacyMetadataPath = Path.Combine(_root, $"{recording.DisplayName}.json");
        File.Move(recording.AudioPath, legacyAudioPath);
        var legacyMetadata = CloneAsLegacy(recording.Metadata);
        legacyMetadata.AudioFileName = Path.GetFileName(legacyAudioPath);
        File.WriteAllText(
            legacyMetadataPath,
            JsonSerializer.Serialize(legacyMetadata, JsonDefaults.Options));
        File.Delete(recording.MetadataPath);
        return new RecordingItem(legacyMetadata, _root);
    }

    private static RecordingMetadata CloneAsLegacy(RecordingMetadata metadata)
    {
        var clone = JsonSerializer.Deserialize<RecordingMetadata>(
            JsonSerializer.Serialize(metadata, JsonDefaults.Options),
            JsonDefaults.Options)!;
        clone.Schema = RecordingMetadata.CurrentSchema;
        clone.SchemaVersion = RecordingMetadata.MinimumSupportedSchemaVersion;
        clone.StorageKey = null;
        return clone;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
