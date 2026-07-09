using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;

var options = Args.Parse(args);
var root = Path.Combine(Path.GetTempPath(), $"wsr-e2e-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);

try
{
    Console.WriteLine($"E2E folder: {root}");
    var library = new RecordingLibrary(root);
    var tempAudio = Path.Combine(root, $".in-progress-microphone-{Guid.NewGuid():N}.wav");
    CreateToneWave(tempAudio);

    var startedAt = DateTimeOffset.UtcNow.AddSeconds(-2);
    var recording = library.FinishRecording(
        tempAudio,
        "WSR E2E Recording",
        AudioSource.Microphone,
        startedAt,
        DateTimeOffset.UtcNow,
        2,
        1);
    Require(File.Exists(recording.AudioPath), "audio file exists after finish");
    Require(File.Exists(recording.MetadataPath), "metadata exists after finish");
    Console.WriteLine("OK finish recording");

    var loaded = library.LoadRecordings();
    Require(loaded.Count == 1, "recording loads from metadata");
    Require(loaded[0].DisplayName == recording.DisplayName, "loaded recording display name matches");
    Console.WriteLine("OK load recordings");

    var renamed = library.Rename(recording, "WSR E2E Renamed");
    Require(File.Exists(renamed.AudioPath), "renamed audio exists");
    Require(File.Exists(renamed.MetadataPath), "renamed metadata exists");
    Console.WriteLine("OK rename");

    library.WriteTranscript("Speaker 1:\nHello from WSR.", renamed);
    library.WriteTranscriptSegments([
        new TranscriptSegment
        {
            Speaker = "Speaker 1",
            StartTime = 0,
            EndTime = 1.4,
            Text = "Hello from WSR."
        }
    ], renamed);
    library.WriteSummary("## Brief Summary\n- E2E passed.", renamed);
    Require(File.ReadAllText(renamed.TranscriptPath).Contains("Hello from WSR."), "transcript write/read");
    Require(library.LoadTranscriptSegments(renamed).Count == 1, "segments write/read");
    Require(File.ReadAllText(renamed.SummaryPath).Contains("E2E passed"), "summary write/read");
    Console.WriteLine("OK sidecars");

    var settingsPath = Path.Combine(root, "settings.json");
    var settingsStore = new AppSettingsStore(settingsPath);
    settingsStore.Save(new AppSettings
    {
        Provider = AIProvider.OpenAI,
        SelectedSource = AudioSource.MicAndSystem,
        RecordingsFolderPath = root,
        RecordingSort = RecordingSortOption.NameAscending,
        EnableSilenceDetection = true,
        ThemePreference = AppThemePreference.Dark,
        PlaybackSpeed = 1.25
    });
    var settings = settingsStore.Load();
    Require(settings.Provider == AIProvider.OpenAI, "settings provider persists");
    Require(settings.SelectedSource == AudioSource.MicAndSystem, "settings source persists");
    Require(settings.EnableSilenceDetection, "settings silence detection persists");
    Require(settings.ThemePreference == AppThemePreference.Dark, "settings theme preference persists");
    Require(library.LoadRecordings().Count == 1, "library ignores non-recording json files");
    Console.WriteLine("OK settings");

    foreach (var format in Enum.GetValues<TranscriptExportFormat>())
    {
        var path = TranscriptExporter.Export(renamed, File.ReadAllText(renamed.TranscriptPath), library.LoadTranscriptSegments(renamed), format);
        Require(File.Exists(path), $"{format} export exists");
        Require(new FileInfo(path).Length > 0, $"{format} export is not empty");
    }
    Console.WriteLine("OK exports");

    var jobStore = new TranscriptionJobStore(root);
    var job = TranscriptionJob.Queue(
        renamed,
        AIProvider.ElevenLabs,
        replacingExistingTranscript: true,
        trimStartSeconds: 0.25,
        trimEndSeconds: 1.25);
    jobStore.Save(job);
    var loadedJob = jobStore.LoadIfExists(renamed.Id);
    Require(loadedJob?.Status == TranscriptionJobStatus.Queued, "queued job persists");
    Require(Math.Abs((loadedJob?.TrimStartSeconds ?? 0) - 0.25) < 0.001, "job trim start persists");
    Require(Math.Abs((loadedJob?.TrimEndSeconds ?? 0) - 1.25) < 0.001, "job trim end persists");
    if (loadedJob is null)
    {
        throw new InvalidOperationException("queued job was null");
    }

    loadedJob.MarkFailed("test failure");
    jobStore.Save(loadedJob);
    Require(jobStore.LoadAll().First().Status == TranscriptionJobStatus.Failed, "failed job persists");
    Console.WriteLine("OK jobs");

    var deleteTempAudio = Path.Combine(root, $".in-progress-delete-{Guid.NewGuid():N}.wav");
    CreateToneWave(deleteTempAudio);
    var deleteTarget = library.FinishRecording(
        deleteTempAudio,
        "WSR E2E Delete Target",
        AudioSource.Microphone,
        DateTimeOffset.UtcNow.AddSeconds(-2),
        DateTimeOffset.UtcNow,
        2,
        1);
    library.WriteTranscript("delete me", deleteTarget);
    library.WriteSummary("delete me", deleteTarget);
    library.Delete(deleteTarget);
    Require(!File.Exists(deleteTarget.AudioPath), "deleted audio removed");
    Require(!File.Exists(deleteTarget.MetadataPath), "deleted metadata removed");
    Require(!File.Exists(deleteTarget.TranscriptPath), "deleted transcript removed");
    Require(!File.Exists(deleteTarget.SummaryPath), "deleted summary removed");
    Console.WriteLine("OK delete");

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
    Console.Error.WriteLine($"E2E FAIL: {ex.Message}");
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
            // Best-effort cleanup only.
        }
    }
}

static void CreateToneWave(string path)
{
    var format = new WaveFormat(16000, 16, 1);
    using var writer = new WaveFileWriter(path, format);
    for (var sample = 0; sample < format.SampleRate * 2; sample++)
    {
        var value = (short)(Math.Sin(2 * Math.PI * 440 * sample / format.SampleRate) * short.MaxValue * 0.18);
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
