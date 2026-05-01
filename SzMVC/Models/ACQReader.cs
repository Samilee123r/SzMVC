/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines a reader for BIOPAC ACQ files containing raw EEG data.
/// This class is responsible for opening ACQ files, reading header
/// metadata, extracting channel labels, and loading raw Int32 sample
/// data for one or more channels over a requested time range.
///
/// This implementation assumes that EEG samples are stored as Int32
/// values in the ACQ data region, and that the data start offset is
/// measured from the beginning of the file (legacy ACQ format, idk 
/// if that assumption is correct)./////////////////////////////////////////////////////////////
/// </summary>

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SzMVC.Models
{
    /// <summary>
    /// Reads raw EEG data from BIOPAC ACQ files and stores metadata
    /// about the currently opened file.
    /// </summary>
    public sealed class AcqReader : IDisposable
    {
        /// <summary>
        /// Number of bytes used to store one EEG sample.
        /// This project assumes Int32 sample storage, which is 4 bytes./////////////////////////////////////////
        /// </summary>
        private const int BytesPerSample = 4;

        /// <summary>
        /// File stream for the currently opened ACQ file.
        /// </summary>
        private FileStream? stream;

        /// <summary>
        /// Binary reader used to read values from the ACQ file.
        /// </summary>
        private BinaryReader? reader;

        /// <summary>
        /// Cached end-of-file position for the currently opened ACQ file.
        /// Used to avoid reading past the end of the file.
        /// </summary>
        private long endOfFile;

        /// <summary>
        /// Length of the extended header region in bytes.
        /// This is read from the ACQ header.
        /// </summary>
        private int extendedHeaderLength;

        /// <summary>
        /// Length of a single channel header block in bytes.
        /// </summary>
        private int channelHeaderLength;

        /// <summary>
        /// Length of the foreign header block in bytes.
        /// </summary>
        private int foreignHeaderLength;

        /// <summary>
        /// Full path of the currently opened ACQ file.
        /// </summary>
        public string filePath { get; private set; } = string.Empty;

        /// <summary>
        /// Total number of channels defined in the ACQ file.
        ///
        /// This reflects the physical file structure, not the number of
        /// meaningful or non-empty channels. If the file defines 12 channels,
        /// this value remains 12 even if some are labeled "E". /////////////////////////////////////////////
        /// </summary>
        public int channelCount { get; private set; }

        /// <summary>
        /// Sampling rate of the EEG data in Hertz (samples per second).
        /// </summary>
        public int sampleRate { get; private set; }

        /// <summary>
        /// Duration of the ACQ recording in seconds.
        /// </summary>
        public int durationSeconds { get; private set; }

        /// <summary>
        /// Byte offset from the beginning of the file where raw EEG sample
        /// data begins. All data reads start relative to this position.
        ///
        /// For legacy ACQ files, this offset is measured from file position 0.////////////////////////////////////
        /// </summary>
        public int dataStartOffset { get; private set; }

        /// <summary>
        /// Channel labels read directly from the ACQ header.
        ///
        /// The number of items in this list should match channelCount.
        /// Labels may include meaningful names such as "G5" or  "E" 
        /// for empty/unused channels.
        /// </summary>
        public IReadOnlyList<string> channelLabels { get; private set; } = new List<string>();

        /// <summary>
        /// Indicates whether an ACQ file is currently open and ready for reading.
        /// </summary>
        public bool isOpen { get; private set; }

        /// <summary>
        /// Releases any open file handles and suppresses finalization.
        /// </summary>
        public void Dispose()
        {
            close();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Closes the currently opened ACQ file and resets all metadata
        /// properties to their default values. This is safe to call even
        /// if no file is currently open.
        /// </summary>
        public void close()
        {
            reader?.Dispose();
            reader = null;

            stream?.Dispose();
            stream = null;

            isOpen = false;

            filePath = string.Empty;
            channelCount = 0;
            sampleRate = 0;
            durationSeconds = 0;
            dataStartOffset = 0;
            channelLabels = new List<string>();
            endOfFile = 0;
            extendedHeaderLength = 0;
            channelHeaderLength = 0;
            foreignHeaderLength = 0;
        }

        /// <summary>
        /// Opens an ACQ file and reads its header metadata.
        /// </summary>
        /// <param name="newFilePath">Full path to the ACQ file.</param>
        public void open(string newFilePath)
        {
            if (string.IsNullOrWhiteSpace(newFilePath))
            {
                throw new ArgumentException("File path cannot be empty.", nameof(newFilePath));
            }

            if (!File.Exists(newFilePath))
            {
                throw new FileNotFoundException("ACQ file was not found.", newFilePath);
            }

            close();

            stream = new FileStream(newFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: false);

            stream.Seek(0, SeekOrigin.End);
            endOfFile = stream.Position;

            filePath = newFilePath;
            readHeader();

            isOpen = true;
        }

        /// <summary>
        /// Reads all channels over a requested time range.
        /// </summary>
        /// <param name="startSecond">Starting time in seconds.</param>
        /// <param name="lengthSeconds">Length of time to read in seconds.</param>
        /// <returns>A jagged array indexed as [channel][sample].</returns>
        public int[][] readChannels(int startSecond, int lengthSeconds)
        {
            ensureOpen();
            validateTimeRange(startSecond, lengthSeconds);

            int samplesPerChannel = checked(sampleRate * lengthSeconds);
            int[][] data = createBuffer(channelCount, samplesPerChannel);

            stream!.Seek(computeSeekPoint(startSecond), SeekOrigin.Begin);

            fillMultiChannelBuffer(reader!, data, channelCount, samplesPerChannel, endOfFile);

            return data;
        }

        /// <summary>
        /// Reads only one channel over a requested time range.
        ///
        /// Unlike readChannels(...), this method does not allocate buffers
        /// for every channel. It reads sequentially through interleaved data,
        /// discarding samples from other channels using a stack-allocated skip
        /// buffer to avoid repeated seek calls and allow OS read-ahead to work
        /// effectively.
        /// </summary>
        /// <param name="channelIndex">Zero-based channel index.</param>
        /// <param name="startSecond">Starting time in seconds.</param>
        /// <param name="lengthSeconds">Length of time to read in seconds.</param>
        /// <returns>An array of Int32 samples for the requested channel.</returns>
        public int[] readChannel(int channelIndex, int startSecond, int lengthSeconds)
        {
            ensureOpen();

            if (channelIndex < 0 || channelIndex >= channelCount)
            {
                throw new ArgumentOutOfRangeException(nameof(channelIndex),
                    $"Channel index must be between 0 and {channelCount - 1}. Got: {channelIndex}.");
            }

            validateTimeRange(startSecond, lengthSeconds);

            int samplesToRead = checked(sampleRate * lengthSeconds);
            int[] channelData = new int[samplesToRead];

            // Move to the first sample for the requested channel.
            long firstSamplePosition = computeSeekPoint(startSecond) + ((long)channelIndex * BytesPerSample);

            stream!.Seek(firstSamplePosition, SeekOrigin.Begin);

            // Bytes to skip per frame after reading the requested channel's sample.
            // A full interleaved frame is channelCount * BytesPerSample bytes.
            // We consume one channel's worth, so skip the remaining (channelCount - 1).
            int bytesToSkipPerFrame = checked((channelCount - 1) * BytesPerSample);

            // Use a stack-allocated buffer to discard interleaved samples sequentially.
            // This avoids issuing a Seek call per sample, which is costly on HDDs
            // and prevents the OS from using read-ahead buffering effectively.
            Span<byte> skipBuffer = stackalloc byte[bytesToSkipPerFrame];

            for (int sampleIndex = 0; sampleIndex < samplesToRead; sampleIndex++)
            {
                if (stream.Position + BytesPerSample > endOfFile)
                {
                    break;
                }

                channelData[sampleIndex] = reader!.ReadInt32();

                // For single-channel files there is nothing to skip.
                if (bytesToSkipPerFrame == 0)
                {
                    continue;
                }

                if (stream.Position + bytesToSkipPerFrame > endOfFile)
                {
                    break;
                }

                int bytesRead = reader.Read(skipBuffer);

                if (bytesRead < bytesToSkipPerFrame)
                {
                    // Partial read — the file ended mid-frame.
                    break;
                }
            }
            return channelData;
        }

        /// <summary>
        /// Reads a single channel and writes its raw Int32 samples to an output file.
        /// Samples are batched into a byte array before writing to minimize
        /// the number of write calls issued to the file system.
        /// </summary>
        /// <param name="outputPath">Destination file path.</param>
        /// <param name="channelIndex">Zero-based channel index.</param>
        /// <param name="startSecond">Starting time in seconds.</param>
        /// <param name="lengthSeconds">Length of time to export in seconds.</param>
        public void dumpChannelToFile(
            string outputPath,
            int channelIndex,
            int startSecond,
            int lengthSeconds)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));
            }

            int[] channelData = readChannel(channelIndex, startSecond, lengthSeconds);

            // Convert all samples to bytes in one pass using Buffer.BlockCopy,
            // then write the entire buffer at once rather than one sample at a time.
            byte[] outputBuffer = new byte[channelData.Length * BytesPerSample];
            Buffer.BlockCopy(channelData, 0, outputBuffer, 0, outputBuffer.Length);

            using FileStream fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
            fileStream.Write(outputBuffer, 0, outputBuffer.Length);
        }

        /// <summary>
        /// Reads metadata from the ACQ file header and stores it in the reader.
        ///
        /// For legacy ACQ files, dataStartOffset is measured from position 0
        /// in the file (i.e., it is an absolute file offset, not a relative one)./////////////////////////////
        /// </summary>
        private void readHeader()
        {
            if (stream == null || reader == null)
            {
                throw new InvalidOperationException("ACQ stream is not initialized.");
            }

            stream.Seek(6, SeekOrigin.Begin);
            extendedHeaderLength = reader.ReadInt32();
            channelCount = reader.ReadInt16();

            stream.Seek(16, SeekOrigin.Begin);
            double timeBaseMilliseconds = reader.ReadDouble();

            sampleRate = timeBaseMilliseconds != 0
                ? (int)(1000.0 / timeBaseMilliseconds)
                : 0;

            stream.Seek(extendedHeaderLength, SeekOrigin.Begin);
            channelHeaderLength = reader.ReadInt32();

            List<string> labels = new();

            for (int i = 0; i < channelCount; i++)
            {
                stream.Seek(extendedHeaderLength + (channelHeaderLength * i) + 6, SeekOrigin.Begin);
                string label = readNullTerminatedAscii(reader, channelHeaderLength - 6);
                labels.Add(label);
            }

            stream.Seek(extendedHeaderLength + (channelHeaderLength * channelCount), SeekOrigin.Begin);
            foreignHeaderLength = reader.ReadInt32();

            // For legacy ACQ files, dataStartOffset is an absolute offset from///////////////////////////////
            // the beginning of the file (position 0).
            dataStartOffset = foreignHeaderLength + (4 * channelCount) + (channelHeaderLength * channelCount)
                              + extendedHeaderLength;

            System.Diagnostics.Debug.Assert(
            dataStartOffset > 0 && dataStartOffset < stream.Length,
            $"Suspicious dataStartOffset={dataStartOffset} for '{filePath}'. " +
            "Verify the formula against a hex editor — the ACQ format assumption " +
            "may be incorrect for this file.");

            if (channelCount <= 0)
            {
                throw new InvalidDataException(
                    "Invalid ACQ file: channel count must be greater than zero.");
            }

            if (sampleRate <= 0)
            {
                throw new InvalidDataException(
                    "Invalid ACQ file: sample rate must be greater than zero.");
            }

            if (dataStartOffset < 0)
            {
                throw new InvalidDataException(
                    $"Invalid ACQ file: computed data start offset is negative ({dataStartOffset}). " +
                    $"File: '{filePath}'");
            }

            long dataBytesAvailable = stream.Length - (long)dataStartOffset;
            long bytesPerSecond = (long)BytesPerSample * channelCount * sampleRate;
            long bytesPerFrame = (long)BytesPerSample * channelCount;

            durationSeconds = (int)(dataBytesAvailable / bytesPerSecond);

            if (dataBytesAvailable % bytesPerFrame != 0)
            {
                // Trailing bytes that don't complete a full interleaved frame
                // (one sample per channel). This likely indicates a truncated or
                // corrupted file. durationSeconds is floored to the last complete second.
                Console.Error.WriteLine(
                    $"Warning: ACQ file '{filePath}' has {dataBytesAvailable % bytesPerFrame} " +
                    $"trailing bytes that do not form a complete interleaved frame " +
                    $"({bytesPerFrame} bytes = {channelCount} channels x {BytesPerSample} bytes). " +
                    $"Duration has been floored to {durationSeconds} seconds.");
            }

            channelLabels = labels;
        }

        /// <summary>
        /// Computes the absolute byte offset in the file for the first interleaved
        /// sample frame at the given start time.
        /// </summary>
        /// <param name="startSecond">Starting time in seconds.</param>
        /// <returns>Absolute file position of the first sample frame.</returns>
        private long computeSeekPoint(int startSecond)
        {
            long samplesBeforeStart = checked((long)startSecond * sampleRate * channelCount);
            return checked(samplesBeforeStart * BytesPerSample) + dataStartOffset;
        }

        /// <summary>
        /// Validates that a time range request is within legal bounds.
        /// Throws ArgumentOutOfRangeException if either value is invalid.
        /// </summary>
        /// <param name="startSecond">Starting time in seconds.</param>
        /// <param name="lengthSeconds">Length of time in seconds.</param>
        private static void validateTimeRange(int startSecond, int lengthSeconds)
        {
            if (startSecond < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(startSecond),
                    $"Start second must be non-negative. Got: {startSecond}.");
            }

            if (lengthSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(lengthSeconds),
                    $"Length in seconds must be greater than zero. Got: {lengthSeconds}.");
            }
        }

        /// <summary>
        /// Reads a null-terminated ASCII string from the current reader position,
        /// stopping at the null byte, end-of-stream, or maxBytes — whichever comes
        /// first. The maxBytes guard prevents a malformed file with no null terminator
        /// from consuming the rest of the header as a single garbage label.
        /// StringBuilder is used to avoid building a temporary byte list and array.
        /// </summary>
        /// <param name="reader">Reader positioned at the start of the string.</param>
        /// <param name="maxBytes">Maximum bytes to read before stopping. Default 256.</param>
        /// <returns>The decoded ASCII string.</returns>
        private static string readNullTerminatedAscii(BinaryReader reader, int maxBytes = 256)
        {
            StringBuilder builder = new StringBuilder();
            int bytesRead = 0;

            while (bytesRead < maxBytes && reader.BaseStream.Position < reader.BaseStream.Length)
            {
                byte value = reader.ReadByte();
                bytesRead++;

                if (value == 0)
                {
                    break;
                }

                builder.Append((char)value);
            }

            return builder.ToString();
        }

        /// <summary>
        /// Allocates a jagged array for raw sample data.
        /// </summary>
        /// <param name="channelCount">Number of channels.</param>
        /// <param name="samplesPerChannel">Number of samples per channel.</param>
        /// <returns>A [channel][sample] buffer initialized to zero.</returns>
        private static int[][] createBuffer(int channelCount, int samplesPerChannel)
        {
            int[][] buffer = new int[channelCount][];

            for (int i = 0; i < channelCount; i++)
            {
                buffer[i] = new int[samplesPerChannel];
            }

            return buffer;
        }

        /// <summary>
        /// Fills a channel/sample buffer from the current reader position.
        /// ACQ data is interleaved by channel, so the outer loop advances by
        /// sample and the inner loop reads one value per channel. This maps
        /// directly onto the file layout and avoids modulo or division to
        /// recover channel and sample indices from a flat counter.
        /// </summary>
        /// <param name="reader">Reader positioned at the first sample.</param>
        /// <param name="data">Destination buffer indexed as [channel][sample].</param>
        /// <param name="channelCount">Number of channels in the file.</param>
        /// <param name="samplesPerChannel">Number of samples per channel to read.</param>
        /// <param name="endOfFile">Cached file length for bounds checking.</param>
        private static void fillMultiChannelBuffer(
            BinaryReader reader,
            int[][] data,
            int channelCount,
            int samplesPerChannel,
            long endOfFile)
        {
            for (int s = 0; s < samplesPerChannel; s++)
            {
                for (int c = 0; c < channelCount; c++)
                {
                    if (reader.BaseStream.Position + BytesPerSample > endOfFile)
                    {
                        return;
                    }

                    data[c][s] = reader.ReadInt32();
                }
            }
        }

        /// <summary>
        /// Verifies that a valid ACQ file is currently open before read operations begin.
        /// </summary>
        private void ensureOpen()
        {
            if (!isOpen || stream == null || reader == null)
            {
                throw new InvalidOperationException(
                    $"No ACQ file is currently open. " +
                    (string.IsNullOrEmpty(filePath)
                        ? "Call open() before reading."
                        : $"Last file path was: '{filePath}'."));
            }
        }
    }
}
