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

        /// <summary>Inclusive absolute recording second where the seizure starts.</summary>
        public int StartSecond { get; }

        /// <summary>
        /// Exclusive absolute recording second where the seizure ends. Duration
        /// is therefore <c>EndSecond - StartSecond</c>.
        /// </summary>
        public int EndSecond { get; }

        /// <summary>
        /// Zero-based line index of this seizure in the recording summary file.
        /// This identifies the exact saved seizure if two boxes share a range.
        /// </summary>
        public int SummaryLineIndex { get; }

        public SavedSeizureSelection(
            int channelIndex,
            int startSecond,
            int endSecond,
            int summaryLineIndex = -1)
        {
            ChannelIndex = channelIndex;
            StartSecond = startSecond;
            EndSecond = endSecond;
            SummaryLineIndex = summaryLineIndex;
        }
    }
}
