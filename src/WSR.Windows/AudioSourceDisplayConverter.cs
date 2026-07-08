using System.Globalization;
using System.Windows.Data;
using WSR.Core.Models;

namespace WSR.Windows;

public sealed class AudioSourceDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is AudioSource source ? source.ToDisplayName() : value;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return System.Windows.Data.Binding.DoNothing;
    }
}
