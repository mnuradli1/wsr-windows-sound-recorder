using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using WSR.Core.Models;
using WSR.Windows.Services;

namespace WSR.Windows;

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool flag && !flag;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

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
        return value switch
        {
            DateTimeOffset date => date.LocalDateTime.ToString("MMM d, ", culture) + date.LocalDateTime.ToString("t", culture),
            DateTime date => date.ToString("MMM d, ", culture) + date.ToString("t", culture),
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
            AudioSource source => source.ToDisplayName(),
            AIProvider provider => provider.ToDisplayName(),
            RecordingSortOption sort => sort.ToDisplayName(),
            TranscriptExportFormat format => format.ToDisplayName(),
            AppThemePreference theme => theme.ToDisplayName(),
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

public sealed class DateGroupConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset date)
        {
            return "Earlier";
        }

        var today = DateTime.Today;
        var local = date.LocalDateTime.Date;
        if (local == today)
        {
            return "Today";
        }

        if (local == today.AddDays(-1))
        {
            return "Yesterday";
        }

        if (local > today.AddDays(-7))
        {
            return "This Week";
        }

        if (local.Year == today.Year && local.Month == today.Month)
        {
            return "This Month";
        }

        return local.ToString("MMMM yyyy", culture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}

public sealed class FileExistsToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is string path && File.Exists(path) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}
