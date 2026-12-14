using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Library;

namespace WSR.Services.Tests;

public sealed class RecordingSearchIndexTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"wsr-fts-tests-{Guid.NewGuid():N}");
    private readonly string indexDir = Path.Combine(Path.GetTempPath(), $"wsr-fts-index-{Guid.NewGuid():N}");

    public RecordingSearchIndexTests()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(indexDir);
    }

    [Fact]
    public void SearchIndex_FindsMatchesAcrossTitlesTranscriptsSegmentsSummariesAndReturnsTimestamp()
    {
        var library = new RecordingLibrary(root);
        var recording = CreateRecording(library, "Quarterly Planning");
        library.WriteTranscript("Speaker 1:\nWe finalized the Cloudflare backup budget.", recording);
        library.WriteTranscriptSegments([
            new TranscriptSegment { Speaker = "Adli", StartTime = 42.5, EndTime = 48.0, Text = "We finalized the Cloudflare backup budget." }
        ], recording);
        library.WriteSummary("## Brief Summary\n- Approved Q4 roadmap milestone.", recording);

        using var index = new RecordingSearchIndex(root, indexDir);
        Assert.DoesNotContain(
            Path.TrimEndingDirectorySeparator(root),
            Path.GetDirectoryName(index.DatabasePath)!,
            StringComparison.OrdinalIgnoreCase); // Strictly inside indexDir, separate from recordings!
        Assert.StartsWith(indexDir, index.DatabasePath, StringComparison.OrdinalIgnoreCase);

        index.Sync(library.LoadRecordings());

        var transcriptHits = index.Search("Cloudflare");
        var hit = Assert.Single(transcriptHits);
        Assert.Equal(recording.Id, hit.RecordingId);
        Assert.Equal(42.5, hit.MatchedTimestampSeconds);

        var summaryHits = index.Search("milestone");
        Assert.Equal(recording.Id, Assert.Single(summaryHits).RecordingId);

        var speakerHits = index.Search("Adli");
        Assert.Equal(recording.Id, Assert.Single(speakerHits).RecordingId);
    }

    [Fact]
    public void SearchIndex_AutomaticallyRebuildsAfterDatabaseCorruption()
    {
        var library = new RecordingLibrary(root);
        var recording = CreateRecording(library, "Resilient Meeting");
        library.WriteTranscript("Hello resilient search index.", recording);

        using var index = new RecordingSearchIndex(root, indexDir);
        var loaded = library.LoadRecordings();
        index.Sync(loaded);
        Assert.Single(index.Search("resilient"));

        // Corrupt the SQLite file intentionally.
        File.WriteAllText(index.DatabasePath, "corrupted-non-sqlite-bytes");

        index.Sync(loaded);
        Assert.Single(index.Search("resilient"));
    }

    private RecordingItem CreateRecording(RecordingLibrary library, string name)
    {
        var tempWav = Path.Combine(root, $".tmp-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(tempWav, new WaveFormat(8000, 16, 1)))
        {
            writer.Write(new byte[1600], 0, 1600);
        }

        return library.FinishRecording(
            tempWav,
            name,
            AudioSource.Microphone,
            DateTimeOffset.UtcNow.AddSeconds(-2),
            DateTimeOffset.UtcNow,
            2,
            1);
    }

    public void Dispose()
    {
        foreach (var path in new[] { root, indexDir })
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
