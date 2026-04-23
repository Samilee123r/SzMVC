using System;
using System.Globalization;
using System.Windows.Data;

namespace SzMVC.Converters
{
    public sealed class PlayPauseConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is true ? "⏸  Pause" : "▶  Play";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}