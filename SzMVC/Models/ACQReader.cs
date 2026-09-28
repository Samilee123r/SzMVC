/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines a reader for BIOPAC ACQ files containing raw EEG data.
/// Small/typical recordings are deinterleaved into channel-major RAM during
/// startup so every interactive read is a contiguous memory copy. Larger files
/// retain a buffered, thread-safe disk fallback.
/// </summary>

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SzMVC.Models
{
    public sealed class AcqReader : IDisposable
    {
        private const int BytesPerSample = 4;
        private const int StreamBufferBytes = 1024 * 1024;
        private const int DecodeBufferTargetBytes = 8 * 1024 * 1024;
        private const int SecondsPerHour = 60 * 60;
        private const double SampleRateIntegerTolerance = 0.000001;

        /// <summary>
        /// Default upper bound for eagerly cached sample data. The payload, not
        /// the ACQ header, is compared with this limit.
        /// </summary>
        public const long DefaultMaximumInMemoryDataBytes = 1024L * 1024L * 1024L;

        private readonly object streamLock = new();
        private readonly long maximumInMemoryDataBytes;

        private FileStream? stream;
        private BinaryReader? reader;

        private int extendedHeaderLength;
        private int channelHeaderLength;
        private int foreignHeaderLength;
        private long completeSampleFrameCount;

        /// <summary>
        /// Immutable full-recording data, indexed as [channel][sample]. It is
        /// assigned only after a complete successful preload.
        /// </summary>
        private int[][]? cachedChannelData;

        public AcqReader()
            : this(DefaultMaximumInMemoryDataBytes)
        {
        }

        public AcqReader(long maximumInMemoryDataBytes)
        {
            if (maximumInMemoryDataBytes < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumInMemoryDataBytes),
                    "The in-memory ACQ limit cannot be negative.");
            }

            this.maximumInMemoryDataBytes = maximumInMemoryDataBytes;
        }

        public string filePath { get; private set; } = string.Empty;

        public int channelCount { get; private set; }

        public int sampleRate { get; private set; }

        /// <summary>
        /// Describes a non-integral sample rate found in the ACQ time base.
        /// Empty when the reciprocal is an integer within floating-point tolerance.
        /// </summary>
        public string sampleRateWarning { get; private set; } = string.Empty;

        public int durationSeconds { get; private set; }

        public int dataStartOffset { get; private set; }

        public IReadOnlyList<string> channelLabels { get; private set; } = Array.Empty<string>();

        public bool isOpen { get; private set; }

        /// <summary>
        /// True when the full usable ACQ sample payload has been loaded and
        /// deinterleaved into RAM. In this mode the source file handle is closed.
        /// </summary>
        public bool isDataCachedInMemory => cachedChannelData != null;

        public long cachedDataBytes { get; private set; }

        public long maximumCachedDataBytes => maximumInMemoryDataBytes;

        public void Dispose()
        {
            close();
            GC.SuppressFinalize(this);
        }

        public void close()
        {
            lock (streamLock)
            {
                releaseFileHandles();

                cachedChannelData = null;
                cachedDataBytes = 0;

                isOpen = false;
                filePath = string.Empty;
                channelCount = 0;
                sampleRate = 0;
                sampleRateWarning = string.Empty;
                durationSeconds = 0;
                dataStartOffset = 0;
                channelLabels = Array.Empty<string>();
                extendedHeaderLength = 0;
                channelHeaderLength = 0;
                foreignHeaderLength = 0;
                completeSampleFrameCount = 0;
            }
        }

        /// <summary>
        /// Opens an ACQ file and eagerly caches its complete usable sample payload
        /// when it is safe and within the configured size limit.
        /// </summary>
        public void open(string newFilePath)
            => open(newFilePath, preloadSamples: true);

        /// <summary>
        /// Opens an ACQ file with optional eager sample loading. Pass false for a
        /// short-lived metadata-only reader so channel-label discovery does not
        /// load the same recording a second time.
        /// </summary>
        public void open(string newFilePath, bool preloadSamples)
        {
            if (string.IsNullOrWhiteSpace(newFilePath))
                throw new ArgumentException("File path cannot be empty.", nameof(newFilePath));

            if (!File.Exists(newFilePath))
                throw new FileNotFoundException("ACQ file was not found.", newFilePath);

            lock (streamLock)
            {
                close();

                try
                {
                    stream = new FileStream(
                        newFilePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        StreamBufferBytes,
                        preloadSamples ? FileOptions.SequentialScan : FileOptions.RandomAccess);

                    reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
                    filePath = newFilePath;

                    readHeader();

                    if (preloadSamples && shouldCacheSamplesInMemory())
                        tryLoadAllSamplesIntoMemory();

                    if (cachedChannelData != null)
                        releaseFileHandles();
                    else if (preloadSamples)
                        reopenDiskReaderForRandomAccess();

                    isOpen = true;
                }
                catch
                {
                    close();
                    throw;
                }
            }
        }

        public int[][] readChannels(int startSecond, int lengthSeconds)
        {
            int[][]? memoryData;
            int localSampleRate;
            int localChannelCount;

            lock (streamLock)
            {
                ensureOpen();
                validateTimeRange(startSecond, lengthSeconds);
                memoryData = cachedChannelData;
                localSampleRate = sampleRate;
                localChannelCount = channelCount;

                if (memoryData == null)
                {
                    int diskSamplesPerChannel = checked(localSampleRate * lengthSeconds);
                    int[][] diskData = createBuffer(localChannelCount, diskSamplesPerChannel);

                    ensureDiskReaderAvailable();
                    stream!.Seek(computeSeekPoint(startSecond), SeekOrigin.Begin);
                    int completeFramesRead = fillChannelsFromInterleavedStream(
                        stream,
                        diskData,
                        0,
                        diskSamplesPerChannel);

                    ensureCompleteRead(
                        startSecond,
                        lengthSeconds,
                        diskSamplesPerChannel,
                        completeFramesRead);

                    return diskData;
                }
            }

            int samplesPerChannel = checked(localSampleRate * lengthSeconds);
            int[][] data = createBuffer(localChannelCount, samplesPerChannel);
            int availableSamples = memoryData.Length > 0
                ? memoryData[0].Length
                : 0;

            copyCachedChannels(
                memoryData,
                data,
                startSecond,
                samplesPerChannel,
                localSampleRate,
                localChannelCount,
                availableSamples);

            return data;
        }

        public int[] readChannel(int channelIndex, int startSecond, int lengthSeconds)
        {
            int[][]? memoryData;
            int localSampleRate;

            lock (streamLock)
            {
                ensureOpen();
                validateTimeRange(startSecond, lengthSeconds);
                validateChannelIndex(channelIndex);
                memoryData = cachedChannelData;
                localSampleRate = sampleRate;

                if (memoryData == null)
                {
                    int diskSamplesToRead = checked(localSampleRate * lengthSeconds);
                    int[] diskChannelData = new int[diskSamplesToRead];

                    ensureDiskReaderAvailable();
                    stream!.Seek(computeSeekPoint(startSecond), SeekOrigin.Begin);
                    int completeFramesRead = fillOneChannelFromInterleavedStream(
                        stream,
                        channelIndex,
                        diskChannelData,
                        diskSamplesToRead);

                    ensureCompleteRead(
                        startSecond,
                        lengthSeconds,
                        diskSamplesToRead,
                        completeFramesRead);

                    return diskChannelData;
                }
            }

            int samplesToRead = checked(localSampleRate * lengthSeconds);
            int[] channelData = new int[samplesToRead];

            copyCachedChannel(
                memoryData[channelIndex],
                channelData,
                startSecond,
                samplesToRead,
                localSampleRate);

            return channelData;
        }

        /// <summary>
        /// Calculates one mean-centered RMS value per physical channel for every
        /// complete hour in the recording. A trailing partial hour is deliberately
        /// omitted so its display can reuse the preceding complete hour's zoom.
        /// Recordings shorter than one hour receive one calculation covering all
        /// available whole seconds, because no prior complete hour exists.
        /// </summary>
        public double[][] calculateHourlyRms()
        {
            int[][]? memoryData;
            int localChannelCount;
            int localSampleRate;
            int localDurationSeconds;

            lock (streamLock)
            {
                ensureOpen();
                memoryData = cachedChannelData;
                localChannelCount = channelCount;
                localSampleRate = sampleRate;
                localDurationSeconds = durationSeconds;

                if (localDurationSeconds <= 0 ||
                    localChannelCount <= 0 ||
                    localSampleRate <= 0)
                {
                    return Array.Empty<double[]>();
                }

                if (memoryData == null)
                {
                    ensureDiskReaderAvailable();
                    return calculateHourlyRmsFromDisk(
                        stream!,
                        localChannelCount,
                        localSampleRate,
                        localDurationSeconds);
                }
            }

            return calculateHourlyRmsFromMemory(
                memoryData,
                localChannelCount,
                localSampleRate,
                localDurationSeconds);
        }

        /// <summary>
        /// Calculates the largest absolute deviation from the hourly mean for
        /// every physical channel in each recording hour. This uses the same
        /// centered amplitude convention as calculateHourlyRms and EEGPlot, so a
        /// channel's DC offset cannot distort its Auto Zoom reference. A trailing
        /// partial hour is omitted so it reuses the preceding complete hour's zoom.
        /// If the entire recording is shorter than one hour, all available data is
        /// calculated once because there is no preceding hour to reuse.
        /// </summary>
        public double[][] calculateHourlyAbsolutePeaks()
        {
            int[][]? memoryData;
            int localChannelCount;
            int localSampleRate;
            int localDurationSeconds;

            lock (streamLock)
            {
                ensureOpen();
                memoryData = cachedChannelData;
                localChannelCount = channelCount;
                localSampleRate = sampleRate;
                localDurationSeconds = durationSeconds;

                if (localDurationSeconds <= 0 ||
                    localChannelCount <= 0 ||
                    localSampleRate <= 0)
                {
                    return Array.Empty<double[]>();
                }

                if (memoryData == null)
                {
                    ensureDiskReaderAvailable();
                    return calculateHourlyAbsolutePeaksFromDisk(
                        stream!,
                        localChannelCount,
                        localSampleRate,
                        localDurationSeconds);
                }
            }

            return calculateHourlyAbsolutePeaksFromMemory(
                memoryData,
                localChannelCount,
                localSampleRate,
                localDurationSeconds);
        }

        public void dumpChannelToFile(
            string outputPath,
            int channelIndex,
            int startSecond,
            int lengthSeconds)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));

            int[] channelData = readChannel(channelIndex, startSecond, lengthSeconds);

            using FileStream fileStream = new FileStream(
                outputPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StreamBufferBytes,
                FileOptions.SequentialScan);

            writeChannelSamples(fileStream, channelData);
        }

        /// <summary>
        /// Writes one channel to an output stream that the caller has already
        /// opened or reserved. This lets a save transaction hold an exclusive
        /// file reservation before committing its summary row, eliminating the
        /// check-then-create race of reopening the path with FileMode.CreateNew.
        /// The stream remains open and is owned by the caller.
        /// </summary>
        public void dumpChannelToStream(
            Stream outputStream,
            int channelIndex,
            int startSecond,
            int lengthSeconds)
        {
            if (outputStream == null)
                throw new ArgumentNullException(nameof(outputStream));

            if (!outputStream.CanWrite)
            {
                throw new ArgumentException(
                    "The output stream must be writable.",
                    nameof(outputStream));
            }

            int[] channelData = readChannel(channelIndex, startSecond, lengthSeconds);
            writeChannelSamples(outputStream, channelData);
        }

        private bool shouldCacheSamplesInMemory()
        {
            if (!Environment.Is64BitProcess || maximumInMemoryDataBytes == 0)
                return false;

            long samplesPerChannel = completeSampleFrameCount;
            long dataBytes = checked(samplesPerChannel * channelCount * BytesPerSample);

            return samplesPerChannel > 0 &&
                   samplesPerChannel <= int.MaxValue &&
                   dataBytes <= maximumInMemoryDataBytes;
        }

        private void tryLoadAllSamplesIntoMemory()
        {
            try
            {
                loadAllSamplesIntoMemory();
            }
            catch (OutOfMemoryException ex)
            {
                // The size guard handles the normal case, but available process RAM
                // may still be lower than the configured limit. Keep the application
                // usable through the buffered disk fallback.
                cachedChannelData = null;
                cachedDataBytes = 0;

                Debug.WriteLine(
                    $"ACQ RAM preload was skipped because memory allocation failed: {ex.Message}");
            }
        }

        private void loadAllSamplesIntoMemory()
        {
            if (stream == null)
                throw new InvalidOperationException("ACQ stream is not initialized.");

            int samplesPerChannel = checked((int)completeSampleFrameCount);
            int[][] loadedData = createBuffer(channelCount, samplesPerChannel);

            stream.Seek(dataStartOffset, SeekOrigin.Begin);
            int samplesLoaded = fillChannelsFromInterleavedStream(
                stream,
                loadedData,
                0,
                samplesPerChannel);

            if (samplesLoaded != samplesPerChannel)
            {
                throw new EndOfStreamException(
                    $"The ACQ file ended after {samplesLoaded} complete sample frames; " +
                    $"{samplesPerChannel} complete frames were expected from the file length.");
            }

            // Publish only the complete cache. Readers can now use these immutable
            // arrays concurrently without sharing a stream cursor or lock.
            cachedChannelData = loadedData;
            cachedDataBytes = checked((long)samplesPerChannel * channelCount * BytesPerSample);
        }

        private void readHeader()
        {
            if (stream == null || reader == null)
                throw new InvalidOperationException("ACQ stream is not initialized.");

            if (stream.Length < 24)
                throw new InvalidDataException("Invalid ACQ file: the header is incomplete.");

            stream.Seek(6, SeekOrigin.Begin);
            extendedHeaderLength = reader.ReadInt32();
            channelCount = reader.ReadInt16();

            if (channelCount <= 0)
                throw new InvalidDataException("Invalid ACQ file: channel count must be greater than zero.");

            if (extendedHeaderLength < 0 ||
                (long)extendedHeaderLength + BytesPerSample > stream.Length)
            {
                throw new InvalidDataException(
                    $"Invalid ACQ file: extended header offset {extendedHeaderLength} is outside the file.");
            }

            stream.Seek(16, SeekOrigin.Begin);
            double timeBaseMilliseconds = reader.ReadDouble();

            if (double.IsNaN(timeBaseMilliseconds) ||
                double.IsInfinity(timeBaseMilliseconds) ||
                timeBaseMilliseconds <= 0)
            {
                throw new InvalidDataException(
                    "Invalid ACQ file: the sample time base must be finite and greater than zero.");
            }

            double derivedSampleRate = 1000.0 / timeBaseMilliseconds;
            double roundedSampleRate = Math.Round(
                derivedSampleRate,
                MidpointRounding.AwayFromZero);

            if (double.IsNaN(derivedSampleRate) ||
                double.IsInfinity(derivedSampleRate) ||
                roundedSampleRate < 1.0 ||
                roundedSampleRate > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"Invalid ACQ file: derived sample rate {derivedSampleRate} is outside the supported range.");
            }

            sampleRate = checked((int)roundedSampleRate);

            if (Math.Abs(derivedSampleRate - roundedSampleRate) > SampleRateIntegerTolerance)
            {
                sampleRateWarning =
                    $"Warning: the ACQ time base implies a non-integer sample rate " +
                    $"of {derivedSampleRate:0.#########} Hz; using {sampleRate} Hz for time calculations.";
                Trace.TraceWarning($"{sampleRateWarning} File: '{filePath}'.");
            }

            stream.Seek(extendedHeaderLength, SeekOrigin.Begin);
            channelHeaderLength = reader.ReadInt32();

            if (channelHeaderLength < 6)
            {
                throw new InvalidDataException(
                    $"Invalid ACQ file: channel header length must be at least 6 bytes. Got {channelHeaderLength}.");
            }

            long allChannelHeadersEnd = checked(
                (long)extendedHeaderLength + (long)channelHeaderLength * channelCount);

            if (allChannelHeadersEnd + BytesPerSample > stream.Length)
                throw new InvalidDataException("Invalid ACQ file: channel headers extend past the end of the file.");

            string[] labels = new string[channelCount];

            for (int i = 0; i < channelCount; i++)
            {
                long labelOffset = checked(
                    (long)extendedHeaderLength + (long)channelHeaderLength * i + 6L);

                stream.Seek(labelOffset, SeekOrigin.Begin);
                labels[i] = EegLabel.Sanitize(
                    readNullTerminatedAscii(reader, channelHeaderLength - 6),
                    i);
            }

            stream.Seek(allChannelHeadersEnd, SeekOrigin.Begin);
            foreignHeaderLength = reader.ReadInt32();

            if (foreignHeaderLength < 0)
            {
                throw new InvalidDataException(
                    $"Invalid ACQ file: foreign header length cannot be negative. Got {foreignHeaderLength}.");
            }

            long computedDataStart = checked(
                (long)foreignHeaderLength +
                4L * channelCount +
                (long)channelHeaderLength * channelCount +
                extendedHeaderLength);

            if (computedDataStart < 0 || computedDataStart > stream.Length || computedDataStart > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"Invalid ACQ file: computed data start offset {computedDataStart} is outside the file.");
            }

            dataStartOffset = (int)computedDataStart;

            long dataBytesAvailable = stream.Length - dataStartOffset;
            long bytesPerFrame = checked((long)BytesPerSample * channelCount);
            completeSampleFrameCount = dataBytesAvailable / bytesPerFrame;
            durationSeconds = checked((int)(completeSampleFrameCount / sampleRate));

            if (dataBytesAvailable % bytesPerFrame != 0)
            {
                Trace.TraceWarning(
                    $"ACQ file '{filePath}' has {dataBytesAvailable % bytesPerFrame} trailing bytes " +
                    $"that do not form a complete {bytesPerFrame}-byte sample frame.");
            }

            channelLabels = Array.AsReadOnly(labels);
        }

        private int fillChannelsFromInterleavedStream(
            Stream source,
            int[][] destination,
            int destinationStartSample,
            int samplesRequested)
        {
            if (samplesRequested <= 0)
                return 0;

            int bytesPerFrame = checked(channelCount * BytesPerSample);
            int framesPerBuffer = Math.Max(1, DecodeBufferTargetBytes / bytesPerFrame);
            int bufferBytes = checked(framesPerBuffer * bytesPerFrame);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
            int totalFramesRead = 0;

            try
            {
                while (totalFramesRead < samplesRequested)
                {
                    int framesWanted = Math.Min(
                        framesPerBuffer,
                        samplesRequested - totalFramesRead);

                    int bytesWanted = checked(framesWanted * bytesPerFrame);
                    int bytesRead = readUpTo(source, buffer, bytesWanted);
                    int completeFramesRead = bytesRead / bytesPerFrame;

                    if (completeFramesRead <= 0)
                        break;

                    int sourceOffset = 0;
                    int destinationSample = destinationStartSample + totalFramesRead;

                    for (int frame = 0; frame < completeFramesRead; frame++, destinationSample++)
                    {
                        for (int channel = 0; channel < channelCount; channel++)
                        {
                            destination[channel][destinationSample] =
                                readInt32LittleEndian(buffer, sourceOffset);

                            sourceOffset += BytesPerSample;
                        }
                    }

                    totalFramesRead += completeFramesRead;

                    if (completeFramesRead < framesWanted)
                        break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return totalFramesRead;
        }

        private static double[][] calculateHourlyRmsFromMemory(
            int[][] source,
            int sourceChannelCount,
            int sourceSampleRate,
            int sourceDurationSeconds)
        {
            int completeHourCount = sourceDurationSeconds / SecondsPerHour;
            int intervalCount = completeHourCount > 0 ? completeHourCount : 1;
            int intervalSeconds = completeHourCount > 0
                ? SecondsPerHour
                : sourceDurationSeconds;
            int samplesPerInterval = checked(sourceSampleRate * intervalSeconds);
            double[][] result = new double[intervalCount][];

            for (int intervalIndex = 0; intervalIndex < intervalCount; intervalIndex++)
            {
                long startSample = checked(
                    (long)intervalIndex * SecondsPerHour * sourceSampleRate);
                double[] channelRms = new double[sourceChannelCount];

                for (int channelIndex = 0; channelIndex < sourceChannelCount; channelIndex++)
                {
                    channelRms[channelIndex] = calculateCenteredRms(
                        source[channelIndex],
                        startSample,
                        samplesPerInterval);
                }

                result[intervalIndex] = channelRms;
            }

            return result;
        }

        private static double[][] calculateHourlyAbsolutePeaksFromMemory(
            int[][] source,
            int sourceChannelCount,
            int sourceSampleRate,
            int sourceDurationSeconds)
        {
            int completeHourCount = sourceDurationSeconds / SecondsPerHour;
            int intervalCount = completeHourCount > 0 ? completeHourCount : 1;
            int intervalSeconds = completeHourCount > 0
                ? SecondsPerHour
                : sourceDurationSeconds;
            int samplesInInterval = checked(sourceSampleRate * intervalSeconds);
            double[][] result = new double[intervalCount][];

            for (int intervalIndex = 0; intervalIndex < intervalCount; intervalIndex++)
            {
                long startSample = checked(
                    (long)intervalIndex * SecondsPerHour * sourceSampleRate);
                double[] channelPeaks = new double[sourceChannelCount];

                for (int channelIndex = 0; channelIndex < sourceChannelCount; channelIndex++)
                {
                    channelPeaks[channelIndex] = calculateCenteredAbsolutePeak(
                        source[channelIndex],
                        startSample,
                        samplesInInterval);
                }

                result[intervalIndex] = channelPeaks;
            }

            return result;
        }

        private double[][] calculateHourlyRmsFromDisk(
            Stream source,
            int sourceChannelCount,
            int sourceSampleRate,
            int sourceDurationSeconds)
        {
            int completeHourCount = sourceDurationSeconds / SecondsPerHour;
            int intervalCount = completeHourCount > 0 ? completeHourCount : 1;
            int intervalSeconds = completeHourCount > 0
                ? SecondsPerHour
                : sourceDurationSeconds;
            int samplesPerInterval = checked(sourceSampleRate * intervalSeconds);
            double[][] result = new double[intervalCount][];

            for (int intervalIndex = 0; intervalIndex < intervalCount; intervalIndex++)
            {
                int startSecond = checked(intervalIndex * SecondsPerHour);
                source.Seek(computeSeekPoint(startSecond), SeekOrigin.Begin);
                result[intervalIndex] = calculateCenteredRmsFromInterleavedStream(
                    source,
                    sourceChannelCount,
                    samplesPerInterval);
            }

            return result;
        }

        private double[][] calculateHourlyAbsolutePeaksFromDisk(
            Stream source,
            int sourceChannelCount,
            int sourceSampleRate,
            int sourceDurationSeconds)
        {
            int completeHourCount = sourceDurationSeconds / SecondsPerHour;
            int intervalCount = completeHourCount > 0 ? completeHourCount : 1;
            int intervalSeconds = completeHourCount > 0
                ? SecondsPerHour
                : sourceDurationSeconds;
            int samplesInInterval = checked(sourceSampleRate * intervalSeconds);
            double[][] result = new double[intervalCount][];

            for (int intervalIndex = 0; intervalIndex < intervalCount; intervalIndex++)
            {
                int startSecond = checked(intervalIndex * SecondsPerHour);
                source.Seek(computeSeekPoint(startSecond), SeekOrigin.Begin);
                result[intervalIndex] = calculateCenteredAbsolutePeaksFromInterleavedStream(
                    source,
                    sourceChannelCount,
                    samplesInInterval);
            }

            return result;
        }

        private static double calculateCenteredAbsolutePeak(
            int[] source,
            long startSample,
            int sampleCount)
        {
            if (source == null ||
                sampleCount <= 0 ||
                startSample < 0 ||
                startSample >= source.LongLength)
            {
                return 0.0;
            }

            long availableCount = Math.Min(
                (long)sampleCount,
                source.LongLength - startSample);

            if (availableCount <= 0)
                return 0.0;

            long endSample = checked(startSample + availableCount);
            double mean = 0.0;
            int minimum = source[startSample];
            int maximum = minimum;
            long observedCount = 0;

            for (long sampleIndex = startSample; sampleIndex < endSample; sampleIndex++)
            {
                int sample = source[sampleIndex];
                observedCount++;
                mean += (sample - mean) / observedCount;

                if (sample < minimum)
                    minimum = sample;

                if (sample > maximum)
                    maximum = sample;
            }

            return Math.Max(
                Math.Abs(minimum - mean),
                Math.Abs(maximum - mean));
        }

        private static double[] calculateCenteredAbsolutePeaksFromInterleavedStream(
            Stream source,
            int sourceChannelCount,
            int samplesRequested)
        {
            double[] result = new double[sourceChannelCount];

            if (samplesRequested <= 0 || sourceChannelCount <= 0)
                return result;

            int bytesPerFrame = checked(sourceChannelCount * BytesPerSample);
            int framesPerBuffer = Math.Max(1, DecodeBufferTargetBytes / bytesPerFrame);
            int bufferBytes = checked(framesPerBuffer * bytesPerFrame);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
            double[] channelMeans = new double[sourceChannelCount];
            int[] channelMinimums = new int[sourceChannelCount];
            int[] channelMaximums = new int[sourceChannelCount];
            int totalFramesRead = 0;

            try
            {
                while (totalFramesRead < samplesRequested)
                {
                    int framesWanted = Math.Min(
                        framesPerBuffer,
                        samplesRequested - totalFramesRead);
                    int bytesWanted = checked(framesWanted * bytesPerFrame);
                    int bytesRead = readUpTo(source, buffer, bytesWanted);
                    int completeFramesRead = bytesRead / bytesPerFrame;

                    if (completeFramesRead <= 0)
                        break;

                    int sourceOffset = 0;

                    for (int frame = 0; frame < completeFramesRead; frame++)
                    {
                        long observedCount = (long)totalFramesRead + frame + 1L;

                        for (int channel = 0; channel < sourceChannelCount; channel++)
                        {
                            int sample = readInt32LittleEndian(buffer, sourceOffset);

                            if (observedCount == 1L)
                            {
                                channelMinimums[channel] = sample;
                                channelMaximums[channel] = sample;
                            }
                            else
                            {
                                if (sample < channelMinimums[channel])
                                    channelMinimums[channel] = sample;

                                if (sample > channelMaximums[channel])
                                    channelMaximums[channel] = sample;
                            }

                            channelMeans[channel] +=
                                (sample - channelMeans[channel]) / observedCount;

                            sourceOffset += BytesPerSample;
                        }
                    }

                    totalFramesRead += completeFramesRead;

                    if (completeFramesRead < framesWanted)
                        break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (totalFramesRead > 0)
            {
                for (int channel = 0; channel < sourceChannelCount; channel++)
                {
                    result[channel] = Math.Max(
                        Math.Abs(channelMinimums[channel] - channelMeans[channel]),
                        Math.Abs(channelMaximums[channel] - channelMeans[channel]));
                }
            }

            return result;
        }

        private static double calculateCenteredRms(
            int[] source,
            long startSample,
            int sampleCount)
        {
            if (source == null ||
                sampleCount <= 0 ||
                startSample < 0 ||
                startSample >= source.LongLength)
            {
                return 0.0;
            }

            long availableCount = Math.Min(
                (long)sampleCount,
                source.LongLength - startSample);

            if (availableCount <= 0)
                return 0.0;

            double anchor = source[startSample];
            double deltaSum = 0.0;
            double deltaSquareSum = 0.0;
            long endSample = checked(startSample + availableCount);

            for (long sampleIndex = startSample; sampleIndex < endSample; sampleIndex++)
            {
                double delta = source[sampleIndex] - anchor;
                deltaSum += delta;
                deltaSquareSum += delta * delta;
            }

            return finishCenteredRms(deltaSum, deltaSquareSum, availableCount);
        }

        private static double[] calculateCenteredRmsFromInterleavedStream(
            Stream source,
            int sourceChannelCount,
            int samplesRequested)
        {
            double[] result = new double[sourceChannelCount];

            if (samplesRequested <= 0 || sourceChannelCount <= 0)
                return result;

            int bytesPerFrame = checked(sourceChannelCount * BytesPerSample);
            int framesPerBuffer = Math.Max(1, DecodeBufferTargetBytes / bytesPerFrame);
            int bufferBytes = checked(framesPerBuffer * bytesPerFrame);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
            double[] anchors = new double[sourceChannelCount];
            double[] deltaSums = new double[sourceChannelCount];
            double[] deltaSquareSums = new double[sourceChannelCount];
            int totalFramesRead = 0;

            try
            {
                while (totalFramesRead < samplesRequested)
                {
                    int framesWanted = Math.Min(
                        framesPerBuffer,
                        samplesRequested - totalFramesRead);
                    int bytesWanted = checked(framesWanted * bytesPerFrame);
                    int bytesRead = readUpTo(source, buffer, bytesWanted);
                    int completeFramesRead = bytesRead / bytesPerFrame;

                    if (completeFramesRead <= 0)
                        break;

                    int sourceOffset = 0;

                    for (int frame = 0; frame < completeFramesRead; frame++)
                    {
                        for (int channel = 0; channel < sourceChannelCount; channel++)
                        {
                            int sample = readInt32LittleEndian(buffer, sourceOffset);

                            if (totalFramesRead == 0 && frame == 0)
                                anchors[channel] = sample;

                            double delta = sample - anchors[channel];
                            deltaSums[channel] += delta;
                            deltaSquareSums[channel] += delta * delta;
                            sourceOffset += BytesPerSample;
                        }
                    }

                    totalFramesRead += completeFramesRead;

                    if (completeFramesRead < framesWanted)
                        break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            for (int channel = 0; channel < sourceChannelCount; channel++)
            {
                result[channel] = finishCenteredRms(
                    deltaSums[channel],
                    deltaSquareSums[channel],
                    totalFramesRead);
            }

            return result;
        }

        private static double finishCenteredRms(
            double deltaSum,
            double deltaSquareSum,
            long sampleCount)
        {
            if (sampleCount <= 0)
                return 0.0;

            double meanDelta = deltaSum / sampleCount;
            double variance = deltaSquareSum / sampleCount - meanDelta * meanDelta;

            // Floating-point cancellation can produce a tiny negative value for a
            // nearly flat channel. Its mathematically correct variance is zero.
            return Math.Sqrt(Math.Max(0.0, variance));
        }

        private int fillOneChannelFromInterleavedStream(
            Stream source,
            int channelIndex,
            int[] destination,
            int samplesRequested)
        {
            if (samplesRequested <= 0)
                return 0;

            int bytesPerFrame = checked(channelCount * BytesPerSample);
            int channelByteOffset = checked(channelIndex * BytesPerSample);
            int framesPerBuffer = Math.Max(1, DecodeBufferTargetBytes / bytesPerFrame);
            int bufferBytes = checked(framesPerBuffer * bytesPerFrame);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
            int totalFramesRead = 0;

            try
            {
                while (totalFramesRead < samplesRequested)
                {
                    int framesWanted = Math.Min(
                        framesPerBuffer,
                        samplesRequested - totalFramesRead);

                    int bytesWanted = checked(framesWanted * bytesPerFrame);
                    int bytesRead = readUpTo(source, buffer, bytesWanted);
                    int completeFramesRead = bytesRead / bytesPerFrame;

                    if (completeFramesRead <= 0)
                        break;

                    int sourceOffset = channelByteOffset;

                    for (int frame = 0; frame < completeFramesRead; frame++)
                    {
                        destination[totalFramesRead + frame] =
                            readInt32LittleEndian(buffer, sourceOffset);

                        sourceOffset += bytesPerFrame;
                    }

                    totalFramesRead += completeFramesRead;

                    if (completeFramesRead < framesWanted)
                        break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return totalFramesRead;
        }

        private void copyCachedChannels(
            int[][] source,
            int[][] destination,
            int startSecond,
            int samplesRequested,
            int sourceSampleRate,
            int sourceChannelCount,
            int sourceSamplesPerChannel)
        {
            long sourceStartLong = checked((long)startSecond * sourceSampleRate);

            if (sourceStartLong >= sourceSamplesPerChannel)
                return;

            int sourceStart = (int)sourceStartLong;
            int samplesToCopy = Math.Min(
                samplesRequested,
                sourceSamplesPerChannel - sourceStart);

            if (samplesToCopy <= 0)
                return;

            for (int channel = 0; channel < sourceChannelCount; channel++)
            {
                Array.Copy(
                    source[channel],
                    sourceStart,
                    destination[channel],
                    0,
                    samplesToCopy);
            }
        }

        private void copyCachedChannel(
            int[] source,
            int[] destination,
            int startSecond,
            int samplesRequested,
            int sourceSampleRate)
        {
            long sourceStartLong = checked((long)startSecond * sourceSampleRate);

            if (sourceStartLong >= source.Length)
                return;

            int sourceStart = (int)sourceStartLong;
            int samplesToCopy = Math.Min(samplesRequested, source.Length - sourceStart);

            if (samplesToCopy > 0)
                Array.Copy(source, sourceStart, destination, 0, samplesToCopy);
        }

        private long computeSeekPoint(int startSecond)
        {
            long samplesBeforeStart = checked((long)startSecond * sampleRate * channelCount);
            return checked(checked(samplesBeforeStart * BytesPerSample) + dataStartOffset);
        }

        private void ensureCompleteRead(
            int startSecond,
            int lengthSeconds,
            int expectedCompleteFrames,
            int actualCompleteFrames)
        {
            if (actualCompleteFrames == expectedCompleteFrames)
                return;

            long bytesPerFrame = checked((long)channelCount * BytesPerSample);
            long expectedBytes = checked((long)expectedCompleteFrames * bytesPerFrame);
            long actualCompleteFrameBytes = checked((long)actualCompleteFrames * bytesPerFrame);

            throw new EndOfStreamException(
                $"The ACQ read from '{filePath}' was incomplete. " +
                $"Seconds {startSecond} through {startSecond + lengthSeconds} require " +
                $"{expectedCompleteFrames} complete sample frames ({expectedBytes} source bytes), " +
                $"but only {actualCompleteFrames} complete frames " +
                $"({actualCompleteFrameBytes} source bytes) were available. " +
                "The file may be truncated or still growing; no zero-filled EEG data was returned.");
        }

        private static void writeChannelSamples(Stream outputStream, int[] channelData)
        {
            outputStream.Write(MemoryMarshal.AsBytes(channelData.AsSpan()));
        }

        private static int readUpTo(Stream source, byte[] buffer, int bytesRequested)
        {
            int totalRead = 0;

            while (totalRead < bytesRequested)
            {
                int bytesRead = source.Read(buffer, totalRead, bytesRequested - totalRead);

                if (bytesRead <= 0)
                    break;

                totalRead += bytesRead;
            }

            return totalRead;
        }

        private static int readInt32LittleEndian(byte[] buffer, int offset)
        {
            return buffer[offset] |
                   (buffer[offset + 1] << 8) |
                   (buffer[offset + 2] << 16) |
                   (buffer[offset + 3] << 24);
        }

        private static string readNullTerminatedAscii(BinaryReader sourceReader, int maxBytes)
        {
            StringBuilder builder = new StringBuilder(Math.Min(maxBytes, 64));
            int bytesRead = 0;

            while (bytesRead < maxBytes &&
                   sourceReader.BaseStream.Position < sourceReader.BaseStream.Length)
            {
                byte value = sourceReader.ReadByte();
                bytesRead++;

                if (value == 0)
                    break;

                builder.Append((char)value);
            }

            return builder.ToString();
        }

        private static int[][] createBuffer(int channels, int samplesPerChannel)
        {
            int[][] buffer = new int[channels][];

            for (int channel = 0; channel < channels; channel++)
                buffer[channel] = new int[samplesPerChannel];

            return buffer;
        }

        private void validateChannelIndex(int channelIndex)
        {
            if (channelIndex < 0 || channelIndex >= channelCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(channelIndex),
                    $"Channel index must be between 0 and {channelCount - 1}. Got: {channelIndex}.");
            }
        }

        private void validateTimeRange(int startSecond, int lengthSeconds)
        {
            if (startSecond < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(startSecond),
                    $"Start second must be non-negative. Got: {startSecond}.");
            }

            if (lengthSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(lengthSeconds),
                    $"Length in seconds must be greater than zero. Got: {lengthSeconds}.");
            }

            // Use long arithmetic so an extreme request cannot wrap around and
            // bypass the recording boundary check.
            long endSecondExclusive = (long)startSecond + lengthSeconds;

            if (endSecondExclusive > durationSeconds)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(lengthSeconds),
                    lengthSeconds,
                    $"Requested time range [{startSecond}, {endSecondExclusive}) " +
                    $"exceeds the recording duration of {durationSeconds} seconds.");
            }
        }

        private void ensureOpen()
        {
            if (!isOpen || (cachedChannelData == null && (stream == null || reader == null)))
            {
                throw new InvalidOperationException(
                    "No ACQ file is currently open. Call open() before reading.");
            }
        }

        private void ensureDiskReaderAvailable()
        {
            if (stream == null || reader == null)
            {
                throw new InvalidOperationException(
                    "The ACQ disk reader is unavailable because the file is not open in disk mode.");
            }
        }

        private void reopenDiskReaderForRandomAccess()
        {
            string currentPath = filePath;
            releaseFileHandles();

            stream = new FileStream(
                currentPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StreamBufferBytes,
                FileOptions.RandomAccess);

            reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        }

        private void releaseFileHandles()
        {
            reader?.Dispose();
            reader = null;

            stream?.Dispose();
            stream = null;
        }
    }
}
