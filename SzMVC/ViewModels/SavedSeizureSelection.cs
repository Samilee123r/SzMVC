/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Immutable record of a confirmed seizure selection.
/// Stored in MainWindowViewModel and passed to EEGPlot so saved
/// selections can be redrawn whenever the viewing window overlaps them.
/// </summary>

namespace SzMVC.ViewModels
{
    public sealed class SavedSeizureSelection
    {
        /// <summary>Zero-based channel row that was selected.</summary>
        public int ChannelIndex { get; }

        /// <summary>Absolute recording second of the earlier boundary.</summary>
        public int StartSecond { get; }

        /// <summary>Absolute recording second of the later boundary.</summary>
        public int EndSecond { get; }

        public SavedSeizureSelection(int channelIndex, int startSecond, int endSecond)
        {
            ChannelIndex = channelIndex;
            StartSecond = startSecond;
            EndSecond = endSecond;
        }
    }
}