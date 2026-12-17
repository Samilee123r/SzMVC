/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines PlayPauseConverter, a WPF value converter.
///
/// </summary>
using System;
using System.Globalization;
using System.Windows.Data;

namespace SzMVC.Converters
{
    public sealed class PlayPauseConverter : IValueConverter
    {
        /// <summary>
        /// Converts a bool IsPlaying value to a button label string.
        /// true  → "Pause"  (currently playing, button will pause)
        /// false → "Play"   (currently paused, button will play)
        /// </summary>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is true ? "⏸  Pause" : "▶  Play";

        /// <summary>
        ///This converter is one way only (the button label is 
        ///display-only) so ConvertBack is not supported.
        /// </summary>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}