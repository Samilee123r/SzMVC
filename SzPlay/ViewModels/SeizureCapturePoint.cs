/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Immutable data carrier that represents a single mouse click on the EEG
/// canvas — the channel the user clicked, the absolute recording second that
/// corresponds to that x position, and the EEG page used for the conversion.
/// </summary>

namespace SzMVC.ViewModels
{
    public sealed class SeizureCapturePoint
    {
        /// <summary>Zero-based index of the channel row the user clicked.</summary>
        public int ChannelIndex { get; }

        /// <summary>Absolute recording time in whole seconds of the click position.</summary>
        public int Second { get; }

        /// <summary>
        /// Absolute recording second at the left edge of the EEG page where this
        /// point was calculated. Drag endpoints must have the same value.
        /// </summary>
        public int WindowStartSecond { get; }

        public SeizureCapturePoint(
            int channelIndex,
            int second,
            int windowStartSecond)
        {
            ChannelIndex = channelIndex;
            Second = second;
            WindowStartSecond = windowStartSecond;
        }
    }
}
