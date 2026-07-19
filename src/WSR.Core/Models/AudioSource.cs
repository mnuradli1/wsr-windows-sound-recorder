using System.Text.Json;
using System.Text.Json.Serialization;

namespace WSR.Core.Models;

[JsonConverter(typeof(AudioSourceJsonConverter))]
public enum AudioSource
{
    Microphone,
    System,
    MicAndSystem
}

public static class AudioSourceExtensions
{
    public static string ToDisplayName(this AudioSource source) => source switch
    {
        AudioSource.Microphone => "Mic",
        AudioSource.System => "System",
        AudioSource.MicAndSystem => "Mic + System",
        _ => source.ToString()
    };

    public static string ToWireValue(this AudioSource source) => source switch
    {
        AudioSource.Microphone => "microphone",
        AudioSource.System => "system",
        AudioSource.MicAndSystem => "micAndSystem",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };

    public static AudioSource FromWireValue(string value) => value switch
    {
        "microphone" => AudioSource.Microphone,
        "system" => AudioSource.System,
        "micAndSystem" => AudioSource.MicAndSystem,
        // ImportedAt is the durable marker. Normalize the legacy wire value
        // emitted by a short-lived pre-v4 build to the neutral source.
        "imported" => AudioSource.Microphone,
        _ => throw new JsonException($"Unknown audio source '{value}'.")
    };
}

public sealed class AudioSourceJsonConverter : JsonConverter<AudioSource>
{
    public override AudioSource Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return AudioSourceExtensions.FromWireValue(reader.GetString() ?? "");
    }

    public override void Write(Utf8JsonWriter writer, AudioSource value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireValue());
    }
}
