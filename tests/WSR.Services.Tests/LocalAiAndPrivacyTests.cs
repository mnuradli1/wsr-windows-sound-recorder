using System.Net;
using System.Text;
using NAudio.Wave;
using WSR.Core.Models;
using WSR.Services.AI;
using WSR.Services.Audio;

namespace WSR.Services.Tests;

public sealed class LocalAiAndPrivacyTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"wsr-localai-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task LocalOnlyHttpMessageHandler_BlocksExternalHostsAndAllowsLoopback()
    {
        var innerCalled = 0;
        var inner = new StubHandler(_ =>
        {
            innerCalled++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        using var client = new HttpClient(new LocalOnlyHttpMessageHandler(() => true, inner));

        await Assert.ThrowsAsync<LocalOnlyPrivacyException>(
            () => client.GetAsync("https://api.openai.com/v1/responses"));
        Assert.Equal(0, innerCalled);

        var ok = await client.GetAsync("http://localhost:11434/v1/chat/completions");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(1, innerCalled);
    }

    [Fact]
    public async Task OpenAICompatibleChatProvider_SupportsLoopbackOllamaWithoutApiKeyAndScopedQA()
    {
        string? capturedBody = null;
        var handler = new StubHandler(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"## Brief Summary\\n- Decided to launch Friday.\"}}]}", Encoding.UTF8, "application/json")
            };
        });
        var provider = new OpenAICompatibleChatProvider(new HttpClient(handler));

        var summary = await provider.SummarizeAsync(
            "Team agreed to launch Friday.",
            "http://localhost:11434/v1",
            "llama3.2",
            apiKey: null,
            SummaryTemplateKind.Standup);

        Assert.Contains("Decided to launch Friday", summary);
        Assert.Contains("llama3.2", capturedBody);
        Assert.Contains("## Blockers", capturedBody);

        var meetings = new[]
        {
            new ScopedMeetingContext(Guid.NewGuid(), "Launch Sync", DateTimeOffset.UtcNow, "Launch is Friday.")
        };
        var preview = OpenAICompatibleChatProvider.BuildQuestionPreview("http://127.0.0.1:11434/v1", meetings);
        Assert.True(preview.IsLocalLoopback);
        Assert.Equal(1, preview.MeetingCount);

        var answer = await provider.AskScopedMeetingsAsync("When do we launch?", meetings, "http://127.0.0.1:11434/v1", "llama3.2", apiKey: null);
        Assert.NotEmpty(answer);
    }

    [Fact]
    public void DualChannelTranscriptMerger_GatesSilenceAndDeduplicatesAcousticBleed()
    {
        var silence = new float[16_000];
        Assert.False(DualChannelTranscriptMerger.HasSpeechEnergy(silence));

        // Simulate 2 seconds: Remote speaks loudly on R (0.5), bleeds weakly onto L (0.05).
        var left = new float[32_000];
        var right = new float[32_000];
        for (var i = 0; i < 16_000; i++)
        {
            left[i] = 0.05f;
            right[i] = 0.50f;
        }
        for (var i = 16_000; i < 32_000; i++)
        {
            left[i] = 0.45f; // Me speaks loudly in second 1..2
            right[i] = 0.01f;
        }

        var me = new List<TranscriptSegment>
        {
            new() { Speaker = "Me", StartTime = 0.0, EndTime = 1.0, Text = "We should ship next Tuesday." },
            new() { Speaker = "Me", StartTime = 1.0, EndTime = 2.0, Text = "Sounds great, I will prepare the release." }
        };
        var remote = new List<TranscriptSegment>
        {
            new() { Speaker = "Remote", StartTime = 0.0, EndTime = 1.0, Text = "We should ship next Tuesday." }
        };

        var merged = DualChannelTranscriptMerger.MergeAndDeduplicateBleed(me, remote, left, right, 16_000);

        Assert.Equal(2, merged.Count);
        Assert.Equal("Remote", merged[0].Speaker);
        Assert.Equal("Me", merged[1].Speaker);
        Assert.Contains("prepare the release", merged[1].Text);
    }

    [Fact]
    public void CombineDualChannelToWave_KeepsMicOnLeftAndSystemOnRightStrictlyIsolated()
    {
        Directory.CreateDirectory(root);
        var micPath = Path.Combine(root, "mic.wav");
        var sysPath = Path.Combine(root, "sys.wav");
        var outPath = Path.Combine(root, "dual.wav");

        CreateConstantWave(micPath, amplitude: 0.6f, seconds: 0.1);
        CreateConstantWave(sysPath, amplitude: 0.0f, seconds: 0.1);

        WaveAudioTools.CombineDualChannelToWave(micPath, sysPath, outPath);

        using var reader = new AudioFileReader(outPath);
        Assert.Equal(2, reader.WaveFormat.Channels);
        var buffer = new float[2048];
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.True(read >= 200);
        float maxLeft = 0, maxRight = 0;
        for (var i = 0; i + 1 < read; i += 2)
        {
            maxLeft = Math.Max(maxLeft, Math.Abs(buffer[i]));
            maxRight = Math.Max(maxRight, Math.Abs(buffer[i + 1]));
        }

        Assert.True(maxLeft > 0.5f, $"Expected Mic signal on Left channel, got {maxLeft}");
        Assert.True(maxRight < 0.01f, $"Expected System silence on Right channel, got {maxRight}");
    }

    private static void CreateConstantWave(string path, float amplitude, double seconds)
    {
        var format = new WaveFormat(16_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var count = (int)(format.SampleRate * seconds);
        var sample = (short)(amplitude * short.MaxValue);
        for (var i = 0; i < count; i++)
        {
            writer.WriteByte((byte)(sample & 0xff));
            writer.WriteByte((byte)((sample >> 8) & 0xff));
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
        catch
        {
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
