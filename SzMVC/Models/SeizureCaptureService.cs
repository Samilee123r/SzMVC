/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class manages seizure capture and storage for EEG recordings. It provides functionality 
/// to save seizure events, load existing seizure records, and delete seizures. The service 
/// interacts with ACQ files to extract relevant data and generates associated DAT and video 
/// snippets for each seizure event. It also maintains a 
/// summary of all seizures in a dedicated summary file.
///
/// </summary>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SzMVC.Models
{
    public sealed class SeizureCaptureService
    {
        private const string DebugSummaryHeader =
            "File\tAnimal ID\tSeizure Number\tStart Second\tEnd Second\tDuration Seconds\tSeizure Type\tNotes\tSnippet File\tDAT File\tDAT Status\tVideo File\tVideo Status";
        private const int FinalSummaryFieldCount = 8;

        private readonly AcqReader _acqReader;
        private readonly object _acqReadLock;
        private readonly SemaphoreSlim _sessionOperationGate = new(1, 1);

        // Highest seizure number observed for each animal while loading the
        // summary. Save allocation never trusts this cache; it rescans the
        // on-disk summary while holding the cross-process writer lock.
        private readonly Dictionary<string, int> _seizureCounts =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public sealed class ExistingSeizureRecord
        {
            public int ChannelNumber { get; }
            public string AnimalId { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }

            public ExistingSeizureRecord(
                int channelNumber,
                string animalId,
                int startSecond,
                int endSecond)
            {
                ChannelNumber = channelNumber;
                AnimalId = animalId ?? string.Empty;
                StartSecond = startSecond;
                EndSecond = endSecond;
            }
        }

        public sealed class SavedSeizureRecord
        {
            public int SummaryLineIndex { get; }
            public string RawSummaryLine { get; }
            public string FileName { get; }
            public int ChannelNumber { get; }
            public string AnimalId { get; }
            public int SeizureNumber { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }
            public int DurationSeconds { get; }
            public string SeizureType { get; }
            public string Notes { get; }
            public string SnippetFile { get; }
            public string DatFile { get; }
            public string DatStatus { get; }
            public string VideoFile { get; }
            public string VideoStatus { get; }

            public SavedSeizureRecord(
                int summaryLineIndex,
                string rawSummaryLine,
                string fileName,
                int channelNumber,
                string animalId,
                int seizureNumber,
                int startSecond,
                int endSecond,
                int durationSeconds,
                string seizureType,
                string notes,
                string snippetFile,
                string datFile,
                string datStatus,
                string videoFile,
                string videoStatus)
            {
                SummaryLineIndex = summaryLineIndex;
                RawSummaryLine = rawSummaryLine ?? string.Empty;
                FileName = fileName ?? string.Empty;
                ChannelNumber = channelNumber;
                AnimalId = animalId ?? string.Empty;
                SeizureNumber = seizureNumber;
                StartSecond = startSecond;
                EndSecond = endSecond;
                DurationSeconds = durationSeconds;
                SeizureType = seizureType ?? string.Empty;
                Notes = notes ?? string.Empty;
                SnippetFile = snippetFile ?? string.Empty;
                DatFile = datFile ?? string.Empty;
                DatStatus = datStatus ?? string.Empty;
                VideoFile = videoFile ?? string.Empty;
                VideoStatus = videoStatus ?? string.Empty;
            }
        }

        /// <summary>
        /// One seizure selection made during secondary review. These are held
        /// in memory only and are never written to the primary summary file.
        /// </summary>
        public sealed class ReviewComparisonPoint
        {
            public int ChannelNumber { get; }
            public string AnimalId { get; }
            public int SeizureNumber { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }
            public string SeizureType { get; }
            public string Notes { get; }

            public ReviewComparisonPoint(
                int channelNumber,
                string animalId,
                int startSecond,
                int endSecond,
                int seizureNumber = 0,
                string seizureType = "",
                string notes = "")
            {
                ChannelNumber = channelNumber;
                AnimalId = animalId ?? string.Empty;
                SeizureNumber = Math.Max(0, seizureNumber);
                StartSecond = Math.Min(startSecond, endSecond);
                EndSecond = Math.Max(startSecond, endSecond);
                SeizureType = seizureType ?? string.Empty;
                Notes = notes ?? string.Empty;
            }

            public int MiddleSecond =>
                StartSecond +
                Math.Max(0, EndSecond - StartSecond) / 2;
        }

        public sealed class SaveSeizureResult
        {
            public string SummaryPath { get; }

            // Keep the existing property available to older view code. It now
            // points to the recording-level summary rather than an individual
            // seizure text file, because those files are no longer created.
            public string TextSnippetPath => SummaryPath;
            public string DatSnippetPath { get; }
            public bool DatSnippetSaved { get; }
            public string DatErrorMessage { get; }
            public string VideoSnippetPath { get; }
            public bool VideoSnippetSaved { get; }
            public string VideoErrorMessage { get; }

            public SaveSeizureResult(
                string summaryPath,
                string datSnippetPath,
                bool datSnippetSaved,
                string datErrorMessage,
                string videoSnippetPath,
                bool videoSnippetSaved,
                string videoErrorMessage)
            {
                SummaryPath = summaryPath ?? throw new ArgumentNullException(nameof(summaryPath));
                DatSnippetPath = datSnippetPath ?? throw new ArgumentNullException(nameof(datSnippetPath));
                DatSnippetSaved = datSnippetSaved;
                DatErrorMessage = datErrorMessage ?? string.Empty;
                VideoSnippetPath = videoSnippetPath ?? throw new ArgumentNullException(nameof(videoSnippetPath));
                VideoSnippetSaved = videoSnippetSaved;
                VideoErrorMessage = videoErrorMessage ?? string.Empty;
            }
        }

        public sealed class DeleteSeizuresResult
        {
            public int RequestedCount { get; }
            public int DeletedCount { get; }
            public IReadOnlyList<string> Errors { get; }
            public bool Succeeded => DeletedCount == RequestedCount && Errors.Count == 0;

            public DeleteSeizuresResult(int requestedCount, int deletedCount, IReadOnlyList<string> errors)
            {
                RequestedCount = requestedCount;
                DeletedCount = deletedCount;
                Errors = errors ?? Array.Empty<string>();
            }
        }

        private sealed class StagedFile
        {
            public string OriginalPath { get; }
            public string TemporaryPath { get; }

            public StagedFile(string originalPath, string temporaryPath)
            {
                OriginalPath = originalPath;
                TemporaryPath = temporaryPath;
            }
        }

        private sealed class RenumberedSeizure
        {
            public SavedSeizureRecord OriginalRecord { get; }
            public int NewSeizureNumber { get; }
            public string SnippetFile { get; }
            public string DatFile { get; }
            public string VideoFile { get; }

            public RenumberedSeizure(
                SavedSeizureRecord originalRecord,
                int newSeizureNumber,
                string snippetFile,
                string datFile,
                string videoFile)
            {
                OriginalRecord = originalRecord;
                NewSeizureNumber = newSeizureNumber;
                SnippetFile = snippetFile ?? string.Empty;
                DatFile = datFile ?? string.Empty;
                VideoFile = videoFile ?? string.Empty;
            }
        }

        private sealed class RenamedFile
        {
            public string OriginalPath { get; }
            public string TemporaryPath { get; }
            public string NewPath { get; }
            public byte[]? OriginalTextContents { get; }
            public bool WasCommittedToNewPath { get; set; }

            public RenamedFile(
                string originalPath,
                string temporaryPath,
                string newPath,
                byte[]? originalTextContents)
            {
                OriginalPath = originalPath;
                TemporaryPath = temporaryPath;
                NewPath = newPath;
                OriginalTextContents = originalTextContents;
            }
        }

        private sealed class SeizureFileAllocation : IDisposable
        {
            private FileStream? _datReservationStream;
            private bool _keepDatFile;
            private bool _datReservationFinalized;

            public int SeizureNumber { get; }
            public string DatFileName { get; }
            public string DatPath { get; }
            public string VideoFileName { get; }
            public string VideoPath { get; }

            public Stream DatOutputStream => _datReservationStream ??
                throw new ObjectDisposedException(
                    nameof(SeizureFileAllocation),
                    "The reserved DAT output stream is no longer available.");

            public SeizureFileAllocation(
                int seizureNumber,
                string datFileName,
                string datPath,
                string videoFileName,
                string videoPath,
                FileStream datReservationStream)
            {
                SeizureNumber = seizureNumber;
                DatFileName = datFileName;
                DatPath = datPath;
                VideoFileName = videoFileName;
                VideoPath = videoPath;
                _datReservationStream = datReservationStream ??
                    throw new ArgumentNullException(nameof(datReservationStream));
            }

            public void CommitDatFile()
            {
                FileStream reservation = _datReservationStream ??
                    throw new ObjectDisposedException(nameof(SeizureFileAllocation));

                reservation.Flush(flushToDisk: true);
                reservation.Dispose();
                _datReservationStream = null;
                _keepDatFile = true;
                _datReservationFinalized = true;
            }

            public void AbandonDatFile()
            {
                if (_datReservationFinalized)
                    return;

                FileStream? reservation = _datReservationStream;
                _datReservationStream = null;
                _datReservationFinalized = true;

                try
                {
                    reservation?.Dispose();
                }
                catch
                {
                    // Preserve the original export or summary error.
                }

                try
                {
                    if (!_keepDatFile && File.Exists(DatPath))
                        File.Delete(DatPath);
                }
                catch
                {
                    // Preserve the original export error. A zero-length or
                    // partial reservation is never treated as saved.
                }
            }

            public void Dispose()
            {
                if (!_datReservationFinalized)
                    AbandonDatFile();
            }
        }

        public SeizureCaptureService(AcqReader acqReader, object? acqReadLock = null)
        {
            _acqReader = acqReader ?? throw new ArgumentNullException(nameof(acqReader));
            _acqReadLock = acqReadLock ?? new object();
        }

        public async Task<SaveSeizureResult> SaveSeizureAsync(
            int channelIndex,
            int startSecond,
            int endSecond,
            string seizureType,
            string notes)
        {
            await _sessionOperationGate.WaitAsync().ConfigureAwait(false);

            try
            {
                // WaitAsync commonly completes synchronously when no other save
                // is active. Invoke the whole core on the thread pool so its
                // synchronous prefix (directory creation, cross-process lock
                // retries, allocation, and summary scanning) can never run on
                // the WPF dispatcher thread.
                return await Task.Run(() =>
                        SaveSeizureCoreAsync(
                            channelIndex,
                            startSecond,
                            endSecond,
                            seizureType,
                            notes))
                    .ConfigureAwait(false);
            }
            finally
            {
                _sessionOperationGate.Release();
            }
        }

        private async Task<SaveSeizureResult> SaveSeizureCoreAsync(
            int channelIndex,
            int startSecond,
            int endSecond,
            string seizureType,
            string notes)
        {
            string sourceAcqPath;
            string animalId;

            lock (_acqReadLock)
            {
                EnsureOpen();
                sourceAcqPath = _acqReader.filePath;
                animalId = EegLabel.Resolve(_acqReader.channelLabels, channelIndex);
            }

            int trueStart = Math.Min(startSecond, endSecond);
            int trueEnd = Math.Max(startSecond, endSecond);
            int lengthSeconds = trueEnd - trueStart;

            if (lengthSeconds <= 0)
                throw new InvalidOperationException("Seizure length must be greater than 0 seconds.");

            string normalizedSeizureType = NormalizeSingleLine(seizureType);
            string normalizedNotes = NormalizeSingleLine(notes);

            if (string.IsNullOrWhiteSpace(normalizedSeizureType))
                throw new InvalidOperationException("A seizure type must be selected before saving.");

            string sourceAcqFolder = Path.GetDirectoryName(sourceAcqPath) ?? string.Empty;
            string seizureFolder = Path.Combine(sourceAcqFolder, "Seizure");
            Directory.CreateDirectory(seizureFolder);

            string baseFileName = GetBaseAcqName(sourceAcqPath);
            string summaryPath = Path.Combine(
                seizureFolder,
                $"{baseFileName}.txt");

            // FileShare.None is a cross-process lock on Windows and on SMB
            // shares. Keep it for the complete transaction so a second SzMVC
            // instance cannot allocate from an in-between summary/export state.
            using FileStream recordingWriterLock = AcquireRecordingWriterLock(
                seizureFolder,
                baseFileName);

            using SeizureFileAllocation allocation = GetNextSeizureFileAllocation(
                summaryPath,
                seizureFolder,
                baseFileName,
                animalId,
                channelIndex);

            int seizureNumber = allocation.SeizureNumber;
            int channelNumber = channelIndex + 1;
            string datSnippetFileName = allocation.DatFileName;
            string datSnippetPath = allocation.DatPath;
            string videoSnippetFileName = allocation.VideoFileName;
            string videoSnippetPath = allocation.VideoPath;

            // The recording-level summary is the authoritative deliverable.
            // Commit it before starting either potentially slow artifact export.
            // If the summary is locked or unwritable, no DAT or MP4 is retained.
            try
            {
                await AppendSummaryFileAsync(
                        summaryPath,
                        channelNumber,
                        animalId,
                        seizureNumber,
                        trueStart,
                        trueEnd,
                        lengthSeconds,
                        normalizedNotes,
                        datSnippetFileName,
                        normalizedSeizureType)
                    .ConfigureAwait(false);

                _seizureCounts[animalId] = seizureNumber;
            }
            catch
            {
                // The write may have failed during its final flush/replace.
                // Force the next attempt to rescan the summary rather than
                // trusting an in-memory number that was never confirmed.
                _seizureCounts.Remove(animalId);
                throw;
            }

            bool datSnippetSaved = false;
            string datErrorMessage = string.Empty;

            try
            {
                await Task.Run(() =>
                {
                    lock (_acqReadLock)
                    {
                        if (!_acqReader.isOpen ||
                            !string.Equals(
                                _acqReader.filePath,
                                sourceAcqPath,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                "The open ACQ recording changed before the seizure data was exported.");
                        }

                        _acqReader.dumpChannelToStream(
                            allocation.DatOutputStream,
                            channelIndex,
                            trueStart,
                            lengthSeconds);
                    }
                })
                    .ConfigureAwait(false);

                allocation.CommitDatFile();
                datSnippetSaved = IsNonEmptyFile(datSnippetPath);
            }
            catch (Exception ex)
            {
                allocation.AbandonDatFile();
                datErrorMessage = NormalizeSingleLine(ex.Message);
            }

            bool videoSnippetSaved = false;
            string videoErrorMessage = string.Empty;

            try
            {
                await VideoSnippetExportService.ExportSnippetAsync(
                        sourceAcqPath,
                        channelIndex,
                        trueStart,
                        trueEnd,
                        videoSnippetPath)
                    .ConfigureAwait(false);

                videoSnippetSaved = File.Exists(videoSnippetPath);
            }
            catch (Exception ex)
            {
                videoErrorMessage = NormalizeSingleLine(ex.Message);
            }

            return new SaveSeizureResult(
                summaryPath,
                datSnippetPath,
                datSnippetSaved,
                datErrorMessage,
                videoSnippetPath,
                videoSnippetSaved,
                videoErrorMessage);
        }

        /// <summary>
        /// Creates an empty recording-level seizure summary (Seizure\{base}.txt) if
        /// one does not exist yet. Called when a primary review starts with
        /// Reviewing checked, so the recording has a seizure file before the first
        /// seizure is marked. An existing summary is never modified.
        /// </summary>
        public string EnsureSummaryFileExists()
        {
            if (!_sessionOperationGate.Wait(0))
            {
                throw new InvalidOperationException(
                    "A seizure save or delete operation is already in progress.");
            }

            try
            {
                string seizureFolder;
                string baseFileName;

                lock (_acqReadLock)
                {
                    EnsureOpen();
                    seizureFolder = GetSeizureFolder();
                    baseFileName = GetBaseAcqName(_acqReader.filePath);
                }

                string summaryPath = Path.Combine(seizureFolder, $"{baseFileName}.txt");

                if (File.Exists(summaryPath))
                    return summaryPath;

                Directory.CreateDirectory(seizureFolder);

                // Same cross-process lock used by the save and delete paths.
                using FileStream recordingWriterLock =
                    AcquireRecordingWriterLock(seizureFolder, baseFileName);

                try
                {
                    // CreateNew never truncates. If another SzMVC instance created the
                    // file a moment ago, its contents are left untouched.
                    new FileStream(
                        summaryPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None).Dispose();
                }
                catch (IOException) when (File.Exists(summaryPath))
                {
                    // Already created by another writer.
                }

                return summaryPath;
            }
            finally
            {
                _sessionOperationGate.Release();
            }
        }

        public IReadOnlyList<SavedSeizureRecord> LoadSavedSeizureRecords()
        {
            if (!_sessionOperationGate.Wait(0))
            {
                throw new InvalidOperationException(
                    "A seizure save or delete operation is already in progress.");
            }

            try
            {
                lock (_acqReadLock)
                    return LoadSavedSeizureRecordsCore();
            }
            finally
            {
                _sessionOperationGate.Release();
            }
        }

        private IReadOnlyList<SavedSeizureRecord> LoadSavedSeizureRecordsCore()
        {
            EnsureOpen();
            _seizureCounts.Clear();

            TryDeleteStaleRecordingWriterLock(
                GetSeizureFolder(),
                GetBaseAcqName(_acqReader.filePath));

            string summaryPath = GetSummaryPath();
            if (!File.Exists(summaryPath))
                return Array.Empty<SavedSeizureRecord>();

            UpgradeSummaryFileIfNeeded(summaryPath);

            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            string[] lines = ReadAllLinesShared(summaryPath);
            List<SavedSeizureRecord> records = new();

            for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                if (!TryParseSummaryLine(lines[lineIndex], lineIndex, out SavedSeizureRecord? record) || record == null)
                    continue;

                if (!string.Equals(record.FileName, baseFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                records.Add(record);

                if (_seizureCounts.TryGetValue(record.AnimalId, out int currentMax))
                    _seizureCounts[record.AnimalId] = Math.Max(currentMax, record.SeizureNumber);
                else
                    _seizureCounts[record.AnimalId] = record.SeizureNumber;
            }

            return records;
        }

        public IReadOnlyList<ExistingSeizureRecord> LoadExistingSeizures()
        {
            return LoadSavedSeizureRecords()
                .Select(record => new ExistingSeizureRecord(
                    record.ChannelNumber,
                    record.AnimalId,
                    record.StartSecond,
                    record.EndSecond))
                .ToArray();
        }

        public DeleteSeizuresResult DeleteSeizures(IReadOnlyCollection<SavedSeizureRecord> requestedRecords)
        {
            if (!_sessionOperationGate.Wait(0))
            {
                return new DeleteSeizuresResult(
                    requestedRecords?.Count ?? 0,
                    0,
                    new[] { "A seizure save or delete operation is already in progress." });
            }

            try
            {
                lock (_acqReadLock)
                    return DeleteSeizuresCore(requestedRecords);
            }
            finally
            {
                _sessionOperationGate.Release();
            }
        }

        private DeleteSeizuresResult DeleteSeizuresCore(
            IReadOnlyCollection<SavedSeizureRecord> requestedRecords)
        {
            EnsureOpen();

            if (requestedRecords == null || requestedRecords.Count == 0)
                return new DeleteSeizuresResult(0, 0, Array.Empty<string>());

            string seizureFolder = GetSeizureFolder();
            Directory.CreateDirectory(seizureFolder);

            using FileStream recordingWriterLock = AcquireRecordingWriterLock(
                seizureFolder,
                GetBaseAcqName(_acqReader.filePath));

            string summaryPath = GetSummaryPath();
            if (!File.Exists(summaryPath))
            {
                return new DeleteSeizuresResult(
                    requestedRecords.Count,
                    0,
                    new[] { $"The seizure summary file was not found: {summaryPath}" });
            }

            string[] originalLines = ReadAllLinesShared(summaryPath);
            HashSet<int> removableLineIndexes = new();
            List<StagedFile> deletedFileStages = new();
            List<string> errors = new();

            foreach (SavedSeizureRecord record in requestedRecords
                         .Where(record => record != null)
                         .GroupBy(record => record.SummaryLineIndex)
                         .Select(group => group.First()))
            {
                int actualLineIndex = FindCurrentSummaryLineIndex(originalLines, record);

                if (actualLineIndex < 0)
                {
                    errors.Add($"Could not find seizure {record.SeizureNumber} for {record.AnimalId} in the summary file.");
                    continue;
                }

                try
                {
                    List<StagedFile> stagedForRecord = StageAssociatedFiles(seizureFolder, record);
                    deletedFileStages.AddRange(stagedForRecord);
                    removableLineIndexes.Add(actualLineIndex);
                }
                catch (Exception ex)
                {
                    errors.Add(
                        $"Could not prepare seizure {record.SeizureNumber} for {record.AnimalId} for deletion: " +
                        NormalizeSingleLine(ex.Message));
                }
            }

            if (removableLineIndexes.Count == 0)
            {
                _seizureCounts.Clear();
                return new DeleteSeizuresResult(requestedRecords.Count, 0, errors);
            }

            List<RenumberedSeizure> renumberedSeizures =
                BuildRenumberedSeizures(originalLines, removableLineIndexes);

            List<RenamedFile> renamedFiles = new();

            try
            {
                // Stage every file that needs a new number before moving any of
                // them to their final names. This avoids collisions such as
                // sz3 -> sz2 while the old sz2 file still exists.
                renamedFiles = StageRenumberedFiles(seizureFolder, renumberedSeizures);
                CommitRenumberedFiles(renamedFiles);

                // Older sessions may still contain individual seizure text files.
                // Update only files that already existed; never create new ones.
                RewriteExistingRenumberedIndividualTextFiles(
                    seizureFolder,
                    renumberedSeizures,
                    renamedFiles);

                List<string> rewrittenSummary = BuildRenumberedSummaryLines(
                    originalLines,
                    removableLineIndexes,
                    renumberedSeizures);

                WriteAllLinesAtomically(summaryPath, rewrittenSummary);
            }
            catch (Exception ex)
            {
                RollBackRenumberedFiles(renamedFiles);
                RollBackStagedFiles(deletedFileStages);
                errors.Add(
                    "Could not renumber the remaining seizures after deletion: " +
                    NormalizeSingleLine(ex.Message));
                _seizureCounts.Clear();

                return new DeleteSeizuresResult(
                    requestedRecords.Count,
                    0,
                    errors);
            }

            // The summary and all remaining files are now committed with their
            // new numbers. Permanently remove the files belonging to deletions.
            foreach (StagedFile stagedFile in deletedFileStages)
            {
                try
                {
                    if (File.Exists(stagedFile.TemporaryPath))
                        File.Delete(stagedFile.TemporaryPath);
                }
                catch (Exception ex)
                {
                    errors.Add(
                        "The seizure was deleted and numbering was updated, but a staged " +
                        $"file could not be removed: {Path.GetFileName(stagedFile.OriginalPath)} " +
                        $"({NormalizeSingleLine(ex.Message)})");
                }
            }

            _seizureCounts.Clear();

            return new DeleteSeizuresResult(
                requestedRecords.Count,
                removableLineIndexes.Count,
                errors);
        }


        private List<RenumberedSeizure> BuildRenumberedSeizures(
            string[] originalLines,
            HashSet<int> removableLineIndexes)
        {
            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            Dictionary<string, int> countByAnimal =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            List<RenumberedSeizure> result = new();

            for (int lineIndex = 0; lineIndex < originalLines.Length; lineIndex++)
            {
                if (removableLineIndexes.Contains(lineIndex))
                    continue;

                if (!TryParseSummaryLine(
                        originalLines[lineIndex],
                        lineIndex,
                        out SavedSeizureRecord? record) ||
                    record == null)
                {
                    continue;
                }

                if (!string.Equals(
                        record.FileName,
                        baseFileName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                countByAnimal.TryGetValue(record.AnimalId, out int currentCount);
                int newNumber = currentCount + 1;
                countByAnimal[record.AnimalId] = newNumber;

                string snippetFile = string.IsNullOrWhiteSpace(record.SnippetFile)
                    ? string.Empty
                    : $"{baseFileName}_{record.AnimalId}_sz{newNumber}.txt";

                string videoFile = string.IsNullOrWhiteSpace(record.VideoFile)
                    ? string.Empty
                    : $"{baseFileName}_{record.AnimalId}_sz{newNumber}.mp4";

                string datFile = record.DatFile;
                int channelIndex = ResolveSavedChannelIndex(record);

                if (!string.IsNullOrWhiteSpace(record.DatFile) && channelIndex >= 0)
                    datFile = $"{baseFileName}_{channelIndex:D3}_S{newNumber}.dat";

                result.Add(new RenumberedSeizure(
                    record,
                    newNumber,
                    snippetFile,
                    datFile,
                    videoFile));
            }

            return result;
        }

        private List<RenamedFile> StageRenumberedFiles(
            string seizureFolder,
            IReadOnlyList<RenumberedSeizure> renumberedSeizures)
        {
            List<RenamedFile> staged = new();
            HashSet<string> stagedSourcePaths =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (RenumberedSeizure renumbered in renumberedSeizures)
                {
                    SavedSeizureRecord record = renumbered.OriginalRecord;

                    if (record.SeizureNumber == renumbered.NewSeizureNumber)
                        continue;

                    StageOneRenumberedFile(
                        seizureFolder,
                        GetExistingAssociatedPath(
                            seizureFolder,
                            record.SnippetFile,
                            $"{record.FileName}_{record.AnimalId}_sz{record.SeizureNumber}.txt"),
                        renumbered.SnippetFile,
                        stagedSourcePaths,
                        staged);

                    int channelIndex = ResolveSavedChannelIndex(record);

                    string fallbackDatFile = channelIndex >= 0
                        ? $"{record.FileName}_{channelIndex:D3}_S{record.SeizureNumber}.dat"
                        : string.Empty;

                    string legacyDatFile = channelIndex >= 0
                        ? $"{record.FileName}_{channelIndex + 1}_S{record.SeizureNumber}.dat"
                        : string.Empty;

                    StageOneRenumberedFile(
                        seizureFolder,
                        GetExistingAssociatedPath(
                            seizureFolder,
                            record.DatFile,
                            fallbackDatFile,
                            legacyDatFile),
                        renumbered.DatFile,
                        stagedSourcePaths,
                        staged);

                    StageOneRenumberedFile(
                        seizureFolder,
                        GetExistingAssociatedPath(
                            seizureFolder,
                            record.VideoFile,
                            $"{record.FileName}_{record.AnimalId}_sz{record.SeizureNumber}.mp4"),
                        renumbered.VideoFile,
                        stagedSourcePaths,
                        staged);
                }

                return staged;
            }
            catch
            {
                RollBackRenumberedFiles(staged);
                throw;
            }
        }

        private static string? GetExistingAssociatedPath(
            string seizureFolder,
            params string[] candidateNames)
        {
            foreach (string candidateName in candidateNames)
            {
                string? path = ResolveSafeAssociatedPath(seizureFolder, candidateName);
                if (path != null && File.Exists(path))
                    return path;
            }

            return null;
        }

        private static void StageOneRenumberedFile(
            string seizureFolder,
            string? sourcePath,
            string newFileName,
            ISet<string> stagedSourcePaths,
            ICollection<RenamedFile> staged)
        {
            if (sourcePath == null || string.IsNullOrWhiteSpace(newFileName))
                return;

            if (!stagedSourcePaths.Add(sourcePath))
                return;

            string? newPath = ResolveSafeAssociatedPath(seizureFolder, newFileName);
            if (newPath == null)
                throw new InvalidOperationException($"Unsafe renumber target: {newFileName}");

            if (string.Equals(sourcePath, newPath, StringComparison.OrdinalIgnoreCase))
                return;

            byte[]? originalTextContents =
                string.Equals(Path.GetExtension(sourcePath), ".txt", StringComparison.OrdinalIgnoreCase)
                    ? File.ReadAllBytes(sourcePath)
                    : null;

            string temporaryPath =
                sourcePath + ".renumber." + Guid.NewGuid().ToString("N");

            File.Move(sourcePath, temporaryPath);
            staged.Add(new RenamedFile(
                sourcePath,
                temporaryPath,
                newPath,
                originalTextContents));
        }

        private static void CommitRenumberedFiles(IReadOnlyList<RenamedFile> renamedFiles)
        {
            foreach (RenamedFile renamedFile in renamedFiles)
            {
                if (File.Exists(renamedFile.NewPath))
                {
                    throw new IOException(
                        $"Cannot renumber because the target file already exists: " +
                        Path.GetFileName(renamedFile.NewPath));
                }
            }

            foreach (RenamedFile renamedFile in renamedFiles)
            {
                File.Move(renamedFile.TemporaryPath, renamedFile.NewPath);
                renamedFile.WasCommittedToNewPath = true;
            }
        }

        private static void RewriteExistingRenumberedIndividualTextFiles(
            string seizureFolder,
            IReadOnlyList<RenumberedSeizure> renumberedSeizures,
            IReadOnlyList<RenamedFile> renamedFiles)
        {
            HashSet<string> movedTextTargets = new HashSet<string>(
                renamedFiles
                    .Where(file => file.OriginalTextContents != null)
                    .Select(file => file.NewPath),
                StringComparer.OrdinalIgnoreCase);

            foreach (RenumberedSeizure renumbered in renumberedSeizures)
            {
                SavedSeizureRecord record = renumbered.OriginalRecord;

                if (record.SeizureNumber == renumbered.NewSeizureNumber ||
                    string.IsNullOrWhiteSpace(renumbered.SnippetFile))
                {
                    continue;
                }

                string? snippetPath = ResolveSafeAssociatedPath(
                    seizureFolder,
                    renumbered.SnippetFile);

                if (snippetPath == null)
                    throw new InvalidOperationException(
                        $"Unsafe seizure text target: {renumbered.SnippetFile}");

                if (!movedTextTargets.Contains(snippetPath))
                    continue;

                WriteIndividualSeizureFile(
                    snippetPath,
                    record.FileName,
                    record.AnimalId,
                    renumbered.NewSeizureNumber,
                    record.StartSecond,
                    record.EndSecond,
                    record.DurationSeconds,
                    record.SeizureType,
                    record.Notes,
                    renumbered.DatFile,
                    record.DatStatus,
                    renumbered.VideoFile,
                    record.VideoStatus);
            }
        }

        private static List<string> BuildRenumberedSummaryLines(
            string[] originalLines,
            HashSet<int> removableLineIndexes,
            IReadOnlyList<RenumberedSeizure> renumberedSeizures)
        {
            Dictionary<int, RenumberedSeizure> byOriginalLineIndex =
                renumberedSeizures.ToDictionary(
                    item => item.OriginalRecord.SummaryLineIndex,
                    item => item);

            List<string> result = new List<string>();

            for (int lineIndex = 0; lineIndex < originalLines.Length; lineIndex++)
            {
                if (IsDebugSummaryHeader(originalLines[lineIndex]))
                    continue;

                if (removableLineIndexes.Contains(lineIndex))
                    continue;

                if (!byOriginalLineIndex.TryGetValue(
                        lineIndex,
                        out RenumberedSeizure? renumbered))
                {
                    result.Add(originalLines[lineIndex]);
                    continue;
                }

                SavedSeizureRecord record = renumbered.OriginalRecord;
                result.Add(BuildSummaryLine(
                    record.ChannelNumber,
                    record.AnimalId,
                    renumbered.NewSeizureNumber,
                    record.StartSecond,
                    record.EndSecond,
                    record.DurationSeconds,
                    record.Notes,
                    renumbered.DatFile,
                    record.SeizureType));
            }

            return result;
        }

        private static string BuildSummaryLine(
            int channelNumber,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds,
            string notes,
            string datSnippetFileName,
            string seizureType)
        {
            int middleSecond = startSecond + (Math.Max(0, endSecond - startSecond) / 2);
            string datFileStem = NormalizeSingleLine(
                Path.GetFileNameWithoutExtension(datSnippetFileName));
            string safeAnimalId = NormalizeSingleLine(
                EegLabel.Sanitize(animalId, channelNumber - 1));

            // The final summary is TSV rather than unquoted CSV. NormalizeSingleLine
            // removes tabs while preserving commas, so notes and seizure types round-trip
            // without changing the text or shifting subsequent fields.
            return string.Join(
                "\t",
                channelNumber.ToString(),
                safeAnimalId,
                seizureNumber.ToString(),
                FormatRecordingTime(middleSecond),
                durationSeconds.ToString(),
                NormalizeSingleLine(notes),
                datFileStem,
                NormalizeSingleLine(seizureType));
        }

        private static void RollBackRenumberedFiles(
            IEnumerable<RenamedFile> renamedFiles)
        {
            foreach (RenamedFile renamedFile in renamedFiles.Reverse())
            {
                try
                {
                    if (renamedFile.WasCommittedToNewPath &&
                        File.Exists(renamedFile.NewPath) &&
                        !File.Exists(renamedFile.OriginalPath))
                    {
                        File.Move(renamedFile.NewPath, renamedFile.OriginalPath);
                    }
                    else if (File.Exists(renamedFile.TemporaryPath) &&
                             !File.Exists(renamedFile.OriginalPath))
                    {
                        File.Move(renamedFile.TemporaryPath, renamedFile.OriginalPath);
                    }

                    if (renamedFile.OriginalTextContents != null &&
                        File.Exists(renamedFile.OriginalPath))
                    {
                        File.WriteAllBytes(
                            renamedFile.OriginalPath,
                            renamedFile.OriginalTextContents);
                    }
                }
                catch
                {
                    // Preserve the original exception while attempting all restores.
                }
            }
        }

        private static void WriteIndividualSeizureFile(
            string snippetPath,
            string baseFileName,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds,
            string seizureType,
            string notes,
            string datSnippetFileName,
            string datStatus,
            string videoSnippetFileName,
            string videoStatus)
        {
            // Legacy cleanup only: FileMode.Truncate requires the old text file
            // to exist and therefore cannot create a new individual seizure file.
            using FileStream stream = new FileStream(
                snippetPath,
                FileMode.Truncate,
                FileAccess.Write,
                FileShare.None);
            using StreamWriter writer = new StreamWriter(stream);

            writer.WriteLine($"File: {baseFileName}");
            writer.WriteLine($"Animal ID: {animalId}");
            writer.WriteLine($"Seizure Number: {seizureNumber}");
            writer.WriteLine($"Start Second: {startSecond}");
            writer.WriteLine($"End Second: {endSecond}");
            writer.WriteLine($"Duration Seconds: {durationSeconds}");
            writer.WriteLine($"Seizure Type: {seizureType}");
            writer.WriteLine($"Notes: {notes}");
            writer.WriteLine($"DAT Snippet File: {datSnippetFileName}");
            writer.WriteLine($"DAT Export Status: {datStatus}");
            writer.WriteLine($"Video Snippet File: {videoSnippetFileName}");
            writer.WriteLine($"Video Export Status: {videoStatus}");
        }

        private bool TryParseSummaryLine(
            string rawLine,
            int summaryLineIndex,
            out SavedSeizureRecord? record)
        {
            record = null;

            if (string.IsNullOrWhiteSpace(rawLine) || IsDebugSummaryHeader(rawLine))
                return false;

            if (rawLine.Contains('\t'))
            {
                return TryParseTabDelimitedSummaryLine(
                           rawLine,
                           summaryLineIndex,
                           out record) ||
                       TryParseDebugSummaryLine(
                           rawLine,
                           summaryLineIndex,
                           out record);
            }

            return TryParseFinalSummaryLine(rawLine, summaryLineIndex, out record);
        }

        private bool TryParseTabDelimitedSummaryLine(
            string rawLine,
            int summaryLineIndex,
            out SavedSeizureRecord? record)
        {
            record = null;

            string[] parts = rawLine.Split('\t');
            if (parts.Length != FinalSummaryFieldCount)
                return false;

            string GetPart(int index) => parts[index].Trim();

            if (!int.TryParse(GetPart(0), out int channelNumber) || channelNumber <= 0 ||
                !int.TryParse(GetPart(2), out int seizureNumber) || seizureNumber <= 0 ||
                !TryParseRecordingTime(GetPart(3), out int middleSecond) ||
                !int.TryParse(GetPart(4), out int durationSeconds) || durationSeconds <= 0)
            {
                return false;
            }

            return TryCreateFinalSummaryRecord(
                rawLine,
                summaryLineIndex,
                channelNumber,
                GetPart(1),
                seizureNumber,
                middleSecond,
                durationSeconds,
                GetPart(5),
                GetPart(6),
                GetPart(7),
                out record);
        }

        private bool TryParseFinalSummaryLine(
            string rawLine,
            int summaryLineIndex,
            out SavedSeizureRecord? record)
        {
            record = null;

            string[] parts = rawLine.Split(',');
            if (parts.Length < 8)
                return false;

            string GetPart(int index)
                => index >= 0 && index < parts.Length ? parts[index].Trim() : string.Empty;

            if (!int.TryParse(GetPart(0), out int channelNumber) || channelNumber <= 0)
                return false;

            // Older versions wrote animal IDs without CSV escaping. Find the
            // stable number/time/duration sequence so a legacy label containing
            // commas can still be recovered and counted.
            int timingIndex = -1;
            int seizureNumber = 0;
            int middleSecond = 0;
            int durationSeconds = 0;

            for (int index = 3; index <= parts.Length - 5; index++)
            {
                if (int.TryParse(GetPart(index - 1), out int candidateSeizureNumber) &&
                    candidateSeizureNumber > 0 &&
                    TryParseRecordingTime(GetPart(index), out int candidateMiddleSecond) &&
                    int.TryParse(GetPart(index + 1), out int candidateDurationSeconds) &&
                    candidateDurationSeconds > 0)
                {
                    timingIndex = index;
                    seizureNumber = candidateSeizureNumber;
                    middleSecond = candidateMiddleSecond;
                    durationSeconds = candidateDurationSeconds;
                    break;
                }
            }

            if (timingIndex < 0)
                return false;

            string rawAnimalId = string.Join(",", parts
                .Skip(1)
                .Take(timingIndex - 2)
                .Select(part => part.Trim()))
                .Trim();
            int datIndex = FindLegacyDatReferenceIndex(
                parts,
                timingIndex + 2,
                seizureNumber);

            if (datIndex < 0 || datIndex >= parts.Length - 1)
                return false;

            // Keep the characters around embedded commas exactly as they were
            // written. Older code inserted spaces here by trimming each piece and
            // rejoining it with ", ". Locate the generated DAT reference so legacy
            // seizure types containing commas can also be recovered.
            string notes = string.Join(",", parts
                .Skip(timingIndex + 2)
                .Take(datIndex - timingIndex - 2))
                .Trim();
            string datReference = GetPart(datIndex);
            string seizureType = string.Join(",", parts.Skip(datIndex + 1)).Trim();

            return TryCreateFinalSummaryRecord(
                rawLine,
                summaryLineIndex,
                channelNumber,
                rawAnimalId,
                seizureNumber,
                middleSecond,
                durationSeconds,
                notes,
                datReference,
                seizureType,
                out record);
        }

        private bool TryCreateFinalSummaryRecord(
            string rawLine,
            int summaryLineIndex,
            int channelNumber,
            string rawAnimalId,
            int seizureNumber,
            int middleSecond,
            int durationSeconds,
            string notes,
            string datReference,
            string seizureType,
            out SavedSeizureRecord? record)
        {
            record = null;

            if (string.IsNullOrWhiteSpace(datReference))
                return false;

            string animalId = EegLabel.Sanitize(rawAnimalId, channelNumber - 1);

            string datFile = Path.GetFileName(datReference);
            if (string.IsNullOrWhiteSpace(Path.GetExtension(datFile)))
                datFile += ".dat";

            string baseFileName = GetBaseFileNameFromDatReference(datReference);
            if (string.IsNullOrWhiteSpace(baseFileName))
                baseFileName = GetBaseAcqName(_acqReader.filePath);

            int startSecond = Math.Max(0, middleSecond - (durationSeconds / 2));
            int endSecond = startSecond + durationSeconds;
            string seizureFolder = GetSeizureFolder();
            string videoFile = $"{baseFileName}_{animalId}_sz{seizureNumber}.mp4";
            string legacyVideoFile = $"{baseFileName}_{rawAnimalId}_sz{seizureNumber}.mp4";
            string? legacyVideoPath = IsSafeLegacyFileNameComponent(rawAnimalId)
                ? ResolveSafeAssociatedPath(seizureFolder, legacyVideoFile)
                : null;

            if (!string.Equals(videoFile, legacyVideoFile, StringComparison.Ordinal) &&
                legacyVideoPath != null &&
                File.Exists(legacyVideoPath))
            {
                videoFile = legacyVideoFile;
            }

            string datStatus = IsNonEmptyFile(Path.Combine(seizureFolder, datFile))
                ? "Saved"
                : "Missing";
            string videoStatus = File.Exists(Path.Combine(seizureFolder, videoFile))
                ? "Saved"
                : "Missing";

            record = new SavedSeizureRecord(
                summaryLineIndex,
                rawLine,
                baseFileName,
                channelNumber,
                animalId,
                seizureNumber,
                startSecond,
                endSecond,
                durationSeconds,
                seizureType,
                notes,
                string.Empty,
                datFile,
                datStatus,
                videoFile,
                videoStatus);

            return true;
        }

        private static int FindLegacyDatReferenceIndex(
            IReadOnlyList<string> parts,
            int firstCandidateIndex,
            int seizureNumber)
        {
            // In the normal legacy row the DAT reference is second-to-last. Check
            // that position first, then search the remaining middle fields to
            // recover rows whose seizure type itself contained commas.
            int expectedIndex = parts.Count - 2;
            if (expectedIndex >= firstCandidateIndex &&
                IsDatReferenceForSeizure(parts[expectedIndex], seizureNumber))
            {
                return expectedIndex;
            }

            for (int index = firstCandidateIndex; index < parts.Count - 1; index++)
            {
                if (IsDatReferenceForSeizure(parts[index], seizureNumber))
                    return index;
            }

            // Preserve support for older/nonstandard DAT references that do not
            // follow the generated _<channel>_S<number> naming convention.
            return expectedIndex >= firstCandidateIndex
                ? expectedIndex
                : -1;
        }

        private static bool IsDatReferenceForSeizure(
            string value,
            int seizureNumber)
        {
            string stem = Path.GetFileNameWithoutExtension(value?.Trim() ?? string.Empty);
            int seizureSeparator = stem.LastIndexOf("_S", StringComparison.OrdinalIgnoreCase);

            return seizureSeparator > 0 &&
                   int.TryParse(stem.Substring(seizureSeparator + 2), out int parsedNumber) &&
                   parsedNumber == seizureNumber &&
                   GetChannelNumberFromDatReference(stem) > 0;
        }

        private bool TryParseDebugSummaryLine(
            string rawLine,
            int summaryLineIndex,
            out SavedSeizureRecord? record)
        {
            record = null;

            string[] parts = rawLine.Split('\t');
            if (parts.Length < 5)
                return false;

            string GetPart(int index)
                => index >= 0 && index < parts.Length ? parts[index].Trim() : string.Empty;

            if (!int.TryParse(GetPart(2), out int seizureNumber))
                seizureNumber = 0;

            if (!int.TryParse(GetPart(3), out int startSecond))
                return false;

            if (!int.TryParse(GetPart(4), out int endSecond))
                return false;

            int trueStart = Math.Min(startSecond, endSecond);
            int trueEnd = Math.Max(startSecond, endSecond);
            if (trueEnd <= trueStart)
                return false;

            int durationSeconds = trueEnd - trueStart;
            if (int.TryParse(GetPart(5), out int parsedDuration) && parsedDuration > 0)
                durationSeconds = parsedDuration;

            string seizureType;
            string notes;
            string snippetFile;
            string datFile;
            string datStatus;
            string videoFile;
            string videoStatus;

            // Legacy rows used column 6 as the snippet file and had no type/notes.
            if (parts.Length <= 7)
            {
                seizureType = string.Empty;
                notes = string.Empty;
                snippetFile = GetPart(6);
                datFile = string.Empty;
                datStatus = string.Empty;
                videoFile = string.Empty;
                videoStatus = string.Empty;
            }
            else
            {
                seizureType = GetPart(6);
                notes = GetPart(7);
                snippetFile = GetPart(8);
                datFile = GetPart(9);
                datStatus = GetPart(10);
                videoFile = GetPart(11);
                videoStatus = GetPart(12);
            }

            string rawAnimalId = GetPart(1);
            int channelNumber = GetChannelNumberFromDatReference(datFile);

            if (channelNumber <= 0)
            {
                int legacyChannelIndex = FindChannelIndexByAnimalId(rawAnimalId);
                if (legacyChannelIndex >= 0)
                    channelNumber = legacyChannelIndex + 1;
            }

            string animalId = EegLabel.Sanitize(
                rawAnimalId,
                channelNumber > 0 ? channelNumber - 1 : 0);

            record = new SavedSeizureRecord(
                summaryLineIndex,
                rawLine,
                GetPart(0),
                channelNumber,
                animalId,
                seizureNumber,
                trueStart,
                trueEnd,
                durationSeconds,
                seizureType,
                notes,
                snippetFile,
                datFile,
                datStatus,
                videoFile,
                videoStatus);

            return true;
        }

        private static bool IsDebugSummaryHeader(string value)
        {
            string trimmed = value?.Trim() ?? string.Empty;
            return string.Equals(trimmed, DebugSummaryHeader, StringComparison.Ordinal) ||
                   trimmed.StartsWith(
                       "File\tAnimal ID\tSeizure Number\t",
                       StringComparison.Ordinal);
        }

        private static bool TryParseRecordingTime(string value, out int totalSeconds)
        {
            totalSeconds = 0;
            string[] parts = (value ?? string.Empty).Trim().Split(':');

            if (parts.Length != 3 ||
                !int.TryParse(parts[0], out int hours) || hours < 0 ||
                !int.TryParse(parts[1], out int minutes) || minutes < 0 || minutes > 59 ||
                !int.TryParse(parts[2], out int seconds) || seconds < 0 || seconds > 59)
            {
                return false;
            }

            long calculatedSeconds = ((long)hours * 3600L) + (minutes * 60L) + seconds;
            if (calculatedSeconds > int.MaxValue)
                return false;

            totalSeconds = (int)calculatedSeconds;
            return true;
        }

        private static string FormatRecordingTime(int totalSeconds)
        {
            int safeSeconds = Math.Max(0, totalSeconds);
            int hours = safeSeconds / 3600;
            int minutes = (safeSeconds % 3600) / 60;
            int seconds = safeSeconds % 60;
            return $"{hours:D2}:{minutes:D2}:{seconds:D2}";
        }

        private static string GetBaseFileNameFromDatReference(string datReference)
        {
            string stem = Path.GetFileNameWithoutExtension(datReference ?? string.Empty);
            int seizureSeparator = stem.LastIndexOf("_S", StringComparison.OrdinalIgnoreCase);
            if (seizureSeparator <= 0)
                return string.Empty;

            int channelSeparator = stem.LastIndexOf('_', seizureSeparator - 1);
            return channelSeparator > 0
                ? stem.Substring(0, channelSeparator)
                : string.Empty;
        }

        private static int GetChannelNumberFromDatReference(string datReference)
        {
            string stem = Path.GetFileNameWithoutExtension(datReference ?? string.Empty);
            int seizureSeparator = stem.LastIndexOf("_S", StringComparison.OrdinalIgnoreCase);
            if (seizureSeparator <= 0)
                return 0;

            int channelSeparator = stem.LastIndexOf('_', seizureSeparator - 1);
            if (channelSeparator < 0)
                return 0;

            string channelText = stem.Substring(
                channelSeparator + 1,
                seizureSeparator - channelSeparator - 1);

            // The final DAT convention stores the zero-based channel index as
            // three digits, while the displayed channel is one based.
            return int.TryParse(channelText, out int channelIndex)
                ? channelIndex + 1
                : 0;
        }

        private static int FindCurrentSummaryLineIndex(string[] lines, SavedSeizureRecord record)
        {
            if (record.SummaryLineIndex >= 0 &&
                record.SummaryLineIndex < lines.Length &&
                string.Equals(lines[record.SummaryLineIndex], record.RawSummaryLine, StringComparison.Ordinal))
            {
                return record.SummaryLineIndex;
            }

            for (int index = 0; index < lines.Length; index++)
            {
                if (string.Equals(lines[index], record.RawSummaryLine, StringComparison.Ordinal))
                    return index;
            }

            return -1;
        }

        private List<StagedFile> StageAssociatedFiles(
            string seizureFolder,
            SavedSeizureRecord record)
        {
            List<string> candidateNames = GetAssociatedFileNames(record);
            List<StagedFile> staged = new();

            try
            {
                foreach (string candidateName in candidateNames)
                {
                    string? fullPath = ResolveSafeAssociatedPath(seizureFolder, candidateName);
                    if (fullPath == null || !File.Exists(fullPath))
                        continue;

                    string temporaryPath = fullPath + ".delete." + Guid.NewGuid().ToString("N");
                    File.Move(fullPath, temporaryPath);
                    staged.Add(new StagedFile(fullPath, temporaryPath));
                }

                return staged;
            }
            catch
            {
                RollBackStagedFiles(staged);
                throw;
            }
        }

        private List<string> GetAssociatedFileNames(SavedSeizureRecord record)
        {
            List<string> candidateNames = new();

            // Stage the video first because it is the file most likely to be
            // locked by LibVLC. If that fails, no DAT or text file is moved.
            AddCandidateName(candidateNames, record.VideoFile);
            AddCandidateName(candidateNames, record.DatFile);
            AddCandidateName(candidateNames, record.SnippetFile);

            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            AddCandidateName(candidateNames, $"{baseFileName}_{record.AnimalId}_sz{record.SeizureNumber}.mp4");

            int channelIndex = ResolveSavedChannelIndex(record);

            if (channelIndex >= 0)
            {
                AddCandidateName(candidateNames, $"{baseFileName}_{channelIndex:D3}_S{record.SeizureNumber}.dat");
                AddCandidateName(candidateNames, $"{baseFileName}_{channelIndex + 1}_S{record.SeizureNumber}.dat");
            }

            AddCandidateName(candidateNames, $"{baseFileName}_{record.AnimalId}_sz{record.SeizureNumber}.txt");

            return candidateNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void RollBackStagedFiles(IEnumerable<StagedFile> stagedFiles)
        {
            foreach (StagedFile stagedFile in stagedFiles.Reverse())
            {
                try
                {
                    if (File.Exists(stagedFile.TemporaryPath) && !File.Exists(stagedFile.OriginalPath))
                        File.Move(stagedFile.TemporaryPath, stagedFile.OriginalPath);
                }
                catch
                {
                    // Preserve the original exception. A failed rollback is very
                    // unlikely because the temporary file is in the same folder.
                }
            }
        }

        private int FindChannelIndexByAnimalId(string animalId)
        {
            for (int index = 0; index < _acqReader.channelLabels.Count; index++)
            {
                string label = EegLabel.Resolve(_acqReader.channelLabels, index);
                if (string.Equals(label, animalId, StringComparison.OrdinalIgnoreCase))
                    return index;
            }

            return -1;
        }

        private int ResolveSavedChannelIndex(SavedSeizureRecord record)
        {
            int storedChannelIndex = record.ChannelNumber - 1;
            if (storedChannelIndex >= 0 &&
                storedChannelIndex < _acqReader.channelLabels.Count)
            {
                return storedChannelIndex;
            }

            // Debug summaries created by older versions did not store a channel
            // number, so retain label matching only for those legacy rows.
            return FindChannelIndexByAnimalId(record.AnimalId);
        }

        private static void AddCandidateName(ICollection<string> names, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                names.Add(value.Trim());
        }

        private static string? ResolveSafeAssociatedPath(string seizureFolder, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string root = Path.GetFullPath(seizureFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;

            string combined = Path.IsPathRooted(value)
                ? value
                : Path.Combine(seizureFolder, value);

            string fullPath = Path.GetFullPath(combined);

            return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? fullPath
                : null;
        }

        private static bool IsSafeLegacyFileNameComponent(string value)
        {
            return (value ?? string.Empty).All(character =>
                !char.IsControl(character) &&
                "\\/:*?\"<>|".IndexOf(character) < 0);
        }

        private static void WriteAllLinesAtomically(string path, IReadOnlyCollection<string> lines)
        {
            string directory = Path.GetDirectoryName(path) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            string tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");

            try
            {
                File.WriteAllLines(tempPath, lines);
                File.Move(tempPath, path, overwrite: true);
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
                    // Best-effort cleanup of the temporary file.
                }
            }
        }

        private static string[] ReadAllLinesShared(string path)
        {
            using FileStream stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            using StreamReader reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);

            List<string> lines = new List<string>();
            string? line;

            while ((line = reader.ReadLine()) != null)
                lines.Add(line);

            return lines.ToArray();
        }

        private async Task AppendSummaryFileAsync(
            string summaryPath,
            int channelNumber,
            string animalId,
            int seizureNumber,
            int startSecond,
            int endSecond,
            int durationSeconds,
            string notes,
            string datSnippetFileName,
            string seizureType)
        {
            string summaryLine = BuildSummaryLine(
                channelNumber,
                animalId,
                seizureNumber,
                startSecond,
                endSecond,
                durationSeconds,
                notes,
                datSnippetFileName,
                seizureType);

            await Task.Run(() =>
            {
                UpgradeSummaryFileIfNeeded(summaryPath);

                List<string> lines = File.Exists(summaryPath)
                    ? ReadAllLinesShared(summaryPath).ToList()
                    : new List<string>();

                lines.Add(summaryLine);
                WriteAllLinesAtomically(summaryPath, lines);
            }).ConfigureAwait(false);
        }

        private void UpgradeSummaryFileIfNeeded(string summaryPath)
        {
            if (!File.Exists(summaryPath))
                return;

            string[] lines = ReadAllLinesShared(summaryPath);
            bool containsDebugFormat = lines.Any(line =>
                IsDebugSummaryHeader(line) ||
                (line.Contains('\t') && !IsFinalTabDelimitedSummaryLine(line)));

            if (!containsDebugFormat)
                return;

            List<string> convertedLines = new();

            for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                if (string.IsNullOrWhiteSpace(lines[lineIndex]) ||
                    IsDebugSummaryHeader(lines[lineIndex]))
                {
                    continue;
                }

                if (!TryParseSummaryLine(
                        lines[lineIndex],
                        lineIndex,
                        out SavedSeizureRecord? record) ||
                    record == null ||
                    record.ChannelNumber <= 0 ||
                    string.IsNullOrWhiteSpace(record.DatFile))
                {
                    // Do not partially convert a file if an unfamiliar row is
                    // encountered. Keeping the source intact avoids data loss.
                    return;
                }

                convertedLines.Add(BuildSummaryLine(
                    record.ChannelNumber,
                    record.AnimalId,
                    record.SeizureNumber,
                    record.StartSecond,
                    record.EndSecond,
                    record.DurationSeconds,
                    record.Notes,
                    record.DatFile,
                    record.SeizureType));
            }

            WriteAllLinesAtomically(summaryPath, convertedLines);
        }

        private static bool IsFinalTabDelimitedSummaryLine(string rawLine)
        {
            string[] parts = (rawLine ?? string.Empty).Split('\t');

            return parts.Length == FinalSummaryFieldCount &&
                   int.TryParse(parts[0].Trim(), out int channelNumber) &&
                   channelNumber > 0 &&
                   int.TryParse(parts[2].Trim(), out int seizureNumber) &&
                   seizureNumber > 0 &&
                   TryParseRecordingTime(parts[3], out _) &&
                   int.TryParse(parts[4].Trim(), out int durationSeconds) &&
                   durationSeconds > 0 &&
                   !string.IsNullOrWhiteSpace(parts[6]);
        }

        private SeizureFileAllocation GetNextSeizureFileAllocation(
            string summaryPath,
            string seizureFolder,
            string baseFileName,
            string animalId,
            int channelIndex)
        {
            // Always rescan immediately before allocating. Another application
            // instance may have appended rows since this service last loaded the
            // summary, so the in-memory count is never authoritative here.
            int currentMax = 0;

            if (File.Exists(summaryPath))
            {
                string[] lines = ReadAllLinesShared(summaryPath);

                for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
                {
                    if (!TryParseSummaryLine(
                            lines[lineIndex],
                            lineIndex,
                            out SavedSeizureRecord? record) ||
                        record == null)
                    {
                        continue;
                    }

                    if (string.Equals(
                            record.AnimalId,
                            animalId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        currentMax = Math.Max(currentMax, record.SeizureNumber);
                    }
                }
            }

            int candidateNumber = currentMax;

            while (candidateNumber < int.MaxValue)
            {
                candidateNumber++;

                string datFileName =
                    $"{baseFileName}_{channelIndex:D3}_S{candidateNumber}.dat";
                string datPath = Path.Combine(seizureFolder, datFileName);

                string videoFileName =
                    $"{baseFileName}_{animalId}_sz{candidateNumber}.mp4";
                string videoPath = Path.Combine(seizureFolder, videoFileName);

                // File.Exists followed later by FileMode.CreateNew is a race: a
                // competing writer can claim the DAT name after the summary row
                // is committed. Claim the name atomically now and keep the
                // exclusive handle open through the summary commit and export.
                if (File.Exists(videoPath))
                    continue;

                try
                {
                    FileStream datReservationStream = new FileStream(
                        datPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None);

                    return new SeizureFileAllocation(
                        candidateNumber,
                        datFileName,
                        datPath,
                        videoFileName,
                        videoPath,
                        datReservationStream);
                }
                catch (IOException) when (File.Exists(datPath))
                {
                    // Another writer claimed this exact candidate between the
                    // directory scan and CreateNew. Advance to the next number.
                }
            }

            throw new InvalidOperationException(
                $"No unused seizure number is available for {animalId}.");
        }

        private static string GetRecordingWriterLockPath(
            string seizureFolder,
            string baseFileName)
        {
            return Path.Combine(
                seizureFolder,
                $"{baseFileName}.szmvc.write.lock");
        }

        /// <summary>
        /// Opens the cross-process writer lock for one recording. The lock file
        /// exists only while the returned stream is open: DeleteOnClose tells
        /// Windows to remove it when the handle closes, including when the
        /// process ends unexpectedly, so no .szmvc.write.lock is left behind.
        /// </summary>
        private static FileStream AcquireRecordingWriterLock(
            string seizureFolder,
            string baseFileName)
        {
            string lockPath = GetRecordingWriterLockPath(seizureFolder, baseFileName);

            const int maxAttempts = 5;
            const int retryDelayMilliseconds = 100;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return new FileStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 1,
                        FileOptions.DeleteOnClose);
                }
                // IOException: another SzMVC instance holds the lock.
                // UnauthorizedAccessException: the previous holder just closed
                // it and Windows is still completing the delete-on-close.
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt < maxAttempts)
                    {
                        Thread.Sleep(retryDelayMilliseconds);
                        continue;
                    }

                    throw new InvalidOperationException(
                        "Another copy of SzMVC is currently saving or deleting seizures " +
                        "for this recording. Wait for it to finish, then try again.",
                        ex);
                }
            }
        }

        /// <summary>
        /// Removes a lock file left behind by older versions, which never
        /// deleted it. If another instance currently holds the lock, Windows
        /// refuses the delete and the file is left alone.
        /// </summary>
        private static void TryDeleteStaleRecordingWriterLock(
            string seizureFolder,
            string baseFileName)
        {
            try
            {
                string lockPath = GetRecordingWriterLockPath(seizureFolder, baseFileName);
                if (File.Exists(lockPath))
                    File.Delete(lockPath);
            }
            catch (IOException)
            {
                // In use by another instance.
            }
            catch (UnauthorizedAccessException)
            {
                // In use, pending delete, or read-only folder.
            }
        }

        private static bool IsNonEmptyFile(string path)
        {
            try
            {
                return File.Exists(path) && new FileInfo(path).Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private string GetSeizureFolder()
        {
            string acqFolder = Path.GetDirectoryName(_acqReader.filePath) ?? string.Empty;
            return Path.Combine(acqFolder, "Seizure");
        }

        private string GetSummaryPath()
        {
            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            return Path.Combine(GetSeizureFolder(), $"{baseFileName}.txt");
        }

        private void EnsureOpen()
        {
            if (!_acqReader.isOpen)
                throw new InvalidOperationException("No ACQ file is open.");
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

        private static string GetBaseAcqName(string acqPath)
        {
            string name = Path.GetFileNameWithoutExtension(acqPath);

            if (name.EndsWith("-000", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);

            return name;
        }

        // ─────────────────────────────────────────────────────────────────────
        // SECONDARY REVIEW DISCREPANCIES
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A seizure from either review, reduced to the fields needed for
        /// matching and for writing one discrepancy row.
        /// </summary>
        private sealed class DiscrepancyCandidate
        {
            public int ChannelNumber { get; }
            public string AnimalId { get; }
            public int SeizureNumber { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }
            public int DurationSeconds { get; }
            public string SeizureType { get; }
            public string Notes { get; }

            public int MiddleSecond =>
                StartSecond + Math.Max(0, EndSecond - StartSecond) / 2;

            public DiscrepancyCandidate(
                int channelNumber,
                string animalId,
                int seizureNumber,
                int startSecond,
                int endSecond,
                int durationSeconds,
                string seizureType,
                string notes)
            {
                ChannelNumber = channelNumber;
                AnimalId = animalId ?? string.Empty;
                SeizureNumber = seizureNumber;
                StartSecond = Math.Min(startSecond, endSecond);
                EndSecond = Math.Max(startSecond, endSecond);
                DurationSeconds = durationSeconds > 0
                    ? durationSeconds
                    : Math.Max(1, EndSecond - StartSecond);
                SeizureType = seizureType ?? string.Empty;
                Notes = notes ?? string.Empty;
            }
        }

        /// <summary>
        /// Compares the primary review (read from the recording's seizure
        /// summary) against the in-memory secondary review and writes
        /// Seizure\{base}_disc.txt.
        ///
        /// Each row uses the normal seizure summary layout without the DAT
        /// column, followed by one extra column holding the initials of the
        /// reviewer who marked that seizure. Only unmatched seizures are
        /// written. An empty file means both reviews agreed. If the original
        /// review has no reviewer recorded, its rows are labeled "NoInitials".
        ///
        /// Matching ("hitbox") rules:
        ///   • Both seizures must be on the same channel (or, for legacy rows
        ///     with no channel number, the same animal ID).
        ///   • Each selection is widened by <paramref name="hitboxToleranceSeconds"/>
        ///     on both sides. Two seizures match when the widened ranges overlap.
        ///     So any real overlap always matches, and two selections that miss
        ///     each other by up to 2 × tolerance seconds still match.
        ///   • Matching is one-to-one. When several pairings are possible, the
        ///     pairs with the most real overlap are claimed first, then the pairs
        ///     whose midpoints are closest. This is decided across the whole file,
        ///     so a poor early pairing cannot take a better later partner.
        /// </summary>
        public string WriteSecondaryReviewDiscrepancyFile(
            string primaryReviewerInitials,
            string secondaryReviewerInitials,
            IReadOnlyList<SavedSeizureRecord> primaryRecords,
            IReadOnlyList<ReviewComparisonPoint> secondaryRecords,
            int hitboxToleranceSeconds = 2)
        {
            string seizureFolder;
            string baseFileName;

            lock (_acqReadLock)
            {
                EnsureOpen();
                seizureFolder = GetSeizureFolder();
                baseFileName = GetBaseAcqName(_acqReader.filePath);
            }

            int tolerance = Math.Max(0, hitboxToleranceSeconds);

            List<DiscrepancyCandidate> primary = (primaryRecords ?? Array.Empty<SavedSeizureRecord>())
                .Where(record => record != null)
                .Select(record => new DiscrepancyCandidate(
                    record.ChannelNumber,
                    record.AnimalId,
                    record.SeizureNumber,
                    record.StartSecond,
                    record.EndSecond,
                    record.DurationSeconds,
                    record.SeizureType,
                    record.Notes))
                .ToList();

            List<DiscrepancyCandidate> secondary = (secondaryRecords ?? Array.Empty<ReviewComparisonPoint>())
                .Where(record => record != null)
                .Select(record => new DiscrepancyCandidate(
                    record.ChannelNumber,
                    record.AnimalId,
                    record.SeizureNumber,
                    record.StartSecond,
                    record.EndSecond,
                    record.EndSecond - record.StartSecond,
                    record.SeizureType,
                    record.Notes))
                .ToList();

            MatchReviews(
                primary,
                secondary,
                tolerance,
                out HashSet<int> matchedPrimary,
                out HashSet<int> matchedSecondary);

            string primaryUser = NormalizeReviewerColumn(primaryReviewerInitials, "NoInitials");
            string secondaryUser = NormalizeReviewerColumn(secondaryReviewerInitials, "SECONDARY");

            var discrepancies = primary
                .Select((candidate, index) => (candidate, index, user: primaryUser, isPrimary: true))
                .Where(item => !matchedPrimary.Contains(item.index))
                .Concat(secondary
                    .Select((candidate, index) => (candidate, index, user: secondaryUser, isPrimary: false))
                    .Where(item => !matchedSecondary.Contains(item.index)))
                .OrderBy(item => item.candidate.StartSecond)
                .ThenBy(item => item.candidate.ChannelNumber)
                .ThenBy(item => item.isPrimary ? 0 : 1)
                .ToList();

            List<string> lines = new List<string>(discrepancies.Count);

            foreach (var item in discrepancies)
            {
                DiscrepancyCandidate candidate = item.candidate;

                lines.Add(BuildDiscrepancyLine(candidate, item.user));
            }

            Directory.CreateDirectory(seizureFolder);

            string discrepancyPath = Path.Combine(
                seizureFolder,
                $"{baseFileName}_disc.txt");

            using FileStream recordingWriterLock =
                AcquireRecordingWriterLock(seizureFolder, baseFileName);

            WriteAllLinesAtomically(discrepancyPath, lines);

            return discrepancyPath;
        }

        /// <summary>
        /// Same columns and formatting as the normal seizure summary, except the
        /// DAT column is removed and the reviewer's initials are appended:
        /// Channel, Animal ID, Seizure #, Middle Time, Duration, Notes, Type, User.
        /// </summary>
        private static string BuildDiscrepancyLine(
            DiscrepancyCandidate candidate,
            string user)
        {
            string safeAnimalId = NormalizeSingleLine(
                EegLabel.Sanitize(candidate.AnimalId, candidate.ChannelNumber - 1));

            return string.Join(
                "\t",
                candidate.ChannelNumber.ToString(),
                safeAnimalId,
                candidate.SeizureNumber.ToString(),
                FormatRecordingTime(candidate.MiddleSecond),
                candidate.DurationSeconds.ToString(),
                NormalizeSingleLine(candidate.Notes),
                NormalizeSingleLine(candidate.SeizureType),
                user);
        }

        private static void MatchReviews(
            IReadOnlyList<DiscrepancyCandidate> primary,
            IReadOnlyList<DiscrepancyCandidate> secondary,
            int toleranceSeconds,
            out HashSet<int> matchedPrimary,
            out HashSet<int> matchedSecondary)
        {
            matchedPrimary = new HashSet<int>();
            matchedSecondary = new HashSet<int>();

            var pairs = new List<(int p, int s, int overlap, int middleGap)>();

            for (int p = 0; p < primary.Count; p++)
            {
                for (int s = 0; s < secondary.Count; s++)
                {
                    DiscrepancyCandidate a = primary[p];
                    DiscrepancyCandidate b = secondary[s];

                    if (!IsSameChannel(a, b))
                        continue;

                    // Widened hitboxes. End seconds are exclusive, so strict
                    // "<" means ranges that merely touch after widening do not
                    // overlap by a full second and are not matched.
                    long aStart = (long)a.StartSecond - toleranceSeconds;
                    long aEnd = (long)a.EndSecond + toleranceSeconds;
                    long bStart = (long)b.StartSecond - toleranceSeconds;
                    long bEnd = (long)b.EndSecond + toleranceSeconds;

                    if (!(aStart < bEnd && bStart < aEnd))
                        continue;

                    int realOverlap = Math.Max(
                        0,
                        Math.Min(a.EndSecond, b.EndSecond) -
                        Math.Max(a.StartSecond, b.StartSecond));

                    int middleGap = Math.Abs(a.MiddleSecond - b.MiddleSecond);

                    pairs.Add((p, s, realOverlap, middleGap));
                }
            }

            foreach (var pair in pairs
                         .OrderByDescending(pair => pair.overlap)
                         .ThenBy(pair => pair.middleGap)
                         .ThenBy(pair => pair.p)
                         .ThenBy(pair => pair.s))
            {
                if (matchedPrimary.Contains(pair.p) || matchedSecondary.Contains(pair.s))
                    continue;

                matchedPrimary.Add(pair.p);
                matchedSecondary.Add(pair.s);
            }
        }

        private static bool IsSameChannel(DiscrepancyCandidate a, DiscrepancyCandidate b)
        {
            if (a.ChannelNumber > 0 && b.ChannelNumber > 0)
                return a.ChannelNumber == b.ChannelNumber;

            // Legacy summary rows may not carry a channel number.
            return !string.IsNullOrWhiteSpace(a.AnimalId) &&
                   string.Equals(a.AnimalId, b.AnimalId, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeReviewerColumn(string? initials, string fallback)
        {
            string normalized = NormalizeSingleLine(initials).ToUpperInvariant();
            return string.IsNullOrWhiteSpace(normalized) ? fallback : normalized;
        }
    }
}
