/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class manages the review session state for a given ACQ file. 
/// It reads and writes the review settings to a corresponding settings file, allowing 
/// the application to track the user's progress, initials, notes, and completion status across sessions.
/// </summary>

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SzMVC.Models
{
    public sealed class ReviewSessionState
    {
        public string FileName { get; set; } = string.Empty;
        public string SettingsPath { get; set; } = string.Empty;
        public bool SettingsFileExists { get; set; }
        public bool HasEverBeenOpened { get; set; }
        public string Initials { get; set; } = string.Empty;
        public bool IsReviewing { get; set; }
        public bool IsCompleted { get; set; }
        public double CompletePercent { get; set; }
        public string LastReviewedText { get; set; } = string.Empty;
        public string LastOpenText { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
    }

    public sealed class ReviewSessionService
    {
        private const string ReviewSectionName = "Review";
        private const string CompleteKey = "Complete";
        private const string LastReviewedKey = "LastReviewed";
        private const string LastOpenKey = "LastOpen";
        private const string ReviewerKey = "Reviewer";
        private const string NotesKey = "Notes";
        private const string ReviewingKey = "Reviewing";

        private readonly string acqPath;
        private readonly string settingsPath;

        public string SettingsPath => settingsPath;

        public ReviewSessionService(string acqPath)
        {
            if (string.IsNullOrWhiteSpace(acqPath))
                throw new ArgumentException("ACQ path cannot be empty.", nameof(acqPath));

            this.acqPath = acqPath;
            settingsPath = ResolveSettingsPath(acqPath);
        }

        public ReviewSessionState Load(int durationSeconds)
        {
            ReviewFileData reviewData = ReadReviewData();
            Dictionary<string, string> reviewValues = reviewData.Values;

            string reviewer = GetValue(reviewValues, ReviewerKey);
            string lastOpen = GetValue(reviewValues, LastOpenKey);
            string lastReviewed = GetValue(reviewValues, LastReviewedKey);
            string notes = GetValue(reviewValues, NotesKey);
            double completePercent = ParseDouble(GetValue(reviewValues, CompleteKey));
            bool isReviewing = ParseBool(GetValue(reviewValues, ReviewingKey));

            bool hasReviewHistory = reviewData.SectionExists &&
                                    (!string.IsNullOrWhiteSpace(lastOpen) ||
                                     !string.IsNullOrWhiteSpace(lastReviewed) ||
                                     !string.IsNullOrWhiteSpace(reviewer) ||
                                     reviewValues.ContainsKey(CompleteKey));

            return new ReviewSessionState
            {
                FileName = GetBaseAcqName(acqPath),
                SettingsPath = settingsPath,
                SettingsFileExists = File.Exists(settingsPath),
                HasEverBeenOpened = hasReviewHistory,
                Initials = reviewer,
                IsReviewing = isReviewing,
                IsCompleted = IsCompleteEnough(completePercent, durationSeconds),
                CompletePercent = completePercent,
                LastReviewedText = lastReviewed,
                LastOpenText = lastOpen,
                Notes = notes
            };
        }

        public ReviewSessionState MarkOpened(string initials, bool isReviewing, int durationSeconds)
        {
            ReviewSessionState state = Load(durationSeconds);
            string normalizedInitials = NormalizeInitials(initials);
            string today = FormatToday();

            if (!string.IsNullOrWhiteSpace(normalizedInitials))
                state.Initials = normalizedInitials;

            state.IsReviewing = isReviewing;
            state.LastOpenText = today;
            state.HasEverBeenOpened = true;

            if (isReviewing)
                state.LastReviewedText = today;

            Save(state);
            return Load(durationSeconds);
        }

        public ReviewSessionState MarkProgress(
            string initials,
            int currentSecond,
            int durationSeconds,
            bool forceCompleted = false)
        {
            ReviewSessionState state = Load(durationSeconds);
            string normalizedInitials = NormalizeInitials(initials);
            string today = FormatToday();

            if (!state.IsReviewing)
                return state;

            if (!string.IsNullOrWhiteSpace(normalizedInitials))
                state.Initials = normalizedInitials;

            double progressPercent = GetProgressPercent(currentSecond, durationSeconds);
            state.CompletePercent = Math.Max(state.CompletePercent, progressPercent);

            if (forceCompleted)
            {
                // Once the reviewer reaches the completion point, store a permanent
                // completed value. Future opens may start at the beginning, but the
                // Complete value remains set in the settings file.
                state.CompletePercent = 100.0;
            }

            if (IsCompleteEnough(state.CompletePercent, durationSeconds))
            {
                state.IsCompleted = true;

                // Only an active review can reach this block because non-reviewing
                // sessions return above. Completion clears IsReviewing, so later
                // progress calls preserve this date.
                state.LastReviewedText = today;

                state.IsReviewing = false;
            }

            Save(state);
            return Load(durationSeconds);
        }

        public ReviewSessionState MarkCompleted(string initials, int currentSecond, int durationSeconds)
            => MarkProgress(initials, currentSecond, durationSeconds, forceCompleted: true);

        /// <summary>Uses the same 99% completion threshold for every recording, including browser lookups without a duration.</summary>
        public static double GetCompletionPercentThreshold(int durationSeconds)
        {
            // Keep the saved percentage intact. Reaching 99% is sufficient for
            // completed status; an explicit MarkCompleted still records 100%.
            return 99.0;
        }

        private void Save(ReviewSessionState state)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [CompleteKey] = FormatDouble(state.CompletePercent),
                [LastReviewedKey] = state.LastReviewedText ?? string.Empty,
                [LastOpenKey] = state.LastOpenText ?? string.Empty,
                [ReviewerKey] = NormalizeInitials(state.Initials),
                [NotesKey] = NormalizeSingleLine(state.Notes),
                [ReviewingKey] = state.IsReviewing ? "true" : "false"
            };

            UpsertReviewValues(values);
        }

        private sealed class ReviewFileData
        {
            public bool SectionExists { get; set; }
            public Dictionary<string, string> Values { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class SettingsFileData
        {
            public List<string> Lines { get; }
            public Encoding Encoding { get; }

            public SettingsFileData(List<string> lines, Encoding encoding)
            {
                Lines = lines;
                Encoding = encoding;
            }
        }

        private ReviewFileData ReadReviewData()
        {
            ReviewFileData data = new ReviewFileData();

            if (!File.Exists(settingsPath))
                return data;

            SettingsFileData settingsFile = ReadSettingsFile();
            bool inReviewSection = false;

            foreach (string line in settingsFile.Lines)
            {
                string trimmed = line.Trim();

                if (IsSectionHeader(trimmed))
                {
                    inReviewSection = string.Equals(
                        GetSectionName(trimmed),
                        ReviewSectionName,
                        StringComparison.OrdinalIgnoreCase);

                    if (inReviewSection)
                        data.SectionExists = true;

                    continue;
                }

                if (!inReviewSection)
                    continue;

                int separatorIndex = line.IndexOf('=');
                if (separatorIndex <= 0)
                    continue;

                string key = line.Substring(0, separatorIndex).Trim();
                string value = line.Substring(separatorIndex + 1).Trim();
                data.Values[key] = value;
            }

            return data;
        }

        private void UpsertReviewValues(Dictionary<string, string> values)
        {
            string? directory = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            SettingsFileData settingsFile = ReadSettingsFile();
            List<string> lines = settingsFile.Lines;

            int reviewStart = -1;
            int reviewEnd = lines.Count;

            for (int i = 0; i < lines.Count; i++)
            {
                string trimmed = lines[i].Trim();

                if (!IsSectionHeader(trimmed))
                    continue;

                if (string.Equals(GetSectionName(trimmed), ReviewSectionName, StringComparison.OrdinalIgnoreCase))
                {
                    reviewStart = i;
                    reviewEnd = lines.Count;

                    for (int j = i + 1; j < lines.Count; j++)
                    {
                        if (IsSectionHeader(lines[j].Trim()))
                        {
                            reviewEnd = j;
                            break;
                        }
                    }

                    break;
                }
            }

            if (reviewStart < 0)
            {
                if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[lines.Count - 1]))
                    lines.Add(string.Empty);

                reviewStart = lines.Count;
                lines.Add($"[{ReviewSectionName}]");
                reviewEnd = lines.Count;
            }

            // Preserve the familiar order used by the existing recorder settings file.
            string[] orderedKeys =
            {
                CompleteKey,
                LastReviewedKey,
                LastOpenKey,
                ReviewerKey,
                NotesKey,
                ReviewingKey
            };

            foreach (string key in orderedKeys)
            {
                if (!values.TryGetValue(key, out string? value))
                    continue;

                int existingIndex = FindKeyIndex(lines, reviewStart + 1, reviewEnd, key);

                if (existingIndex >= 0)
                {
                    lines[existingIndex] = $"{key}={value}";
                }
                else
                {
                    lines.Insert(reviewEnd, $"{key}={value}");
                    reviewEnd++;
                }
            }

            WriteSettingsFileAtomically(lines, settingsFile.Encoding);
        }

        private SettingsFileData ReadSettingsFile()
        {
            if (!File.Exists(settingsPath))
            {
                return new SettingsFileData(
                    new List<string>(),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            byte[] contents = File.ReadAllBytes(settingsPath);
            Encoding encoding = DetectEncoding(contents, out int preambleLength);
            List<string> lines = new List<string>();

            using MemoryStream stream = new MemoryStream(
                contents,
                preambleLength,
                contents.Length - preambleLength,
                writable: false);
            using StreamReader reader = new StreamReader(
                stream,
                encoding,
                detectEncodingFromByteOrderMarks: false);

            string? line;
            while ((line = reader.ReadLine()) != null)
                lines.Add(line);

            return new SettingsFileData(lines, encoding);
        }

        private static Encoding DetectEncoding(byte[] contents, out int preambleLength)
        {
            preambleLength = 0;

            // Check four-byte preambles before UTF-16 because UTF-32 LE begins
            // with the same two bytes as UTF-16 LE.
            if (StartsWith(contents, 0xFF, 0xFE, 0x00, 0x00))
            {
                preambleLength = 4;
                return new UTF32Encoding(
                    bigEndian: false,
                    byteOrderMark: true,
                    throwOnInvalidCharacters: true);
            }

            if (StartsWith(contents, 0x00, 0x00, 0xFE, 0xFF))
            {
                preambleLength = 4;
                return new UTF32Encoding(
                    bigEndian: true,
                    byteOrderMark: true,
                    throwOnInvalidCharacters: true);
            }

            if (StartsWith(contents, 0xEF, 0xBB, 0xBF))
            {
                preambleLength = 3;
                return new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier: true,
                    throwOnInvalidBytes: true);
            }

            if (StartsWith(contents, 0xFF, 0xFE))
            {
                preambleLength = 2;
                return new UnicodeEncoding(
                    bigEndian: false,
                    byteOrderMark: true,
                    throwOnInvalidBytes: true);
            }

            if (StartsWith(contents, 0xFE, 0xFF))
            {
                preambleLength = 2;
                return new UnicodeEncoding(
                    bigEndian: true,
                    byteOrderMark: true,
                    throwOnInvalidBytes: true);
            }

            UTF8Encoding strictUtf8 = new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true);

            try
            {
                strictUtf8.GetString(contents);
                return strictUtf8;
            }
            catch (DecoderFallbackException)
            {
                // Legacy recorder settings are ANSI. Latin-1 is the safe
                // fallback when the process has no registered Windows code
                // pages because it round-trips every original byte unchanged.
                if (Encoding.Default.CodePage != Encoding.UTF8.CodePage)
                    return Encoding.Default;

                try
                {
                    return Encoding.GetEncoding(
                        CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
                }
                catch (ArgumentException)
                {
                    return Encoding.Latin1;
                }
                catch (NotSupportedException)
                {
                    return Encoding.Latin1;
                }
            }
        }

        private static bool StartsWith(byte[] contents, params byte[] prefix)
        {
            if (contents.Length < prefix.Length)
                return false;

            for (int index = 0; index < prefix.Length; index++)
            {
                if (contents[index] != prefix[index])
                    return false;
            }

            return true;
        }

        private void WriteSettingsFileAtomically(
            IReadOnlyCollection<string> lines,
            Encoding encoding)
        {
            string tempPath = settingsPath + ".tmp." + Guid.NewGuid().ToString("N");

            try
            {
                File.WriteAllLines(tempPath, lines, encoding);

                if (File.Exists(settingsPath))
                    File.Replace(tempPath, settingsPath, destinationBackupFileName: null);
                else
                    File.Move(tempPath, settingsPath);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup; the original settings file was not
                    // modified unless the atomic replace completed.
                }
            }
        }

        private static int FindKeyIndex(List<string> lines, int startIndex, int endIndex, string key)
        {
            for (int i = startIndex; i < endIndex && i < lines.Count; i++)
            {
                int separatorIndex = lines[i].IndexOf('=');
                if (separatorIndex <= 0)
                    continue;

                string existingKey = lines[i].Substring(0, separatorIndex).Trim();
                if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }

        private static bool IsCompleteEnough(double completePercent, int durationSeconds)
        {
            // The completed indicator depends only on the saved Complete percentage.
            // It must not depend on whether the user chose Resume, Start From Beginning,
            // or the current playback position.
            return !double.IsNaN(completePercent) &&
                   !double.IsInfinity(completePercent) &&
                   completePercent >= GetCompletionPercentThreshold(durationSeconds);
        }

        private static double GetProgressPercent(int currentSecond, int durationSeconds)
        {
            if (durationSeconds <= 0)
                return 0.0;

            double clampedSecond = Math.Max(0, Math.Min(currentSecond, durationSeconds));
            return clampedSecond / durationSeconds * 100.0;
        }

        private static string GetValue(Dictionary<string, string> values, string key)
            => values.TryGetValue(key, out string? value) ? value : string.Empty;

        private static bool ParseBool(string value)
            => bool.TryParse(value, out bool result) && result;

        private static double ParseDouble(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return 0.0;

            string trimmed = value.Trim();

            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
                return result;

            string withoutPercent = trimmed.TrimEnd('%').Trim();

            if (double.TryParse(withoutPercent, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                return result;

            // Accept older or hand-edited settings values such as:
            // Complete=true, Complete=yes, Complete=completed, or Complete=100 completed.
            if (ParseBool(trimmed) ||
                string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "completed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "complete", StringComparison.OrdinalIgnoreCase))
            {
                return 100.0;
            }

            string[] tokens = trimmed.Split(new[] { ' ', '\t', '%', ';', ',' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (string token in tokens)
            {
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                    return result;
            }

            return 0.0;
        }

        private static string FormatDouble(double value)
            => Math.Max(0, Math.Min(100, value)).ToString("0.###############", CultureInfo.InvariantCulture);

        private static string FormatToday()
            => DateTime.Now.ToString("dddd, MMMM d, yyyy", CultureInfo.InvariantCulture);

        private static string NormalizeInitials(string? value)
            => NormalizeSingleLine(value).ToUpperInvariant();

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

        private static bool IsSectionHeader(string value)
            => value.Length >= 3 && value[0] == '[' && value[value.Length - 1] == ']';

        private static string GetSectionName(string header)
            => header.Substring(1, header.Length - 2).Trim();

        /// <summary>
        /// Finds the recorder's settings file for this ACQ. Exact names are checked
        /// in the ACQ folder and its parent first, then both folders are searched for
        /// a matching "*_Settings*" file.
        ///
        /// This runs while the application starts, and the settings file is not
        /// needed to review a recording, so a failed lookup must never stop startup.
        /// A folder that cannot be searched (for example, a network-share parent the
        /// user has no permission to list) is skipped, and when nothing is found the
        /// default "{base}_Settings" path beside the ACQ is used. If a settings file
        /// does exist in a folder that could not be searched, it is not updated; a
        /// new file is created beside the ACQ the first time review status is saved.
        /// </summary>
        private static string ResolveSettingsPath(string acqPath)
        {
            // These Path calls only parse the string and do not touch the disk.
            string folder = Path.GetDirectoryName(acqPath) ?? string.Empty;
            string rawFileName = Path.GetFileNameWithoutExtension(acqPath);
            string baseFileName = GetBaseAcqName(acqPath);

            // Default save target for a brand-new file, and the fallback whenever
            // the lookup below cannot find or reach an existing file.
            string defaultSettingsPath = Path.Combine(folder, $"{baseFileName}_Settings");

            try
            {
                string? parentFolder = TryGetParentFolder(folder);

                List<string> candidatePaths = new List<string>();
                AddSettingsCandidates(candidatePaths, folder, baseFileName);
                AddSettingsCandidates(candidatePaths, folder, rawFileName);

                // Some data exports put the settings file one folder above the ACQ.
                if (!string.IsNullOrWhiteSpace(parentFolder))
                {
                    AddSettingsCandidates(candidatePaths, parentFolder, baseFileName);
                    AddSettingsCandidates(candidatePaths, parentFolder, rawFileName);
                }

                // File.Exists returns false, rather than throwing, when the file
                // or its folder cannot be accessed.
                foreach (string candidate in candidatePaths.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(candidate))
                        return candidate;
                }

                List<string> searchFolders = new List<string>();
                if (!string.IsNullOrWhiteSpace(folder))
                    searchFolders.Add(folder);
                if (!string.IsNullOrWhiteSpace(parentFolder))
                    searchFolders.Add(parentFolder);

                // Each folder is searched independently, so a parent folder that
                // cannot be listed does not prevent a match in the ACQ folder.
                foreach (string searchFolder in searchFolders.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string? matchingPath = FindSettingsFileInFolder(
                        searchFolder,
                        baseFileName,
                        rawFileName);

                    if (!string.IsNullOrWhiteSpace(matchingPath))
                        return matchingPath;
                }
            }
            catch (Exception ex) when (IsFileSystemLookupException(ex))
            {
                // Defensive only: expected failures are handled per folder above.
                Trace.TraceWarning(
                    $"Could not look up the review settings file for '{acqPath}'. " +
                    $"Using '{defaultSettingsPath}'. {ex.Message}");
            }

            return defaultSettingsPath;
        }

        private static string? TryGetParentFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                return null;

            try
            {
                return Directory.GetParent(folder)?.FullName;
            }
            catch (Exception ex) when (IsFileSystemLookupException(ex))
            {
                Trace.TraceWarning(
                    $"Could not resolve the parent of '{folder}' while looking for a review settings file: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Searches one folder for a settings file. Returns null when nothing matches
        /// or when the folder cannot be listed.
        /// </summary>
        private static string? FindSettingsFileInFolder(
            string searchFolder,
            string baseFileName,
            string rawFileName)
        {
            try
            {
                if (!Directory.Exists(searchFolder))
                    return null;

                // EnumerateFiles is lazy and can also throw while iterating (for
                // example, when a network share disconnects), so the whole query,
                // including FirstOrDefault, stays inside this try block.
                return Directory
                    .EnumerateFiles(searchFolder, "*_Settings*")
                    .Where(path => IsLikelySettingsFile(path, baseFileName, rawFileName))
                    .OrderBy(path => Path.GetFileName(path).Length)
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (IsFileSystemLookupException(ex))
            {
                Trace.TraceWarning(
                    $"Skipped '{searchFolder}' while looking for a review settings file: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Failures a directory lookup can raise for reasons outside the application:
        /// permissions, disconnected or slow network shares, and unusual paths.
        /// IOException also covers DirectoryNotFoundException and PathTooLongException.
        /// </summary>
        private static bool IsFileSystemLookupException(Exception ex)
            => ex is IOException ||
               ex is UnauthorizedAccessException ||
               ex is System.Security.SecurityException ||
               ex is ArgumentException ||
               ex is NotSupportedException;

        private static void AddSettingsCandidates(List<string> candidates, string folder, string fileStem)
        {
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(fileStem))
                return;

            string path = Path.Combine(folder, $"{fileStem}_Settings");
            candidates.Add(path);
            candidates.Add(path + ".txt");
            candidates.Add(path + ".ini");
        }

        private static bool IsLikelySettingsFile(string path, string baseFileName, string rawFileName)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            return name.StartsWith(baseFileName + "_Settings", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(rawFileName + "_Settings", StringComparison.OrdinalIgnoreCase);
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
