using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Recording;

namespace WSR.Services.Tests;

public sealed class RecordingRecoveryServiceTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-recovery-tests-{Guid.NewGuid():N}");
    private readonly DateTimeOffset recoveredAt = new(2026, 7, 14, 8, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task RecoverPending_ConcatenatesSegmentsPublishesMetadataThenCleansSession()
    {
        var context = CreateContext();
        var firstName = ".segment-first.wav";
        var secondName = ".segment-second.wav";
        CreateToneWave(Path.Combine(root, firstName), 0.10, frequency: 330);
        CreateToneWave(Path.Combine(root, secondName), 0.15, frequency: 440);
        var manifest = Manifest(
            AudioSource.Microphone,
            "Recovered planning",
            Segment(firstName, 0, 0.10),
            Segment(secondName, 0.10, 0.25));
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.RecoveredCount);
        Assert.Equal(0, result.FailedCount);
        var recording = Assert.Single(context.Library.LoadRecordings());
        Assert.Equal("Recovered planning", recording.DisplayName);
        Assert.Equal(recoveredAt, recording.Metadata.RecoveredAt);
        Assert.Contains(manifest.Id.ToString("D"), recording.Metadata.RecoveryNote);
        Assert.InRange(recording.DurationSeconds, 0.24, 0.27);
        Assert.False(File.Exists(Path.Combine(root, firstName)));
        Assert.False(File.Exists(Path.Combine(root, secondName)));
        Assert.Empty(context.Store.LoadAll());
    }

    [Fact]
    public async Task RecoverPending_MixesTrackedMicrophoneAndSystemTracks()
    {
        var context = CreateContext();
        var segmentName = ".segment-micAndSystem-tracked.wav";
        var microphoneName = ".segment-tracked-microphone.wav";
        var systemName = ".segment-tracked-system.wav";
        CreateToneWave(Path.Combine(root, microphoneName), 0.12, frequency: 330);
        CreateToneWave(Path.Combine(root, systemName), 0.12, frequency: 550);
        var segment = Segment(segmentName, 0, 0.12);
        segment.MicrophoneFileName = microphoneName;
        segment.SystemFileName = systemName;
        var manifest = Manifest(AudioSource.MicAndSystem, "Tracked channels", segment);
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.RecoveredCount);
        var recording = Assert.Single(context.Library.LoadRecordings());
        Assert.Equal(AudioSource.MicAndSystem, recording.Source);
        using var reader = new AudioFileReader(recording.AudioPath);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.11, 0.13);
        Assert.False(File.Exists(Path.Combine(root, microphoneName)));
        Assert.False(File.Exists(Path.Combine(root, systemName)));
        Assert.False(File.Exists(Path.Combine(root, segmentName)));
    }

    [Fact]
    public async Task RecoverPending_DiscoversLegacyUntrackedChannelArtifacts()
    {
        var context = CreateContext();
        var segmentName = ".segment-micAndSystem-legacytoken.wav";
        var microphoneName = "..segment-micAndSystem-legacytoken-mic-old.wav";
        var systemName = "..segment-micAndSystem-legacytoken-system-old.wav";
        CreateToneWave(Path.Combine(root, microphoneName), 0.08, frequency: 220);
        CreateToneWave(Path.Combine(root, systemName), 0.08, frequency: 660);
        ZeroWaveSizes(Path.Combine(root, microphoneName));
        var manifest = Manifest(
            AudioSource.MicAndSystem,
            "Legacy channels",
            Segment(segmentName, 0, 0.08));
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.RecoveredCount);
        Assert.Single(context.Library.LoadRecordings());
        Assert.False(File.Exists(Path.Combine(root, microphoneName)));
        Assert.False(File.Exists(Path.Combine(root, systemName)));
        Assert.Empty(context.Store.LoadAll());
    }

    [Fact]
    public async Task RecoverPending_WhenPublishingFailsPreservesManifestAndEveryArtifact()
    {
        var context = CreateContext();
        var segmentName = ".segment-preserved.wav";
        var segmentPath = Path.Combine(root, segmentName);
        CreateToneWave(segmentPath, 0.10, frequency: 440);
        var manifest = Manifest(
            AudioSource.Microphone,
            "Cannot publish",
            Segment(segmentName, 0, 0.10));
        manifest.FinalRecordingId = Guid.NewGuid();
        context.Store.Save(manifest);
        Directory.CreateDirectory(Path.Combine(root, $"recording-{manifest.FinalRecordingId:N}.json"));

        var result = await context.Service.RecoverPendingAsync();

        var failure = Assert.Single(result.Failures);
        Assert.Equal(manifest.Id, failure.SessionId);
        Assert.False(string.IsNullOrWhiteSpace(failure.ErrorMessage));
        Assert.True(File.Exists(segmentPath));
        Assert.True(File.Exists(Path.Combine(root, $".recovered-{manifest.Id:N}.wav")));
        var preservedManifest = Assert.Single(context.Store.LoadAll());
        Assert.Equal(RecordingSessionState.Finalizing, preservedManifest.State);
        Assert.NotNull(preservedManifest.FinalRecordingId);
        Assert.NotEqual(Guid.Empty, preservedManifest.FinalRecordingId);
        Assert.False(string.IsNullOrWhiteSpace(preservedManifest.RecoveryNote));
        Assert.Empty(context.Library.LoadRecordings());
    }

    [Fact]
    public async Task RecoverPending_CommittedManifestOnlyCleansArtifacts()
    {
        var context = CreateContext();
        var segmentName = ".segment-committed.wav";
        var segmentPath = Path.Combine(root, segmentName);
        CreateToneWave(segmentPath, 0.05, frequency: 440);
        var manifest = Manifest(
            AudioSource.Microphone,
            "Already committed",
            Segment(segmentName, 0, 0.05));
        manifest.MarkCommitted();
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.CleanupCount);
        Assert.Equal(0, result.RecoveredCount);
        Assert.False(File.Exists(segmentPath));
        Assert.Empty(context.Store.LoadAll());
        Assert.Empty(context.Library.LoadRecordings());
    }

    [Fact]
    public async Task RecoverPending_FinalizingManifestWithPublishedRecordingIdDoesNotDuplicate()
    {
        var context = CreateContext();
        var finalRecordingId = Guid.NewGuid();
        var publishedSourcePath = Path.Combine(root, ".already-published.wav");
        CreateToneWave(publishedSourcePath, 0.05, frequency: 330);
        var published = context.Library.FinishRecording(
            publishedSourcePath,
            "Already published",
            AudioSource.Microphone,
            recoveredAt.AddMinutes(-1),
            recoveredAt,
            durationSecondsOverride: 0.05,
            recordingId: finalRecordingId);

        var segmentName = ".segment-after-publish.wav";
        var segmentPath = Path.Combine(root, segmentName);
        CreateToneWave(segmentPath, 0.05, frequency: 440);
        var manifest = Manifest(
            AudioSource.Microphone,
            "Would otherwise duplicate",
            Segment(segmentName, 0, 0.05));
        manifest.State = RecordingSessionState.Finalizing;
        manifest.FinalRecordingId = finalRecordingId;
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.RecoveredCount);
        var onlyRecording = Assert.Single(context.Library.LoadRecordings());
        Assert.Equal(published.Id, onlyRecording.Id);
        Assert.Equal(finalRecordingId, onlyRecording.Id);
        Assert.False(File.Exists(segmentPath));
        Assert.Empty(context.Store.LoadAll());
    }

    [Fact]
    public async Task RecoverPending_UsesPreviouslyMergedOutputWhenSegmentsAreGone()
    {
        var context = CreateContext();
        var manifest = Manifest(
            AudioSource.Microphone,
            "Merged fallback",
            Segment(".segment-no-longer-present.wav", 0, 0.07));
        context.Store.Save(manifest);
        var mergedPath = Path.Combine(root, $".recovered-{manifest.Id:N}.wav");
        CreateToneWave(mergedPath, 0.07, frequency: 440);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.RecoveredCount);
        Assert.Contains(
            Assert.Single(result.Items).Warnings,
            warning => warning.Contains("previously rebuilt", StringComparison.OrdinalIgnoreCase));
        var recording = Assert.Single(context.Library.LoadRecordings());
        Assert.InRange(recording.DurationSeconds, 0.06, 0.08);
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(context.Store.LoadAll());
    }

    [Fact]
    public async Task RecoverPending_RemovesManifestWhenNoAudioArtifactRemains()
    {
        var context = CreateContext();
        var manifest = Manifest(
            AudioSource.Microphone,
            "Empty interrupted session",
            Segment(".segment-missing.wav", 0, 0.07));
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        Assert.Equal(1, result.NoAudioCleanupCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Empty(context.Store.LoadAll());
        Assert.Empty(context.Library.LoadRecordings());
    }

    [Fact]
    public async Task RecoverPending_PartialRecoveryPersistsSkippedSegmentWarning()
    {
        var context = CreateContext();
        var corruptName = ".segment-corrupt.wav";
        var validName = ".segment-valid.wav";
        File.WriteAllText(Path.Combine(root, corruptName), "not a wave file");
        CreateToneWave(Path.Combine(root, validName), 0.09, frequency: 440);
        var manifest = Manifest(
            AudioSource.Microphone,
            "Partially recovered",
            Segment(corruptName, 0, 0.05),
            Segment(validName, 0.05, 0.14));
        context.Store.Save(manifest);

        var result = await context.Service.RecoverPendingAsync();

        var item = Assert.Single(result.Items);
        Assert.True(item.IsRecovered);
        var warning = Assert.Single(item.Warnings);
        Assert.Contains("skipped", warning, StringComparison.OrdinalIgnoreCase);
        var recording = Assert.Single(context.Library.LoadRecordings());
        Assert.Contains("skipped", recording.Metadata.RecoveryNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(manifest.Id.ToString("D"), recording.Metadata.RecoveryNote, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(recording.DurationSeconds, 0.08, 0.10);
    }

    private TestContext CreateContext()
    {
        Directory.CreateDirectory(root);
        var library = new RecordingLibrary(root);
        var store = new RecordingSessionManifestStore(root);
        var service = new RecordingRecoveryService(
            library,
            store,
            new FixedTimeProvider(recoveredAt));
        return new TestContext(library, store, service);
    }

    private static RecordingSessionManifest Manifest(
        AudioSource source,
        string requestedName,
        params RecordingSessionSegment[] segments)
    {
        var startedAt = new DateTimeOffset(2026, 7, 14, 7, 0, 0, TimeSpan.Zero);
        return new RecordingSessionManifest
        {
            Id = Guid.NewGuid(),
            Source = source,
            RequestedName = requestedName,
            StartedAt = startedAt,
            UpdatedAt = startedAt.AddMinutes(1),
            CompletedSegments = segments.ToList()
        };
    }

    private static RecordingSessionSegment Segment(
        string fileName,
        double startSeconds,
        double endSeconds)
    {
        var sessionStart = new DateTimeOffset(2026, 7, 14, 7, 0, 0, TimeSpan.Zero);
        return new RecordingSessionSegment
        {
            FileName = fileName,
            StartedAt = sessionStart.AddSeconds(startSeconds),
            EndedAt = sessionStart.AddSeconds(endSeconds)
        };
    }

    private static void CreateToneWave(string path, double seconds, double frequency)
    {
        var format = new WaveFormat(16_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var sampleCount = (int)(format.SampleRate * seconds);
        for (var sample = 0; sample < sampleCount; sample++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * frequency * sample / format.SampleRate) * short.MaxValue * 0.25);
            writer.WriteByte((byte)(value & 0xff));
            writer.WriteByte((byte)((value >> 8) & 0xff));
        }
    }

    private static void ZeroWaveSizes(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var dataOffset = -1;
        for (var index = 12; index <= bytes.Length - 4; index++)
        {
            if (bytes[index] == (byte)'d' &&
                bytes[index + 1] == (byte)'a' &&
                bytes[index + 2] == (byte)'t' &&
                bytes[index + 3] == (byte)'a')
            {
                dataOffset = index;
                break;
            }
        }

        Assert.True(dataOffset >= 12);
        Array.Clear(bytes, 4, sizeof(uint));
        Array.Clear(bytes, dataOffset + 4, sizeof(uint));
        File.WriteAllBytes(path, bytes);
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

    private sealed record TestContext(
        RecordingLibrary Library,
        RecordingSessionManifestStore Store,
        RecordingRecoveryService Service);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
