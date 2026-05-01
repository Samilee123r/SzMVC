using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SzMVC.Models
{
    public sealed class SeizureCaptureService
    {
        private readonly AcqReader _acqReader;

        public SeizureCaptureService(AcqReader acqReader)
        {
            _acqReader = acqReader ?? throw new ArgumentNullException(nameof(acqReader));
        }

        public async Task<string> SaveSeizureAsync(int channelIndex, int startSecond, int endSecond)
        {
            if (!_acqReader.isOpen)
                throw new InvalidOperationException("No ACQ file is open.");

            int trueStart = Math.Min(startSecond, endSecond);
            int trueEnd = Math.Max(startSecond, endSecond);
            int lengthSeconds = trueEnd - trueStart;

            if (lengthSeconds <= 0)
                throw new InvalidOperationException("Seizure length must be greater than 0 seconds.");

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
                lengthSeconds);

            await AppendSummaryFileAsync(
                summaryPath,
                baseFileName,
                animalId,
                seizureNumber,
                trueStart,
                trueEnd,
                lengthSeconds,
                snippetFileName);

            return snippetPath;
        }

        private static async Task WriteIndividualSeizureFileAsync(
            string snippetPath,
            string baseFileName,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds)
        {
            await using StreamWriter writer = new StreamWriter(snippetPath, append: false);

            await writer.WriteLineAsync($"File: {baseFileName}");
            await writer.WriteLineAsync($"Animal ID: {animalId}");
            await writer.WriteLineAsync($"Seizure Number: {seizureNumber}");
            await writer.WriteLineAsync($"Start Second: {startSecond}");
            await writer.WriteLineAsync($"End Second: {endSecond}");
            await writer.WriteLineAsync($"Duration Seconds: {durationSeconds}");
        }

        private static async Task AppendSummaryFileAsync(
            string summaryPath,
            string baseFileName,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds,
            string snippetFileName)
        {
            bool summaryExists = File.Exists(summaryPath);

            await using StreamWriter writer = new StreamWriter(summaryPath, append: true);

            if (!summaryExists)
            {
                await writer.WriteLineAsync(
                    "File\tAnimal ID\tSeizure Number\tStart Second\tEnd Second\tDuration Seconds\tSnippet File");
            }

            await writer.WriteLineAsync(
                $"{baseFileName}\t{animalId}\t{seizureNumber}\t{startSecond}\t{endSecond}\t{durationSeconds}\t{snippetFileName}");
        }

        private static int GetNextSeizureNumber(string summaryPath, string animalId)
        {
            if (!File.Exists(summaryPath))
                return 1;

            int count = File.ReadLines(summaryPath)
                .Skip(1)
                .Count(line =>
                {
                    string[] parts = line.Split('\t');
                    return parts.Length >= 2 &&
                           string.Equals(parts[1], animalId, StringComparison.OrdinalIgnoreCase);
                });

            return count + 1;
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