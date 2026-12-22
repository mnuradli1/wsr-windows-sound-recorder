using System.Net;
using System.Text;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Integrations;
using WSR.Services.Library;
using Xunit;

namespace WSR.Services.Tests;

public sealed class V60NoteTakerTests : IDisposable
{
    private readonly string tempDir;
    private readonly RecordingLibrary library;

    public V60NoteTakerTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"wsr-v60-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        library = new RecordingLibrary(tempDir);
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
    public void StandaloneNote_CreateAttachAudioAndDailyNote_WorkAtomically()
    {
        var note = library.CreateStandaloneNote(
            "Product Kickoff Plan",
            folderName: "Work",
            initialNotes: "# Kickoff\n- [ ] Prepare slides",
            tags: ["roadmap", "#q4"]);

        Assert.True(note.IsNoteOnly);
        Assert.Equal("Work", note.FolderName);
        Assert.False(note.HasLocalAudio);

        var loaded = library.LoadRecordings();
        Assert.Contains(loaded, r => r.Id == note.Id && r.IsNoteOnly && r.FolderName == "Work");

        // Attach audio later ("Record into This Note")
        var tempWav = Path.Combine(tempDir, "captured-temp.wav");
        File.WriteAllBytes(tempWav, [82, 73, 70, 70, 36, 0, 0, 0]);
        var started = DateTimeOffset.UtcNow.AddMinutes(-5);
        var ended = DateTimeOffset.UtcNow;

        var attached = library.AttachAudioToNote(note, tempWav, AudioSource.MicAndSystem, started, ended, 300.0);
        Assert.Equal(note.Id, attached.Id);
        Assert.False(attached.IsNoteOnly);
        Assert.True(attached.HasLocalAudio);
        Assert.Equal("Work", attached.FolderName);
        Assert.Contains("Prepare slides", attached.Metadata.ManualNotes);

        // Daily Note Quick Capture appends cleanly
        var now = new DateTimeOffset(2026, 12, 22, 10, 30, 0, TimeSpan.FromHours(7));
        var d1 = library.AppendToDailyNote("Call Budi about Q4 budget", now, "Inbox", ["urgent"]);
        var d2 = library.AppendToDailyNote("Review PR #42", now.AddMinutes(15), "Inbox", ["dev"]);
        Assert.Equal(d1.Id, d2.Id);
        Assert.Contains("Call Budi", d2.Metadata.ManualNotes);
        Assert.Contains("Review PR #42", d2.Metadata.ManualNotes);
        Assert.Contains("urgent", d2.Metadata.Tags!);
        Assert.Contains("dev", d2.Metadata.Tags!);
    }

    [Fact]
    public void NoteMarkdownHelper_SlashCommandsTimestampsAndCheckboxes_WorkEndToEnd()
    {
        var expandedTodo = NoteMarkdownHelper.TryExpandTrailingSlashCommand("/todo", 5, 125, DateTimeOffset.Now, out var todoText, out var todoCaret);
        Assert.True(expandedTodo);
        Assert.Equal("- [ ] ", todoText);
        Assert.Equal(6, todoCaret);

        var expandedTime = NoteMarkdownHelper.TryExpandTrailingSlashCommand("Key point /time", 15, 135, DateTimeOffset.Now, out var timeText, out _);
        Assert.True(expandedTime);
        Assert.Equal("Key point [02:15] ", timeText);

        var notes = "## Notes\n[02:15] Discussed R2 rollout\n- [ ] Send contract\n- [x] Book room\n[01:02:03] Wrap up";
        var anchors = NoteMarkdownHelper.ExtractTimestampAnchors(notes);
        Assert.Equal(2, anchors.Count);
        Assert.Equal(135, anchors[0].TimestampSeconds, 1);
        Assert.Equal(3723, anchors[1].TimestampSeconds, 1);

        var checkboxes = NoteMarkdownHelper.ExtractCheckboxes(notes);
        Assert.Equal(2, checkboxes.Count);
        Assert.False(checkboxes[0].IsCompleted);
        Assert.True(checkboxes[1].IsCompleted);

        var toggled = NoteMarkdownHelper.ToggleCheckboxAtLine(notes, checkboxes[0].LineIndex, true);
        Assert.Contains("- [x] Send contract", toggled);
    }

    [Fact]
    public void WikiLinkResolver_ResolvesOutgoingLinksAndBacklinks()
    {
        var alpha = library.CreateStandaloneNote("Project Alpha", "Clients", "Kickoff notes for [[Project Beta]]");
        var beta = library.CreateStandaloneNote("Project Beta", "Clients", "Depends on [[Project Alpha|Alpha]]");

        var all = library.LoadRecordings();
        var outgoing = WikiLinkResolver.ResolveOutgoingLinks(alpha, all);
        Assert.Single(outgoing);
        Assert.Equal(beta.Id, outgoing[0].RecordingId);
        Assert.False(outgoing[0].IsBacklink);

        var backlinks = WikiLinkResolver.FindBacklinks(alpha, all);
        Assert.Single(backlinks);
        Assert.Equal(beta.Id, backlinks[0].RecordingId);
        Assert.True(backlinks[0].IsBacklink);
    }

    [Fact]
    public void PeopleAndSeriesTracker_FindsPreviousMeetingAndBuildsPeopleDirectory()
    {
        var first = library.CreateStandaloneNote("Weekly Engineering Sync", "Work", "- [ ] Migrate SQLite FTS5");
        first.Metadata.StartedAt = DateTimeOffset.UtcNow.AddDays(-7);
        first.Metadata.Bookmarks = [new RecordingBookmark { TimestampSeconds = 0, Label = "Attendees: Budi Santoso, Sari Dewi" }];
        first = library.UpdateMetadata(first);
        library.WriteTranscriptSegments(
            [new TranscriptSegment { Speaker = "Budi Santoso", StartTime = 0, EndTime = 5, Text = "Hello team" }],
            first);

        var second = library.CreateStandaloneNote("Weekly Engineering Sync #2", "Work", "Follow-up agenda");
        second.Metadata.StartedAt = DateTimeOffset.UtcNow;
        second = library.UpdateMetadata(second);

        var all = library.LoadRecordings();
        var prev = PeopleAndSeriesTracker.FindPreviousMeetingContext(second, all);
        Assert.NotNull(prev);
        Assert.Equal(first.Id, prev!.PreviousRecordingId);
        Assert.Contains("Migrate SQLite FTS5", prev.OpenActionItems);

        var directory = PeopleAndSeriesTracker.BuildPeopleDirectory(all, library);
        Assert.Contains(directory, p => p.Name == "Budi Santoso" && p.MeetingCount == 1);
        Assert.Contains(directory, p => p.Name == "Sari Dewi" && p.MeetingCount == 1);
    }

    [Fact]
    public void MarkdownVaultSyncService_PerformsTrueTwoWaySync()
    {
        var vaultDir = Path.Combine(tempDir, "obsidian-vault");
        var sync = new MarkdownVaultSyncService();

        var note = library.CreateStandaloneNote("Architecture Notes", "Work", "Initial WSR content", ["arch"]);
        note.Metadata.IsPinned = true;
        note = library.UpdateMetadata(note);

        // 1. Export WSR -> Vault
        var firstReport = sync.Sync(library, vaultDir);
        Assert.Equal(1, firstReport.ExportedCount);
        var exportedMd = Path.Combine(vaultDir, "Work", "Architecture Notes.md");
        Assert.True(File.Exists(exportedMd));
        var mdText = File.ReadAllText(exportedMd);
        Assert.Contains($"wsr_id: {note.Id:D}", mdText);
        Assert.Contains("pinned: true", mdText);

        // 2. Edit externally in Obsidian (make LastWriteTimeUtc newer) -> Pull into WSR
        var editedMd = mdText.Replace("Initial WSR content", "Updated externally in Obsidian!");
        File.WriteAllText(exportedMd, editedMd, Encoding.UTF8);
        File.SetLastWriteTimeUtc(exportedMd, DateTime.UtcNow.AddMinutes(5));

        // 3. Also create a brand new Markdown note directly in the vault
        var vaultOnlyMd = Path.Combine(vaultDir, "Inbox", "Vault Brainstorm.md");
        Directory.CreateDirectory(Path.GetDirectoryName(vaultOnlyMd)!);
        File.WriteAllText(vaultOnlyMd, "# Vault Brainstorm\n\nIdea captured directly in Obsidian.\n", Encoding.UTF8);

        var secondReport = sync.Sync(library, vaultDir);
        Assert.Equal(1, secondReport.ImportedUpdatesCount);
        Assert.Equal(1, secondReport.CreatedStandaloneNotesCount);

        var reloaded = library.LoadRecordings();
        var updatedNote = reloaded.First(r => r.Id == note.Id);
        Assert.Contains("Updated externally in Obsidian!", updatedNote.Metadata.ManualNotes);

        var importedVaultNote = reloaded.FirstOrDefault(r => r.DisplayName == "Vault Brainstorm");
        Assert.NotNull(importedVaultNote);
        Assert.True(importedVaultNote!.IsNoteOnly);
        Assert.Equal("Inbox", importedVaultNote.FolderName);
        Assert.Contains("Idea captured directly in Obsidian.", importedVaultNote.Metadata.ManualNotes);
    }

    [Fact]
    public void RecordingSearchIndex_IndexesStandaloneNotesAndFolderNames()
    {
        var note = library.CreateStandaloneNote(
            "Quarterly OKR Brainstorm",
            folderName: "Clients",
            initialNotes: "Key initiative: zero-egress Cloudflare R2 archive for enterprise tier.");

        using var index = new RecordingSearchIndex(tempDir);
        index.Sync(library.LoadRecordings());

        var hits = index.Search("zero-egress");
        Assert.Contains(hits, h => h.RecordingId == note.Id);

        var folderHits = index.Search("Clients");
        Assert.Contains(folderHits, h => h.RecordingId == note.Id);
    }

    [Fact]
    public async Task OpenAICompatibleChatProvider_TransformNoteTextAsync_SendsActionAndTranscriptContext()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"content":"- [ ] Finalize Cloudflare R2 pricing by Friday"}}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var provider = new OpenAICompatibleChatProvider(client);
        var result = await provider.TransformNoteTextAsync(
            "Need to finalize R2 pricing",
            "tasks",
            "Budi: Let's finish Cloudflare R2 pricing by Friday.",
            "http://localhost:11434/v1",
            "llama3.2",
            null,
            "Cloudflare R2");

        Assert.Contains("Finalize Cloudflare R2 pricing", result);
        Assert.NotNull(capturedBody);
        Assert.Contains("actionable task", capturedBody!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cloudflare R2", capturedBody!);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
