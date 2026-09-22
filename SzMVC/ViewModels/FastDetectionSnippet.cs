/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class is a simple data container for a snippet of EEG data around a detected seizure event.
///
/// </summary>

namespace SzMVC.ViewModels
{
    public sealed class FastDetectionSnippet
    {
        public int DetectionId { get; }
        public int ChannelIndex { get; }
        public int ChannelNumber => ChannelIndex + 1;
        public string ChannelLabel { get; }
        public int MiddleSecond { get; }
        public int StartSecond { get; }
        public int EndSecond { get; }
        public int WindowSeconds => EndSecond - StartSecond;
        public int SampleRate { get; }
        public int[] Samples { get; }
        public bool IsTemporarilySelected { get; }

        public string DisplayText => $"Ch {ChannelNumber} ({ChannelLabel})  middle {MiddleSecond}s";

        public string StackedDisplayText => $"Ch {ChannelNumber} ({ChannelLabel})\nMiddle: {MiddleSecond}s";

        public string TemporarySelectionText => IsTemporarilySelected
            ? "TEMP SELECTED"
            : "Click row to select";

        public FastDetectionSnippet(
            int detectionId,
            int channelIndex,
            string channelLabel,
            int middleSecond,
            int startSecond,
            int endSecond,
            int sampleRate,
            int[] samples,
            bool isTemporarilySelected)
        {
            DetectionId = detectionId;
            ChannelIndex = channelIndex;
            ChannelLabel = channelLabel ?? string.Empty;
            MiddleSecond = middleSecond;
            StartSecond = startSecond;
            EndSecond = endSecond;
            SampleRate = sampleRate;
            Samples = samples ?? new int[0];
            IsTemporarilySelected = isTemporarilySelected;
        }
    }
}
