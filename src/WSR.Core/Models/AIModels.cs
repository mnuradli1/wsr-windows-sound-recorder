using System.Text.Json;
using System.Text.Json.Serialization;

namespace WSR.Core.Models;

[JsonConverter(typeof(AIProviderJsonConverter))]
public enum AIProvider
{
    ElevenLabs,
    OpenAI
}

public static class AIProviderExtensions
{
    public static string ToDisplayName(this AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "ElevenLabs",
        AIProvider.OpenAI => "OpenAI",
        _ => provider.ToString()
    };

    public static string ToWireValue(this AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "elevenlabs",
        AIProvider.OpenAI => "openai",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    public static AIProvider FromWireValue(string value) => value switch
    {
        "elevenlabs" => AIProvider.ElevenLabs,
        "openai" => AIProvider.OpenAI,
        _ => throw new JsonException($"Unknown AI provider '{value}'.")
    };
}

public sealed class AIProviderJsonConverter : JsonConverter<AIProvider>
{
    public override AIProvider Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return AIProviderExtensions.FromWireValue(reader.GetString() ?? "");
    }

    public override void Write(Utf8JsonWriter writer, AIProvider value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireValue());
    }
}

public sealed class AppSettings
{
    public AIProvider Provider { get; set; } = AIProvider.ElevenLabs;
    public string? RecordingsFolderPath { get; set; }
}

public sealed class TranscribeRequest
{
    public string AudioPath { get; set; } = "";
    public AIProvider Provider { get; set; } = AIProvider.ElevenLabs;
}

public sealed class TranscribeResponse
{
    public string Text { get; set; } = "";
    public AIProvider Provider { get; set; } = AIProvider.ElevenLabs;
    public string? LanguageCode { get; set; }
    public List<TranscriptSegment> Segments { get; set; } = [];
}

public sealed class SummarizeRequest
{
    public string Transcript { get; set; } = "";
}

public sealed class SummarizeResponse
{
    public string Markdown { get; set; } = "";
}

