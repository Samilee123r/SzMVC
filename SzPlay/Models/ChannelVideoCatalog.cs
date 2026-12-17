/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Information read from the ACQ file is used to find the corresponding video files for each channel. 
/// The video files are expected to be in the same folder as the ACQ file and have a specific naming 
/// convention that includes the recording prefix, channel index, and sequence number. The 
/// class provides methods to retrieve the available channels and the video files for each channel.
///
/// </summary>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SzMVC.Models
{
    public sealed class ChannelVideoFile
    {
        public int ChannelIndex { get; }
        public int SequenceNumber { get; }
        public string FilePath { get; }

        public ChannelVideoFile(int channelIndex, int sequenceNumber, string filePath)
        {
            ChannelIndex = channelIndex;
            SequenceNumber = sequenceNumber;
            FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        }
    }

    /// <summary>
    /// One video file placed on the shared ACQ-relative timeline. Times remain
    /// fractional so segment boundaries do not drift after many files.
    /// </summary>
    public sealed class ChannelVideoTimelineSegment
    {
        public ChannelVideoFile Source { get; }
        public double StartSeconds { get; }
        public double DurationSeconds { get; }
        public double EndSeconds => StartSeconds + DurationSeconds;

        public ChannelVideoTimelineSegment(
            ChannelVideoFile source,
            double startSeconds,
            double durationSeconds)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));

            if (double.IsNaN(startSeconds) ||
                double.IsInfinity(startSeconds) ||
                startSeconds < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(startSeconds),
                    "Timeline start must be finite and non-negative.");
            }

            if (double.IsNaN(durationSeconds) ||
                double.IsInfinity(durationSeconds) ||
                durationSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(durationSeconds),
                    "Timeline duration must be finite and greater than zero.");
            }

            StartSeconds = startSeconds;
            DurationSeconds = durationSeconds;
        }
    }

    public sealed class ChannelVideoCatalog
    {
        private static readonly string[] VideoExtensions =
        {
            ".mp4", ".avi", ".mov", ".mkv", ".wmv", ".mpg", ".mpeg"
        };

        private readonly Dictionary<int, IReadOnlyList<ChannelVideoFile>> filesByChannel;
        private readonly IReadOnlyList<int> availableChannels;

        public static ChannelVideoCatalog Empty { get; } =
            new ChannelVideoCatalog(
                string.Empty,
                string.Empty,
                new Dictionary<int, List<ChannelVideoFile>>(),
                0);

        public string FolderPath { get; }
        public string RecordingPrefix { get; }
        public long DirectoryWriteTicksAtScan { get; }

        public IReadOnlyList<int> AvailableChannels => availableChannels;

        private ChannelVideoCatalog(
            string folderPath,
            string recordingPrefix,
            Dictionary<int, List<ChannelVideoFile>> filesByChannel,
            long directoryWriteTicksAtScan)
        {
            FolderPath = folderPath;
            RecordingPrefix = recordingPrefix;
            DirectoryWriteTicksAtScan = directoryWriteTicksAtScan;

            this.filesByChannel = filesByChannel.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<ChannelVideoFile>)Array.AsReadOnly(pair.Value.ToArray()));

            availableChannels = Array.AsReadOnly(
                this.filesByChannel.Keys
                    .OrderBy(channelIndex => channelIndex)
                    .ToArray());
        }

        public IReadOnlyList<ChannelVideoFile> GetFilesForChannel(int channelIndex)
        {
            return filesByChannel.TryGetValue(channelIndex, out IReadOnlyList<ChannelVideoFile>? files)
                ? files
                : Array.Empty<ChannelVideoFile>();
        }

        public static ChannelVideoCatalog FromAcqPath(string acqPath)
        {
            if (string.IsNullOrWhiteSpace(acqPath))
                throw new ArgumentException("ACQ path cannot be empty.", nameof(acqPath));

            string folder = Path.GetDirectoryName(acqPath) ?? string.Empty;
            string prefix = GetRecordingPrefix(acqPath);

            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                return new ChannelVideoCatalog(
                    folder,
                    prefix,
                    new Dictionary<int, List<ChannelVideoFile>>(),
                    0);
            }

            // Store the generation observed before enumeration. If the folder
            // changes during the scan, the exporter sees a mismatch on its next
            // lookup and refreshes instead of accepting a stale snapshot.
            long directoryWriteTicksAtScan = Directory.GetLastWriteTimeUtc(folder).Ticks;
            Dictionary<int, List<ChannelVideoFile>> grouped = new Dictionary<int, List<ChannelVideoFile>>();

            foreach (string filePath in Directory.EnumerateFiles(folder))
            {
                if (!TryParseVideoFile(filePath, prefix, out int channelIndex, out int sequenceNumber))
                    continue;

                if (!grouped.TryGetValue(channelIndex, out List<ChannelVideoFile>? files))
                {
                    files = new List<ChannelVideoFile>();
                    grouped[channelIndex] = files;
                }

                files.Add(new ChannelVideoFile(channelIndex, sequenceNumber, filePath));
            }

            foreach (List<ChannelVideoFile> files in grouped.Values)
            {
                files.Sort((left, right) =>
                {
                    int sequenceComparison = left.SequenceNumber.CompareTo(right.SequenceNumber);
                    return sequenceComparison != 0
                        ? sequenceComparison
                        : string.Compare(left.FilePath, right.FilePath, StringComparison.OrdinalIgnoreCase);
                });
            }

            return new ChannelVideoCatalog(
                folder,
                prefix,
                grouped,
                directoryWriteTicksAtScan);
        }

        private static string GetRecordingPrefix(string acqPath)
        {
            string fileName = Path.GetFileNameWithoutExtension(acqPath);

            // ACQ files are named like 20241209-124332-000.acq, while videos
            // start with 20241209-124332_###. Keep only the date-time prefix.
            if (fileName.Length >= 15 &&
                char.IsDigit(fileName[0]) &&
                char.IsDigit(fileName[7]) &&
                fileName[8] == '-' &&
                char.IsDigit(fileName[9]) &&
                char.IsDigit(fileName[14]))
            {
                return fileName.Substring(0, 15);
            }

            int lastDash = fileName.LastIndexOf('-');
            return lastDash > 0 ? fileName.Substring(0, lastDash) : fileName;
        }

        private static bool TryParseVideoFile(
            string filePath,
            string recordingPrefix,
            out int channelIndex,
            out int sequenceNumber)
        {
            channelIndex = -1;
            sequenceNumber = -1;

            string extension = Path.GetExtension(filePath);
            if (!VideoExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                return false;

            string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(filePath);
            string expectedPrefix = recordingPrefix + "_";

            if (!fileNameWithoutExtension.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            string suffix = fileNameWithoutExtension.Substring(expectedPrefix.Length);
            string[] parts = suffix.Split('.');

            if (parts.Length < 1 || parts.Length > 2)
                return false;

            if (!int.TryParse(parts[0], out channelIndex))
                return false;

            sequenceNumber = 0;

            if (parts.Length == 2 && !int.TryParse(parts[1], out sequenceNumber))
                return false;

            return channelIndex >= 0 && sequenceNumber >= 0;
        }
    }
}
