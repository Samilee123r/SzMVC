using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SzMVC.Models
{
    public sealed class SeizureCaptureService
    {
        private const string SummaryHeader =
            "File\tAnimal ID\tSeizure Number\tStart Second\tEnd Second\tDuration Seconds\tSeizure Type\tNotes\tSnippet File";

        private readonly AcqReader _acqReader;

        /// <summary>
        /// In-memory seizure count per animal ID. Populated on first access from
        /// the summary file, then incremented locally so the file is not re-read
        /// on every save.
        /// </summary>
        private readonly Dictionary<string, int> _seizureCounts = new();

        public sealed class ExistingSeizureRecord
        {
            public string AnimalId { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }

            public ExistingSeizureRecord(string animalId, int startSecond, int endSecond)
            {
                AnimalId = animalId;
                StartSecond = startSecond;
                EndSecond = endSecond;
            }
        }

        public SeizureCaptureService(AcqReader acqReader)
        {
            _acqReader = acqReader ?? throw new ArgumentNullException(nameof(acqReader));
        }

        public async Task<string> SaveSeizureAsync(
            int channelIndex,
            int startSecond,
            int endSecond,
            string seizureType,
            string notes)
        {
            if (!_acqReader.isOpen)
                throw new InvalidOperationException("No ACQ file is open.");

            int trueStart = Math.Min(startSecond, endSecond);
            int trueEnd = Math.Max(startSecond, endSecond);
            int lengthSeconds = trueEnd - trueStart;

            if (lengthSeconds <= 0)
                throw new InvalidOperationException("Seizure length must be greater than 0 seconds.");

            string normalizedSeizureType = NormalizeSingleLine(seizureType);
            string normalizedNotes = NormalizeSingleLine(notes);

            if (string.IsNullOrWhiteSpace(normalizedSeizureType))
                throw new InvalidOperationException("A seizure type must be selected before saving.");

            string acqFolder = Path.GetDirectoryName(_acqReader.filePath) ?? "";
            string seizureFolder = Path.Combine(acqFolder, "Seizure");
            Directory.CreateDirectory(seizureFolder);

            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            string animalId = EegLabel.Resolve(_acqReader.channelLabels, channelIndex);

            string summaryPath = Path.Combine(seizureFolder, $"{baseFileName}_AllSeizures.txt");

            int seizureNumber = GetNextSeizureNumber(summaryPath, animalId);

            string snippetFileName = $"{baseFileName}_{animalId}_sz{seizureNumber}.txt";
            string snippetPath = Path.Combine(seizureFolder, snippetFileName);

            await WriteIndividualSeizureFileAsync(
                snippetPath,
                baseFileName,
                animalId,
                seizureNumber,
                trueStart,
                trueEnd,
                lengthSeconds,
                normalizedSeizureType,
                normalizedNotes);

            await AppendSummaryFileAsync(
                summaryPath,
                baseFileName,
                animalId,
                seizureNumber,
                trueStart,
                trueEnd,
                lengthSeconds,
                normalizedSeizureType,
                normalizedNotes,
                snippetFileName);

            return snippetPath;
        }

        public IReadOnlyList<ExistingSeizureRecord> LoadExistingSeizures()
        {
            if (!_acqReader.isOpen)
                throw new InvalidOperationException("No ACQ file is open.");

            _seizureCounts.Clear();

            string acqFolder = Path.GetDirectoryName(_acqReader.filePath) ?? "";
            string seizureFolder = Path.Combine(acqFolder, "Seizure");
            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            string summaryPath = Path.Combine(seizureFolder, $"{baseFileName}_AllSeizures.txt");

            if (!File.Exists(summaryPath))
                return Array.Empty<ExistingSeizureRecord>();

            List<ExistingSeizureRecord> records = new();

            foreach (string line in File.ReadLines(summaryPath).Skip(1))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                string[] parts = line.Split('\t');

                // Expected current format:
                // 0 File
                // 1 Animal ID
                // 2 Seizure Number
                // 3 Start Second
                // 4 End Second
                // 5 Duration Seconds
                // 6 Snippet File
                if (parts.Length < 5)
                    continue;

                string fileName = parts[0].Trim();
                string animalId = parts[1].Trim();

                if (!string.Equals(fileName, baseFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!int.TryParse(parts[3], out int startSecond))
                    continue;

                if (!int.TryParse(parts[4], out int endSecond))
                    continue;

                int trueStart = Math.Min(startSecond, endSecond);
                int trueEnd = Math.Max(startSecond, endSecond);

                if (trueEnd <= trueStart)
                    continue;

                records.Add(new ExistingSeizureRecord(animalId, trueStart, trueEnd));

                // Keep seizure numbering correct after loading prior records.
                // The next save for this animal should continue after the highest
                // seizure number already found in the summary file.
                if (parts.Length >= 3 && int.TryParse(parts[2], out int seizureNumber))
                {
                    if (_seizureCounts.TryGetValue(animalId, out int currentMax))
                        _seizureCounts[animalId] = Math.Max(currentMax, seizureNumber);
                    else
                        _seizureCounts[animalId] = seizureNumber;
                }
            }

            return records;
        }

        private static async Task WriteIndividualSeizureFileAsync(
            string snippetPath,
            string baseFileName,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds,
            string seizureType,
            string notes)
        {
            await using StreamWriter writer = new StreamWriter(snippetPath, append: false);

            await writer.WriteLineAsync($"File: {baseFileName}");
            await writer.WriteLineAsync($"Animal ID: {animalId}");
            await writer.WriteLineAsync($"Seizure Number: {seizureNumber}");
            await writer.WriteLineAsync($"Start Second: {startSecond}");
            await writer.WriteLineAsync($"End Second: {endSecond}");
            await writer.WriteLineAsync($"Duration Seconds: {durationSeconds}");
            await writer.WriteLineAsync($"Seizure Type: {seizureType}");
            await writer.WriteLineAsync($"Notes: {notes}");
        }

        private static async Task AppendSummaryFileAsync(
            string summaryPath,
            string baseFileName,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds,
            string seizureType,
            string notes,
            string snippetFileName)
        {
            bool summaryExists = File.Exists(summaryPath);

            if (summaryExists)
                UpgradeSummaryHeaderIfNeeded(summaryPath);

            await using StreamWriter writer = new StreamWriter(summaryPath, append: true);

            if (!summaryExists)
                await writer.WriteLineAsync(SummaryHeader);

            await writer.WriteLineAsync(
                $"{baseFileName}\t{animalId}\t{seizureNumber}\t{startSecond}\t{endSecond}\t{durationSeconds}\t{seizureType}\t{notes}\t{snippetFileName}");
        }

        private static void UpgradeSummaryHeaderIfNeeded(string summaryPath)
        {
            string? firstLine = File.ReadLines(summaryPath).FirstOrDefault();

            if (string.Equals(firstLine, SummaryHeader, StringComparison.Ordinal))
                return;

            string[] lines = File.ReadAllLines(summaryPath);

            if (lines.Length == 0)
            {
                File.WriteAllText(summaryPath, SummaryHeader + Environment.NewLine);
                return;
            }

            if (lines[0].IndexOf("Seizure Type", StringComparison.OrdinalIgnoreCase) >= 0)
                return;

            lines[0] = SummaryHeader;
            File.WriteAllLines(summaryPath, lines);
        }

        private static string NormalizeSingleLine(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            return value
                .Replace("\r\n", " ")
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Replace('\t', ' ')
                .Trim();
        }

        /// <summary>
        /// Returns the next seizure number for the given animal ID and increments
        /// the in-memory counter. On the first call for a given ID the count is
        /// cold-started by reading the summary file once; subsequent calls return
        /// the cached value without touching disk.
        /// </summary>
        private int GetNextSeizureNumber(string summaryPath, string animalId)
        {
            if (!_seizureCounts.ContainsKey(animalId))
            {
                _seizureCounts[animalId] = File.Exists(summaryPath)
                    ? File.ReadLines(summaryPath)
                          .Skip(1)
                          .Count(line =>
                          {
                              string[] parts = line.Split('\t');
                              return parts.Length >= 2 &&
                                     string.Equals(parts[1], animalId, StringComparison.OrdinalIgnoreCase);
                          })
                    : 0;
            }

            return ++_seizureCounts[animalId];
        }

        private static string GetBaseAcqName(string acqPath)
        {
            string name = Path.GetFileNameWithoutExtension(acqPath);

            if (name.EndsWith("-000", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);

            return name;
        }
    }
}