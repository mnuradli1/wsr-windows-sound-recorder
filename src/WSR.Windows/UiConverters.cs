using System.Globalization;
using System.Windows;
using System.Windows.Data;
using WSR.Core.Models;
using WSR.Windows.Services;

namespace WSR.Windows;

public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool flag && !flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class DurationDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double seconds)
        {
            return "";
        }

        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss", culture)
            : duration.ToString(@"mm\:ss", culture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class DateTimeDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        culture = LocalizationService.Current.Culture;
        return value switch
        {
            DateTimeOffset date => date.LocalDateTime.ToString("g", culture),
            DateTime date => date.ToString("g", culture),
            _ => ""
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class DisplayNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            AudioSource source => LocalizedDisplayNames.AudioSource(source),
            AIProvider provider => provider.ToDisplayName(),
            TextAIProvider textProvider => textProvider switch
            {
                TextAIProvider.OpenAI => "OpenAI (Cloud)",
                TextAIProvider.OpenAICompatible => "OpenAI-Compatible (Ollama / LM Studio / Groq)",
                TextAIProvider.None => "Disabled (None)",
                _ => textProvider.ToString()
            },
            SummaryTemplateKind template => template switch
            {
                SummaryTemplateKind.General => "General Meeting",
                SummaryTemplateKind.OneOnOne => "1:1 Meeting",
                SummaryTemplateKind.Standup => "Daily Standup",
                SummaryTemplateKind.Interview => "Interview Notes",
                SummaryTemplateKind.TechDesign => "Tech Design Review",
                SummaryTemplateKind.Custom => "Custom Prompt",
                _ => template.ToString()
            },
            DualChannelMonitorMode monitorMode => monitorMode switch
            {
                DualChannelMonitorMode.CenteredMono => "Centered Mono (Me + Remote)",
                DualChannelMonitorMode.SoloLeftMe => "Solo Me (Left)",
                DualChannelMonitorMode.SoloRightRemote => "Solo Remote (Right)",
                DualChannelMonitorMode.OriginalStereo => "Original Stereo (L/R)",
                _ => monitorMode.ToString()
            },
            RecordingSortOption sort => LocalizedDisplayNames.Sort(sort),
            TranscriptExportFormat format => LocalizedDisplayNames.ExportFormat(format),
            AppThemePreference theme => LocalizedDisplayNames.Theme(theme),
            AppLanguagePreference language => LocalizedDisplayNames.Language(language),
            double speed => $"{speed:0.##}x",
            _ => value?.ToString() ?? ""
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class PeakHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var peak = value is double number ? number : 0;
        var maxHeight = 56d;
        if (parameter is string text && double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            maxHeight = parsed;
        }

        return Math.Max(3, Math.Clamp(peak, 0, 1) * maxHeight);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class WaveformColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // Red is reserved for true clipping; normal speech renders in the accent hue.
        var peak = value is double number ? Math.Clamp(number, 0, 1) : 0;
        if (peak >= 0.95)
        {
            return UiThemeResource.Brush("RedBrush");
        }

        if (peak >= 0.34)
        {
            return UiThemeResource.Brush("AccentBrush");
        }

        return UiThemeResource.Brush("WaveformTrackBrush");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class LevelMeterBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var level = value switch
        {
            float floatLevel => floatLevel,
            double doubleLevel => doubleLevel,
            _ => 0
        };

        level = Math.Clamp(level, 0, 1);
        if (level >= 0.95)
        {
            return UiThemeResource.Brush("RedBrush");
        }

        if (level >= 0.18)
        {
            return UiThemeResource.Brush("GreenBrush");
        }

        return UiThemeResource.Brush("AccentBrush");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }

}

internal static class UiThemeResource
{
    public static object Brush(string key)
    {
        var resource = ThemeService.Resource(key);
        return ReferenceEquals(resource, DependencyProperty.UnsetValue) ? "#2563EB" : resource;
    }
}

public sealed class SegmentTimestampConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var seconds = value is double number ? number : 0;
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1
            ? duration.ToString(@"h\:mm\:ss", culture)
            : duration.ToString(@"m\:ss", culture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

internal static class LocalizedDisplayNames
{
    private const string DevicesReadyMessage = "Devices ready";
    private const string MicrophoneMutedMessage = "The selected microphone is muted in Windows. Unmute it in Settings > System > Sound > Input, then try again.";
    private const string MicrophoneUnavailableMessage = "The selected microphone is not available in Windows. Reconnect or enable it in Settings > System > Sound > Input, then select it again.";
    private const string MicrophoneReadinessFailedMessage = "Microphone readiness could not be checked.";

    public static string AudioSource(AudioSource source) => LocalizationService.Current.Get(source switch
    {
        WSR.Core.Models.AudioSource.Microphone => "AudioSourceMicrophone",
        WSR.Core.Models.AudioSource.System => "AudioSourceSystem",
        WSR.Core.Models.AudioSource.MicAndSystem => "AudioSourceMicrophoneSystem",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    });

    public static string Theme(AppThemePreference theme) => LocalizationService.Current.Get(theme switch
    {
        AppThemePreference.System => "ThemeSystem",
        AppThemePreference.Light => "ThemeLight",
        AppThemePreference.Dark => "ThemeDark",
        _ => throw new ArgumentOutOfRangeException(nameof(theme), theme, null)
    });

    public static string Language(AppLanguagePreference language) => LocalizationService.Current.Get(language switch
    {
        AppLanguagePreference.System => "LanguageSystem",
        AppLanguagePreference.English => "LanguageEnglish",
        AppLanguagePreference.Indonesian => "LanguageIndonesian",
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, null)
    });

    public static string Sort(RecordingSortOption sort) => LocalizationService.Current.Get(sort switch
    {
        RecordingSortOption.NewestFirst => "SortNewest",
        RecordingSortOption.OldestFirst => "SortOldest",
        RecordingSortOption.NameAscending => "SortNameAscending",
        RecordingSortOption.NameDescending => "SortNameDescending",
        RecordingSortOption.DurationLongest => "SortDurationLongest",
        RecordingSortOption.DurationShortest => "SortDurationShortest",
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, null)
    });

    public static string ExportFormat(TranscriptExportFormat format) => format switch
    {
        TranscriptExportFormat.HtmlRecap => "HTML Executive Recap (.html)",
        TranscriptExportFormat.PdfRecap => "PDF Executive Recap (.pdf)",
        _ => LocalizationService.Current.Get(format switch
        {
            TranscriptExportFormat.Markdown => "ExportMarkdown",
            TranscriptExportFormat.Text => "ExportText",
            TranscriptExportFormat.Srt => "ExportSrt",
            TranscriptExportFormat.Docx => "ExportDocx",
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        })
    };

    public static string TranscriptionJobStatus(TranscriptionJobStatus status) => LocalizationService.Current.Get(status switch
    {
        WSR.Core.Models.TranscriptionJobStatus.Queued => "JobStatusQueued",
        WSR.Core.Models.TranscriptionJobStatus.Running => "JobStatusRunning",
        WSR.Core.Models.TranscriptionJobStatus.Completed => "JobStatusCompleted",
        WSR.Core.Models.TranscriptionJobStatus.Failed => "JobStatusFailed",
        WSR.Core.Models.TranscriptionJobStatus.Cancelled => "JobStatusCancelled",
        _ => "JobStatusUnknown"
    });

    public static string AudioDeviceReadiness(string message) => message switch
    {
        DevicesReadyMessage => LocalizationService.Current.Get("DevicesReady"),
        MicrophoneMutedMessage => LocalizationService.Current.Get("MicrophoneMutedWindowsHelp"),
        MicrophoneUnavailableMessage => LocalizationService.Current.Get("MicrophoneUnavailableWindowsHelp"),
        MicrophoneReadinessFailedMessage => LocalizationService.Current.Get("MicrophoneReadinessCheckFailedSentence"),
        _ => message
    };
}

public sealed class TranscriptionJobStatusDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TranscriptionJobStatus status
            ? LocalizedDisplayNames.TranscriptionJobStatus(status)
            : LocalizationService.Current.Get("JobStatusUnknown");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class RecoveryNoteDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is string note && !string.IsNullOrWhiteSpace(note)
            ? note
            : LocalizationService.Current.Get("RecoveredTooltip");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class SpeakerBadgeBrushConverter : IValueConverter
{
    private static readonly System.Windows.Media.Brush[] Palette =
    [
        CreateFrozen(37, 99, 235),   // Blue
        CreateFrozen(220, 38, 38),   // Crimson
        CreateFrozen(5, 150, 105),   // Emerald
        CreateFrozen(147, 51, 234),  // Purple
        CreateFrozen(217, 119, 6),   // Amber
        CreateFrozen(8, 145, 178),   // Cyan
        CreateFrozen(219, 39, 119),  // Pink
        CreateFrozen(79, 70, 229)    // Indigo
    ];

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var speaker = (value as string)?.Trim();
        if (string.IsNullOrEmpty(speaker))
        {
            return UiThemeResource.Brush("TextSecondaryBrush");
        }

        var lower = speaker.ToLowerInvariant();
        if (lower == "me")
        {
            return Palette[0];
        }

        if (lower == "remote")
        {
            return Palette[2];
        }

        unchecked
        {
            uint hash = 2166136261;
            foreach (var ch in speaker.ToLowerInvariant())
            {
                hash = (hash ^ ch) * 16777619;
            }

            return Palette[hash % Palette.Length];
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }

    private static System.Windows.Media.SolidColorBrush CreateFrozen(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class NonEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is string text && !string.IsNullOrWhiteSpace(text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}
