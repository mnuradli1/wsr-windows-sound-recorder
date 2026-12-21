using System.Text.Json;
using System.Text.Json.Serialization;

namespace WSR.Core.Models;

[JsonConverter(typeof(AIProviderJsonConverter))]
public enum AIProvider
{
    ElevenLabs,
    OpenAI,
    LocalWhisper
}

public static class AIProviderExtensions
{
    public static string ToDisplayName(this AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "ElevenLabs",
        AIProvider.OpenAI => "OpenAI",
        AIProvider.LocalWhisper => "Local Whisper",
        _ => provider.ToString()
    };

    public static string ToWireValue(this AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "elevenlabs",
        AIProvider.OpenAI => "openai",
        AIProvider.LocalWhisper => "localWhisper",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    public static AIProvider FromWireValue(string value) => value switch
    {
        "elevenlabs" => AIProvider.ElevenLabs,
        "openai" => AIProvider.OpenAI,
        "localWhisper" => AIProvider.LocalWhisper,
        _ => throw new JsonException($"Unknown AI provider '{value}'.")
    };
}

public enum TextAIProvider
{
    OpenAI,
    OpenAICompatible,
    None
}

public enum SummaryTemplateKind
{
    General,
    OneOnOne,
    Standup,
    Interview,
    TechDesign,
    Custom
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
    public AppLanguagePreference LanguagePreference { get; set; } = AppLanguagePreference.System;
    public bool CompressAudioBeforeUpload { get; set; } = true;
    public bool AutoNameRecordings { get; set; } = true;
    public bool EnableGlobalHotkey { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public TextAIProvider TextProvider { get; set; } = TextAIProvider.OpenAI;
    public bool LocalOnlyMode { get; set; }
    public bool EnableDualChannelRecording { get; set; }
    public string LocalWhisperModel { get; set; } = "base";
    public string CustomLlmEndpoint { get; set; } = "http://localhost:11434/v1";
    public string CustomLlmModel { get; set; } = "llama3.2";
    public SummaryTemplateKind SummaryTemplate { get; set; } = SummaryTemplateKind.General;
    public string? CustomSummaryPrompt { get; set; }
    public bool EnablePostStopM4aArchival { get; set; }
    public bool CloudflareR2BackupEnabled { get; set; }
    public bool CloudflareR2EncryptBackups { get; set; } = true;
    public string? CloudflareR2AccountId { get; set; }
    public string? CloudflareR2BucketName { get; set; }
    public string? ObsidianVaultPath { get; set; }
    public bool EnableFloatingRecordingPill { get; set; } = true;
    public bool EnableMeetingAutoDetect { get; set; } = true;
    public int SilenceAutoPauseMinutes { get; set; } = 12;
    public bool EnableSmartSpeedSkipSilence { get; set; }
    public bool EnablePlaybackLoudnessNormalization { get; set; } = true;
    public bool EnableLiveCaptions { get; set; }
    public int AutoOffloadDays { get; set; } = 30;
    public bool AutoStartWithWindows { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool EnablePlaybackVoiceClarity { get; set; }
    public bool EnablePreTranscribeVoiceClarity { get; set; }
    public string? CalendarIcsSource { get; set; }
    public bool EnableAutoCheckUpdates { get; set; } = true;
    public string? SelectedCustomSummaryTemplateId { get; set; }
    public List<CustomSummaryTemplateItem> CustomSummaryTemplates { get; set; } = [];
    public string? CustomVocabulary { get; set; }
    public string? TargetCaptureProcessName { get; set; }
    public string? SummaryWebhookUrl { get; set; }
    public bool AutoSendSummaryWebhook { get; set; }
}

public sealed class CustomSummaryTemplateItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? "Untitled Template" : Name;
}

public sealed record ApiKeyTestResult(bool Success, string Message);

[JsonConverter(typeof(AppLanguagePreferenceJsonConverter))]
public enum AppLanguagePreference
{
    System,
    English,
    Indonesian
}

public static class AppLanguagePreferenceExtensions
{
    public static string ToWireValue(this AppLanguagePreference preference) => preference switch
    {
        AppLanguagePreference.System => "system",
        AppLanguagePreference.English => "english",
        AppLanguagePreference.Indonesian => "indonesian",
        _ => throw new ArgumentOutOfRangeException(nameof(preference), preference, null)
    };

    public static AppLanguagePreference FromWireValue(string value) => value.ToLowerInvariant() switch
    {
        "system" => AppLanguagePreference.System,
        "english" or "en" or "en-us" => AppLanguagePreference.English,
        "indonesian" or "indonesia" or "id" or "id-id" => AppLanguagePreference.Indonesian,
        _ => throw new JsonException($"Unknown language preference '{value}'.")
    };
}

public sealed class AppLanguagePreferenceJsonConverter : JsonConverter<AppLanguagePreference>
{
    public override AppLanguagePreference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => AppLanguagePreferenceExtensions.FromWireValue(reader.GetString() ?? ""),
            JsonTokenType.Number when reader.TryGetInt32(out var value) && Enum.IsDefined(typeof(AppLanguagePreference), value) => (AppLanguagePreference)value,
            _ => throw new JsonException("Invalid language preference value.")
        };
    }

    public override void Write(Utf8JsonWriter writer, AppLanguagePreference value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireValue());
    }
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

public enum TranscriptExportFormat
{
    Markdown,
    Text,
    Srt,
    Docx,
    HtmlRecap,
    PdfRecap
}

public sealed class TranscribeResponse
{
    public string Text { get; set; } = "";
    public AIProvider Provider { get; set; } = AIProvider.ElevenLabs;
    public string? LanguageCode { get; set; }
    public List<TranscriptSegment> Segments { get; set; } = [];
}

public sealed class SummarizeResponse
{
    public string Markdown { get; set; } = "";
}
