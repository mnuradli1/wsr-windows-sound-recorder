using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Calendar;
using WSR.Services.Updates;

namespace WSR.Services.Tests;

public sealed class V53ServicesTests
{
    [Fact]
    public void VoiceClaritySampleProvider_Attenuates50HzRumbleAndPreserves1kHzVoice()
    {
        const int sampleRate = 16000;
        var rumble = new SineWaveProvider(sampleRate, frequencyHz: 50, amplitude: 0.4f);
        var filteredRumble = new VoiceClaritySampleProvider(rumble);
        var rumbleRms = MeasureSteadyStateRms(filteredRumble, sampleRate);

        var voice = new SineWaveProvider(sampleRate, frequencyHz: 1000, amplitude: 0.4f);
        var filteredVoice = new VoiceClaritySampleProvider(voice);
        var voiceRms = MeasureSteadyStateRms(filteredVoice, sampleRate);

        Assert.True(rumbleRms < voiceRms * 0.45f, $"Expected 50 Hz rumble ({rumbleRms:F4}) to be strongly attenuated relative to 1 kHz voice ({voiceRms:F4}).");
        Assert.True(voiceRms > 0.2f, $"Expected 1 kHz voice RMS ({voiceRms:F4}) to stay strong.");
    }

    [Fact]
    public void WaveAudioTools_ExportClip_WritesCleanNonDestructiveWavClip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wsr-clip-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var sourcePath = Path.Combine(tempDir, "source.wav");
            var clipPath = Path.Combine(tempDir, "highlight.wav");
            CreateTestWave(sourcePath, durationSeconds: 4.0);

            WaveAudioTools.ExportClip(sourcePath, clipPath, startSeconds: 1.0, endSeconds: 2.5, applyVoiceClarity: true);

            Assert.True(File.Exists(clipPath));
            var clipDuration = WaveAudioTools.ReadDurationSeconds(clipPath);
            Assert.InRange(clipDuration, 1.35, 1.65);
            Assert.InRange(WaveAudioTools.ReadDurationSeconds(sourcePath), 3.9, 4.1);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ProviderAIService_ValidateApiKeyFormat_CatchesShortElevenLabsKeyAndWhitespace()
    {
        var shortKey = "sk_" + new string('a', 47); // 50 chars instead of 51
        var shortResult = ProviderAIService.ValidateApiKeyFormat(AIProvider.ElevenLabs, shortKey);
        Assert.False(shortResult.Success);
        Assert.Contains("50", shortResult.Message);
        Assert.Contains("51", shortResult.Message);

        var valid51 = "sk_" + new string('a', 48); // 51 chars
        Assert.True(ProviderAIService.ValidateApiKeyFormat(AIProvider.ElevenLabs, valid51).Success);

        var spaced = "sk_" + new string('a', 20) + " " + new string('b', 27);
        Assert.False(ProviderAIService.ValidateApiKeyFormat(AIProvider.ElevenLabs, spaced).Success);

        Assert.True(ProviderAIService.ValidateApiKeyFormat(AIProvider.LocalWhisper, "").Success);
    }

    [Fact]
    public void OpenAICompatibleChatProvider_SuggestHeuristicTitle_ExtractsCleanTitleOffline()
    {
        var transcript = "Speaker 1: Q4 roadmap budget review and cloudflare rollout plan for next sprint.\nSpeaker 2: Sounds great.";
        var title = OpenAICompatibleChatProvider.SuggestHeuristicTitle(transcript);
        Assert.Equal("Q4 roadmap budget review and cloudflare", title);
    }

    [Fact]
    public void IcsCalendarService_ParseEvents_UnfoldsLinesParsesAttendeesAndSelectsActiveMeeting()
    {
        var now = new DateTimeOffset(2026, 12, 21, 10, 15, 0, TimeSpan.Zero);
        var ics = """
                  BEGIN:VCALENDAR
                  VERSION:2.0
                  BEGIN:VEVENT
                  SUMMARY:Weekly Product Sync\, Q1
                   Planning
                  DTSTART:20261221T100000Z
                  DTEND:20261221T110000Z
                  ATTENDEE;CN="Budi Santoso":mailto:budi@example.com
                  ATTENDEE;CN=Sari Dewi:mailto:sari@example.com
                  ATTENDEE:mailto:alex.chen@example.com
                  END:VEVENT
                  BEGIN:VEVENT
                  SUMMARY:Afternoon Retrospective
                  DTSTART:20261221T150000Z
                  DTEND:20261221T160000Z
                  END:VEVENT
                  END:VCALENDAR
                  """;

        var events = IcsCalendarService.ParseEvents(ics);
        Assert.Equal(2, events.Count);
        Assert.Equal("Weekly Product Sync, Q1Planning", events[0].Summary);
        Assert.Contains("Budi Santoso", events[0].Attendees);
        Assert.Contains("Sari Dewi", events[0].Attendees);
        Assert.Contains("Alex Chen", events[0].Attendees);

        var active = IcsCalendarService.SelectActiveOrUpcoming(events, now, leadWindowMinutes: 10);
        Assert.NotNull(active);
        Assert.Equal(events[0].Summary, active!.Summary);
    }

    [Fact]
    public void GitHubReleaseUpdateService_ComparesSemVerAndParsesLatestReleaseJson()
    {
        Assert.True(GitHubReleaseUpdateService.IsNewerVersion("5.2.2", "5.3.0"));
        Assert.False(GitHubReleaseUpdateService.IsNewerVersion("5.3.0", "5.3.0"));
        Assert.False(GitHubReleaseUpdateService.IsNewerVersion("5.3.0", "5.2.9"));

        var json = """
                   {
                     "tag_name": "v5.4.0",
                     "html_url": "https://github.com/mnuradli1/wsr-windows-sound-recorder/releases/tag/v5.4.0",
                     "body": "Added awesome new features.",
                     "assets": [
                       {
                         "name": "wsr-windows-sound-recorder-setup-5.4.0-win-x64.exe",
                         "browser_download_url": "https://example.com/setup.exe"
                       }
                     ]
                   }
                   """;

        var result = GitHubReleaseUpdateService.ParseLatestReleaseResponse(json, "5.3.0+abc123");
        Assert.True(result.UpdateAvailable);
        Assert.Equal("5.4.0", result.LatestVersion);
        Assert.Equal("https://example.com/setup.exe", result.DownloadUrl);
    }

    [Fact]
    public void SpeakerRenamer_RenameInSummary_UpdatesSummaryMentionsWholeWord()
    {
        var summary = "## Action Items\n- [ ] Speaker 1 to send Q1 deck\n- [ ] Speaker 10 to review";
        var updated = SpeakerRenamer.RenameInSummary(summary, "Speaker 1", "Budi");
        Assert.Contains("Budi to send Q1 deck", updated);
        Assert.Contains("Speaker 10 to review", updated);
    }

    private static float MeasureSteadyStateRms(ISampleProvider provider, int sampleRate)
    {
        var buf = new float[sampleRate];
        // Warm up filters for 0.5s
        _ = provider.Read(buf, 0, sampleRate / 2);
        var read = provider.Read(buf, 0, sampleRate / 2);
        double sumSq = 0;
        for (var i = 0; i < read; i++)
        {
            sumSq += buf[i] * buf[i];
        }

        return (float)Math.Sqrt(sumSq / Math.Max(1, read));
    }

    private static void CreateTestWave(string path, double durationSeconds)
    {
        const int sampleRate = 16000;
        var totalSamples = (int)(sampleRate * durationSeconds);
        using var writer = new WaveFileWriter(path, new WaveFormat(sampleRate, 16, 1));
        var buffer = new float[sampleRate / 4];
        var written = 0;
        while (written < totalSamples)
        {
            var chunk = Math.Min(buffer.Length, totalSamples - written);
            for (var i = 0; i < chunk; i++)
            {
                var t = (written + i) / (double)sampleRate;
                buffer[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 800 * t));
            }

            writer.WriteSamples(buffer, 0, chunk);
            written += chunk;
        }
    }

    private sealed class SineWaveProvider(int sampleRate, double frequencyHz, float amplitude) : ISampleProvider
    {
        private long sampleIndex;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var t = sampleIndex++ / (double)sampleRate;
                buffer[offset + i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequencyHz * t));
            }

            return count;
        }
    }
}
