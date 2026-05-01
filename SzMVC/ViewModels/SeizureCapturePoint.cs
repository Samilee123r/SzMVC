/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Immutable data carrier that represents a single mouse click on the EEG
/// canvas — the channel the user clicked and the absolute recording second
/// that corresponds to that x position.
/// </summary>

namespace SzMVC.ViewModels
{
    public sealed class SeizureCapturePoint
    {
        /// <summary>Zero-based index of the channel row the user clicked.</summary>
        public int ChannelIndex { get; }

        /// <summary>Absolute recording time in whole seconds of the click position.</summary>
        public int Second { get; }

        public SeizureCapturePoint(int channelIndex, int second)
        {
            ChannelIndex = channelIndex;
            Second = second;
        }
    }
}
