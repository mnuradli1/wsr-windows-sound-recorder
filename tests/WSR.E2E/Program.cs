using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Backup;
using WSR.Services.Calendar;
using WSR.Services.Integrations;
using WSR.Services.Library;
using WSR.Services.Recording;
using WSR.Services.Updates;

var options = Args.Parse(args);
var root = Path.Combine(Path.GetTempPath(), $"wsr-e2e-{Guid.NewGuid():N}");
var indexRoot = Path.Combine(root, ".fts-index");
Directory.CreateDirectory(root);

try
{
    Console.WriteLine($"E2E folder: {root}");
    var library = new RecordingLibrary(root);

    // 1. Finish recording + load
    var tempAudio = Path.Combine(root, $".in-progress-microphone-{Guid.NewGuid():N}.wav");
    CreateToneWave(tempAudio, seconds: 3.0, frequency: 660);
    var startedAt = DateTimeOffset.UtcNow.AddSeconds(-3);
    var recording = library.FinishRecording(
        tempAudio,
        "WSR E2E Recording",
        AudioSource.Microphone,
        startedAt,
        DateTimeOffset.UtcNow,
        3.0,
        1);
    Require(File.Exists(recording.AudioPath), "audio file exists after finish");
    Require(File.Exists(recording.MetadataPath), "metadata exists after finish");
    Console.WriteLine("OK 01 finish recording");

    var loaded = library.LoadRecordings();
    Require(loaded.Count == 1, "recording loads from metadata");
    Require(loaded[0].DisplayName == recording.DisplayName, "loaded recording display name matches");
    Console.WriteLine("OK 02 load recordings");

    // 2. Rename
    var renamed = library.Rename(recording, "WSR E2E Renamed");
    Require(File.Exists(renamed.AudioPath), "renamed audio exists");
    Require(File.Exists(renamed.MetadataPath), "renamed metadata exists");
    Console.WriteLine("OK 03 rename");

    // 3. Hybrid notes, bookmarks, chapters, tags, favorite metadata persistence
    renamed.Metadata.ManualNotes = "Budget approved at 50jt; launch target Jan 15.";
    renamed.Metadata.IsFavorite = true;
    renamed.Metadata.Tags = ["client", "roadmap"];
    renamed.Metadata.Bookmarks =
    [
        new RecordingBookmark { TimestampSeconds = 1.2, Label = "Budget decision" }
    ];
    renamed.Metadata.Chapters =
    [
        new RecordingChapter { TimestampSeconds = 0.0, Title = "Kickoff" },
        new RecordingChapter { TimestampSeconds = 1.5, Title = "Roadmap & Budget" }
    ];
    renamed = library.UpdateMetadata(renamed);
    var reloadedMeta = library.LoadRecordings().Single(r => r.Id == renamed.Id);
    Require(reloadedMeta.Metadata.IsFavorite, "favorite persists");
    Require(reloadedMeta.Metadata.ManualNotes!.Contains("50jt"), "hybrid manual notes persist");
    Require(reloadedMeta.Metadata.Bookmarks!.Count == 1, "bookmarks persist");
    Require(reloadedMeta.Metadata.Chapters!.Count == 2, "chapters persist");
    Require(reloadedMeta.TagsDisplay.Contains("#client") && reloadedMeta.TagsDisplay.Contains("#roadmap"), "tags persist");
    Console.WriteLine("OK 04 hybrid notes, bookmarks, chapters, tags & favorite");

    // 4. Sidecars + Bulk Speaker Rename (transcript + segments + summary)
    library.WriteTranscript("Speaker 1: Hello from WSR about Cloudflare R2 rollout.\nSpeaker 2: Budget 50jt approved.", renamed);
    library.WriteTranscriptSegments([
        new TranscriptSegment { Speaker = "Speaker 1", StartTime = 0.0, EndTime = 1.2, Text = "Hello from WSR about Cloudflare R2 rollout." },
        new TranscriptSegment { Speaker = "Speaker 2", StartTime = 1.3, EndTime = 2.6, Text = "Budget 50jt approved." }
    ], renamed);
    library.WriteSummary("## Brief Summary\nSpeaker 1 presented the Cloudflare R2 rollout.\n## Action Items\n- [ ] Speaker 1 to send final contract\n- [ ] Speaker 2 to verify budget", renamed);

    var (renamedTranscript, renamedSegments, replacedCount) = SpeakerRenamer.Rename(
        File.ReadAllText(renamed.TranscriptPath),
        library.LoadTranscriptSegments(renamed),
        "Speaker 1",
        "Budi (PM)");
    var renamedSummary = SpeakerRenamer.RenameInSummary(File.ReadAllText(renamed.SummaryPath), "Speaker 1", "Budi (PM)");
    library.WriteTranscript(renamedTranscript, renamed);
    library.WriteTranscriptSegments(renamedSegments, renamed);
    library.WriteSummary(renamedSummary, renamed);
    Require(replacedCount == 1, "bulk speaker rename updated segment");
    Require(File.ReadAllText(renamed.TranscriptPath).Contains("Budi (PM):"), "bulk speaker rename updated transcript");
    Require(File.ReadAllText(renamed.SummaryPath).Contains("Budi (PM) to send final contract"), "bulk speaker rename updated summary");
    Console.WriteLine("OK 05 sidecars & bulk speaker rename");

    // 5. SQLite FTS5 Search Index + Snippet & Timestamp hit
    using (var searchIndex = new RecordingSearchIndex(root, indexRoot))
    {
        searchIndex.Sync(library.LoadRecordings());
        var hits = searchIndex.Search("Cloudflare");
        Require(hits.Count == 1 && hits[0].RecordingId == renamed.Id, "FTS5 search matches transcript content");
        Require(!string.IsNullOrWhiteSpace(hits[0].Snippet), "FTS5 returns highlight snippet");
    }
    Console.WriteLine("OK 06 SQLite FTS5 search & snippets");

    // 6. Action Items Hub extraction + atomic disk toggle
    var actionItems = ActionItemsTracker.LoadAll(library.LoadRecordings());
    Require(actionItems.Count == 2, $"expected 2 action items, got {actionItems.Count}");
    Require(ActionItemsTracker.ToggleItem(actionItems[0], completed: true), "action item toggle succeeds");
    var toggledItems = ActionItemsTracker.LoadAll(library.LoadRecordings());
    Require(toggledItems.Count(i => i.IsCompleted) == 1, "toggled action item persists to .summary.md");
    Console.WriteLine("OK 07 cross-meeting action items tracker");

    // 7. All 6 Export formats (MD, TXT, SRT, DOCX, Executive HTML Recap, Executive PDF Recap)
    foreach (var format in Enum.GetValues<TranscriptExportFormat>())
    {
        var exportPath = TranscriptExporter.Export(
            library.LoadRecordings().Single(r => r.Id == renamed.Id),
            File.ReadAllText(renamed.TranscriptPath),
            library.LoadTranscriptSegments(renamed),
            format);
        Require(File.Exists(exportPath), $"{format} export exists");
        var bytes = File.ReadAllBytes(exportPath);
        Require(bytes.Length > 0, $"{format} export is non-empty");
        if (format == TranscriptExportFormat.PdfRecap)
        {
            Require(Encoding.ASCII.GetString(bytes, 0, 5) == "%PDF-", "PDF recap starts with %PDF- header");
        }
        else if (format == TranscriptExportFormat.HtmlRecap)
        {
            Require(Encoding.UTF8.GetString(bytes).Contains("<!DOCTYPE html>", StringComparison.OrdinalIgnoreCase), "HTML recap is valid HTML5");
        }
    }
    Console.WriteLine("OK 08 all 6 export formats (MD, TXT, SRT, DOCX, HTML, PDF)");

    // 8. Follow-Up Formatter (WhatsApp/Slack + mailto) & Custom Vocabulary
    var chatRecap = FollowUpFormatter.FormatForChat(renamed.DisplayName, renamed.StartedAt, File.ReadAllText(renamed.SummaryPath), renamed.Metadata.ManualNotes);
    Require(chatRecap.Contains("*WSR E2E Renamed*") && chatRecap.Contains("☑"), "WA/Slack chat recap formats headings and checkboxes");
    var mailto = FollowUpFormatter.BuildMailtoUri(renamed.DisplayName, renamed.StartedAt, File.ReadAllText(renamed.SummaryPath), renamed.Metadata.ManualNotes);
    Require(mailto.StartsWith("mailto:?subject=", StringComparison.Ordinal), "mailto follow-up URI built");
    var whisperGlossary = VocabularyPromptBuilder.BuildWhisperInitialPrompt("Cloudflare R2, Budi (PM), Antigravity");
    Require(!string.IsNullOrWhiteSpace(whisperGlossary) && whisperGlossary.Contains("Cloudflare R2"), "custom vocabulary builds Whisper initial_prompt");
    Console.WriteLine("OK 09 WA/Slack follow-up, mailto & custom vocabulary");

    // 9. Voice Clarity DSP + Non-destructive Highlight Clip Export (BOTH .wav & .m4a!)
    var clipWav = Path.Combine(root, "highlight.wav");
    var clipM4a = Path.Combine(root, "highlight.m4a");
    WaveAudioTools.ExportClip(renamed.AudioPath, clipWav, 0.5, 2.0, applyVoiceClarity: true);
    Require(File.Exists(clipWav) && WaveAudioTools.ReadDurationSeconds(clipWav) is > 1.35 and < 1.65, "WAV highlight clip with Voice Clarity");
    WaveAudioTools.ExportClip(renamed.AudioPath, clipM4a, 0.5, 2.0, applyVoiceClarity: true);
    Require(File.Exists(clipM4a) && new FileInfo(clipM4a).Length > 1000, "M4A highlight clip with Voice Clarity");
    Require(WaveAudioTools.ReadDurationSeconds(renamed.AudioPath) is > 2.85 and < 3.15, "source recording unmodified after clip export");
    Console.WriteLine("OK 10 Voice Clarity DSP & highlight clip export (.wav + .m4a)");

    // 10. Dual-Channel Stereo WAV (L=Me / R=Remote) + bleed deduplication
    var micTrack = Path.Combine(root, ".dual-mic.wav");
    var sysTrack = Path.Combine(root, ".dual-sys.wav");
    var dualOut = Path.Combine(root, ".dual-combined.wav");
    CreateToneWave(micTrack, seconds: 1.5, frequency: 440);
    CreateToneWave(sysTrack, seconds: 1.5, frequency: 880);
    WaveAudioTools.CombineDualChannelToWave(micTrack, sysTrack, dualOut);
    using (var dualReader = new WaveFileReader(dualOut))
    {
        Require(dualReader.WaveFormat.Channels == 2, "dual-channel WAV has 2 channels (L=Me, R=Remote)");
    }
    Console.WriteLine("OK 11 dual-channel stereo combine");

    // 11. TranscriptionAudioPreparer (trim + Voice Clarity + M4A compression + temp cleanup)
    var preparerTemp = Path.Combine(root, ".prep-temp");
    var preparer = new TranscriptionAudioPreparer(
        temporaryDirectory: preparerTemp,
        shouldCompress: () => true,
        shouldApplyVoiceClarity: () => true);
    var prepJob = TranscriptionJob.Queue(renamed, AIProvider.OpenAI, replacingExistingTranscript: true, trimStartSeconds: 0.2, trimEndSeconds: 2.2);
    string preparedPath;
    using (var prepared = await preparer.PrepareAsync(renamed, prepJob))
    {
        preparedPath = prepared.FilePath;
        Require(File.Exists(preparedPath), "prepared audio exists");
        Require(prepared.WasTrimmed && prepared.WasCompressed, "audio trimmed, Voice-Clarity filtered & compressed");
    }
    Require(!File.Exists(preparedPath), "prepared temporary artifacts cleaned on dispose");
    Console.WriteLine("OK 12 pre-transcribe audio preparer (trim + clarity + compress)");

    // 12. Post-Stop M4A Archival
    var archivalTemp = Path.Combine(root, $".in-progress-archive-{Guid.NewGuid():N}.wav");
    CreateToneWave(archivalTemp, seconds: 2.0, frequency: 520);
    var archiveRec = library.FinishRecording(archivalTemp, "Archive Target", AudioSource.Microphone, DateTimeOffset.UtcNow.AddSeconds(-2), DateTimeOffset.UtcNow, 2.0, 1);
    var archiveResult = await new PostStopArchivalService().ArchiveRecordingAsync(library, archiveRec);
    Require(archiveResult.Status == ArchivalStatus.Archived, $"archival succeeded (got {archiveResult.Status})");
    Require(archiveResult.Recording.AudioPath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase), "archived recording uses .m4a");
    Require(File.Exists(archiveResult.Recording.AudioPath), "archived .m4a exists on disk");
    Console.WriteLine("OK 13 post-stop M4A archival");

    // 13. Client-side AES-256-GCM Backup Encryption roundtrip & tamper detection
    var samplePayload = Encoding.UTF8.GetBytes("Confidential meeting audio payload for Cloudflare R2");
    var encrypted = BackupEncryption.Encrypt(samplePayload, "strong-e2e-passphrase");
    var decrypted = BackupEncryption.Decrypt(encrypted, "strong-e2e-passphrase");
    Require(decrypted.SequenceEqual(samplePayload), "AES-256-GCM decrypt matches original");
    encrypted[^1] ^= 0xFF;
    var tamperRejected = false;
    try { _ = BackupEncryption.Decrypt(encrypted, "strong-e2e-passphrase"); }
    catch { tamperRejected = true; }
    Require(tamperRejected, "tampered AES-256-GCM ciphertext rejected");
    Console.WriteLine("OK 14 R2 AES-256-GCM encryption & tamper check");

    // 14. Real Local Loopback HTTP E2E (Webhook + ICS Calendar + Hybrid LLM + Citations + API Key Test + Update Check)
    await RunLoopbackHttpE2EAsync(library.LoadRecordings().Single(r => r.Id == renamed.Id), File.ReadAllText(renamed.SummaryPath));
    Console.WriteLine("OK 15 live loopback HTTP E2E (Webhook, ICS Calendar, Hybrid LLM, Citations, Endpoint Test)");

    // 15. Per-App Audio Catalog + Audio Self-Test + Update SemVer
    var runningApps = AudioAppProcessCatalog.GetRunningAudioApps();
    Require(runningApps.Count >= 1 && runningApps[0].ProcessName == "", "per-app catalog includes All System Audio");
    var selfTest = await new AudioSelfTestService().RunAsync(null, null, root);
    Require(selfTest.FreeDiskBytes is > 0, "audio self-test reports free disk space");
    Require(GitHubReleaseUpdateService.IsNewerVersion("5.3.0", "5.4.0"), "SemVer comparison works");
    Console.WriteLine($"OK 16 per-app catalog ({runningApps.Count} entries), audio self-test (AAC={selfTest.MediaFoundationAacOk}) & SemVer");

    // 16. Settings roundtrip (all v1.0–v5.4 settings)
    var settingsPath = Path.Combine(root, "settings.json");
    var settingsStore = new AppSettingsStore(settingsPath);
    settingsStore.Save(new AppSettings
    {
        Provider = AIProvider.LocalWhisper,
        SelectedSource = AudioSource.MicAndSystem,
        RecordingsFolderPath = root,
        RecordingSort = RecordingSortOption.NameAscending,
        EnableSilenceDetection = true,
        ThemePreference = AppThemePreference.Dark,
        LanguagePreference = AppLanguagePreference.Indonesian,
        PlaybackSpeed = 1.5,
        EnablePlaybackVoiceClarity = true,
        EnablePreTranscribeVoiceClarity = true,
        CustomVocabulary = "Cloudflare R2, Budi, Antigravity",
        TargetCaptureProcessName = "Zoom",
        CalendarIcsSource = "https://example.com/cal.ics",
        SummaryWebhookUrl = "https://hooks.example.com/wsr",
        AutoSendSummaryWebhook = true,
        AutoStartWithWindows = true,
        StartMinimizedToTray = true,
        CustomSummaryTemplates = [new CustomSummaryTemplateItem { Name = "Exec", Prompt = "Executive brief" }]
    });
    var loadedSettings = settingsStore.Load();
    Require(loadedSettings.Provider == AIProvider.LocalWhisper, "provider persists");
    Require(loadedSettings.LanguagePreference == AppLanguagePreference.Indonesian, "language persists");
    Require(loadedSettings.EnablePlaybackVoiceClarity && loadedSettings.EnablePreTranscribeVoiceClarity, "voice clarity flags persist");
    Require(loadedSettings.CustomVocabulary == "Cloudflare R2, Budi, Antigravity", "custom vocabulary persists");
    Require(loadedSettings.TargetCaptureProcessName == "Zoom", "target capture app persists");
    Require(loadedSettings.AutoSendSummaryWebhook && loadedSettings.SummaryWebhookUrl == "https://hooks.example.com/wsr", "webhook settings persist");
    Require(loadedSettings.CustomSummaryTemplates.Count == 1 && loadedSettings.CustomSummaryTemplates[0].Name == "Exec", "custom summary templates persist");
    Console.WriteLine("OK 17 full v5.4 settings persistence");

    // 17. Crash recovery
    var recoveryStore = new RecordingSessionManifestStore(root);
    var recoveryStartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
    var firstRecoverySegment = ".segment-e2e-recovery-1.wav";
    var secondRecoverySegment = ".segment-e2e-recovery-2.wav";
    CreateToneWave(Path.Combine(root, firstRecoverySegment), seconds: 0.12, frequency: 330);
    CreateToneWave(Path.Combine(root, secondRecoverySegment), seconds: 0.18, frequency: 550);
    var recoveryManifest = new RecordingSessionManifest
    {
        Id = Guid.NewGuid(),
        Source = AudioSource.Microphone,
        RequestedName = "WSR E2E Recovered",
        StartedAt = recoveryStartedAt,
        UpdatedAt = recoveryStartedAt.AddSeconds(0.30),
        CompletedSegments =
        [
            new RecordingSessionSegment { FileName = firstRecoverySegment, StartedAt = recoveryStartedAt, EndedAt = recoveryStartedAt.AddSeconds(0.12) },
            new RecordingSessionSegment { FileName = secondRecoverySegment, StartedAt = recoveryStartedAt.AddSeconds(0.12), EndedAt = recoveryStartedAt.AddSeconds(0.30) }
        ]
    };
    recoveryStore.Save(recoveryManifest);
    var recovery = await new RecordingRecoveryService(library, recoveryStore).RecoverPendingAsync();
    var recovered = recovery.Items.Single(item => item.SessionId == recoveryManifest.Id).Recording;
    Require(recovery.RecoveredCount == 1 && recovered is not null && File.Exists(recovered.AudioPath), "interrupted session recovery succeeds");
    Console.WriteLine("OK 18 crash recovery");

    // 18. Jobs & Delete
    var jobStore = new TranscriptionJobStore(root);
    var job = TranscriptionJob.Queue(renamed, AIProvider.ElevenLabs, replacingExistingTranscript: true, trimStartSeconds: 0.25, trimEndSeconds: 1.25);
    jobStore.Save(job);
    var loadedJob = jobStore.LoadIfExists(renamed.Id);
    Require(loadedJob?.Status == TranscriptionJobStatus.Queued, "queued job persists");
    loadedJob!.MarkFailed("test failure");
    jobStore.Save(loadedJob);
    Require(jobStore.LoadAll().First().Status == TranscriptionJobStatus.Failed, "failed job persists");

    var deleteTempAudio = Path.Combine(root, $".in-progress-delete-{Guid.NewGuid():N}.wav");
    CreateToneWave(deleteTempAudio);
    var deleteTarget = library.FinishRecording(deleteTempAudio, "WSR E2E Delete Target", AudioSource.Microphone, DateTimeOffset.UtcNow.AddSeconds(-2), DateTimeOffset.UtcNow, 2, 1);
    library.WriteTranscript("delete me", deleteTarget);
    library.WriteSummary("delete me", deleteTarget);
    library.Delete(deleteTarget);
    Require(!File.Exists(deleteTarget.AudioPath) && !File.Exists(deleteTarget.MetadataPath) && !File.Exists(deleteTarget.TranscriptPath) && !File.Exists(deleteTarget.SummaryPath), "delete removes all sidecars");
    Console.WriteLine("OK 19 jobs & delete");

    // 20. Local Whisper Worker health + NDJSON JSON-RPC framing check
    var repoWorkerDebug = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "WSR.Worker", "bin", "Debug", "net8.0-windows", "WSR.Worker.exe"));
    var repoWorkerRelease = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "WSR.Worker", "bin", "Release", "net8.0-windows", "WSR.Worker.exe"));
    var candidateWorkerPaths = new[]
    {
        Path.Combine(AppContext.BaseDirectory, "WSR.Worker.exe"),
        repoWorkerDebug,
        repoWorkerRelease,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "WSR Windows Sound Recorder", "WSR.Worker.exe")
    };
    var workerExe = candidateWorkerPaths.FirstOrDefault(File.Exists);
    if (workerExe is not null)
    {
        var workerClient = new LocalWhisperWorkerClient(workerExe);
        Require(await workerClient.CheckHealthAsync(), "WSR.Worker.exe --health returned ok");

        // Verify NDJSON JSON-RPC request/response framing end-to-end (missing model should return structured error, NOT JsonException).
        var missingModelPath = Path.Combine(root, "fake-model.bin");
        File.WriteAllBytes(missingModelPath, [1, 2, 3]);
        string? rpcError = null;
        try
        {
            _ = await workerClient.TranscribeAsync(
                renamed.AudioPath,
                missingModelPath,
                dualChannel: false,
                initialPrompt: "Glossary: Cloudflare R2");
        }
        catch (InvalidOperationException ex)
        {
            rpcError = ex.Message;
        }
        Require(
            !string.IsNullOrWhiteSpace(rpcError) &&
            rpcError.StartsWith("Local Whisper failed:", StringComparison.Ordinal),
            $"WSR.Worker NDJSON JSON-RPC returned structured worker error (got: '{rpcError ?? "none"}')");
        Console.WriteLine("OK 20 WSR.Worker.exe --health & NDJSON JSON-RPC framing");
    }
    else
    {
        Console.WriteLine("SKIP 20 WSR.Worker.exe --health (worker binary not present in test output)");
    }

    // 21. v6.0 Standalone Notes + Daily Note Quick Capture + Record into This Note (AttachAudioToNote)
    var standaloneNote = library.CreateStandaloneNote(
        "Q4 Launch Plan",
        folderName: "Work",
        initialNotes: "# Launch Plan\n[00:01] Kickoff\n- [ ] Verify Cloudflare R2\nSee [[Sprint Architecture Sync]]",
        tags: ["launch", "q4"]);
    standaloneNote.Metadata.IsPinned = true;
    standaloneNote = library.UpdateMetadata(standaloneNote);
    Require(standaloneNote.IsNoteOnly && standaloneNote.IsPinned && standaloneNote.FolderName == "Work", "standalone note persisted with pin & folder");

    var daily1 = library.AppendToDailyNote("Remember to review [[Q4 Launch Plan]]", DateTimeOffset.Now, "Inbox", ["daily"]);
    var daily2 = library.AppendToDailyNote("Sync with Budi Santoso at 3pm", DateTimeOffset.Now, "Inbox", ["followup"]);
    Require(daily1.Id == daily2.Id && daily2.Metadata.ManualNotes!.Contains("Budi Santoso"), "daily note appends into same day item");

    var attachWav = Path.Combine(root, "attach-into-note.wav");
    CreateToneWave(attachWav, seconds: 1.5, frequency: 520);
    var attachedNote = library.AttachAudioToNote(
        standaloneNote,
        attachWav,
        AudioSource.MicAndSystem,
        DateTimeOffset.UtcNow.AddSeconds(-2),
        DateTimeOffset.UtcNow,
        1.5);
    Require(attachedNote.Id == standaloneNote.Id && !attachedNote.IsNoteOnly && attachedNote.HasLocalAudio && attachedNote.FolderName == "Work", "AttachAudioToNote preserved note metadata & attached audio");
    Console.WriteLine("OK 21 standalone note, daily note quick capture & attach audio to note");

    // 22. v6.0 Slash Commands + Timestamp Anchors + Interactive Checkboxes
    Require(
        NoteMarkdownHelper.TryExpandTrailingSlashCommand("Action /todo", 12, 95, DateTimeOffset.Now, out var expandedSlash, out _) &&
        expandedSlash == "Action - [ ] ",
        "slash command /todo expanded cleanly");
    var noteAnchors = NoteMarkdownHelper.ExtractTimestampAnchors(attachedNote.Metadata.ManualNotes);
    Require(noteAnchors.Count == 1 && Math.Abs(noteAnchors[0].TimestampSeconds - 1.0) < 0.1, "note timestamp anchor [00:01] extracted");
    var noteBoxes = NoteMarkdownHelper.ExtractCheckboxes(attachedNote.Metadata.ManualNotes);
    Require(noteBoxes.Count == 1 && !noteBoxes[0].IsCompleted, "note checkbox extracted");
    var toggledNotes = NoteMarkdownHelper.ToggleCheckboxAtLine(attachedNote.Metadata.ManualNotes, noteBoxes[0].LineIndex, true);
    Require(toggledNotes.Contains("- [x] Verify Cloudflare R2"), "note checkbox toggled cleanly");
    attachedNote.Metadata.ManualNotes = toggledNotes;
    attachedNote = library.UpdateMetadata(attachedNote);
    Console.WriteLine("OK 22 slash commands, timestamp anchors & interactive checkboxes");

    // 23. v6.0 [[Wiki-Links]] + Backlinks + FTS5 Standalone Note Search
    var allAfterV6 = library.LoadRecordings();
    var outgoingLinks = WikiLinkResolver.ResolveOutgoingLinks(daily2, allAfterV6);
    Require(outgoingLinks.Any(l => l.RecordingId == attachedNote.Id), "daily note resolves [[Q4 Launch Plan]] outgoing link");
    var backlinks = WikiLinkResolver.FindBacklinks(attachedNote, allAfterV6);
    Require(backlinks.Any(l => l.RecordingId == daily2.Id), "Q4 Launch Plan sees backlink from Daily Note");
    using (var ftsV6 = new RecordingSearchIndex(Path.Combine(root, "fts-v6")))
    {
        ftsV6.Sync(allAfterV6);
        var ftsNoteHits = ftsV6.Search("Budi Santoso");
        Require(ftsNoteHits.Any(h => h.RecordingId == daily2.Id), "FTS5 indexes standalone note ManualNotes");
    }
    Console.WriteLine("OK 23 [[Wiki-Links]], backlinks & FTS5 standalone note search");

    // 24. v6.0 Last Time We Met Context + People Directory
    var recurring1 = library.CreateStandaloneNote("Client Alpha Weekly", "Clients", "- [ ] Send revised proposal");
    recurring1.Metadata.StartedAt = DateTimeOffset.UtcNow.AddDays(-7);
    recurring1.Metadata.Bookmarks = [new RecordingBookmark { TimestampSeconds = 0, Label = "Attendees: Nadia Putri, Budi Santoso" }];
    recurring1 = library.UpdateMetadata(recurring1);
    var recurring2 = library.CreateStandaloneNote("Client Alpha Weekly #2", "Clients", "Agenda");
    recurring2.Metadata.StartedAt = DateTimeOffset.UtcNow;
    recurring2 = library.UpdateMetadata(recurring2);
    var allForPeople = library.LoadRecordings();
    var prevCtx = PeopleAndSeriesTracker.FindPreviousMeetingContext(recurring2, allForPeople);
    Require(prevCtx is not null && prevCtx.PreviousRecordingId == recurring1.Id && prevCtx.OpenActionItems.Contains("Send revised proposal"), "Last Time We Met resolved previous meeting & open action items");
    var peopleDir = PeopleAndSeriesTracker.BuildPeopleDirectory(allForPeople, library);
    Require(peopleDir.Any(p => p.Name == "Nadia Putri") && peopleDir.Any(p => p.Name == "Budi Santoso"), "People Directory aggregated speakers and attendees");
    Console.WriteLine($"OK 24 Last Time We Met & People Directory ({peopleDir.Count} people)");

    // 25. v6.0 True 2-Way Obsidian / Markdown Vault Sync
    var vault2Way = Path.Combine(root, "obsidian-2way");
    var vaultSyncService = new MarkdownVaultSyncService();
    var sync1 = vaultSyncService.Sync(library, vault2Way);
    Require(sync1.ExportedCount >= 4, $"2-way vault export wrote notes (exported={sync1.ExportedCount})");
    var exportedLaunchPath = Path.Combine(vault2Way, "Work", "Q4 Launch Plan.md");
    Require(File.Exists(exportedLaunchPath), "folder-structured vault note exported");
    var modifiedVaultContent = File.ReadAllText(exportedLaunchPath) + "\nExternal Obsidian edit verified.";
    File.WriteAllText(exportedLaunchPath, modifiedVaultContent, Encoding.UTF8);
    File.SetLastWriteTimeUtc(exportedLaunchPath, DateTime.UtcNow.AddMinutes(5));
    var brandNewVaultMd = Path.Combine(vault2Way, "Personal", "Obsidian Created Idea.md");
    Directory.CreateDirectory(Path.GetDirectoryName(brandNewVaultMd)!);
    File.WriteAllText(brandNewVaultMd, "# Obsidian Created Idea\n\nBorn in Obsidian and synced into WSR.\n", Encoding.UTF8);
    var sync2 = vaultSyncService.Sync(library, vault2Way);
    Require(sync2.ImportedUpdatesCount >= 1 && sync2.CreatedStandaloneNotesCount == 1, $"2-way vault sync pulled edit & created note ({sync2.SummaryMessage})");
    var afterSyncItems = library.LoadRecordings();
    Require(afterSyncItems.First(r => r.Id == attachedNote.Id).Metadata.ManualNotes!.Contains("External Obsidian edit verified."), "external vault edit imported into WSR");
    Require(afterSyncItems.Any(r => r.DisplayName == "Obsidian Created Idea" && r.FolderName == "Personal"), "new vault note imported as standalone WSR note");
    Console.WriteLine("OK 25 true 2-way Obsidian / Markdown vault sync");

    if (!string.IsNullOrWhiteSpace(options.ElevenLabsAudioPath))
    {
        Require(File.Exists(options.ElevenLabsAudioPath), "ElevenLabs audio path exists");
        Require(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY")), "ELEVENLABS_API_KEY is set");
        var service = new ProviderAIService();
        var response = await service.TranscribeAsync(options.ElevenLabsAudioPath, AIProvider.ElevenLabs);
        Require(!string.IsNullOrWhiteSpace(response.Text), "ElevenLabs returned non-empty transcript text");
        Console.WriteLine($"OK elevenlabs transcript chars={response.Text.Length} segments={response.Segments.Count}");
    }
    else
    {
        Console.WriteLine("SKIP elevenlabs: pass --elevenlabs-audio <path> and set ELEVENLABS_API_KEY");
    }

    Console.WriteLine("E2E PASS");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"E2E FAIL: {ex.Message}\n{ex}");
    return 1;
}
finally
{
    if (!options.KeepArtifacts)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }
}

static async Task RunLoopbackHttpE2EAsync(RecordingItem recording, string summaryMarkdown)
{
    var port = GetFreeLoopbackPort();
    var baseUrl = $"http://127.0.0.1:{port}";
    string? webhookBodyReceived = null;
    string? webhookSecretReceived = null;
    string? llmPromptReceived = null;

    using var listener = new HttpListener();
    listener.Prefixes.Add($"{baseUrl}/");
    listener.Start();

    using var serverCts = new CancellationTokenSource();
    var serverTask = Task.Run(async () =>
    {
        while (!serverCts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            try
            {
                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                string reqBody;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    reqBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                }

                if (path == "/webhook")
                {
                    webhookBodyReceived = reqBody;
                    webhookSecretReceived = ctx.Request.Headers["X-WSR-Secret"];
                    await WriteResponseAsync(ctx.Response, 200, """{"ok":true}""", "application/json");
                }
                else if (path == "/calendar.ics")
                {
                    var nowUtc = DateTimeOffset.UtcNow;
                    var startStr = nowUtc.AddMinutes(-5).ToString("yyyyMMdd'T'HHmmss'Z'");
                    var endStr = nowUtc.AddMinutes(45).ToString("yyyyMMdd'T'HHmmss'Z'");
                    var ics = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nSUMMARY:E2E Live Architecture Review\r\nDTSTART:{startStr}\r\nDTEND:{endStr}\r\nATTENDEE;CN=\"Budi Santoso\":mailto:budi@example.com\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
                    await WriteResponseAsync(ctx.Response, 200, ics, "text/calendar");
                }
                else if (path == "/v1/models")
                {
                    await WriteResponseAsync(ctx.Response, 200, """{"data":[{"id":"llama3.2"}]}""", "application/json");
                }
                else if (path == "/v1/chat/completions")
                {
                    llmPromptReceived = reqBody;
                    var reply = reqBody.Contains("Ask", StringComparison.OrdinalIgnoreCase) || reqBody.Contains("Question:", StringComparison.OrdinalIgnoreCase)
                        ? $"Budget 50jt was approved [{recording.DisplayName} · 00:01]."
                        : "## Brief Summary\nHybrid summary with 50jt budget & Cloudflare R2.\n## Action Items\n- [ ] Ship v5.4.0";
                    var json = JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content = reply } } }
                    });
                    await WriteResponseAsync(ctx.Response, 200, json, "application/json");
                }
                else
                {
                    await WriteResponseAsync(ctx.Response, 404, "not found", "text/plain");
                }
            }
            catch
            {
                try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
            }
        }
    });

    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        // A) Webhook POST over real loopback HTTP
        var webhook = new SummaryWebhookService(http, isLocalOnlyMode: () => true);
        var hookRes = await webhook.SendRecordingSummaryAsync($"{baseUrl}/webhook", "e2e-secret", recording, summaryMarkdown);
        Require(hookRes.Success, $"loopback webhook failed: {hookRes.Message}");
        Require(webhookSecretReceived == "e2e-secret", "webhook secret header delivered");
        Require(webhookBodyReceived is not null && webhookBodyReceived.Contains("50jt"), "webhook payload includes hybrid notes");

        // B) ICS Calendar over real loopback HTTP
        var cal = new IcsCalendarService(http, isLocalOnlyMode: () => true);
        var activeEvent = await cal.FindActiveOrUpcomingEventAsync($"{baseUrl}/calendar.ics");
        Require(activeEvent is not null && activeEvent.Summary == "E2E Live Architecture Review", "ICS loopback feed resolved active meeting");
        Require(activeEvent!.Attendees.Contains("Budi Santoso"), "ICS parsed attendee CN");

        // C) OpenAI-compatible Endpoint Test + Hybrid Summarize + Ask AI Citations
        var chat = new OpenAICompatibleChatProvider(http);
        var endpointCheck = await chat.TestEndpointAsync($"{baseUrl}/v1", apiKey: null);
        Require(endpointCheck.Success, $"LLM endpoint test failed: {endpointCheck.Message}");

        var hybridSummary = await chat.SummarizeAsync(
            transcript: "Budi: Cloudflare R2 rollout approved.",
            baseUrl: $"{baseUrl}/v1",
            model: "llama3.2",
            apiKey: null,
            manualNotes: "Budget 50jt confirmed",
            vocabularyContext: VocabularyPromptBuilder.BuildLlmVocabularyContext("Cloudflare R2, Budi"));
        Require(hybridSummary.Contains("50jt"), "hybrid summary returned");
        Require(llmPromptReceived is not null && llmPromptReceived.Contains("Budget 50jt confirmed") && llmPromptReceived.Contains("Cloudflare R2"), "LLM received both hybrid manual notes and glossary");

        var scoped = new List<ScopedMeetingContext> { new(recording.Id, recording.DisplayName, recording.StartedAt, "[00:01] Budget 50jt approved.") };
        var answer = await chat.AskScopedMeetingsAsync("What was approved?", scoped, $"{baseUrl}/v1", "llama3.2", apiKey: null);
        var citations = OpenAICompatibleChatProvider.ParseCitations(answer, scoped);
        Require(citations.Count == 1 && citations[0].RecordingId == recording.Id && Math.Abs(citations[0].TimestampSeconds - 1.0) < 0.1, "Ask AI clickable citation parsed cleanly");

        var transformed = await chat.TransformNoteTextAsync("budget approved", "expand", "[00:01] Budget 50jt approved.", $"{baseUrl}/v1", "llama3.2", apiKey: null);
        Require(!string.IsNullOrWhiteSpace(transformed), "Inline AI note transform succeeded over loopback");
    }
    finally
    {
        serverCts.Cancel();
        try { listener.Stop(); } catch { }
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}

static async Task WriteResponseAsync(HttpListenerResponse response, int statusCode, string body, string contentType)
{
    var bytes = Encoding.UTF8.GetBytes(body);
    response.StatusCode = statusCode;
    response.ContentType = contentType;
    response.ContentLength64 = bytes.Length;
    await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    response.Close();
}

static int GetFreeLoopbackPort()
{
    using var tcp = new TcpListener(IPAddress.Loopback, 0);
    tcp.Start();
    return ((IPEndPoint)tcp.LocalEndpoint).Port;
}

static void CreateToneWave(string path, double seconds = 2, double frequency = 440)
{
    var format = new WaveFormat(16000, 16, 1);
    using var writer = new WaveFileWriter(path, format);
    for (var sample = 0; sample < format.SampleRate * seconds; sample++)
    {
        var value = (short)(Math.Sin(2 * Math.PI * frequency * sample / format.SampleRate) * short.MaxValue * 0.18);
        writer.WriteByte((byte)(value & 0xff));
        writer.WriteByte((byte)((value >> 8) & 0xff));
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

internal sealed class Args
{
    public string? ElevenLabsAudioPath { get; private init; }
    public bool KeepArtifacts { get; private init; }

    public static Args Parse(string[] args)
    {
        string? elevenLabsAudioPath = null;
        var keepArtifacts = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--elevenlabs-audio" when index + 1 < args.Length:
                    elevenLabsAudioPath = args[++index];
                    break;
                case "--keep-artifacts":
                    keepArtifacts = true;
                    break;
            }
        }

        return new Args
        {
            ElevenLabsAudioPath = elevenLabsAudioPath,
            KeepArtifacts = keepArtifacts
        };
    }
}
