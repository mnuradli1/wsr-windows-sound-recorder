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
    public AudioSource SelectedSource { get; set; } = AudioSource.Microphone;
    public string? MicrophoneDeviceId { get; set; }
    public string? SystemDeviceId { get; set; }
    public RecordingSortOption RecordingSort { get; set; } = RecordingSortOption.NewestFirst;
    public bool EnableSilenceDetection { get; set; }
    public double SilenceThreshold { get; set; } = 0.02;
    public double PlaybackSpeed { get; set; } = 1;
    public double WindowWidth { get; set; } = 1240;
    public double WindowHeight { get; set; } = 840;
    public bool RememberApiKeys { get; set; }
    public AppThemePreference ThemePreference { get; set; } = AppThemePreference.System;
}

[JsonConverter(typeof(AppThemePreferenceJsonConverter))]
public enum AppThemePreference
{
    System,
    Light,
    Dark
}

public static class AppThemePreferenceExtensions
{
    public static string ToDisplayName(this AppThemePreference preference) => preference switch
    {
        AppThemePreference.System => "System",
        AppThemePreference.Light => "Light",
        AppThemePreference.Dark => "Dark",
        _ => preference.ToString()
    };

    public static string ToWireValue(this AppThemePreference preference) => preference switch
    {
        AppThemePreference.System => "system",
        AppThemePreference.Light => "light",
        AppThemePreference.Dark => "dark",
        _ => throw new ArgumentOutOfRangeException(nameof(preference), preference, null)
    };

    public static AppThemePreference FromWireValue(string value) => value.ToLowerInvariant() switch
    {
        "system" => AppThemePreference.System,
        "light" => AppThemePreference.Light,
        "dark" => AppThemePreference.Dark,
        _ => throw new JsonException($"Unknown theme preference '{value}'.")
    };
}

public sealed class AppThemePreferenceJsonConverter : JsonConverter<AppThemePreference>
{
    public override AppThemePreference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => AppThemePreferenceExtensions.FromWireValue(reader.GetString() ?? ""),
            JsonTokenType.Number when reader.TryGetInt32(out var value) && Enum.IsDefined(typeof(AppThemePreference), value) => (AppThemePreference)value,
            _ => throw new JsonException("Invalid theme preference value.")
        };
    }

    public override void Write(Utf8JsonWriter writer, AppThemePreference value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireValue());
    }
}

public enum RecordingSortOption
{
    NewestFirst,
    OldestFirst,
    NameAscending,
    NameDescending,
    DurationLongest,
    DurationShortest
}

public static class RecordingSortOptionExtensions
{
    public static string ToDisplayName(this RecordingSortOption option) => option switch
    {
        RecordingSortOption.NewestFirst => "Newest",
        RecordingSortOption.OldestFirst => "Oldest",
        RecordingSortOption.NameAscending => "Name A-Z",
        RecordingSortOption.NameDescending => "Name Z-A",
        RecordingSortOption.DurationLongest => "Longest",
        RecordingSortOption.DurationShortest => "Shortest",
        _ => option.ToString()
    };
}

public enum TranscriptExportFormat
{
    Markdown,
    Text,
    Srt,
    Docx
}

public static class TranscriptExportFormatExtensions
{
    public static string ToDisplayName(this TranscriptExportFormat format) => format switch
    {
        TranscriptExportFormat.Markdown => "Markdown",
        TranscriptExportFormat.Text => "Text",
        TranscriptExportFormat.Srt => "SRT",
        TranscriptExportFormat.Docx => "Word DOCX",
        _ => format.ToString()
    };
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
