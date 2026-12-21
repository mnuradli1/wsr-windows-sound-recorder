using System.Net;
using System.Text;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Integrations;

namespace WSR.Services.Tests;

public sealed class V54ServicesTests
{
    [Fact]
    public void VocabularyPromptBuilder_ParsesDeduplicatesAndFormatsForWhisperAndLlm()
    {
        var raw = "Cloudflare R2, Antigravity\nBudi Santoso; cloudflare r2, OKR";
        var terms = VocabularyPromptBuilder.ParseTerms(raw);

        Assert.Equal(4, terms.Count);
        Assert.Contains("Cloudflare R2", terms);
        Assert.Contains("Budi Santoso", terms);

        var whisperPrompt = VocabularyPromptBuilder.BuildWhisperInitialPrompt(raw);
        Assert.NotNull(whisperPrompt);
        Assert.StartsWith("Glossary and names:", whisperPrompt);
        Assert.Contains("Antigravity", whisperPrompt);

        var llmContext = VocabularyPromptBuilder.BuildLlmVocabularyContext(raw);
        Assert.NotNull(llmContext);
        Assert.Contains("Budi Santoso", llmContext);
    }

    [Fact]
    public void FollowUpFormatter_FormatsChatRecapAndMailtoUriCleanly()
    {
        var started = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.FromHours(7));
        var markdown = "## Brief Summary\n**Budget** approved at 50jt.\n## Action Items\n- [ ] Budi to send contract\n- [x] Finalize timeline";

        var chat = FollowUpFormatter.FormatForChat("Q1 Budget Sync", started, markdown);
        Assert.Contains("*Q1 Budget Sync*", chat);
        Assert.Contains("*Brief Summary*", chat);
        Assert.Contains("*Budget* approved at 50jt.", chat);
        Assert.Contains("☐ Budi to send contract", chat);
        Assert.Contains("☑ Finalize timeline", chat);

        var mailto = FollowUpFormatter.BuildMailtoUri("Q1 Budget Sync", started, markdown);
        Assert.StartsWith("mailto:?subject=", mailto);
        Assert.Contains("Q1%20Budget%20Sync", mailto);
    }

    [Fact]
    public async Task SummaryWebhookService_PostsJsonWithSecretAndRespectsLocalOnlyMode()
    {
        string? capturedBody = null;
        string? capturedSecret = null;
        using var handler = new StubHttpHandler((req, body) =>
        {
            capturedBody = body;
            if (req.Headers.TryGetValues("X-WSR-Secret", out var vals))
            {
                capturedSecret = vals.FirstOrDefault();
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);

        var blockedService = new SummaryWebhookService(client, isLocalOnlyMode: () => true);
        var blocked = await blockedService.SendTestAsync("https://hooks.example.com/wsr", "secret-123");
        Assert.False(blocked.Success);
        Assert.Contains("Local-Only Mode", blocked.Message);

        var service = new SummaryWebhookService(client, isLocalOnlyMode: () => false);
        var rec = new RecordingItem(
            new RecordingMetadata
            {
                DisplayName = "Sprint Review",
                StartedAt = DateTimeOffset.UtcNow,
                DurationSeconds = 1800,
                ManualNotes = "Ship v5.4 on Friday",
                Tags = ["sprint"]
            },
            Path.GetTempPath());

        var result = await service.SendRecordingSummaryAsync(
            "https://hooks.example.com/wsr",
            "my-hook-secret",
            rec,
            "## Brief Summary\nAll green.\n## Action Items\n- [ ] Publish release");

        Assert.True(result.Success);
        Assert.Equal("my-hook-secret", capturedSecret);
        Assert.NotNull(capturedBody);
        Assert.Contains("Sprint Review", capturedBody);
        Assert.Contains("Ship v5.4 on Friday", capturedBody);
        Assert.Contains("Publish release", capturedBody);
    }

    [Fact]
    public async Task OpenAICompatibleChatProvider_IncludesManualNotesAndVocabularyInHybridPrompt()
    {
        string? capturedRequestBody = null;
        using var handler = new StubHttpHandler((_, body) =>
        {
            capturedRequestBody = body;
            var okJson = """{"choices":[{"message":{"content":"## Brief Summary\nMerged notes."}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okJson, Encoding.UTF8, "application/json")
            };
        });
        using var client = new HttpClient(handler);
        var chat = new OpenAICompatibleChatProvider(client);

        var output = await chat.SummarizeAsync(
            transcript: "Speaker 1: Let's move deadline to Jan 15.",
            baseUrl: "http://localhost:11434/v1",
            model: "llama3.2",
            apiKey: null,
            manualNotes: "Deadline -> Jan 15, budget 50jt approved",
            vocabularyContext: "Use exact spellings: Cloudflare R2, Budi Santoso.");

        Assert.Contains("Merged notes.", output);
        Assert.NotNull(capturedRequestBody);
        using var reqDoc = System.Text.Json.JsonDocument.Parse(capturedRequestBody!);
        var messagesText = string.Join("\n", reqDoc.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        Assert.Contains("Deadline -> Jan 15, budget 50jt approved", messagesText);
        Assert.Contains("Cloudflare R2, Budi Santoso", messagesText);
    }

    [Fact]
    public void AudioAppProcessCatalog_AlwaysIncludesAllSystemAudioDefault()
    {
        var apps = AudioAppProcessCatalog.GetRunningAudioApps();
        Assert.NotEmpty(apps);
        Assert.Equal("", apps[0].ProcessName);
        Assert.Contains("All System Audio", apps[0].DisplayName);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return responder(request, body);
        }
    }
}
