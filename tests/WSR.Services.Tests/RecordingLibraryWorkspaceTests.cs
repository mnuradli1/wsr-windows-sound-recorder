using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Library;

namespace WSR.Services.Tests;

public sealed class RecordingLibraryWorkspaceTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-library-workspace-tests-{Guid.NewGuid():N}");

    private string LibraryFolder => Path.Combine(root, "library");

    [Fact]
    public void Query_FindsRecordingByTranscriptText()
    {
        var library = new RecordingLibrary(LibraryFolder);
        var matching = CreateRecording(library, "Weekly sync", DateTimeOffset.UtcNow, 30);
        _ = CreateRecording(library, "Status update", DateTimeOffset.UtcNow.AddMinutes(-1), 20);
        library.WriteTranscript("The team approved the Pineapple rollout plan.", matching);
        var workspace = new RecordingLibraryWorkspace(library);

        var results = workspace.Query("pineapple");

        Assert.Equal(matching.Id, Assert.Single(results).Id);
    }

    [Fact]
    public void Query_InvalidatesTranscriptCacheWhenLengthChangesAtSameTimestamp()
    {
        var library = new RecordingLibrary(LibraryFolder);
        var recording = CreateRecording(library, "Cached", DateTimeOffset.UtcNow, 10);
        library.WriteTranscript("alpha", recording);
        var originalTimestamp = File.GetLastWriteTimeUtc(recording.TranscriptPath);
        var workspace = new RecordingLibraryWorkspace(library);
        Assert.Single(workspace.Query("alpha"));

        File.WriteAllText(recording.TranscriptPath, "bravo is longer");
        File.SetLastWriteTimeUtc(recording.TranscriptPath, originalTimestamp);

        Assert.Single(workspace.Query("bravo"));
        Assert.Empty(workspace.Query("alpha"));
    }

    [Fact]
    public void Query_InvalidatesTranscriptCacheWhenTimestampChangesAtSameLength()
    {
        var library = new RecordingLibrary(LibraryFolder);
        var recording = CreateRecording(library, "Cached", DateTimeOffset.UtcNow, 10);
        library.WriteTranscript("alpha", recording);
        var originalTimestamp = File.GetLastWriteTimeUtc(recording.TranscriptPath);
        var workspace = new RecordingLibraryWorkspace(library);
        Assert.Single(workspace.Query("alpha"));

        File.WriteAllText(recording.TranscriptPath, "bravo");
        File.SetLastWriteTimeUtc(recording.TranscriptPath, originalTimestamp.AddSeconds(5));

        Assert.Single(workspace.Query("bravo"));
        Assert.Empty(workspace.Query("alpha"));
    }

    [Fact]
    public void Query_AppliesEveryRecordingSortOption()
    {
        var library = new RecordingLibrary(LibraryFolder);
        var basis = DateTimeOffset.UtcNow.AddHours(-1);
        _ = CreateRecording(library, "Beta", basis, 30);
        _ = CreateRecording(library, "Alpha", basis.AddMinutes(10), 20);
        _ = CreateRecording(library, "Gamma", basis.AddMinutes(20), 10);
        var workspace = new RecordingLibraryWorkspace(library);

        AssertNames(workspace.Query(sort: RecordingSortOption.NewestFirst), "Gamma", "Alpha", "Beta");
        AssertNames(workspace.Query(sort: RecordingSortOption.OldestFirst), "Beta", "Alpha", "Gamma");
        AssertNames(workspace.Query(sort: RecordingSortOption.NameAscending), "Alpha", "Beta", "Gamma");
        AssertNames(workspace.Query(sort: RecordingSortOption.NameDescending), "Gamma", "Beta", "Alpha");
        AssertNames(workspace.Query(sort: RecordingSortOption.DurationLongest), "Beta", "Alpha", "Gamma");
        AssertNames(workspace.Query(sort: RecordingSortOption.DurationShortest), "Gamma", "Alpha", "Beta");
    }

    [Fact]
    public async Task ImportAudioAsync_DetectsDurationAndPublishesImportedMetadata()
    {
        Directory.CreateDirectory(root);
        var sourcePath = Path.Combine(root, "external.wav");
        CreateToneWave(sourcePath, seconds: 0.25);
        var workspace = new RecordingLibraryWorkspace(LibraryFolder);

        var imported = await workspace.ImportAudioAsync(sourcePath, "Customer interview");

        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(imported.AudioPath));
        Assert.Equal(AudioSource.Microphone, imported.Source);
        Assert.NotNull(imported.Metadata.ImportedAt);
        Assert.InRange(imported.DurationSeconds, 0.24, 0.26);
        Assert.Contains(workspace.Recordings, item => item.Id == imported.Id);
    }

    [Fact]
    public void Query_CanOptionallyRefreshExternalLibraryChanges()
    {
        var library = new RecordingLibrary(LibraryFolder);
        var workspace = new RecordingLibraryWorkspace(library);
        _ = CreateRecording(library, "Arrived later", DateTimeOffset.UtcNow, 5);

        Assert.Empty(workspace.Query());
        Assert.Single(workspace.Query(refresh: true));
    }

    private static void AssertNames(IReadOnlyList<RecordingItem> recordings, params string[] expected)
    {
        Assert.Equal(expected, recordings.Select(item => item.DisplayName));
    }

    private static RecordingItem CreateRecording(
        RecordingLibrary library,
        string name,
        DateTimeOffset startedAt,
        double durationSeconds)
    {
        Directory.CreateDirectory(library.FolderPath);
        var temporaryPath = Path.Combine(library.FolderPath, $".temporary-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(temporaryPath, [1, 2, 3, 4]);
        return library.FinishRecording(
            temporaryPath,
            name,
            AudioSource.Microphone,
            startedAt,
            startedAt.AddSeconds(durationSeconds),
            durationSecondsOverride: durationSeconds);
    }

    private static void CreateToneWave(string path, double seconds)
    {
        var format = new WaveFormat(16_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var sampleCount = (int)(format.SampleRate * seconds);
        for (var sample = 0; sample < sampleCount; sample++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * sample / format.SampleRate) * short.MaxValue * 0.25);
            writer.WriteByte((byte)(value & 0xff));
            writer.WriteByte((byte)((value >> 8) & 0xff));
        }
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
}
