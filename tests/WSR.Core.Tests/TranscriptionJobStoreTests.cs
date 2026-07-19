using System.Text.Json;
using System.Text.Json.Nodes;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class TranscriptionJobStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-job-tests-{Guid.NewGuid():N}");

    [Fact]
    public void CorruptJob_RecoversPreviousAtomicWriteAndIsQuarantined()
    {
        var store = new TranscriptionJobStore(_root);
        var job = Job();
        store.Save(job);
        job.ErrorMessage = "new value";
        job.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        store.Save(job);
        var path = store.PathFor(job.Id);
        Assert.True(File.Exists($"{path}.bak"));
        File.WriteAllText(path, "{ broken job");

        var recovered = Assert.Single(store.LoadAll());

        Assert.Equal(job.Id, recovered.Id);
        Assert.Null(recovered.ErrorMessage);
        Assert.True(File.Exists(path));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, ".corrupt"), ".transcription-*.json.*.corrupt"));
    }

    [Fact]
    public void LegacyRecordingIdFile_MigratesToJobIdPath()
    {
        Directory.CreateDirectory(_root);
        var store = new TranscriptionJobStore(_root);
        var job = Job();
        var legacyPath = Path.Combine(_root, $".transcription-{job.RecordingID}.json");
        var legacyJson = JsonNode.Parse(JsonSerializer.Serialize(job, JsonDefaults.Options))!.AsObject();
        Assert.True(legacyJson.Remove("id"));
        File.WriteAllText(legacyPath, legacyJson.ToJsonString(JsonDefaults.Options));

        var loaded = Assert.Single(store.LoadAll());

        Assert.NotEqual(Guid.Empty, loaded.Id);
        Assert.NotEqual(job.Id, loaded.Id);
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(store.PathFor(loaded.Id)));
    }

    [Fact]
    public void MultipleJobsPerRecordingRemainIndependentAndDeleteTogether()
    {
        var store = new TranscriptionJobStore(_root);
        var recording = Recording();
        var older = TranscriptionJob.Queue(recording, AIProvider.OpenAI, false);
        older.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var latest = TranscriptionJob.Queue(recording, AIProvider.ElevenLabs, true);
        latest.UpdatedAt = DateTimeOffset.UtcNow;

        store.Save(older);
        store.Save(latest);

        Assert.NotEqual(store.PathFor(older.Id), store.PathFor(latest.Id));
        Assert.Equal(2, store.LoadAll().Count);
        Assert.Equal(latest.Id, store.LoadIfExists(recording.Id)?.Id);

        store.Delete(recording.Id);

        Assert.Empty(store.LoadAll());
        Assert.False(File.Exists(store.PathFor(older.Id)));
        Assert.False(File.Exists(store.PathFor(latest.Id)));
    }

    private TranscriptionJob Job() =>
        TranscriptionJob.Queue(Recording(), AIProvider.OpenAI, false);

    private RecordingItem Recording() =>
        new(
            new RecordingMetadata
            {
                Id = Guid.Parse("d5fe1b5c-1b9f-4f26-822d-64d961389c27"),
                DisplayName = "Queue",
                AudioFileName = "Queue.wav",
                DurationSeconds = 30
            },
            _root);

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
