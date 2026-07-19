using System.Net;
using System.Text;
using WSR.Core.Models;
using WSR.Services.AI;

namespace WSR.Services.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentVariableCollection
{
    public const string Name = "Provider environment variables";
}

[Collection(EnvironmentVariableCollection.Name)]
public sealed class ProviderAIServiceTests : IDisposable
{
    private readonly string? originalOpenAiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    private readonly string? originalElevenLabsKey = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
    private readonly string audioPath = Path.Combine(
        Path.GetTempPath(),
        $"wsr-provider-test-{Guid.NewGuid():N}.mp3");

    public ProviderAIServiceTests()
    {
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        Environment.SetEnvironmentVariable("ELEVENLABS_API_KEY", "test-key");
        File.WriteAllBytes(audioPath, [1, 2, 3, 4]);
    }

    [Fact]
    public async Task SummarizeAsync_SuccessWithoutOutputTextIsRejected()
    {
        var service = CreateService("{\"output\":[{\"content\":[{\"type\":\"reasoning\"}]}]}");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SummarizeAsync("A useful transcript"));

        Assert.Contains("without any text", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TranscribeAsync_SuccessWithBlankTextIsRejected()
    {
        var service = CreateService("{\"text\":\"   \"}");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.TranscribeAsync(audioPath, AIProvider.OpenAI));

        Assert.Contains("empty transcription", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AIProvider.OpenAI, "{\"text\":\"hello\"}")]
    [InlineData(AIProvider.ElevenLabs, "{\"text\":\"hello\"}")]
    public async Task TranscribeAsync_UsesNeutralUploadFileName(AIProvider provider, string responseJson)
    {
        string? uploadFileName = null;
        var client = new HttpClient(new StubHandler(responseJson, request =>
        {
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            var filePart = multipart.Single(part =>
                string.Equals(
                    part.Headers.ContentDisposition?.Name?.Trim('"'),
                    "file",
                    StringComparison.Ordinal));
            uploadFileName = filePart.Headers.ContentDisposition?.FileName?.Trim('"');
        }))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var service = new ProviderAIService(client);

        await service.TranscribeAsync(audioPath, provider);

        Assert.Equal("wsr-audio.mp3", uploadFileName);
        Assert.DoesNotContain(Path.GetFileNameWithoutExtension(audioPath), uploadFileName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateTitleAsync_RejectsCrossProviderRequestBeforeSendingTranscript()
    {
        var requestCount = 0;
        var client = new HttpClient(new StubHandler("{}", _ => requestCount++));
        var service = new ProviderAIService(client);

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => service.GenerateTitleAsync("private transcript", AIProvider.ElevenLabs));

        Assert.Contains("does not support", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task ProviderResponse_AdvertisedAboveSafetyLimitIsRejectedBeforeReading()
    {
        const long tooLarge = 64L * 1024 * 1024 + 1;
        var client = new HttpClient(new StubHandler(
            "{\"output\":[]}",
            advertisedContentLength: tooLarge));
        var service = new ProviderAIService(client);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.SummarizeAsync("A useful transcript"));

        Assert.Contains("safety limit", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", originalOpenAiKey);
        Environment.SetEnvironmentVariable("ELEVENLABS_API_KEY", originalElevenLabsKey);
        try
        {
            File.Delete(audioPath);
        }
        catch (IOException)
        {
        }
    }

    private static ProviderAIService CreateService(string json)
    {
        var client = new HttpClient(new StubHandler(json))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        return new ProviderAIService(client);
    }

    private sealed class StubHandler(
        string json,
        Action<HttpRequestMessage>? inspect = null,
        long? advertisedContentLength = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            inspect?.Invoke(request);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            if (advertisedContentLength.HasValue)
            {
                content.Headers.ContentLength = advertisedContentLength.Value;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }
}
