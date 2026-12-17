/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class provides functionality to export a snippet of video from a set of 
/// channel video files. It handles the extraction of video segments, concatenation 
/// of multiple segments if necessary, and ensures that the output video snippet is 
/// created correctly. The service uses ffmpeg and ffprobe tools to process the video files.
/// </summary>

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SzMVC.Models
{
    public static class VideoSnippetExportService
    {
        public const double DefaultDurationWarningThresholdSeconds = 3.0;

        private const int MaximumTimelineCacheEntries = 256;
        private const int MaximumDurationCacheEntries = 4096;
        private const int MaximumOutputProfileCacheEntries = 4096;

        private static readonly TimeSpan FfprobeTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan FfmpegTimeout = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan ProcessCleanupGrace = TimeSpan.FromSeconds(5);

        private static readonly ConcurrentDictionary<
            string,
            Lazy<Task<IReadOnlyList<ChannelVideoTimelineSegment>>>> TimelineCache = new();

        private static readonly ConcurrentDictionary<
            string,
            Lazy<Task<double>>> VideoDurationCache = new();

        private static readonly ConcurrentDictionary<
            string,
            Lazy<Task<VideoOutputProfile>>> VideoOutputProfileCache = new();

        private static readonly Lazy<string> FfmpegPath =
            new(() => ResolveToolPath("ffmpeg"), LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly Lazy<string> FfprobePath =
            new(() => ResolveToolPath("ffprobe"), LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly object PreparedCatalogLock = new();
        private static string? preparedCatalogAcqPath;
        private static ChannelVideoCatalog? preparedCatalog;
        private static long preparedCatalogDirectoryWriteTicks;

        /// <summary>
        /// Drops recording-specific probe results when a different ACQ session is
        /// opened. Tool-path discovery remains cached for the process lifetime.
        /// </summary>
        public static void ResetSessionCache()
        {
            TimelineCache.Clear();
            VideoDurationCache.Clear();
            VideoOutputProfileCache.Clear();

            lock (PreparedCatalogLock)
            {
                preparedCatalogAcqPath = null;
                preparedCatalog = null;
                preparedCatalogDirectoryWriteTicks = 0;
            }
        }

        /// <summary>
        /// Starts a recording session. Reopening the same ACQ keeps all completed
        /// probes; switching recordings drops old entries before startup warm-up so
        /// the current session remains resident in the bounded caches.
        /// </summary>
        public static void PrepareSession(string acqPath)
        {
            if (string.IsNullOrWhiteSpace(acqPath))
                throw new ArgumentException("ACQ path cannot be empty.", nameof(acqPath));

            string fullAcqPath = Path.GetFullPath(acqPath);

            lock (PreparedCatalogLock)
            {
                if (string.Equals(
                        preparedCatalogAcqPath,
                        fullAcqPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                TimelineCache.Clear();
                VideoDurationCache.Clear();
                VideoOutputProfileCache.Clear();
                preparedCatalogAcqPath = fullAcqPath;
                preparedCatalog = null;
                preparedCatalogDirectoryWriteTicks = 0;
            }
        }

        private sealed class ExportChunk
        {
            public string InputPath { get; }
            public double LocalStartSeconds { get; }
            public double DurationSeconds { get; }

            public ExportChunk(
                string inputPath,
                double localStartSeconds,
                double durationSeconds)
            {
                InputPath = inputPath;
                LocalStartSeconds = localStartSeconds;
                DurationSeconds = durationSeconds;
            }
        }

        /// <summary>
        /// Canonical encoding settings shared by every temporary part in one
        /// export. The concat demuxer can safely stream-copy only when encoded
        /// streams have matching geometry, pixel aspect ratio, and frame rate.
        /// </summary>
        private sealed class VideoOutputProfile
        {
            public int Width { get; }
            public int Height { get; }
            public string FrameRateArgument { get; }
            public string ScaleFilter { get; }

            public VideoOutputProfile(
                int width,
                int height,
                string frameRateArgument)
            {
                Width = width;
                Height = height;
                FrameRateArgument = frameRateArgument;
                ScaleFilter = string.Format(
                    CultureInfo.InvariantCulture,
                    "scale={0}:{1},setsar=1",
                    width,
                    height);
            }
        }

        private sealed class ToolResult
        {
            public int ExitCode { get; }
            public string StandardOutput { get; }
            public string StandardError { get; }

            public ToolResult(int exitCode, string standardOutput, string standardError)
            {
                ExitCode = exitCode;
                StandardOutput = standardOutput;
                StandardError = standardError;
            }
        }

        public sealed class VideoTimelineChannelAudit
        {
            public int ChannelIndex { get; }
            public int FileCount { get; }
            public int MissingSequenceCount { get; }
            public double ProbedMediaDurationSeconds { get; }
            public double EstimatedTimelineDurationSeconds { get; }
            public string ProbeErrorMessage { get; }
            public bool ProbeSucceeded => string.IsNullOrWhiteSpace(ProbeErrorMessage);

            internal VideoTimelineChannelAudit(
                int channelIndex,
                int fileCount,
                int missingSequenceCount,
                double probedMediaDurationSeconds,
                double estimatedTimelineDurationSeconds,
                string probeErrorMessage)
            {
                ChannelIndex = channelIndex;
                FileCount = fileCount;
                MissingSequenceCount = missingSequenceCount;
                ProbedMediaDurationSeconds = probedMediaDurationSeconds;
                EstimatedTimelineDurationSeconds = estimatedTimelineDurationSeconds;
                ProbeErrorMessage = probeErrorMessage ?? string.Empty;
            }
        }

        public sealed class VideoTimelineAuditResult
        {
            public double EegDurationSeconds { get; }
            public double WarningThresholdSeconds { get; }
            public IReadOnlyList<VideoTimelineChannelAudit> Channels { get; }

            public bool HasWarnings =>
                Channels.Count == 0 || Channels.Any(ChannelRequiresWarning);

            internal VideoTimelineAuditResult(
                double eegDurationSeconds,
                double warningThresholdSeconds,
                IReadOnlyList<VideoTimelineChannelAudit> channels)
            {
                EegDurationSeconds = eegDurationSeconds;
                WarningThresholdSeconds = warningThresholdSeconds;
                Channels = channels ?? Array.Empty<VideoTimelineChannelAudit>();
            }

            public string CreateWarningMessage()
            {
                if (!HasWarnings)
                    return string.Empty;

                StringBuilder message = new StringBuilder();
                message.AppendLine("The EEG/video startup check found a possible timing problem.");
                message.AppendLine();
                message.Append("EEG duration: ")
                    .Append(FormatAuditSeconds(EegDurationSeconds))
                    .Append(" s. Warning threshold: ±")
                    .Append(FormatAuditSeconds(WarningThresholdSeconds))
                    .AppendLine(" s.");

                if (Channels.Count == 0)
                {
                    message.AppendLine();
                    message.AppendLine(
                        "No matching channel video files were found, so duration could not be checked.");
                }
                else
                {
                    foreach (VideoTimelineChannelAudit channel in Channels.Where(ChannelRequiresWarning))
                    {
                        message.AppendLine();
                        message.Append("Channel ")
                            .Append(channel.ChannelIndex + 1)
                            .Append(": ");

                        if (!channel.ProbeSucceeded)
                        {
                            message.Append("video duration could not be measured (")
                                .Append(channel.ProbeErrorMessage)
                                .AppendLine(").");
                            continue;
                        }

                        message.Append(channel.FileCount)
                            .Append(channel.FileCount == 1 ? " file, " : " files, ")
                            .Append("summed ffprobe duration ")
                            .Append(FormatAuditSeconds(channel.ProbedMediaDurationSeconds))
                            .Append(" s (")
                            .Append(DescribeDifference(
                                channel.ProbedMediaDurationSeconds - EegDurationSeconds))
                            .Append("), estimated timeline ")
                            .Append(FormatAuditSeconds(channel.EstimatedTimelineDurationSeconds))
                            .Append(" s (")
                            .Append(DescribeDifference(
                                channel.EstimatedTimelineDurationSeconds - EegDurationSeconds))
                            .Append(')');

                        if (channel.MissingSequenceCount > 0)
                        {
                            message.Append(", ")
                                .Append(channel.MissingSequenceCount)
                                .Append(channel.MissingSequenceCount == 1
                                    ? " missing sequence filled with a median-duration estimate"
                                    : " missing sequences filled with median-duration estimates");
                        }

                        message.AppendLine(".");
                    }
                }

                message.AppendLine();
                message.AppendLine(
                    "This check compares file-metadata durations only. It cannot detect a camera/EEG start offset, " +
                    "dropped frames, or small rollover gaps when the totals happen to match.");
                message.Append(
                    "Spot-check a known event near the end of this recording before relying on " +
                    "late-recording video alignment or exported clips.");

                return message.ToString();
            }

            private bool ChannelRequiresWarning(VideoTimelineChannelAudit channel)
            {
                return !channel.ProbeSucceeded ||
                       channel.MissingSequenceCount > 0 ||
                       Math.Abs(
                           channel.ProbedMediaDurationSeconds - EegDurationSeconds) >
                           WarningThresholdSeconds ||
                       Math.Abs(
                           channel.EstimatedTimelineDurationSeconds - EegDurationSeconds) >
                           WarningThresholdSeconds;
            }

            private static string DescribeDifference(double differenceSeconds)
            {
                if (Math.Abs(differenceSeconds) < 0.0005)
                    return "matches EEG";

                return FormatAuditSeconds(Math.Abs(differenceSeconds)) +
                       (differenceSeconds > 0 ? " s longer than EEG" : " s shorter than EEG");
            }

            private static string FormatAuditSeconds(double seconds)
                => seconds.ToString("0.###", CultureInfo.InvariantCulture);
        }

        public static async Task<string> ExportSnippetAsync(
            string acqPath,
            int channelIndex,
            int startSecond,
            int endSecond,
            string outputPath)
        {
            if (string.IsNullOrWhiteSpace(acqPath))
                throw new ArgumentException("ACQ path cannot be empty.", nameof(acqPath));

            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));

            int trueStart = Math.Min(startSecond, endSecond);
            int trueEnd = Math.Max(startSecond, endSecond);
            double requestedDuration = trueEnd - trueStart;

            if (requestedDuration <= 0)
                throw new InvalidOperationException("Video snippet length must be greater than 0 seconds.");

            string? outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
                Directory.CreateDirectory(outputDirectory);

            ChannelVideoCatalog catalog = GetPreparedCatalog(acqPath);
            IReadOnlyList<ChannelVideoFile> files = catalog.GetFilesForChannel(channelIndex);

            if (files.Count == 0)
            {
                throw new InvalidOperationException(
                    $"No video files were found for channel {channelIndex + 1} in '{catalog.FolderPath}'.");
            }

            IReadOnlyList<ChannelVideoTimelineSegment> timeline =
                await GetTimelineAsync(files).ConfigureAwait(false);
            List<ExportChunk> chunks = GetOverlappingChunks(timeline, trueStart, trueEnd);

            double coveredSeconds = chunks.Sum(chunk => chunk.DurationSeconds);
            if (coveredSeconds + 0.001 < requestedDuration)
            {
                throw new InvalidOperationException(
                    $"Only {FormatSeconds(coveredSeconds)} of " +
                    $"{FormatSeconds(requestedDuration)} requested video seconds were available " +
                    $"for channel {channelIndex + 1}.");
            }

            // Every extracted part must have the same encoded stream parameters
            // before the concat demuxer can safely join them with -c copy. Use
            // the first overlapping source as the canonical output profile.
            VideoOutputProfile outputProfile =
                await GetVideoOutputProfileAsync(chunks[0].InputPath)
                    .ConfigureAwait(false);

            // Claim the final name atomically. ffmpeg may replace this empty
            // reservation, but a file from an earlier seizure is never deleted.
            using (FileStream reservation = new FileStream(
                outputPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            {
            }

            if (chunks.Count == 1)
            {
                ExportChunk chunk = chunks[0];
                await ExtractChunkAsync(
                        chunk.InputPath,
                        chunk.LocalStartSeconds,
                        chunk.DurationSeconds,
                        outputPath,
                        outputProfile)
                    .ConfigureAwait(false);
                return outputPath;
            }

            string tempFolder = Path.Combine(
                Path.GetTempPath(),
                "SzMVC_SeizureVideo_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));

            Directory.CreateDirectory(tempFolder);

            try
            {
                List<string> partPaths = new List<string>();

                for (int i = 0; i < chunks.Count; i++)
                {
                    ExportChunk chunk = chunks[i];
                    string partPath = Path.Combine(tempFolder, $"part_{i:000}.mp4");
                    await ExtractChunkAsync(
                            chunk.InputPath,
                            chunk.LocalStartSeconds,
                            chunk.DurationSeconds,
                            partPath,
                            outputProfile)
                        .ConfigureAwait(false);
                    partPaths.Add(partPath);
                }

                string concatListPath = Path.Combine(tempFolder, "concat.txt");
                await File.WriteAllLinesAsync(
                        concatListPath,
                        partPaths.Select(path => "file '" + EscapeConcatPath(path) + "'"))
                    .ConfigureAwait(false);

                try
                {
                    await RunFfmpegOrThrowAsync(
                        new[]
                        {
                            "-y",
                            "-f", "concat",
                            "-safe", "0",
                            "-i", concatListPath,
                            "-c", "copy",
                            outputPath
                        },
                        $"Could not concatenate video snippet '{outputPath}'.")
                        .ConfigureAwait(false);
                }
                catch
                {
                    DeleteFileBestEffort(outputPath);
                    throw;
                }
            }
            catch
            {
                DeleteFileBestEffort(outputPath);
                throw;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempFolder))
                        Directory.Delete(tempFolder, recursive: true);
                }
                catch
                {
                    // Best effort cleanup only.
                }
            }

            return outputPath;
        }

        /// <summary>
        /// Probes and caches every channel-video timeline in the background at
        /// application startup. A later seizure save reuses the same tasks/results.
        /// </summary>
        public static async Task WarmUpAsync(
            string acqPath,
            ChannelVideoCatalog catalog)
        {
            _ = await AuditVideoTimelinesAsync(
                    acqPath,
                    catalog,
                    eegDurationSeconds: 0.0,
                    warningThresholdSeconds: double.MaxValue)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Probes every available channel and compares both its real media
        /// coverage and its inferred timeline end with the EEG duration.
        /// This is a duration sanity check, not a measured synchronization anchor.
        /// </summary>
        public static async Task<VideoTimelineAuditResult> AuditVideoTimelinesAsync(
            string acqPath,
            ChannelVideoCatalog catalog,
            double eegDurationSeconds,
            double warningThresholdSeconds = DefaultDurationWarningThresholdSeconds)
        {
            if (string.IsNullOrWhiteSpace(acqPath))
                throw new ArgumentException("ACQ path cannot be empty.", nameof(acqPath));

            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));

            if (double.IsNaN(eegDurationSeconds) ||
                double.IsInfinity(eegDurationSeconds) ||
                eegDurationSeconds < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(eegDurationSeconds));
            }

            if (double.IsNaN(warningThresholdSeconds) ||
                double.IsInfinity(warningThresholdSeconds) ||
                warningThresholdSeconds < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(warningThresholdSeconds));
            }

            RegisterPreparedCatalog(acqPath, catalog);
            List<VideoTimelineChannelAudit> channelAudits =
                new List<VideoTimelineChannelAudit>();

            foreach (int channelIndex in catalog.AvailableChannels)
            {
                IReadOnlyList<ChannelVideoFile> files = catalog.GetFilesForChannel(channelIndex);

                if (files.Count > 0)
                {
                    try
                    {
                        IReadOnlyList<ChannelVideoTimelineSegment> timeline =
                            await GetTimelineAsync(files).ConfigureAwait(false);

                        double probedMediaDuration = timeline.Sum(
                            segment => segment.DurationSeconds);
                        double estimatedTimelineDuration = timeline.Count == 0
                            ? 0.0
                            : timeline.Max(segment => segment.EndSeconds);

                        channelAudits.Add(new VideoTimelineChannelAudit(
                            channelIndex,
                            files.Count,
                            CountMissingSequenceFiles(files),
                            probedMediaDuration,
                            estimatedTimelineDuration,
                            string.Empty));
                    }
                    catch (Exception ex)
                    {
                        // One malformed or still-growing video should not prevent
                        // the remaining channel timelines from being prepared.
                        Trace.TraceWarning(
                            $"Could not warm video channel {channelIndex + 1}: {ex.Message}");

                        channelAudits.Add(new VideoTimelineChannelAudit(
                            channelIndex,
                            files.Count,
                            CountMissingSequenceFiles(files),
                            0.0,
                            0.0,
                            TrimForMessage(ex.Message)));
                    }
                }
            }

            return new VideoTimelineAuditResult(
                eegDurationSeconds,
                warningThresholdSeconds,
                Array.AsReadOnly(channelAudits.ToArray()));
        }

        /// <summary>
        /// Returns the single fractional timeline used by both review playback
        /// and snippet export. Only completed timelines are retained; a failed
        /// probe is removed so the next request can retry it.
        /// </summary>
        public static async Task<IReadOnlyList<ChannelVideoTimelineSegment>> GetTimelineAsync(
            IReadOnlyList<ChannelVideoFile> files)
        {
            if (files == null)
                throw new ArgumentNullException(nameof(files));

            if (files.Count == 0)
                return Array.Empty<ChannelVideoTimelineSegment>();

            string cacheKey = CreateTimelineCacheKey(files);
            Lazy<Task<IReadOnlyList<ChannelVideoTimelineSegment>>> lazyTimeline =
                TimelineCache.GetOrAdd(
                    cacheKey,
                    _ => new Lazy<Task<IReadOnlyList<ChannelVideoTimelineSegment>>>(
                        () => BuildTimelineAsync(files),
                        LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                IReadOnlyList<ChannelVideoTimelineSegment> timeline =
                    await lazyTimeline.Value.ConfigureAwait(false);

                TrimCache(TimelineCache, MaximumTimelineCacheEntries);
                return timeline;
            }
            catch
            {
                RemoveExact(TimelineCache, cacheKey, lazyTimeline);
                throw;
            }
        }

        private static async Task<IReadOnlyList<ChannelVideoTimelineSegment>> BuildTimelineAsync(
            IReadOnlyList<ChannelVideoFile> files)
        {
            double[] durations = new double[files.Count];

            for (int index = 0; index < files.Count; index++)
            {
                durations[index] = await GetVideoDurationSecondsAsync(
                        files[index].FilePath)
                    .ConfigureAwait(false);
            }

            double typicalSegmentDuration = GetTypicalSegmentDuration(durations);
            List<ChannelVideoTimelineSegment> timeline =
                new List<ChannelVideoTimelineSegment>(files.Count);
            double startSeconds = 0;
            int nextSequenceNumber = 0;

            for (int index = 0; index < files.Count; index++)
            {
                ChannelVideoFile file = files[index];

                // A missing initial or intermediate sequence represents video
                // time that was not recorded. Preserve that gap instead of
                // silently attaching the next available file to the prior one.
                if (file.SequenceNumber > nextSequenceNumber)
                {
                    startSeconds +=
                        (file.SequenceNumber - nextSequenceNumber) *
                        typicalSegmentDuration;
                }

                double durationSeconds = durations[index];
                timeline.Add(
                    new ChannelVideoTimelineSegment(
                        file,
                        startSeconds,
                        durationSeconds));

                startSeconds += durationSeconds;
                nextSequenceNumber = Math.Max(
                    nextSequenceNumber,
                    file.SequenceNumber + 1);
            }

            return timeline;
        }

        private static double GetTypicalSegmentDuration(double[] durations)
        {
            double[] ordered = (double[])durations.Clone();
            Array.Sort(ordered);

            // Use the upper median so a short final recording fragment does
            // not shrink the estimated duration of a missing full segment.
            return ordered[ordered.Length / 2];
        }

        private static int CountMissingSequenceFiles(
            IReadOnlyList<ChannelVideoFile> files)
        {
            long missingCount = 0;
            long nextSequenceNumber = 0;

            foreach (ChannelVideoFile file in files)
            {
                if (file.SequenceNumber > nextSequenceNumber)
                    missingCount += file.SequenceNumber - nextSequenceNumber;

                nextSequenceNumber = Math.Max(
                    nextSequenceNumber,
                    (long)file.SequenceNumber + 1L);
            }

            return (int)Math.Min(int.MaxValue, missingCount);
        }

        private static List<ExportChunk> GetOverlappingChunks(
            IReadOnlyList<ChannelVideoTimelineSegment> timeline,
            double trueStart,
            double trueEnd)
        {
            List<ExportChunk> chunks = new List<ExportChunk>();

            foreach (ChannelVideoTimelineSegment segment in timeline)
            {
                if (segment.EndSeconds <= trueStart || segment.StartSeconds >= trueEnd)
                    continue;

                double chunkAbsoluteStart = Math.Max(trueStart, segment.StartSeconds);
                double chunkAbsoluteEnd = Math.Min(trueEnd, segment.EndSeconds);
                double chunkDuration = chunkAbsoluteEnd - chunkAbsoluteStart;

                if (chunkDuration <= 0)
                    continue;

                chunks.Add(new ExportChunk(
                    segment.Source.FilePath,
                    chunkAbsoluteStart - segment.StartSeconds,
                    chunkDuration));
            }

            return chunks;
        }

        private static async Task<double> GetVideoDurationSecondsAsync(string filePath)
        {
            string cacheKey = CreateVideoFileCacheKey(filePath);
            Lazy<Task<double>> lazyDuration = VideoDurationCache.GetOrAdd(
                cacheKey,
                _ => new Lazy<Task<double>>(
                    () => ProbeVideoDurationSecondsAsync(filePath),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                double duration = await lazyDuration.Value.ConfigureAwait(false);
                TrimCache(VideoDurationCache, MaximumDurationCacheEntries);
                return duration;
            }
            catch
            {
                RemoveExact(VideoDurationCache, cacheKey, lazyDuration);
                throw;
            }
        }

        private static async Task<double> ProbeVideoDurationSecondsAsync(string filePath)
        {
            ToolResult result = await RunToolAsync(
                "ffprobe",
                new[]
                {
                    "-v", "error",
                    "-show_entries", "format=duration",
                    "-of", "default=noprint_wrappers=1:nokey=1",
                    filePath
                }).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Could not read video duration for '{filePath}'. {TrimForMessage(result.StandardError)}");
            }

            string text = result.StandardOutput.Trim();

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double durationSeconds) ||
                durationSeconds <= 0)
            {
                throw new InvalidOperationException(
                    $"Could not read a valid video duration for '{filePath}'. ffprobe returned '{text}'.");
            }

            return durationSeconds;
        }

        private static async Task<VideoOutputProfile> GetVideoOutputProfileAsync(
            string filePath)
        {
            string cacheKey = CreateVideoFileCacheKey(filePath);
            Lazy<Task<VideoOutputProfile>> lazyProfile =
                VideoOutputProfileCache.GetOrAdd(
                    cacheKey,
                    _ => new Lazy<Task<VideoOutputProfile>>(
                        () => ProbeVideoOutputProfileAsync(filePath),
                        LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                VideoOutputProfile profile =
                    await lazyProfile.Value.ConfigureAwait(false);

                TrimCache(
                    VideoOutputProfileCache,
                    MaximumOutputProfileCacheEntries);
                return profile;
            }
            catch
            {
                RemoveExact(VideoOutputProfileCache, cacheKey, lazyProfile);
                throw;
            }
        }

        private static async Task<VideoOutputProfile> ProbeVideoOutputProfileAsync(
            string filePath)
        {
            ToolResult result = await RunToolAsync(
                "ffprobe",
                new[]
                {
                    "-v", "error",
                    "-select_streams", "v:0",
                    "-show_entries", "stream=width,height,avg_frame_rate,r_frame_rate",
                    "-of", "default=noprint_wrappers=1",
                    filePath
                }).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Could not read the video format for '{filePath}'. " +
                    TrimForMessage(result.StandardError));
            }

            Dictionary<string, string> fields = ParseFfprobeFields(
                result.StandardOutput);

            if (!TryGetPositiveInt(fields, "width", out int sourceWidth) ||
                !TryGetPositiveInt(fields, "height", out int sourceHeight))
            {
                throw new InvalidOperationException(
                    $"Could not read a valid video resolution for '{filePath}'. " +
                    $"ffprobe returned '{TrimForMessage(result.StandardOutput)}'.");
            }

            string frameRateArgument = GetValidatedFrameRateArgument(
                fields,
                filePath);

            // libx264 with yuv420p requires even output dimensions. Rounding a
            // rare odd source dimension down by one pixel also guarantees that
            // every part receives exactly the same legal dimensions.
            int outputWidth = sourceWidth - (sourceWidth & 1);
            int outputHeight = sourceHeight - (sourceHeight & 1);

            if (outputWidth <= 0 || outputHeight <= 0)
            {
                throw new InvalidOperationException(
                    $"Video '{filePath}' has an unsupported resolution of " +
                    $"{sourceWidth}x{sourceHeight}.");
            }

            return new VideoOutputProfile(
                outputWidth,
                outputHeight,
                frameRateArgument);
        }

        private static async Task ExtractChunkAsync(
            string inputPath,
            double localStartSeconds,
            double durationSeconds,
            string outputPath,
            VideoOutputProfile outputProfile)
        {
            if (outputProfile == null)
                throw new ArgumentNullException(nameof(outputProfile));

            try
            {
                await RunFfmpegOrThrowAsync(
                    new[]
                    {
                        "-y",
                        "-ss", FormatSeconds(localStartSeconds),
                        "-i", inputPath,
                        "-t", FormatSeconds(durationSeconds),
                        "-map", "0:v:0",
                        "-an",
                        "-vf", outputProfile.ScaleFilter,
                        "-r", outputProfile.FrameRateArgument,
                        "-fps_mode", "cfr",
                        "-c:v", "libx264",
                        "-preset", "veryfast",
                        "-crf", "23",
                        "-pix_fmt", "yuv420p",
                        "-video_track_timescale", "90000",
                        "-movflags", "+faststart",
                        outputPath
                    },
                    $"Could not create video snippet part '{outputPath}'.")
                    .ConfigureAwait(false);
            }
            catch
            {
                DeleteFileBestEffort(outputPath);
                throw;
            }
        }

        private static async Task RunFfmpegOrThrowAsync(IEnumerable<string> arguments, string errorMessage)
        {
            ToolResult result = await RunToolAsync("ffmpeg", arguments)
                .ConfigureAwait(false);

            if (result.ExitCode != 0)
                throw new InvalidOperationException(errorMessage + " " + TrimForMessage(result.StandardError));
        }

        private static async Task<ToolResult> RunToolAsync(string toolName, IEnumerable<string> arguments)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = GetResolvedToolPath(toolName),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using Process process = new Process { StartInfo = startInfo };

            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(
                    $"Could not start {toolName}.exe. Put ffmpeg.exe and ffprobe.exe beside the application .exe, or add them to PATH.",
                    ex);
            }

            Task<string> standardOutputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> standardErrorTask = process.StandardError.ReadToEndAsync();

            TimeSpan timeout = string.Equals(
                    toolName,
                    "ffprobe",
                    StringComparison.OrdinalIgnoreCase)
                ? FfprobeTimeout
                : FfmpegTimeout;

            using CancellationTokenSource timeoutCts = new CancellationTokenSource(timeout);

            try
            {
                await WaitForProcessExitAsync(process, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Exception? terminationFailure = null;

                try
                {
                    if (!process.HasExited)
                        process.Kill();

                    using CancellationTokenSource cleanupCts =
                        new CancellationTokenSource(ProcessCleanupGrace);

                    await WaitForProcessExitAsync(process, cleanupCts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    terminationFailure = ex;
                }

                if (terminationFailure == null)
                {
                    Task drainTask = Task.WhenAll(standardOutputTask, standardErrorTask);

                    try
                    {
                        bool drained = await WaitForCompletionAsync(
                                drainTask,
                                ProcessCleanupGrace)
                            .ConfigureAwait(false);

                        if (!drained)
                            ObserveFaultInBackground(drainTask);
                    }
                    catch
                    {
                        // The timeout remains the primary failure.
                    }
                }
                else
                {
                    ObserveFaultInBackground(standardOutputTask);
                    ObserveFaultInBackground(standardErrorTask);
                }

                throw new TimeoutException(
                    terminationFailure == null
                        ? $"{toolName} did not finish within {timeout.TotalSeconds:0} seconds and was stopped."
                        : $"{toolName} did not finish within {timeout.TotalSeconds:0} seconds and could not be stopped cleanly.",
                    terminationFailure);
            }

            Task normalDrainTask = Task.WhenAll(
                standardOutputTask,
                standardErrorTask);

            bool normalDrainCompleted = await WaitForCompletionAsync(
                    normalDrainTask,
                    ProcessCleanupGrace)
                .ConfigureAwait(false);

            if (!normalDrainCompleted)
            {
                ObserveFaultInBackground(normalDrainTask);
                throw new TimeoutException(
                    $"{toolName} exited, but its redirected output streams did not close within " +
                    $"{ProcessCleanupGrace.TotalSeconds:0} seconds.");
            }

            return new ToolResult(
                process.ExitCode,
                await standardOutputTask.ConfigureAwait(false),
                await standardErrorTask.ConfigureAwait(false));
        }

        private static ChannelVideoCatalog GetPreparedCatalog(string acqPath)
        {
            string fullAcqPath = Path.GetFullPath(acqPath);

            lock (PreparedCatalogLock)
            {
                if (preparedCatalog != null &&
                    string.Equals(
                        preparedCatalogAcqPath,
                        fullAcqPath,
                        StringComparison.OrdinalIgnoreCase) &&
                    preparedCatalogDirectoryWriteTicks ==
                        GetDirectoryWriteTicks(preparedCatalog.FolderPath))
                {
                    return preparedCatalog;
                }
            }

            ChannelVideoCatalog catalog = ChannelVideoCatalog.FromAcqPath(fullAcqPath);
            RegisterPreparedCatalog(fullAcqPath, catalog);
            return catalog;
        }

        private static void RegisterPreparedCatalog(
            string acqPath,
            ChannelVideoCatalog catalog)
        {
            string fullAcqPath = Path.GetFullPath(acqPath);

            lock (PreparedCatalogLock)
            {
                preparedCatalogAcqPath = fullAcqPath;
                preparedCatalog = catalog;
                preparedCatalogDirectoryWriteTicks = catalog.DirectoryWriteTicksAtScan;
            }
        }

        private static long GetDirectoryWriteTicks(string folderPath)
        {
            return !string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath)
                ? Directory.GetLastWriteTimeUtc(folderPath).Ticks
                : 0;
        }

        private static void ObserveFaultInBackground(Task task)
        {
            _ = task.ContinueWith(
                completedTask =>
                {
                    _ = completedTask.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static async Task WaitForProcessExitAsync(
            Process process,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource<object?> completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            EventHandler handler = (_, __) => completion.TrySetResult(null);
            process.EnableRaisingEvents = true;
            process.Exited += handler;

            try
            {
                if (process.HasExited)
                    completion.TrySetResult(null);

                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => completion.TrySetCanceled());

                await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                process.Exited -= handler;
            }
        }

        private static async Task<bool> WaitForCompletionAsync(
            Task task,
            TimeSpan timeout)
        {
            Task completedTask = await Task.WhenAny(task, Task.Delay(timeout))
                .ConfigureAwait(false);

            if (!ReferenceEquals(completedTask, task))
                return false;

            await task.ConfigureAwait(false);
            return true;
        }

        private static void DeleteFileBestEffort(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch
            {
                // Preserve the original ffmpeg failure.
            }
        }

        private static void RemoveExact<TKey, TValue>(
            ConcurrentDictionary<TKey, TValue> dictionary,
            TKey key,
            TValue value)
            where TKey : notnull
        {
            ICollection<KeyValuePair<TKey, TValue>> collection = dictionary;
            collection.Remove(new KeyValuePair<TKey, TValue>(key, value));
        }

        private static void TrimCache<TKey, TValue>(
            ConcurrentDictionary<TKey, TValue> dictionary,
            int maximumEntries)
            where TKey : notnull
        {
            while (dictionary.Count > maximumEntries)
            {
                bool removed = false;

                foreach (KeyValuePair<TKey, TValue> entry in dictionary)
                {
                    if (RemoveExactAndReport(dictionary, entry.Key, entry.Value))
                    {
                        removed = true;
                        break;
                    }
                }

                if (!removed)
                    break;
            }
        }

        private static bool RemoveExactAndReport<TKey, TValue>(
            ConcurrentDictionary<TKey, TValue> dictionary,
            TKey key,
            TValue value)
            where TKey : notnull
        {
            ICollection<KeyValuePair<TKey, TValue>> collection = dictionary;
            return collection.Remove(new KeyValuePair<TKey, TValue>(key, value));
        }

        private static string GetResolvedToolPath(string toolName)
        {
            if (string.Equals(toolName, "ffmpeg", StringComparison.OrdinalIgnoreCase))
                return FfmpegPath.Value;

            if (string.Equals(toolName, "ffprobe", StringComparison.OrdinalIgnoreCase))
                return FfprobePath.Value;

            return ResolveToolPath(toolName);
        }

        private static string CreateTimelineCacheKey(IReadOnlyList<ChannelVideoFile> files)
        {
            return string.Join(
                "\n",
                files.Select(file => CreateVideoFileCacheKey(file.FilePath)));
        }

        private static string CreateVideoFileCacheKey(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);
            FileInfo fileInfo = new FileInfo(fullPath);

            return string.Concat(
                fullPath,
                "|",
                fileInfo.Exists ? fileInfo.Length.ToString(CultureInfo.InvariantCulture) : "missing",
                "|",
                fileInfo.Exists
                    ? fileInfo.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                    : "0");
        }

        private static string ResolveToolPath(string toolName)
        {
            string executableName = Path.DirectorySeparatorChar == '\\'
                ? toolName + ".exe"
                : toolName;

            string baseDirectory = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, executableName),
                Path.Combine(baseDirectory, "ffmpeg", executableName),
                Path.Combine(baseDirectory, "tools", executableName),
                Path.Combine(baseDirectory, "tools", "ffmpeg", executableName)
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return executableName;
        }

        private static string FormatSeconds(double seconds)
            => seconds.ToString("0.######", CultureInfo.InvariantCulture);

        private static Dictionary<string, string> ParseFfprobeFields(string output)
        {
            Dictionary<string, string> fields = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            string[] lines = (output ?? string.Empty).Split(
                new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string line in lines)
            {
                int separatorIndex = line.IndexOf('=');

                if (separatorIndex <= 0)
                    continue;

                string name = line.Substring(0, separatorIndex).Trim();
                string value = line.Substring(separatorIndex + 1).Trim();

                if (name.Length > 0 && value.Length > 0)
                    fields[name] = value;
            }

            return fields;
        }

        private static bool TryGetPositiveInt(
            IReadOnlyDictionary<string, string> fields,
            string name,
            out int value)
        {
            value = 0;

            return fields.TryGetValue(name, out string? rawValue) &&
                   int.TryParse(
                       rawValue,
                       NumberStyles.Integer,
                       CultureInfo.InvariantCulture,
                       out value) &&
                   value > 0;
        }

        private static string GetValidatedFrameRateArgument(
            IReadOnlyDictionary<string, string> fields,
            string filePath)
        {
            if (fields.TryGetValue("avg_frame_rate", out string? averageRate) &&
                IsPositiveFrameRate(averageRate))
            {
                return averageRate.Trim();
            }

            if (fields.TryGetValue("r_frame_rate", out string? rawRate) &&
                IsPositiveFrameRate(rawRate))
            {
                return rawRate.Trim();
            }

            throw new InvalidOperationException(
                $"ffprobe did not return a valid positive video frame rate for '{filePath}'.");
        }

        private static bool IsPositiveFrameRate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string[] parts = value.Trim().Split('/');

            if (parts.Length == 1)
            {
                return double.TryParse(
                           parts[0],
                           NumberStyles.Float,
                           CultureInfo.InvariantCulture,
                           out double rate) &&
                       double.IsFinite(rate) &&
                       rate > 0.0;
            }

            if (parts.Length != 2 ||
                !double.TryParse(
                    parts[0],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double numerator) ||
                !double.TryParse(
                    parts[1],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double denominator) ||
                !double.IsFinite(numerator) ||
                !double.IsFinite(denominator) ||
                numerator <= 0.0 ||
                denominator <= 0.0)
            {
                return false;
            }

            double rateValue = numerator / denominator;
            return double.IsFinite(rateValue) && rateValue > 0.0;
        }

        private static string EscapeConcatPath(string path)
            => path.Replace("\\", "/").Replace("'", "'\\''");

        private static string TrimForMessage(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            value = value.Trim();
            const int maxLength = 1600;

            return value.Length <= maxLength
                ? value
                : value.Substring(value.Length - maxLength, maxLength);
        }
    }
}
