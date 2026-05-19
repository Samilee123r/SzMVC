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

    public sealed class ChannelVideoCatalog
    {
        private static readonly string[] VideoExtensions =
        {
            ".mp4", ".avi", ".mov", ".mkv", ".wmv", ".mpg", ".mpeg"
        };

        private readonly Dictionary<int, List<ChannelVideoFile>> filesByChannel;

        public static ChannelVideoCatalog Empty { get; } =
            new ChannelVideoCatalog(string.Empty, string.Empty, new Dictionary<int, List<ChannelVideoFile>>());

        public string FolderPath { get; }
        public string RecordingPrefix { get; }

        public IReadOnlyList<int> AvailableChannels =>
            filesByChannel.Keys.OrderBy(channelIndex => channelIndex).ToArray();

        private ChannelVideoCatalog(
            string folderPath,
            string recordingPrefix,
            Dictionary<int, List<ChannelVideoFile>> filesByChannel)
        {
            FolderPath = folderPath;
            RecordingPrefix = recordingPrefix;
            this.filesByChannel = filesByChannel;
        }

        public IReadOnlyList<ChannelVideoFile> GetFilesForChannel(int channelIndex)
        {
            return filesByChannel.TryGetValue(channelIndex, out List<ChannelVideoFile>? files)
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
                    new Dictionary<int, List<ChannelVideoFile>>());
            }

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

            return new ChannelVideoCatalog(folder, prefix, grouped);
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