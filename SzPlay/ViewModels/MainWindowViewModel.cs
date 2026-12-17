/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines the ViewModel for the main EEG window.
///
/// Seizure capture state machine
/// The ViewModel tracks capture state with a single nullable field,
/// _pendingCaptureStart.  null means "waiting for a first click";
/// non-null means "waiting for a second click on the same channel".
/// All disk I/O is delegated to SeizureCaptureService and awaited
/// asynchronously so the UI thread is never blocked.
/// </summary>

using System;
using System.Buffers;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using SzMVC.Models;

namespace SzMVC.ViewModels
{
    public sealed class MainWindowViewModel : BaseViewModel
    {
        /// <summary>Reads raw EEG sample data from the opened ACQ file.</summary>
        private readonly AcqReader _acqReader;

        /// <summary>Shared playback clock.</summary>
        private readonly PlaybackService _playback;

        /// <summary>Writes per-seizure snippet files and the all-seizures summary log.</summary>
        private readonly SeizureCaptureService _seizureCaptureService;

        /// <summary>
        /// First click of a pending seizure selection.
        /// null  → waiting for the user to click a seizure start.
        /// non-null → waiting for the user to click the same channel again.
        /// </summary>
        private SeizureCapturePoint? _pendingCaptureStart;

        private bool _isSaving;

        private bool _isSeizureCaptureMode;

        private bool _isSeizureDetailsOpen;

        /// <summary>Keeps the selected EEG page visible while its video continues playing.</summary>
        private bool IsCaptureWindowLocked => _pendingCaptureStart != null || _isSeizureDetailsOpen;

        private bool _isSpectrogramChannelSelectionMode;

        private bool _isLightMode;

        private int? _spectrogramChannelIndex;

        private int _screenChangeDelaySeconds = 2;
        private bool _isSecondaryReview;
        private string _secondaryReviewerInitials = string.Empty;
        private string _primaryReviewerInitials = string.Empty;

        /// <summary>
        /// Secondary-review selections. These live only in memory for the
        /// current session and are never written to the primary seizure file.
        /// If the application closes early the secondary review starts over.
        /// </summary>
        private readonly List<SecondaryReviewSeizure> _secondaryReviewSeizures = new List<SecondaryReviewSeizure>();
        private int _nextSecondaryReviewSeizureId = 1;

        /// <summary>
        /// True once the secondary reviewer has reached the end of the file.
        /// After that, any add or delete immediately rewrites *_disc.txt so the
        /// file always reflects the reviewer's final selections.
        /// </summary>
        private bool _secondaryReviewFinalized;

        private const int SecondaryReviewHitboxToleranceSeconds = 2;

        private readonly object _acqReadLock = new();
        private readonly Dictionary<int, RenderedEegWindow> _renderCache = new();
        private readonly Dictionary<int, Task<RenderedEegWindow?>> _prefetchTasks = new();
        private int _renderCacheGeneration;
        private int _renderRequestVersion;
        private int? _pendingRenderStartSecond;
        private int _pendingRenderRequestVersion;
        private CancellationTokenSource? _renderDebounceCts;
        private CancellationTokenSource _renderGenerationCts = new();
        private CancellationTokenSource _prefetchCts = new();
        private int _prefetchGeneration;
        private string[] _channelLabelsSnapshot = Array.Empty<string>();
        private double[][] _hourlyAutoZoomFactors = Array.Empty<double[]>();
        private double _autoZoomDisplayReferenceAmplitude = 1.0;
        private string? _initializedAcqPath;
        private bool _isSessionClosed;
        private bool _isAutoZoomEnabled;

        /// <summary>
        /// Start second and length of the EEG window most recently requested
        /// through RenderAtSecond. Rendering is asynchronous, so StartSecond and
        /// WindowSecondsValue lag behind a request until it finishes. Seek
        /// follow-up logic compares against this requested window instead, so a
        /// render that is still in flight is not replaced by a block-aligned one.
        /// </summary>
        private int _targetWindowStart;
        private int _targetWindowSeconds;

        /// <summary>The last plot click, retained until navigation so video playback cannot shift its alignment.</summary>
        private int? _selectedNavigationSecond;

        private const int MaxCachedWindows = 8;
        private const int DiskRenderDebounceMilliseconds = 35;
        private const int MemoryRenderDebounceMilliseconds = 8;
        private const int FastDetectionSnippetsPerPage = 6;
        // The display window is adjustable; quick-save retains its existing event length.
        private const int FastDetectionSavedSnippetSeconds = 8;
        private const double DefaultChannelZoomFactor = 1.5;
        private const double AutoZoomReferenceFactor = 1.5;
        private const double AutoZoomTargetFillFraction = 0.90;
        private const double AutoZoomRmsArtifactLimitMultiplier = 6.0;

        // Display-filter settings. The existing suppressor toggle enables this
        // complete FIR pipeline; when it is off, the plot still receives the
        // untouched ACQ samples.
        private const double FirBandpassLowCutoffHz = 0.01;
        private const double FirBandpassHighCutoffHz = 100.0;
        private const double FirNotchCenterHz = 60.0;
        private const double FirNotchStopbandHalfWidthHz = 0.5;
        private const double FirNotchTransitionWidthHz = 0.5;
        private const int FirFilterContextSeconds = 50;
        private const int FirMinimumAnalysisSeconds = 128;
        private const int FftTwiddleReseedInterval = 256;

        private readonly List<FastDetectionRecord> _fastDetectionRecords = new();
        private FastDetectionRecord[] _visibleFastDetectionRecords = Array.Empty<FastDetectionRecord>();
        private readonly HashSet<int> _temporaryFastDetectionSelectionIds = new();
        private int _fastDetectionPageIndex;
        private bool _isFastDetectionMode;
        private bool _isFastDetectionSelectionReviewMode;
        private int _fastDetectionReviewIndex;
        private readonly HashSet<int> _fastDetectionReviewSelectionIds = new();
        private readonly HashSet<int> _visitedFastDetectionReviewIds = new();
        private FastDetectionSnippet[] _fastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
        private string _fastDetectionStatus = string.Empty;
        private string _fastDetectionReviewStatus = string.Empty;
        private int _fastDetectionPageBuildVersion;
        private CancellationTokenSource? _fastDetectionPageBuildCts;


        private sealed class FastDetectionRecord
        {
            public int DetectionId { get; }
            public int ChannelIndex { get; }
            public int MiddleSecond { get; }

            public FastDetectionRecord(int detectionId, int channelIndex, int middleSecond)
            {
                DetectionId = detectionId;
                ChannelIndex = channelIndex;
                MiddleSecond = middleSecond;
            }
        }

        private sealed class RenderedEegWindow
        {
            public int StartSecond { get; }
            public int WindowSeconds { get; }

            // Legacy name retained inside the cache model. True now means the
            // complete 60 Hz notch + 0.01-100 Hz FIR pipeline was applied.
            public bool IsSixtyHzSuppressed { get; }
            public int[][] ChannelData { get; }

            public RenderedEegWindow(
                int startSecond,
                int windowSeconds,
                bool isSixtyHzSuppressed,
                int[][] channelData)
            {
                StartSecond = startSecond;
                WindowSeconds = windowSeconds;
                IsSixtyHzSuppressed = isSixtyHzSuppressed;
                ChannelData = channelData;
            }
        }

        public sealed class SeizureDetails
        {
            public string SeizureType { get; }
            public string Notes { get; }

            public SeizureDetails(string seizureType, string notes)
            {
                SeizureType = seizureType ?? string.Empty;
                Notes = notes ?? string.Empty;
            }
        }

        /// <summary>
        /// Exact seizure range presented to the reviewer before it is saved.
        /// Times are normalized so these values match the DAT, MP4, and summary row.
        /// </summary>
        public sealed class SeizureDetailsRequest
        {
            public int ChannelIndex { get; }
            public int ChannelNumber => ChannelIndex + 1;
            public string ChannelLabel { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }
            public int DurationSeconds => EndSecond - StartSecond;

            public SeizureDetailsRequest(
                int channelIndex,
                string channelLabel,
                int firstSecond,
                int secondSecond)
            {
                ChannelIndex = channelIndex;
                ChannelLabel = channelLabel ?? string.Empty;
                StartSecond = Math.Min(firstSecond, secondSecond);
                EndSecond = Math.Max(firstSecond, secondSecond);
            }
        }

        public sealed class SavedSeizureReviewRow
        {
            internal SeizureCaptureService.SavedSeizureRecord SourceRecord { get; }

            /// <summary>
            /// One-based position in the complete saved-seizure list currently
            /// displayed in the popup. This is separate from the per-animal
            /// seizure number stored in the summary file.
            /// </summary>
            public int DisplayIndex { get; }

            public string FileName { get; }
            public string AnimalId { get; }
            public string SeizureNumber { get; }
            public string StartSecond { get; }
            public string EndSecond { get; }
            public string DurationSeconds { get; }
            public string SeizureType { get; }
            public string Notes { get; }
            public string SnippetFile { get; }
            public string DatFile { get; }
            public string DatStatus { get; }
            public string VideoFile { get; }
            public string VideoStatus { get; }

            public int StartSecondValue => SourceRecord.StartSecond;
            public int EndSecondValue => SourceRecord.EndSecond;
            public int SeizureNumberValue => SourceRecord.SeizureNumber;

            public SavedSeizureReviewRow(SeizureCaptureService.SavedSeizureRecord sourceRecord)
                : this(sourceRecord, 0)
            {
            }

            public SavedSeizureReviewRow(
                SeizureCaptureService.SavedSeizureRecord sourceRecord,
                int displayIndex)
            {
                SourceRecord = sourceRecord ?? throw new ArgumentNullException(nameof(sourceRecord));
                DisplayIndex = Math.Max(0, displayIndex);

                FileName = sourceRecord.FileName;
                AnimalId = sourceRecord.AnimalId;
                SeizureNumber = sourceRecord.SeizureNumber.ToString(CultureInfo.InvariantCulture);
                StartSecond = sourceRecord.StartSecond.ToString(CultureInfo.InvariantCulture);
                EndSecond = sourceRecord.EndSecond.ToString(CultureInfo.InvariantCulture);
                DurationSeconds = sourceRecord.DurationSeconds.ToString(CultureInfo.InvariantCulture);
                SeizureType = sourceRecord.SeizureType;
                Notes = sourceRecord.Notes;
                SnippetFile = sourceRecord.SnippetFile;
                DatFile = sourceRecord.DatFile;
                DatStatus = sourceRecord.DatStatus;
                VideoFile = sourceRecord.VideoFile;
                VideoStatus = sourceRecord.VideoStatus;
            }
        }

        private sealed class SecondaryReviewSeizure
        {
            /// <summary>
            /// Session-unique id. It is stored in SavedSeizureSelection.SummaryLineIndex
            /// and SavedSeizureRecord.SummaryLineIndex so the existing popup,
            /// box-open and box-delete code can identify a secondary seizure
            /// exactly the same way it identifies a primary summary row.
            /// </summary>
            public int Id { get; }
            public int ChannelIndex { get; }
            public int ChannelNumber => ChannelIndex + 1;
            public string AnimalId { get; }
            public int StartSecond { get; }
            public int EndSecond { get; }
            public string SeizureType { get; }
            public string Notes { get; }

            public SecondaryReviewSeizure(
                int id,
                int channelIndex,
                string animalId,
                int startSecond,
                int endSecond,
                string seizureType,
                string notes)
            {
                Id = id;
                ChannelIndex = channelIndex;
                AnimalId = animalId ?? string.Empty;
                StartSecond = Math.Min(startSecond, endSecond);
                EndSecond = Math.Max(startSecond, endSecond);
                SeizureType = seizureType ?? string.Empty;
                Notes = notes ?? string.Empty;
            }
        }

        public event Action<int, int>? VideoPointRequested;
        public event Func<SeizureDetailsRequest, SeizureDetails?>? SeizureDetailsRequested;
        public event Action<int, int>? ReviewCompletionReached;

        /// <summary>
        /// Keeps the video-window speed setting synchronized when a keyboard
        /// shortcut changes the pause between fast-play screens.
        /// </summary>
        public event Action<int>? ScreenChangeDelayChanged;

        private readonly List<SavedSeizureSelection> _savedSelections = new();

        private bool _reviewCompletionRaised;

        private bool _isReviewProgressEnabled;

        private bool _isReviewCompleted;

        private bool _isSixtyHzSuppressorEnabled;

        private SavedSeizureSelection[] _savedSelectionsSnapshot = Array.Empty<SavedSeizureSelection>();
        private SavedSeizureReviewRow[] _savedSeizureReviewRows = Array.Empty<SavedSeizureReviewRow>();
        private string _savedSeizureReviewStatus = "Saved Seizures: not loaded.";

        public bool PlaybackMarkerRunning => IsPlaying;

        /// <summary>
        /// The single authoritative playback position for the EEG playhead.
        /// EEGPlot calls this every rendered frame instead of interpolating with
        /// a second clock of its own.
        /// </summary>
        public Func<double> PlaybackPositionProvider { get; }

        public bool IsFastMode => _playback.IsFastMode;

        public string SpeedText => IsFastMode ? "Real Time" : "Fast Play";

        public string SeizureCaptureModeText => IsSeizureCaptureMode ? "Seizure Capture: On" : "Seizure Capture: Off";

        public string SpectrogramButtonText
        {
            get
            {
                if (IsSpectrogramChannelSelectionMode)
                    return "Cancel Spectrogram Choice";

                if (SpectrogramChannelIndex is int channelIndex)
                    return $"Hide Spectrogram (Ch {channelIndex + 1})";

                return "Show Spectrogram";
            }
        }

        public int RecordingDurationSeconds => _acqReader.durationSeconds;

        /// <summary>
        /// Startup warning produced by the metadata-only EEG/video duration audit.
        /// An empty value means every discovered video channel was within the
        /// configured tolerance; it does not prove that the streams share an
        /// exact start time or that every rollover was gap-free.
        /// </summary>
        public string VideoTimelineWarning { get; private set; } = string.Empty;

        /// <summary>
        /// True while a seizure summary and its associated DAT/video artifacts
        /// are being saved. The window uses this to prevent shutdown from
        /// interrupting an active export.
        /// </summary>
        public bool IsSaving => _isSaving;

        /// <summary>
        /// Current application-controlled display theme. This is initialized to
        /// false on every launch and is never derived from the operating system.
        /// </summary>
        public bool IsLightMode
        {
            get => _isLightMode;
            private set => SetProperty(ref _isLightMode, value);
        }

        public void SetLightMode(bool isLightMode)
            => IsLightMode = isLightMode;

        public int CurrentReviewSecond
        {
            get
            {
                int durationSeconds = _acqReader.durationSeconds;

                if (durationSeconds <= 0)
                    return 0;

                int currentSecond = _playback.CurrentSecond;

                if (currentSecond <= 0 && PlaybackSecond > 0)
                    currentSecond = PlaybackSecond;

                if (currentSecond <= 0)
                    currentSecond = SliderValue;

                return Math.Max(0, Math.Min(currentSecond, durationSeconds));
            }
        }

        public bool IsReviewCompleted
        {
            get => _isReviewCompleted;
            private set
            {
                if (SetProperty(ref _isReviewCompleted, value))
                    OnPropertyChanged(nameof(ReviewCompletionText));
            }
        }

        public bool IsReviewProgressEnabled
        {
            get => _isReviewProgressEnabled;
            private set => SetProperty(ref _isReviewProgressEnabled, value);
        }

        public string ReviewCompletionText => IsReviewCompleted ? "Completed" : "Not completed";

        public bool IsSixtyHzSuppressorEnabled
        {
            get => _isSixtyHzSuppressorEnabled;
            set
            {
                if (SetProperty(ref _isSixtyHzSuppressorEnabled, value))
                {
                    OnPropertyChanged(nameof(SixtyHzSuppressorText));
                    ClearRenderCache();

                    if (_acqReader.isOpen && !IsFastDetectionMode)
                        RenderAtSecond(SliderValue, debounce: false);

                    if (IsFastDetectionMode && _fastDetectionRecords.Count > 0)
                        ApplyFastDetectionPage();
                }
            }
        }

        // Keep the existing binding name so the supplied XAML does not need to
        // change. The button now controls both requested zero-phase FIR stages.
        public string SixtyHzSuppressorText => IsSixtyHzSuppressorEnabled
            ? "EEG FIR Filters: On"
            : "EEG FIR Filters: Off";

        public bool IsFastDetectionMode
        {
            get => _isFastDetectionMode;
            private set
            {
                if (SetProperty(ref _isFastDetectionMode, value))
                    RaiseFastDetectionSelectionPropertiesChanged();
            }
        }

        public FastDetectionSnippet[] FastDetectionSnippets
        {
            get => _fastDetectionSnippets;
            private set
            {
                if (SetProperty(ref _fastDetectionSnippets, value))
                    OnPropertyChanged(nameof(FastDetectionZoomFactors));
            }
        }

        /// <summary>
        /// Uses the same recording-wide amplitude reference as the normal EEG plot.
        /// </summary>
        public double FastDetectionReferenceAmplitude => Math.Max(1.0, _autoZoomDisplayReferenceAmplitude);

        /// <summary>
        /// Supplies one display factor per snippet. Automatic factors use each
        /// detection's physical channel and hour, independently of the paused
        /// playback position. Manual factors follow the channel sliders.
        /// </summary>
        public double[] FastDetectionZoomFactors
        {
            get
            {
                double[] factors = new double[FastDetectionSnippets.Length];

                for (int i = 0; i < factors.Length; i++)
                    factors[i] = GetFastDetectionZoomFactor(FastDetectionSnippets[i]);

                return factors;
            }
        }

        public string FastDetectionScreenTitle => "Fast Detection";

        public string FastDetectionPageText
        {
            get
            {
                if (_fastDetectionRecords.Count == 0)
                    return "No detections loaded.";

                if (_visibleFastDetectionRecords.Length == 0)
                    return "No detections for the checked channels.";

                return $"Page {_fastDetectionPageIndex + 1} of {GetFastDetectionPageCount()} ({_visibleFastDetectionRecords.Length} detections)";
            }
        }

        public string FastDetectionStatus
        {
            get => _fastDetectionStatus;
            private set => SetProperty(ref _fastDetectionStatus, value);
        }

        public bool IsFastDetectionSelectionReviewMode
        {
            get => _isFastDetectionSelectionReviewMode;
            private set
            {
                if (SetProperty(ref _isFastDetectionSelectionReviewMode, value))
                    RaiseFastDetectionSelectionPropertiesChanged();
            }
        }

        public int FastDetectionSelectedCount => _visibleFastDetectionRecords.Count(
            record => _temporaryFastDetectionSelectionIds.Contains(record.DetectionId));

        public string FastDetectionSelectionText
        {
            get
            {
                int count = FastDetectionSelectedCount;
                return count == 1
                    ? "1 temporarily selected"
                    : $"{count} temporarily selected";
            }
        }

        /// <summary>
        /// Shows the current candidate's position in the selected detections still
        /// available to review, including when navigation wraps after completion.
        /// </summary>
        public string FastDetectionReviewText
        {
            get
            {
                if (!IsFastDetectionSelectionReviewMode || IsFastDetectionMode)
                    return string.Empty;

                IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

                if (selectedRecords.Count == 0)
                    return string.Empty;

                int currentPosition = Math.Clamp(_fastDetectionReviewIndex, 0, selectedRecords.Count - 1) + 1;
                return $"{currentPosition}/{selectedRecords.Count}";
            }
        }

        public bool IsFastDetectionReviewFinished
        {
            get
            {
                bool hasVisibleReviewSelection = false;

                foreach (FastDetectionRecord record in _visibleFastDetectionRecords)
                {
                    if (!_fastDetectionReviewSelectionIds.Contains(record.DetectionId))
                        continue;

                    hasVisibleReviewSelection = true;

                    if (!_visitedFastDetectionReviewIds.Contains(record.DetectionId))
                        return false;
                }

                return hasVisibleReviewSelection;
            }
        }

        public bool ShowFastDetectionReviewProgress => !IsFastDetectionMode &&
            (IsFastDetectionSelectionReviewMode || IsFastDetectionReviewFinished);

        public string FastDetectionReviewStatus
        {
            get => _fastDetectionReviewStatus;
            private set => SetProperty(ref _fastDetectionReviewStatus, value);
        }

        /// <summary>
        /// Snapshot of all confirmed seizure selections.
        /// Replaced (not mutated) on every save so EEGPlot's DP change
        /// callback fires and triggers a redraw.
        /// Bound to EEGPlot.SavedSelections.
        /// </summary>
        public SavedSeizureSelection[] SavedSelections
        {
            get => _savedSelectionsSnapshot;
            private set => SetProperty(ref _savedSelectionsSnapshot, value);
        }

        public SavedSeizureReviewRow[] SavedSeizureReviewRows
        {
            get => _savedSeizureReviewRows;
            private set => SetProperty(ref _savedSeizureReviewRows, value);
        }

        public string SavedSeizureReviewStatus
        {
            get => _savedSeizureReviewStatus;
            private set => SetProperty(ref _savedSeizureReviewStatus, value);
        }

        private int _playbackSecond;

        /// <summary>
        /// Absolute recording second currently being played by the shared playback clock.
        /// Bound to EEGPlot so the green playback marker is positioned from the
        /// real playback time instead of from an independent animation timer.
        /// </summary>
        public int PlaybackSecond
        {
            get => _playbackSecond;
            private set => SetProperty(ref _playbackSecond, Math.Max(0, value));
        }

        private int _sliderMaximum;
        /// <summary>
        /// Upper bound of the timeline slider.
        /// Set once after the file is opened: total duration minus window size,
        /// so the slider cannot be dragged past the last full window.
        /// </summary>
        public int SliderMaximum
        {
            get => _sliderMaximum;
            private set => SetProperty(ref _sliderMaximum, value);
        }

        private int _sliderValue;
        /// <summary>
        /// Current position of the timeline slider in seconds.
        /// Bound two-way to the slider's Value in XAML.
        /// Setting this property also seeks the PlaybackService and triggers
        /// a fresh render of the EEG plot window.
        /// </summary>
        public int SliderValue
        {
            get => _sliderValue;
            set => SetSliderValue(value, debounceRender: true);
        }

        private void SetSliderValue(int value, bool debounceRender)
        {
            if (IsCaptureWindowLocked)
                return;

            int newValue = ClampWindowStart(value);

            if (SetProperty(ref _sliderValue, newValue))
            {
                RenderAtSecond(newValue, debounceRender);
                _playback.Seek(newValue);
            }
        }

        private bool _isPlaying;
        /// <summary>
        /// True while the timer is running, false when paused.
        /// Bound to the Play/Pause button's Content via PlayPauseConverter.
        /// </summary>
        public bool IsPlaying
        {
            get => _isPlaying;
            private set
            {
                if (SetProperty(ref _isPlaying, value))
                {
                    OnPropertyChanged(nameof(PlaybackMarkerRunning));
                }
            }
        }

        private int[][] _channelData = Array.Empty<int[]>();
        /// <summary>
        /// Raw EEG sample data for the current window, indexed as [channel][sample].
        /// Bound to EEGPlot.ChannelData.
        /// </summary>
        public int[][] ChannelData
        {
            get => _channelData;
            private set => SetProperty(ref _channelData, value);
        }

        private string[] _channelLabels = Array.Empty<string>();
        /// <summary>
        /// Channel label strings read from the ACQ file header (e.g. "G5", "E").
        /// Bound to EEGPlot.ChannelLabels.
        /// </summary>
        public string[] ChannelLabels
        {
            get => _channelLabels;
            private set => SetProperty(ref _channelLabels, value);
        }

        private int _sampleRate;
        /// <summary>Samples per second for this recording.</summary>
        public int SampleRate
        {
            get => _sampleRate;
            private set => SetProperty(ref _sampleRate, value);
        }

        private int _startSecond;
        /// <summary>
        /// Absolute start time (in seconds from recording start) of the
        /// currently displayed window.
        /// </summary>
        public int StartSecond
        {
            get => _startSecond;
            private set => SetProperty(ref _startSecond, value);
        }

        private int _windowSecondsValue;
        private int _windowSecondsSetting = PlaybackService.DefaultWindowSeconds;
        /// <summary>
        /// Number of seconds actually loaded and displayed in this render pass.
        /// Usually equals WindowSecondsSetting, but may be shorter near the end
        /// of the recording.
        /// </summary>
        public int WindowSecondsValue
        {
            get => _windowSecondsValue;
            private set => SetProperty(ref _windowSecondsValue, value);
        }

        private string _captureStatus = "Turn on Seizure Capture, then click and drag across one channel.";
        /// <summary>
        /// Human-readable status message for the seizure capture workflow.
        /// Updated at every stage: first click, second click, save success, error.
        /// Bind a TextBlock to this so the user always knows what to do next.
        /// </summary>
        public string CaptureStatus
        {
            get => _captureStatus;
            private set => SetProperty(ref _captureStatus, value);
        }

        private int? _selectionStartSecond;
        /// <summary>
        /// Absolute second bin at the first edge of the active selection.
        /// null when no selection is active. Bound to EEGPlot.SelectionStartSecond.
        /// </summary>
        public int? SelectionStartSecond
        {
            get => _selectionStartSecond;
            private set => SetProperty(ref _selectionStartSecond, value);
        }

        private int? _selectionEndSecond;
        /// <summary>
        /// Absolute second bin at the other edge of the active selection. The
        /// bin is inclusive; the save workflow converts it to an exclusive end.
        /// null while waiting for the second click in the compatibility path.
        /// </summary>
        public int? SelectionEndSecond
        {
            get => _selectionEndSecond;
            private set => SetProperty(ref _selectionEndSecond, value);
        }

        private int? _selectionChannelIndex;
        /// <summary>
        /// Zero-based channel row being captured. null when no selection is active.
        /// </summary>
        public int? SelectionChannelIndex
        {
            get => _selectionChannelIndex;
            private set => SetProperty(ref _selectionChannelIndex, value);
        }

        private int? _highlightedChannelIndex;
        /// <summary>
        /// Zero-based channel row currently selected by the user.
        /// This is separate from the seizure start/end selection so normal video
        /// channel selection can be highlighted without drawing a seizure box.
        /// </summary>
        public int? HighlightedChannelIndex
        {
            get => _highlightedChannelIndex;
            private set => SetProperty(ref _highlightedChannelIndex, value);
        }

        /// <summary>
        /// True after the user presses Show Spectrogram and before a channel row
        /// is clicked. While this is true, the next normal plot click selects the
        /// spectrogram channel instead of jumping the video.
        /// </summary>
        public bool IsSpectrogramChannelSelectionMode
        {
            get => _isSpectrogramChannelSelectionMode;
            private set
            {
                if (SetProperty(ref _isSpectrogramChannelSelectionMode, value))
                    OnPropertyChanged(nameof(SpectrogramButtonText));
            }
        }

        /// <summary>
        /// Zero-based channel displayed in the dedicated spectrogram layout.
        /// The heat map fills the upper plot and that channel's EEG trace is
        /// retained below it. null means all rows use the normal EEG layout.
        /// </summary>
        public int? SpectrogramChannelIndex
        {
            get => _spectrogramChannelIndex;
            private set
            {
                if (SetProperty(ref _spectrogramChannelIndex, value))
                    OnPropertyChanged(nameof(SpectrogramButtonText));
            }
        }

        private double[] _channelZoomFactors = Array.Empty<double>();
        private bool[] _channelVisibility = Array.Empty<bool>();
        private bool _allowChannelOverlap;

        /// <summary>
        /// Per-channel display zoom factors. Index 0 controls channel 1. When
        /// an ACQ is open, the final array element carries the shared RMS-limited
        /// amplitude reference used by EEGPlot; it is not a channel or slider.
        /// These values only affect rendering and never modify raw or saved data.
        /// </summary>
        public double[] ChannelZoomFactors
        {
            get => _channelZoomFactors;
            private set
            {
                if (SetProperty(ref _channelZoomFactors, value))
                {
                    OnPropertyChanged(nameof(FastDetectionZoomFactors));
                    OnPropertyChanged(nameof(FastDetectionReferenceAmplitude));
                }
            }
        }

        /// <summary>
        /// Display visibility for physical ACQ channels. Indexes always match the
        /// original channel indexes in ChannelData; hidden rows are only omitted by EEGPlot.
        /// </summary>
        public bool[] ChannelVisibility
        {
            get => _channelVisibility;
            private set => SetProperty(ref _channelVisibility, value);
        }

        /// <summary>
        /// When true, visible normal-EEG traces may cross into neighboring visible
        /// rows and ordinary row divider lines are suppressed.
        /// </summary>
        public bool AllowChannelOverlap
        {
            get => _allowChannelOverlap;
            private set => SetProperty(ref _allowChannelOverlap, value);
        }

        // Compatibility-only raw-mode surface for unprovided legacy XAML.
        // There is no normalization state or normalized render path.
        public bool UseSignalNormalization => false;

        public bool IsSeizureCaptureMode
        {
            get => _isSeizureCaptureMode;
            private set
            {
                if (SetProperty(ref _isSeizureCaptureMode, value))
                    OnPropertyChanged(nameof(SeizureCaptureModeText));
            }
        }

        public bool IsSecondaryReview
        {
            get => _isSecondaryReview;
            private set => SetProperty(ref _isSecondaryReview, value);
        }

        public int ScreenChangeDelaySeconds
        {
            get => _screenChangeDelaySeconds;
            set
            {
                if (SetProperty(ref _screenChangeDelaySeconds, Math.Max(2, value)))
                {
                    _playback.SetScreenChangeDelay(_screenChangeDelaySeconds);
                    ScreenChangeDelayChanged?.Invoke(_screenChangeDelaySeconds);
                }
            }
        }

        public int WindowSecondsSetting
        {
            get => _windowSecondsSetting;
            set
            {
                int newValue = Math.Max(1, value);

                if (SetProperty(ref _windowSecondsSetting, newValue))
                {
                    _playback.StepSeconds = Math.Max(1, WindowSecondsSetting);
                    _playback.SetWindowSeconds(WindowSecondsSetting);
                    ClearRenderCache();

                    SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSecondsSetting);

                    if (IsFastDetectionMode)
                    {
                        UpdateSliderValueWithoutSeeking(SliderValue);
                        ApplyFastDetectionPage();
                    }
                    else if (IsFastDetectionSelectionReviewMode &&
                             GetCurrentFastDetectionReviewRecord() is FastDetectionRecord record)
                    {
                        int windowStart = GetCenteredWindowStart(record.MiddleSecond);
                        UpdateSliderValueWithoutSeeking(windowStart);
                        RenderAtSecond(windowStart, debounce: false);
                    }
                    else if (SliderValue > SliderMaximum)
                        SliderValue = SliderMaximum;
                    else
                        RenderAtSecond(SliderValue);
                }
            }
        }

        public ICommand ToggleSpeedCommand { get; }

        /// <summary>Pauses and aligns the right edge to the selected time; repeats move back a full window.</summary>
        public ICommand SkipBackwardCommand { get; }

        /// <summary>Pauses and aligns the left edge to the selected time; repeats move forward a full window.</summary>
        public ICommand SkipForwardCommand { get; }

        /// <summary>Starts or stops playback. Updates IsPlaying when done.</summary>
        public ICommand TogglePlaybackCommand { get; }
        /// <summary>
        /// Receives a <see cref="SeizureCapturePoint"/> on every canvas click.
        /// First click stores the start; second click on the same channel saves
        /// the seizure snippet asynchronously.
        /// Bound to EEGPlot.CapturePointCommand in XAML.
        /// </summary>
        public ICommand CapturePointCommand { get; }

        /// <summary>Starts a click-and-drag seizure selection.</summary>
        public ICommand CaptureDragStartCommand { get; }

        /// <summary>Updates the visible seizure box while the mouse is being dragged.</summary>
        public ICommand CaptureDragUpdateCommand { get; }

        /// <summary>Finishes the drag selection and opens the seizure details dialog.</summary>
        public ICommand CaptureDragCompleteCommand { get; }

        public ICommand ToggleSeizureCaptureModeCommand { get; }

        public ICommand ToggleSpectrogramCommand { get; }

        /// <summary>Global Right Arrow behavior for normal and fast playback modes.</summary>
        public ICommand RightArrowHotKeyCommand { get; }

        /// <summary>Global Left Arrow behavior for normal and fast playback modes.</summary>
        public ICommand LeftArrowHotKeyCommand { get; }

        /// <summary>Global Up Arrow behavior for switching between normal and fast time.</summary>
        public ICommand UpArrowHotKeyCommand { get; }

        /// <summary>Global Down Arrow behavior for play/pause.</summary>
        public ICommand DownArrowHotKeyCommand { get; }

        public ICommand FastDetectionPreviousPageCommand { get; }

        public ICommand FastDetectionNextPageCommand { get; }

        public ICommand ExitFastDetectionModeCommand { get; }

        public ICommand ToggleFastDetectionSelectionCommand { get; }

        public ICommand ReviewFastDetectionSelectionsCommand { get; }

        public ICommand FastDetectionSelectedPreviousCommand { get; }

        public ICommand FastDetectionSelectedNextCommand { get; }

        public ICommand BackToFastDetectionListCommand { get; }

        public ICommand ExitFastDetectionReviewCommand { get; }


        public ICommand SaveFastDetectionCandidateCommand { get; }

        /// <summary>
        /// Constructs the ViewModel with injected Model dependencies.
        /// Initialisation order matters: _seizureCaptureService must be set
        /// before CapturePointCommand is created because the command callback
        /// uses the service.
        /// </summary>
        /// <param name="acqReader">Open-capable ACQ file reader.</param>
        /// <param name="playback">Shared application-wide playback clock.</param>
        public MainWindowViewModel(AcqReader acqReader, PlaybackService playback)
        {
            _acqReader = acqReader ?? throw new ArgumentNullException(nameof(acqReader));
            _playback = playback ?? throw new ArgumentNullException(nameof(playback));
            PlaybackPositionProvider = _playback.GetCurrentPositionSeconds;
            _playback.SetScreenChangeDelay(ScreenChangeDelaySeconds);
            _playback.StepSeconds = Math.Max(1, WindowSecondsSetting);
            _playback.SetWindowSeconds(WindowSecondsSetting);

            // Service depends on _acqReader — initialise before commands.
            _seizureCaptureService = new SeizureCaptureService(_acqReader, _acqReadLock);

            // Wire commands to their private implementation methods.
            SkipBackwardCommand = new RelayCommand(SkipBackward);
            SkipForwardCommand = new RelayCommand(SkipForward);
            TogglePlaybackCommand = new RelayCommand(TogglePlayback);
            CapturePointCommand = new RelayCommand<SeizureCapturePoint>(CapturePoint, CanAcceptPlotClick);
            CaptureDragStartCommand = new RelayCommand<SeizureCapturePoint>(
                StartCaptureDrag,
                CanStartCaptureDrag);
            CaptureDragUpdateCommand = new RelayCommand<SeizureCapturePoint>(
                UpdateCaptureDrag,
                CanUpdateCaptureDrag);
            CaptureDragCompleteCommand = new RelayCommand<SeizureCapturePoint>(
                CompleteCaptureDrag,
                CanCompleteCaptureDrag);
            ToggleSeizureCaptureModeCommand = new RelayCommand(
                ToggleSeizureCaptureMode,
                CanToggleSeizureCaptureMode);

            ToggleSpectrogramCommand = new RelayCommand(
                ToggleSpectrogram,
                CanToggleSpectrogram);

            RightArrowHotKeyCommand = new RelayCommand(HandleRightArrowHotKey);
            LeftArrowHotKeyCommand = new RelayCommand(HandleLeftArrowHotKey);
            UpArrowHotKeyCommand = new RelayCommand(HandleUpArrowHotKey);
            DownArrowHotKeyCommand = new RelayCommand(HandleDownArrowHotKey);

            FastDetectionPreviousPageCommand = new RelayCommand(
                FastDetectionPreviousPage,
                CanMoveFastDetectionPrevious);

            FastDetectionNextPageCommand = new RelayCommand(
                FastDetectionNextPage,
                CanMoveFastDetectionNext);

            ExitFastDetectionModeCommand = new RelayCommand(ExitFastDetectionMode);

            ToggleFastDetectionSelectionCommand = new RelayCommand<FastDetectionSnippet>(
                ToggleFastDetectionSelection,
                CanToggleFastDetectionSelection);

            ReviewFastDetectionSelectionsCommand = new RelayCommand(
                StartFastDetectionSelectionReview,
                CanReviewFastDetectionSelections);

            FastDetectionSelectedPreviousCommand = new RelayCommand(
                FastDetectionSelectedPrevious,
                CanMoveFastDetectionSelectedPrevious);

            FastDetectionSelectedNextCommand = new RelayCommand(
                FastDetectionSelectedNext,
                CanMoveFastDetectionSelectedNext);

            BackToFastDetectionListCommand = new RelayCommand(BackToFastDetectionList);

            ExitFastDetectionReviewCommand = new RelayCommand(ExitFastDetectionReview);
            SaveFastDetectionCandidateCommand = new RelayCommand(
                SaveCurrentFastDetectionCandidate,
                CanSaveFastDetectionCandidate);

            // Subscribe to the shared playback clock.
            // Tick and PositionChanged both publish where the clock already is.
            // Seeked means the reviewer asked to be somewhere else.
            _playback.Tick += (_, second) => SyncPlaybackTick(second);
            _playback.PositionChanged += (_, second) => SyncPlaybackPosition(second);
            _playback.Seeked += (_, second) => SyncPlaybackSeek(second);

            ToggleSpeedCommand = new RelayCommand(ToggleSpeed);

            _playback.SpeedChanged += (_, __) =>
            {
                if (_playback.IsFastMode)
                    ClearHighlightedChannel();

                OnPropertyChanged(nameof(IsFastMode));
                OnPropertyChanged(nameof(SpeedText));
            };

            _playback.PlaybackStateChanged += (_, __) =>
            {
                IsPlaying = _playback.IsPlaying;

                // A separate pause selects the time where playback stopped.
                // AlignSignalWindow saves any pending click before it pauses.
                if (!IsPlaying)
                    _selectedNavigationSecond = null;

                if (IsPlaying && _playback.IsFastMode)
                    ClearHighlightedChannel();

                CheckReviewCompletion();
                CommandManager.InvalidateRequerySuggested();
            };
        }

        /// <summary>
        /// Opens the ACQ file and configures the ViewModel for the recording.
        /// Must be called once after construction, before the window is shown.
        /// </summary>
        /// <param name="acqPath">Full path to the .acq file to open.</param>
        /// <param name="reportStartupProgress">
        /// Optional startup-only status callback. It reports the operation
        /// currently running without changing the loading sequence.
        /// </param>
        public void Initialize(
            string acqPath,
            Action<string, int>? reportStartupProgress = null)
        {
            if (_isSaving)
            {
                throw new InvalidOperationException(
                    "Wait for the current seizure save to finish before opening another recording.");
            }

            reportStartupProgress?.Invoke("Preparing the EEG workspace...", 22);

            string fullAcqPath = Path.GetFullPath(acqPath);
            CancelFastDetectionPageBuild();
            bool isSameRecording = string.Equals(
                _initializedAcqPath,
                fullAcqPath,
                StringComparison.OrdinalIgnoreCase);

            // VideoWindowViewModel is initialized first and may already have supplied
            // display settings. Preserve those arrays while reopening the ACQ here.
            double[] requestedZoomFactors = ChannelZoomFactors;
            bool[] requestedVisibility = isSameRecording
                ? ChannelVisibility
                : Array.Empty<bool>();

            // Invalidate every render from a previously opened file before its
            // sample arrays and metadata can be replaced.
            ClearRenderCache();

            // Never pair samples from the prior recording with the incoming
            // recording's labels while the first new window is being prepared.
            ChannelData = Array.Empty<int[]>();
            ChannelLabels = Array.Empty<string>();
            SampleRate = 0;
            StartSecond = 0;
            WindowSecondsValue = 0;
            ResetTargetWindowToDisplayed();
            _hourlyAutoZoomFactors = Array.Empty<double[]>();
            _autoZoomDisplayReferenceAmplitude = 1.0;
            ClearSelection();
            ClearHighlightedChannel();

            reportStartupProgress?.Invoke("Reading acquisition data...", 30);

            lock (_acqReadLock)
                _acqReader.open(fullAcqPath);

            reportStartupProgress?.Invoke("Loading channel metadata...", 54);
            _channelLabelsSnapshot = _acqReader.channelLabels.ToArray();
            ChannelLabels = _channelLabelsSnapshot;
            SampleRate = _acqReader.sampleRate;

            reportStartupProgress?.Invoke("Analyzing hourly signal levels...", 60);
            _hourlyAutoZoomFactors = BuildHourlyAutoZoomFactors();

            // Reset the bounded video caches for this recording, but do not run
            // ffprobe here. The window starts the audit asynchronously after the
            // application is visible, so a large/network video set cannot block
            // the WPF dispatcher during startup.
            reportStartupProgress?.Invoke("Preparing video services...", 73);
            VideoSnippetExportService.PrepareSession(fullAcqPath);
            VideoTimelineWarning = string.Empty;

            reportStartupProgress?.Invoke("Applying channel display settings...", 82);
            SetChannelZoomFactors(requestedZoomFactors);
            SetChannelVisibility(requestedVisibility);
            _initializedAcqPath = fullAcqPath;
            _reviewCompletionRaised = false;
            IsReviewCompleted = false;
            IsSpectrogramChannelSelectionMode = false;
            SpectrogramChannelIndex = null;

            _playback.SetDuration(_acqReader.durationSeconds);
            _playback.SetWindowStart(0);

            SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSecondsSetting);
            PlaybackSecond = 0;

            reportStartupProgress?.Invoke("Loading saved seizure annotations...", 88);
            LoadSavedSelectionsFromDisk();
            RefreshSavedSeizureReviewRows();

            if (!string.IsNullOrWhiteSpace(_acqReader.sampleRateWarning))
                CaptureStatus = $"{_acqReader.sampleRateWarning} {CaptureStatus}";

            reportStartupProgress?.Invoke("Rendering the first EEG window...", 94);
            UpdateSliderValueWithoutSeeking(0);
            _playback.Seek(0);
            RenderInitialWindowSynchronously();
            reportStartupProgress?.Invoke("Finalizing playback state...", 97);
        }

        /// <summary>
        /// Stops this recording's clock and cancels pending EEG work before the
        /// reader is released. Each newly opened recording gets a fresh ViewModel.
        /// </summary>
        public void CloseSession()
        {
            if (_isSessionClosed)
                return;

            _isSessionClosed = true;
            _playback.Pause();
            CancelFastDetectionPageBuild();
            ClearRenderCache();
            _renderGenerationCts.Cancel();
            _prefetchCts.Cancel();
            _initializedAcqPath = null;
        }

        /// <summary>
        /// Probes and caches the video timelines without blocking the caller's
        /// synchronization context. MainWindow starts this after startup has
        /// completed and can display the returned warning when it becomes ready.
        /// </summary>
        public async Task<string> AuditVideoTimelinesAfterStartupAsync()
        {
            string? acqPath = _initializedAcqPath;

            if (string.IsNullOrWhiteSpace(acqPath) || !_acqReader.isOpen)
                return string.Empty;

            string warning = await AuditVideoTimelinesAfterAcqLoadAsync(
                    acqPath,
                    _acqReader.durationSeconds)
                .ConfigureAwait(false);

            // Initialize is documented as a one-time operation, but retain this
            // guard so a stale audit cannot publish a warning for another file.
            if (string.Equals(
                    _initializedAcqPath,
                    acqPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                VideoTimelineWarning = warning;
            }

            return warning;
        }

        private static async Task<string> AuditVideoTimelinesAfterAcqLoadAsync(
            string acqPath,
            int eegDurationSeconds)
        {
            try
            {
                VideoSnippetExportService.PrepareSession(acqPath);
                ChannelVideoCatalog catalog = await Task.Run(
                        () => ChannelVideoCatalog.FromAcqPath(acqPath))
                    .ConfigureAwait(false);
                VideoSnippetExportService.VideoTimelineAuditResult audit =
                    await VideoSnippetExportService.AuditVideoTimelinesAsync(
                        acqPath,
                        catalog,
                        eegDurationSeconds)
                    .ConfigureAwait(false);

                string warning = audit.CreateWarningMessage();

                if (string.IsNullOrWhiteSpace(warning))
                {
                    Trace.TraceInformation(
                        "EEG/video duration audit passed for {0} video channel(s) " +
                        "with a ±{1:0.###} second threshold.",
                        audit.Channels.Count,
                        audit.WarningThresholdSeconds);
                }
                else
                {
                    Trace.TraceWarning(warning);
                }

                return warning;
            }
            catch (Exception ex)
            {
                // EEG review remains usable if video tools are unavailable.
                // A later export retries and returns its detailed error to the UI.
                Trace.TraceWarning($"Background video timeline audit failed: {ex.Message}");
                return
                    "The EEG/video duration check could not be completed, " +
                    "so video synchronization has not been verified.\n\n" +
                    ex.Message +
                    "\n\nSpot-check a known event near the end of this recording " +
                    "before relying on late-recording video alignment or exported clips.";
            }
        }

        public void JumpToReviewProgress(double completePercent)
        {
            if (!_acqReader.isOpen || _acqReader.durationSeconds <= 0)
                return;

            if (double.IsNaN(completePercent) || double.IsInfinity(completePercent) || completePercent <= 0)
                return;

            double clampedPercent = Math.Max(0.0, Math.Min(100.0, completePercent));
            int targetSecond = (int)Math.Round(_acqReader.durationSeconds * clampedPercent / 100.0);
            targetSecond = Math.Max(0, Math.Min(targetSecond, _acqReader.durationSeconds));

            ResetFastDetectionReviewProgress();
            IsFastDetectionMode = false;
            IsFastDetectionSelectionReviewMode = false;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            IsSpectrogramChannelSelectionMode = false;
            ClearSelection();

            int windowStart = GetSeekWindowStart(targetSecond);
            UpdateSliderValueWithoutSeeking(windowStart);
            RenderAtSecond(windowStart, debounce: false);
            _playback.Seek(targetSecond);
            PlaybackSecond = targetSecond;

            CaptureStatus =
                $"Resumed previous review position: {clampedPercent:0.###}% complete ({targetSecond}s).";

            CommandManager.InvalidateRequerySuggested();
        }

        public void SetReviewCompletionStatus(bool isCompleted)
        {
            IsReviewCompleted = isCompleted;
            _reviewCompletionRaised = isCompleted;
        }

        public void SetReviewProgressEnabled(bool isEnabled)
        {
            IsReviewProgressEnabled = isEnabled;
        }

        /// <summary>
        /// Creates the recording's seizure summary file if it does not exist yet
        /// and returns its path. An existing summary is left unchanged.
        /// </summary>
        public string EnsureSeizureSummaryFileExists()
            => _seizureCaptureService.EnsureSummaryFileExists();

        public void EnterFastDetectionMode()
        {
            if (!_acqReader.isOpen)
            {
                FastDetectionStatus = "Open an ACQ file before using fast detection.";
                return;
            }

            _playback.Pause();
            IsPlaying = _playback.IsPlaying;

            IsSeizureCaptureMode = false;
            IsSpectrogramChannelSelectionMode = false;
            _pendingCaptureStart = null;
            ClearSelection();
            ClearHighlightedChannel();

            IsFastDetectionMode = true;
            IsFastDetectionSelectionReviewMode = false;
            CancelFastDetectionPageBuild();
            _fastDetectionPageIndex = 0;
            _fastDetectionReviewIndex = 0;
            _fastDetectionRecords.Clear();
            _visibleFastDetectionRecords = Array.Empty<FastDetectionRecord>();
            _temporaryFastDetectionSelectionIds.Clear();
            ResetFastDetectionReviewProgress();
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            FastDetectionReviewStatus = string.Empty;
            RaiseFastDetectionSelectionPropertiesChanged();

            try
            {
                string detectionPath = FindFastDetectionFile();
                _fastDetectionRecords.AddRange(LoadFastDetectionRecords(detectionPath));
                RebuildVisibleFastDetectionRecords();

                if (_fastDetectionRecords.Count == 0)
                {
                    FastDetectionStatus = $"No valid detections were found in: {detectionPath}";
                    RaiseFastDetectionPagePropertiesChanged();
                    CommandManager.InvalidateRequerySuggested();
                    return;
                }

                FastDetectionStatus = $"Loaded {_fastDetectionRecords.Count} detection(s) from: {detectionPath}";
                ApplyFastDetectionPage();
            }
            catch (Exception ex)
            {
                FastDetectionStatus = $"Could not load fast detection file: {ex.Message}";
                FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
                RaiseFastDetectionPagePropertiesChanged();
            }

            CommandManager.InvalidateRequerySuggested();
        }

        private void ExitFastDetectionMode()
        {
            ResetFastDetectionReviewProgress();
            CancelFastDetectionPageBuild();
            IsFastDetectionMode = false;
            IsFastDetectionSelectionReviewMode = false;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            CaptureStatus = "Seizure capture off. Click EEG signal to jump video.";
            RenderAtSecond(SliderValue);
            CommandManager.InvalidateRequerySuggested();
        }

        private void FastDetectionPreviousPage()
        {
            if (!CanMoveFastDetectionPrevious())
                return;

            _fastDetectionPageIndex--;
            ApplyFastDetectionPage();
        }

        private void FastDetectionNextPage()
        {
            if (!CanMoveFastDetectionNext())
                return;

            _fastDetectionPageIndex++;
            ApplyFastDetectionPage();
        }

        private bool CanMoveFastDetectionPrevious()
            => IsFastDetectionMode && !IsFastDetectionSelectionReviewMode && _fastDetectionPageIndex > 0;

        private bool CanMoveFastDetectionNext()
            => IsFastDetectionMode && !IsFastDetectionSelectionReviewMode && _fastDetectionPageIndex + 1 < GetFastDetectionPageCount();

        /// <summary>Counts pages after excluding detections on unchecked channels.</summary>
        private int GetFastDetectionPageCount()
        {
            if (_visibleFastDetectionRecords.Length == 0)
                return 0;

            return (_visibleFastDetectionRecords.Length + FastDetectionSnippetsPerPage - 1) / FastDetectionSnippetsPerPage;
        }

        /// <summary>Uses the same channel checkboxes as the normal EEG display.</summary>
        private bool IsFastDetectionChannelVisible(int channelIndex)
            => channelIndex >= 0 && channelIndex < ChannelVisibility.Length && ChannelVisibility[channelIndex];

        /// <summary>Filters before paging while retaining original detection IDs and temporary selections.</summary>
        private void RebuildVisibleFastDetectionRecords()
        {
            _visibleFastDetectionRecords = _fastDetectionRecords
                .Where(record => IsFastDetectionChannelVisible(record.ChannelIndex))
                .ToArray();

            _fastDetectionPageIndex = Math.Clamp(_fastDetectionPageIndex, 0, Math.Max(0, GetFastDetectionPageCount() - 1));
        }

        private void RaiseFastDetectionPagePropertiesChanged()
        {
            OnPropertyChanged(nameof(FastDetectionPageText));
            RaiseFastDetectionSelectionPropertiesChanged();
        }

        private void RaiseFastDetectionSelectionPropertiesChanged()
        {
            OnPropertyChanged(nameof(FastDetectionSelectedCount));
            OnPropertyChanged(nameof(FastDetectionSelectionText));
            OnPropertyChanged(nameof(FastDetectionReviewText));
            OnPropertyChanged(nameof(IsFastDetectionReviewFinished));
            OnPropertyChanged(nameof(ShowFastDetectionReviewProgress));
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>Builds the current filtered page; checkbox refreshes do not mark the recording complete.</summary>
        private async void ApplyFastDetectionPage(bool allowReviewCompletion = true)
        {
            if (_isSessionClosed)
                return;

            int startIndex = _fastDetectionPageIndex * FastDetectionSnippetsPerPage;
            FastDetectionRecord[] records = _visibleFastDetectionRecords
                .Skip(startIndex)
                .Take(FastDetectionSnippetsPerPage)
                .ToArray();

            int duration = _acqReader.durationSeconds;
            int channelCount = _acqReader.channelCount;
            int sampleRate = SampleRate;
            int windowSeconds = WindowSecondsSetting;
            bool suppressSixtyHz = IsSixtyHzSuppressorEnabled;
            string[] labels = _channelLabelsSnapshot;
            HashSet<int> selectedIds = new HashSet<int>(
                _temporaryFastDetectionSelectionIds);

            int requestVersion = Interlocked.Increment(
                ref _fastDetectionPageBuildVersion);

            CancellationTokenSource? previousCts = _fastDetectionPageBuildCts;
            CancellationTokenSource cts = new CancellationTokenSource();
            _fastDetectionPageBuildCts = cts;
            previousCts?.Cancel();

            // Page number/buttons can update immediately while sample copying
            // and optional filtering happen away from the dispatcher.
            RaiseFastDetectionPagePropertiesChanged();
            if (allowReviewCompletion)
                MarkReviewCompleteIfLastFastDetectionPage();

            try
            {
                FastDetectionSnippet[] snippets = await Task.Run(() =>
                {
                    List<FastDetectionSnippet> built =
                        new List<FastDetectionSnippet>(records.Length);

                    foreach (FastDetectionRecord record in records)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        FastDetectionSnippet? snippet = TryCreateFastDetectionSnippet(
                            record,
                            duration,
                            channelCount,
                            sampleRate,
                            windowSeconds,
                            suppressSixtyHz,
                            labels,
                            selectedIds,
                            cts.Token);

                        if (snippet != null)
                            built.Add(snippet);
                    }

                    return built.ToArray();
                }, cts.Token);

                if (cts.IsCancellationRequested ||
                    requestVersion != _fastDetectionPageBuildVersion ||
                    !IsFastDetectionMode)
                {
                    return;
                }

                FastDetectionSnippets = snippets;
                RaiseFastDetectionPagePropertiesChanged();
            }
            catch (OperationCanceledException)
            {
                // A newer page/filter/selection request superseded this work.
            }
            catch (Exception ex)
            {
                if (requestVersion == _fastDetectionPageBuildVersion)
                {
                    FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
                    FastDetectionStatus = $"Could not prepare fast detection page: {ex.Message}";
                    RaiseFastDetectionPagePropertiesChanged();
                }
            }
            finally
            {
                if (ReferenceEquals(_fastDetectionPageBuildCts, cts))
                    _fastDetectionPageBuildCts = null;

                cts.Dispose();
            }
        }

        private FastDetectionSnippet? TryCreateFastDetectionSnippet(
            FastDetectionRecord record,
            int duration,
            int channelCount,
            int sampleRate,
            int windowSeconds,
            bool suppressSixtyHz,
            IReadOnlyList<string> labels,
            ISet<int> selectedIds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (record.ChannelIndex < 0 || record.ChannelIndex >= channelCount)
                return null;

            if (duration <= 0)
                return null;

            int halfWindow = windowSeconds / 2;
            int startSecond = Math.Max(0, record.MiddleSecond - halfWindow);
            int endSecond = Math.Min(duration, startSecond + windowSeconds);

            if (endSecond - startSecond < windowSeconds)
                startSecond = Math.Max(0, endSecond - windowSeconds);

            int lengthSeconds = endSecond - startSecond;
            if (lengthSeconds <= 0)
                return null;

            string label = EegLabel.Resolve(labels, record.ChannelIndex);
            int[] displaySamples = suppressSixtyHz
                ? ReadFirFilteredChannel(
                    record.ChannelIndex,
                    startSecond,
                    lengthSeconds,
                    sampleRate,
                    cancellationToken)
                : ReadAcqChannel(
                    record.ChannelIndex,
                    startSecond,
                    lengthSeconds);

            cancellationToken.ThrowIfCancellationRequested();

            return new FastDetectionSnippet(
                record.DetectionId,
                record.ChannelIndex,
                label,
                record.MiddleSecond,
                startSecond,
                endSecond,
                sampleRate,
                displaySamples,
                selectedIds.Contains(record.DetectionId));
        }

        private void CancelFastDetectionPageBuild()
        {
            Interlocked.Increment(ref _fastDetectionPageBuildVersion);
            _fastDetectionPageBuildCts?.Cancel();
        }

        private bool CanToggleFastDetectionSelection(FastDetectionSnippet snippet)
            => snippet != null && IsFastDetectionMode && !IsFastDetectionSelectionReviewMode &&
               !_isSaving && IsFastDetectionChannelVisible(snippet.ChannelIndex);

        private void ToggleFastDetectionSelection(FastDetectionSnippet snippet)
        {
            if (!CanToggleFastDetectionSelection(snippet))
                return;

            if (_temporaryFastDetectionSelectionIds.Contains(snippet.DetectionId))
            {
                _temporaryFastDetectionSelectionIds.Remove(snippet.DetectionId);
                FastDetectionReviewStatus = $"Unselected Ch {snippet.ChannelNumber} ({snippet.ChannelLabel}) at {snippet.MiddleSecond}s.";
            }
            else
            {
                _temporaryFastDetectionSelectionIds.Add(snippet.DetectionId);
                FastDetectionReviewStatus = $"Temporarily selected Ch {snippet.ChannelNumber} ({snippet.ChannelLabel}) at {snippet.MiddleSecond}s.";
            }

            ApplyFastDetectionPage();
            RaiseFastDetectionSelectionPropertiesChanged();
        }

        private bool CanReviewFastDetectionSelections()
            => IsFastDetectionMode && !IsFastDetectionSelectionReviewMode && FastDetectionSelectedCount > 0 && !_isSaving;

        /// <summary>
        /// Clears progress when leaving this pass or choosing a new selection set.
        /// </summary>
        private void ResetFastDetectionReviewProgress()
        {
            _fastDetectionReviewSelectionIds.Clear();
            _visitedFastDetectionReviewIds.Clear();
            RaiseFastDetectionSelectionPropertiesChanged();
        }

        private void StartFastDetectionSelectionReview()
        {
            IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

            if (selectedRecords.Count == 0)
            {
                FastDetectionReviewStatus = "No detections have been temporarily selected yet.";
                RaiseFastDetectionSelectionPropertiesChanged();
                return;
            }

            // Freeze the denominator for this review pass before any saved
            // candidates are removed from the temporary selection list.
            ResetFastDetectionReviewProgress();
            foreach (FastDetectionRecord record in selectedRecords)
                _fastDetectionReviewSelectionIds.Add(record.DetectionId);

            // Review happens on the normal EEG screen. Temporary selections are not written to disk.
            CancelFastDetectionPageBuild();
            IsFastDetectionMode = false;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            IsFastDetectionSelectionReviewMode = true;
            _fastDetectionReviewIndex = 0;
            ShowCurrentFastDetectionReviewCandidate();
        }

        private bool CanMoveFastDetectionSelectedPrevious()
            => IsFastDetectionSelectionReviewMode && GetSelectedFastDetectionRecords().Count > 1 && !_isSaving;

        private bool CanMoveFastDetectionSelectedNext()
            => IsFastDetectionSelectionReviewMode && GetSelectedFastDetectionRecords().Count > 1 && !_isSaving;

        private void FastDetectionSelectedPrevious()
        {
            IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

            if (selectedRecords.Count == 0)
                return;

            // Wrap around so the reviewer can always move backward,
            // even from the first candidate.
            _fastDetectionReviewIndex = (_fastDetectionReviewIndex - 1 + selectedRecords.Count) % selectedRecords.Count;
            ShowCurrentFastDetectionReviewCandidate();
        }

        private void FastDetectionSelectedNext()
        {
            IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

            if (selectedRecords.Count == 0)
                return;

            // Wrap around so the reviewer can keep moving forward without
            // getting stuck on the last candidate.
            _fastDetectionReviewIndex = (_fastDetectionReviewIndex + 1) % selectedRecords.Count;
            ShowCurrentFastDetectionReviewCandidate();
        }

        private void ExitFastDetectionReview()
        {
            ResetFastDetectionReviewProgress();
            CancelFastDetectionPageBuild();
            IsFastDetectionSelectionReviewMode = false;
            IsFastDetectionMode = false;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            ClearHighlightedChannel();
            FastDetectionReviewStatus = "Exited fast detection review. Temporary selections are still kept until you reopen fast detection or close the file.";
            CaptureStatus = "Seizure capture off. Click EEG signal to jump video.";
            RenderAtSecond(SliderValue);
            RaiseFastDetectionSelectionPropertiesChanged();
            CommandManager.InvalidateRequerySuggested();
        }

        private void BackToFastDetectionList()
        {
            ResetFastDetectionReviewProgress();
            _playback.Pause();
            IsPlaying = _playback.IsPlaying;

            IsFastDetectionSelectionReviewMode = false;
            IsFastDetectionMode = true;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            ApplyFastDetectionPage();
            FastDetectionReviewStatus = string.Empty;
            RaiseFastDetectionSelectionPropertiesChanged();
            CommandManager.InvalidateRequerySuggested();
        }
        private bool CanSaveFastDetectionCandidate()
            => IsFastDetectionSelectionReviewMode && GetCurrentFastDetectionReviewRecord() != null && !_isSaving;

        private async void SaveCurrentFastDetectionCandidate()
        {
            FastDetectionRecord? record = GetCurrentFastDetectionReviewRecord();

            if (record == null)
                return;

            if (!TryGetFastDetectionSaveWindow(record.MiddleSecond, out int startSecond, out int endSecond))
            {
                FastDetectionReviewStatus = "Could not save detection because the time window was invalid.";
                RaiseFastDetectionSelectionPropertiesChanged();
                return;
            }

            SeizureDetailsRequest detailsRequest = CreateSeizureDetailsRequest(
                record.ChannelIndex,
                startSecond,
                endSecond);
            SeizureDetails? details = RequestSeizureDetails(detailsRequest);

            if (details == null)
            {
                FastDetectionReviewStatus = "Save cancelled. The detection is still temporarily selected.";
                RaiseFastDetectionSelectionPropertiesChanged();
                return;
            }

            // Secondary review never writes to the primary seizure file.
            if (IsSecondaryReview)
            {
                AddSecondaryReviewSeizure(
                    record.ChannelIndex,
                    startSecond,
                    endSecond,
                    details.SeizureType,
                    details.Notes);

                _temporaryFastDetectionSelectionIds.Remove(record.DetectionId);

                FastDetectionStatus = $"Saved selected detection as seizure at {startSecond}s to {endSecond}s.";
                FastDetectionReviewStatus = $"Saved confirmed seizure: Ch {record.ChannelIndex + 1}, {startSecond}s to {endSecond}s.";

                ContinueFastDetectionReviewAfterSelectionChanged();
                return;
            }

            _isSaving = true;
            CommandManager.InvalidateRequerySuggested();

            try
            {
                FastDetectionReviewStatus = "Saving selected detection as a confirmed seizure...";

                SeizureCaptureService.SaveSeizureResult saveResult = await _seizureCaptureService.SaveSeizureAsync(
                    record.ChannelIndex,
                    startSecond,
                    endSecond,
                    details.SeizureType,
                    details.Notes);

                AddSavedSelection(record.ChannelIndex, startSecond, endSecond);

                _temporaryFastDetectionSelectionIds.Remove(record.DetectionId);

                FastDetectionStatus = $"Saved selected detection as seizure at {startSecond}s to {endSecond}s.";
                FastDetectionReviewStatus = $"Saved confirmed seizure: Ch {record.ChannelIndex + 1}, {startSecond}s to {endSecond}s. Text file: {saveResult.TextSnippetPath}";

                ContinueFastDetectionReviewAfterSelectionChanged();
            }
            catch (Exception ex)
            {
                FastDetectionReviewStatus = $"Could not save selected detection: {ex.Message}";
                RaiseFastDetectionSelectionPropertiesChanged();
            }
            finally
            {
                _isSaving = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void ContinueFastDetectionReviewAfterSelectionChanged()
        {
            IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

            if (selectedRecords.Count == 0)
            {
                IsFastDetectionSelectionReviewMode = false;
                _fastDetectionReviewIndex = 0;
                FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
                FastDetectionReviewStatus = "No temporarily selected detections remain.";
                CaptureStatus = "Fast review finished. Seizure capture off. Click EEG signal to jump video.";
                RaiseFastDetectionSelectionPropertiesChanged();
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            if (_fastDetectionReviewIndex >= selectedRecords.Count)
                _fastDetectionReviewIndex = selectedRecords.Count - 1;

            if (IsFastDetectionMode)
            {
                ApplyFastDetectionPage();
                RaiseFastDetectionSelectionPropertiesChanged();
                return;
            }

            ShowCurrentFastDetectionReviewCandidate();
        }

        private IReadOnlyList<FastDetectionRecord> GetSelectedFastDetectionRecords()
        {
            return _visibleFastDetectionRecords
                .Where(record => _temporaryFastDetectionSelectionIds.Contains(record.DetectionId))
                .ToArray();
        }

        private FastDetectionRecord? GetCurrentFastDetectionReviewRecord()
        {
            IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

            if (selectedRecords.Count == 0)
                return null;

            if (_fastDetectionReviewIndex < 0)
                _fastDetectionReviewIndex = 0;

            if (_fastDetectionReviewIndex >= selectedRecords.Count)
                _fastDetectionReviewIndex = selectedRecords.Count - 1;

            return selectedRecords[_fastDetectionReviewIndex];
        }

        /// <summary>Opens the selected detection and starts playback at its displayed window's beginning.</summary>
        private void ShowCurrentFastDetectionReviewCandidate(bool allowReviewCompletion = true)
        {
            FastDetectionRecord? record = GetCurrentFastDetectionReviewRecord();

            if (record == null)
            {
                IsFastDetectionSelectionReviewMode = false;
                FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
                FastDetectionReviewStatus = "No temporarily selected detections to review.";
                RaiseFastDetectionSelectionPropertiesChanged();
                return;
            }

            // Stop the previous candidate before changing the viewport or playback rate.
            _playback.Pause();
            _playback.SetRealTimeMode();

            if (_fastDetectionReviewSelectionIds.Contains(record.DetectionId))
                _visitedFastDetectionReviewIds.Add(record.DetectionId);

            // Review candidates on the normal EEG plot, not on the fast detection plot.
            IsFastDetectionMode = false;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();

            IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();
            string label = EegLabel.Resolve(_acqReader.channelLabels, record.ChannelIndex);

            int centeredWindowStart = GetCenteredWindowStart(record.MiddleSecond);
            UpdateSliderValueWithoutSeeking(centeredWindowStart);
            RenderAtSecond(centeredWindowStart, debounce: false);
            HighlightedChannelIndex = record.ChannelIndex;

            FastDetectionReviewStatus =
                $"Temporary detection {_fastDetectionReviewIndex + 1} of {selectedRecords.Count}: " +
                $"Ch {record.ChannelIndex + 1} ({label}) at {record.MiddleSecond}s.";

            CaptureStatus =
                $"Fast detection candidate opened: Ch {record.ChannelIndex + 1} ({label}) at {record.MiddleSecond}s.";

            RequestVideoForFastDetectionRecord(record, centeredWindowStart);
            if (allowReviewCompletion)
                MarkReviewCompleteIfFastDetectionSelectionFinished();
            RaiseFastDetectionSelectionPropertiesChanged();
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>
        /// Reaching the final fast-detection page completes the file when the
        /// reviewer has not selected any detections for individual review.
        /// ApplyFastDetectionPage also runs after a selection is removed, so
        /// clearing the final selection while on the last page is handled too.
        /// </summary>
        private void MarkReviewCompleteIfLastFastDetectionPage()
        {
            if (!IsFastDetectionMode || IsFastDetectionSelectionReviewMode)
                return;

            if (FastDetectionSelectedCount != 0)
                return;

            int pageCount = GetFastDetectionPageCount();

            if (pageCount <= 0 || _fastDetectionPageIndex != pageCount - 1)
                return;

            MarkWholeFileReviewComplete(_acqReader.durationSeconds);
        }

        /// <summary>
        /// Marks completion only after every candidate in this pass has been
        /// opened; wrapping backward to the last candidate cannot skip the others.
        /// </summary>
        private void MarkReviewCompleteIfFastDetectionSelectionFinished()
        {
            if (!IsFastDetectionReviewFinished)
                return;

            MarkWholeFileReviewComplete(_acqReader.durationSeconds);
        }

        /// <summary>
        /// Publishes one whole-file completion event for normal EEG review and
        /// both fast-detection completion paths. Reviewing must be enabled;
        /// otherwise neither in-memory status nor the settings file is changed.
        /// </summary>
        private void MarkWholeFileReviewComplete(int completionSecond)
        {
            if (!IsReviewProgressEnabled || _reviewCompletionRaised)
                return;

            int durationSeconds = _acqReader.durationSeconds;

            if (durationSeconds <= 0)
                return;

            _reviewCompletionRaised = true;
            IsReviewCompleted = true;
            ReviewCompletionReached?.Invoke(
                Math.Max(0, Math.Min(completionSecond, durationSeconds)),
                durationSeconds);
        }

        private int GetCenteredWindowStart(int second)
        {
            if (WindowSecondsSetting <= 0)
                return ClampWindowStart(second);

            int centeredStart = Math.Max(0, second - WindowSecondsSetting / 2);
            return ClampWindowStart(centeredStart);
        }

        /// <summary>Seeks the video and shared EEG playhead to the beginning of the displayed candidate.</summary>
        private void RequestVideoForFastDetectionRecord(FastDetectionRecord record, int startSecond)
        {
            // Fire before Seek so the video VM has the selected channel before the shared clock raises Seeked.
            VideoPointRequested?.Invoke(record.ChannelIndex, startSecond);
            _playback.Seek(startSecond);
            PlaybackSecond = _playback.CurrentSecond;

            if (!_playback.IsPlaying)
                _playback.Play();

            IsPlaying = _playback.IsPlaying;
            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));
        }

        private bool TryGetFastDetectionSaveWindow(int middleSecond, out int startSecond, out int endSecond)
        {
            startSecond = 0;
            endSecond = 0;

            int duration = _acqReader.durationSeconds;
            if (duration <= 0)
                return false;

            int halfWindow = FastDetectionSavedSnippetSeconds / 2;
            startSecond = Math.Max(0, middleSecond - halfWindow);
            endSecond = Math.Min(duration, startSecond + FastDetectionSavedSnippetSeconds);

            if (endSecond - startSecond < FastDetectionSavedSnippetSeconds)
                startSecond = Math.Max(0, endSecond - FastDetectionSavedSnippetSeconds);

            return endSecond > startSecond;
        }

        private string FindFastDetectionFile()
        {
            string acqPath = _acqReader.filePath;
            string folder = Path.GetDirectoryName(acqPath) ?? string.Empty;

            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                throw new FileNotFoundException("The ACQ folder could not be found.", folder);

            string acqFileName = Path.GetFileName(acqPath);

            string? matchingPath = Directory
                .EnumerateFiles(folder, acqFileName + "*.det")
                .OrderByDescending(File.GetLastWriteTime)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(matchingPath))
                return matchingPath;

            string acqStem = Path.GetFileNameWithoutExtension(acqPath);
            matchingPath = Directory
                .EnumerateFiles(folder, acqStem + "*.det")
                .OrderByDescending(File.GetLastWriteTime)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(matchingPath))
                return matchingPath;

            throw new FileNotFoundException(
                $"No .det file was found beside the ACQ file. Expected a file beginning with '{acqFileName}', such as '{acqFileName}_Version3_16-Apr-29-2026.det'.");
        }

        private static IReadOnlyList<FastDetectionRecord> LoadFastDetectionRecords(string detectionPath)
        {
            List<FastDetectionRecord> records = new List<FastDetectionRecord>();

            foreach (string rawLine in File.ReadLines(detectionPath))
            {
                if (TryParseFastDetectionLine(rawLine, out FastDetectionRecord? record) && record != null)
                {
                    records.Add(new FastDetectionRecord(
                        records.Count,
                        record.ChannelIndex,
                        record.MiddleSecond));
                }
            }

            return records;
        }

        private static bool TryParseFastDetectionLine(string rawLine, out FastDetectionRecord? record)
        {
            record = null;

            if (string.IsNullOrWhiteSpace(rawLine))
                return false;

            string trimmed = rawLine.Trim();

            if (trimmed.StartsWith("#", StringComparison.Ordinal))
                return false;

            string[] parts = trimmed.Split(
                new[] { ',', '\t', ' ', ';' },
                StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2)
                return false;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int channelNumber))
                return false;

            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double middleSecondValue))
                return false;

            int channelIndex = channelNumber - 1;
            if (channelIndex < 0)
                return false;

            int middleSecond = Math.Max(0, (int)Math.Round(middleSecondValue));
            record = new FastDetectionRecord(-1, channelIndex, middleSecond);
            return true;
        }

        /// <summary>Places the selected time at the right edge, or continues backward from that edge.</summary>
        private void SkipBackward() => AlignSignalWindow(moveForward: false);

        /// <summary>Places the selected time at the left edge, or continues forward from that edge.</summary>
        private void SkipForward() => AlignSignalWindow(moveForward: true);

        /// <summary>Aligns an EEG window to the plot selection and keeps the paused video at that time.</summary>
        private void AlignSignalWindow(bool moveForward)
        {
            if (_isSessionClosed || !_acqReader.isOpen || _acqReader.durationSeconds <= 0 ||
                WindowSecondsSetting <= 0 || IsCaptureWindowLocked || IsFastDetectionMode)
            {
                return;
            }

            // A normal plot click also starts video playback. Preserve the actual
            // clicked second even if that video has advanced before the arrow press.
            int? selectedSecond = _selectedNavigationSecond;
            int currentWindowStart = _targetWindowStart;
            int currentWindowEnd = currentWindowStart + GetTargetWindowLength();
            _playback.Pause();

            int alignmentSecond = Math.Clamp(selectedSecond ?? _playback.CurrentSecond, 0, _acqReader.durationSeconds - 1);

            // Once aligned, another press in the same direction turns a full page.
            // A fresh click always takes precedence, including a click at an edge.
            if (!selectedSecond.HasValue)
            {
                if (moveForward && alignmentSecond == currentWindowStart)
                    alignmentSecond = Math.Min(_acqReader.durationSeconds - 1, currentWindowEnd);
                else if (!moveForward && alignmentSecond == currentWindowEnd)
                    alignmentSecond = currentWindowStart;
            }

            int windowStart = ClampWindowStart(moveForward ? alignmentSecond : alignmentSecond - WindowSecondsSetting);
            _selectedNavigationSecond = null;

            // Record the requested window before Seek. Rendering can finish later;
            // seek-following must not replace this exact position with a page multiple.
            UpdateSliderValueWithoutSeeking(windowStart);
            RenderAtSecond(windowStart, debounce: false);
            _playback.Seek(alignmentSecond);
            IsPlaying = _playback.IsPlaying;
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>
        /// Moves the normal EEG window by half of the selected page length.
        /// A wheel-up notch moves earlier and wheel-down moves later.
        /// </summary>
        public bool ScrollSignalWindow(int wheelDelta)
        {
            if (wheelDelta == 0 ||
                !_acqReader.isOpen ||
                IsFastDetectionMode ||
                _pendingCaptureStart != null)
            {
                return false;
            }

            int stepSeconds = Math.Max(1, WindowSecondsSetting / 2);
            int requestedStart = wheelDelta > 0
                ? SliderValue - stepSeconds
                : SliderValue + stepSeconds;

            SetSliderValue(
                Math.Max(0, Math.Min(SliderMaximum, requestedStart)),
                debounceRender: false);
            return true;
        }

        /// <summary>
        /// Delegates to the shared PlaybackService, then syncs IsPlaying
        /// so the Play/Pause button label updates via the converter binding.
        /// </summary>
        private void TogglePlayback()
        {
            _playback.TogglePlayPause();
            IsPlaying = _playback.IsPlaying;
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>
        /// Moves to the next detection page in fast detection selection,
        /// or applies the existing EEG paging and fast playback shortcut.
        /// </summary>
        private void HandleRightArrowHotKey()
        {
            if (_pendingCaptureStart != null)
                return;

            if (IsFastDetectionMode)
            {
                FastDetectionNextPage();
                return;
            }

            // Speed changes apply only while fast play is running. When playback is
            // paused (for example after marking a seizure during fast play), Right
            // Arrow flips to the next page, as the hotkey help describes.
            if (IsFastMode && _playback.IsPlaying)
            {
                // In fast mode, a shorter pause between screens means faster playback.
                int oldDelay = ScreenChangeDelaySeconds;
                int newDelay = Math.Max(2, oldDelay - 1);
                ScreenChangeDelaySeconds = newDelay;
                CaptureStatus = newDelay == oldDelay
                    ? $"Fast playback is already at maximum speed: one {WindowSecondsSetting}s screen every {newDelay}s."
                    : $"Fast speed increased: one {WindowSecondsSetting}s screen every {newDelay}s.";
                return;
            }

            SkipForward();
        }

        /// <summary>
        /// Moves to the previous detection page in fast detection selection,
        /// or applies the existing EEG paging and fast playback shortcut.
        /// </summary>
        private void HandleLeftArrowHotKey()
        {
            if (_pendingCaptureStart != null)
                return;

            if (IsFastDetectionMode)
            {
                FastDetectionPreviousPage();
                return;
            }

            // See HandleRightArrowHotKey: paused playback always pages.
            if (IsFastMode && _playback.IsPlaying)
            {
                // Match the 1-5 second range offered in the video-window settings.
                int oldDelay = ScreenChangeDelaySeconds;
                int newDelay = Math.Min(5, oldDelay + 1);
                ScreenChangeDelaySeconds = newDelay;
                CaptureStatus = newDelay == oldDelay
                    ? $"Fast playback is already at minimum speed: one {WindowSecondsSetting}s screen every {newDelay}s."
                    : $"Fast speed decreased: one {WindowSecondsSetting}s screen every {newDelay}s.";
                return;
            }

            SkipBackward();
        }

        private void HandleUpArrowHotKey()
        {
            if (_pendingCaptureStart != null)
                return;

            if (IsFastDetectionMode)
                return;

            if (IsFastMode)
            {
                _playback.SetRealTimeMode();
                IsPlaying = _playback.IsPlaying;
                CaptureStatus = IsPlaying
                    ? "Normal-time playback selected."
                    : "Normal time selected. Playback remains paused.";

                OnPropertyChanged(nameof(IsFastMode));
                OnPropertyChanged(nameof(SpeedText));
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            ToggleSpeed();
        }

        private void HandleDownArrowHotKey()
        {
            if (_pendingCaptureStart != null)
                return;

            if (IsFastDetectionMode)
                return;

            TogglePlayback();
        }

        private bool CanAcceptPlotClick(SeizureCapturePoint _)
        {
            // Plot clicks are valid while playback is running.
            // Seizure capture mode decides whether the click marks a seizure
            // or jumps the video, but saving still blocks duplicate clicks.
            return !_isSaving;
        }

        private void SyncPlaybackTick(int second)
        {
            if (_isSessionClosed)
                return;

            PlaybackSecond = second;
            CheckReviewCompletion();

            if (IsCaptureWindowLocked)
                return;

            int windowStart = GetWindowStartForPlaybackSecond(second);

            // Compare with the requested window, not the displayed one, so a
            // page turn that is still rendering is not requested again.
            if (windowStart != _targetWindowStart)
            {
                _selectedNavigationSecond = null;
                RenderAtSecond(windowStart, debounce: false);
            }

            UpdateSliderValueWithoutSeeking(windowStart);
        }

        private void SyncPlaybackSeek(int second)
        {
            if (_isSessionClosed)
                return;

            _selectedNavigationSecond = null;
            PlaybackSecond = second;
            CheckReviewCompletion();
            FollowPlaybackWindow(second);
        }

        /// <summary>
        /// A pause or speed change moved the published second. The window follows
        /// so the reviewer sees where the clock actually stopped, but the change
        /// is not treated as reviewer seek intent and the marker is not touched.
        /// </summary>
        private void SyncPlaybackPosition(int second)
        {
            if (_isSessionClosed)
                return;

            PlaybackSecond = second;
            CheckReviewCompletion();
            FollowPlaybackWindow(second);
        }

        private void FollowPlaybackWindow(int second)
        {
            if (IsCaptureWindowLocked)
                return;

            if (_acqReader.durationSeconds <= 0 || WindowSecondsSetting <= 0)
                return;

            // Use the most recently requested window. A caller that just asked
            // for a window (slider drag, saved seizure, fast-detection review) and
            // then seeks inside it must not have that render replaced because the
            // asynchronous render has not updated StartSecond yet.
            int requestedStart = _targetWindowStart;
            int requestedEnd = requestedStart + GetTargetWindowLength();

            // Backward alignment intentionally leaves the paused marker exactly
            // on the right edge. Treat that edge as visible so Seek does not snap
            // the requested window back to a fixed page boundary.
            if (second >= requestedStart &&
                (second < requestedEnd || (!_playback.IsPlaying && second == requestedEnd)))
                return;

            int windowStart = GetSeekWindowStart(second);
            RenderAtSecond(windowStart, debounce: false);
            UpdateSliderValueWithoutSeeking(windowStart);
        }

        private void CheckReviewCompletion()
        {
            if (_isSessionClosed)
                return;

            if (!IsReviewProgressEnabled)
                return;

            if (_reviewCompletionRaised)
                return;

            int durationSeconds = _acqReader.durationSeconds;
            if (durationSeconds <= 0)
                return;

            // CurrentSecond is deliberately capped at the final readable bin.
            // Completion therefore uses the exact clock position, whose terminal
            // boundary is DurationSeconds rather than DurationSeconds - 1.
            if (_playback.GetCurrentPositionSeconds() < durationSeconds)
                return;

            MarkWholeFileReviewComplete(durationSeconds);
        }

        private void LoadSavedSelectionsFromDisk()
        {
            if (IsSecondaryReview)
            {
                LoadSecondaryReviewSelections();
                return;
            }

            _savedSelections.Clear();

            try
            {
                IReadOnlyList<SeizureCaptureService.SavedSeizureRecord> existingSeizures =
                    _seizureCaptureService.LoadSavedSeizureRecords();

                int skippedCount = 0;

                foreach (SeizureCaptureService.SavedSeizureRecord record in existingSeizures)
                {
                    int channelIndex = ResolveSavedChannelIndex(
                        record.ChannelNumber,
                        record.AnimalId);

                    if (channelIndex < 0)
                    {
                        skippedCount++;
                        continue;
                    }

                    _savedSelections.Add(
                        new SavedSeizureSelection(
                            channelIndex,
                            record.StartSecond,
                            record.EndSecond,
                            record.SummaryLineIndex));
                }

                SavedSelections = _savedSelections.ToArray();

                if (_savedSelections.Count > 0 && skippedCount == 0)
                {
                    CaptureStatus =
                        $"Loaded {_savedSelections.Count} previously marked seizure(s). " +
                        "Seizure capture off. Click EEG signal to jump video.";
                }
                else if (_savedSelections.Count > 0)
                {
                    CaptureStatus =
                        $"Loaded {_savedSelections.Count} previously marked seizure(s). " +
                        $"Skipped {skippedCount} seizure(s) because their stored channel was not available.";
                }
                else
                {
                    CaptureStatus =
                        "No previous seizure selections found. " +
                        "Seizure capture off. Click EEG signal to jump video.";
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Could not load saved seizure selections: {ex}");
                SavedSelections = Array.Empty<SavedSeizureSelection>();
                string errorMessage = ex.Message.Replace('\r', ' ').Replace('\n', ' ');
                CaptureStatus =
                    $"Could not load saved seizure selections ({errorMessage}). " +
                    "The recording remains available.";
            }
        }

        private void RefreshSavedSeizureReviewRows()
        {
            if (!_acqReader.isOpen)
            {
                SavedSeizureReviewRows = Array.Empty<SavedSeizureReviewRow>();
                SavedSeizureReviewStatus = "Saved Seizures: open a file to load saved seizures.";
                return;
            }

            if (IsSecondaryReview)
            {
                // The Saved Seizures popup shows the secondary reviewer's own
                // in-memory selections, never the primary summary file.
                IReadOnlyList<SeizureCaptureService.SavedSeizureRecord> secondaryRecords =
                    BuildSecondaryReviewRecords();

                SavedSeizureReviewRows = secondaryRecords
                    .Select((record, index) => new SavedSeizureReviewRow(record, index + 1))
                    .ToArray();

                SavedSeizureReviewStatus = secondaryRecords.Count == 0
                    ? "Saved Seizures: none found."
                    : $"Saved Seizures: {secondaryRecords.Count} total saved seizure(s).";
                return;
            }

            try
            {
                IReadOnlyList<SeizureCaptureService.SavedSeizureRecord> records =
                    _seizureCaptureService.LoadSavedSeizureRecords();

                SavedSeizureReviewRows = records
                    .Select((record, index) => new SavedSeizureReviewRow(record, index + 1))
                    .ToArray();

                SavedSeizureReviewStatus = records.Count == 0
                    ? "Saved Seizures: none found."
                    : $"Saved Seizures: {records.Count} total saved seizure(s).";
            }
            catch (Exception ex)
            {
                SavedSeizureReviewRows = Array.Empty<SavedSeizureReviewRow>();
                SavedSeizureReviewStatus = $"Saved Seizures: could not load summary ({ex.Message})";
            }
        }

        private void AddSavedSelection(
            int channelIndex,
            int startSecond,
            int endSecond)
        {
            RefreshSavedSeizureReviewRows();

            SeizureCaptureService.SavedSeizureRecord? savedRecord =
                SavedSeizureReviewRows
                    .Select(row => row.SourceRecord)
                    .LastOrDefault(record =>
                        record.StartSecond == startSecond &&
                        record.EndSecond == endSecond &&
                        ResolveSavedChannelIndex(
                            record.ChannelNumber,
                            record.AnimalId) == channelIndex);

            _savedSelections.Add(new SavedSeizureSelection(
                channelIndex,
                startSecond,
                endSecond,
                savedRecord?.SummaryLineIndex ?? -1));
            SavedSelections = _savedSelections.ToArray();
        }

        public SavedSeizureReviewRow? FindSavedSeizure(
            SavedSeizureSelection? selection)
        {
            if (selection == null)
                return null;

            if (selection.SummaryLineIndex >= 0)
            {
                SavedSeizureReviewRow? exactRow = SavedSeizureReviewRows
                    .FirstOrDefault(row =>
                        row.SourceRecord.SummaryLineIndex == selection.SummaryLineIndex);

                if (exactRow != null)
                    return exactRow;
            }

            return SavedSeizureReviewRows.LastOrDefault(row =>
                row.SourceRecord.StartSecond == selection.StartSecond &&
                row.SourceRecord.EndSecond == selection.EndSecond &&
                ResolveSavedChannelIndex(
                    row.SourceRecord.ChannelNumber,
                    row.SourceRecord.AnimalId) == selection.ChannelIndex);
        }

        /// <summary>
        /// Opens one saved seizure on the normal EEG screen and positions the
        /// video at the seizure start without automatically starting playback.
        /// This action is available whether or not the current session is marked
        /// as Reviewing. The Reviewing choice controls progress only.
        /// </summary>
        public bool OpenSavedSeizure(SavedSeizureReviewRow? row)
        {
            if (row == null || !_acqReader.isOpen)
                return false;

            SeizureCaptureService.SavedSeizureRecord record = row.SourceRecord;
            int channelIndex = ResolveSavedChannelIndex(
                record.ChannelNumber,
                record.AnimalId);

            if (channelIndex < 0)
            {
                CaptureStatus =
                    $"Could not open saved seizure {record.SeizureNumber}: " +
                    $"stored channel {record.ChannelNumber} is not available.";
                return false;
            }

            _playback.Pause();
            IsPlaying = _playback.IsPlaying;
            _playback.SetRealTimeMode();

            ResetFastDetectionReviewProgress();
            IsFastDetectionMode = false;
            IsFastDetectionSelectionReviewMode = false;
            FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
            IsSeizureCaptureMode = false;
            IsSpectrogramChannelSelectionMode = false;
            _pendingCaptureStart = null;
            ClearSelection();

            int middleSecond = record.StartSecond +
                               Math.Max(0, record.EndSecond - record.StartSecond) / 2;

            // Center the seizure, but never start the window after the seizure
            // start: playback seeks to the start below, so it must be inside the
            // requested window or the seek would move the page again. This only
            // changes the view for seizures longer than the window.
            int windowStart = Math.Min(
                GetCenteredWindowStart(middleSecond),
                ClampWindowStart(record.StartSecond));

            RenderAtSecond(windowStart);
            UpdateSliderValueWithoutSeeking(windowStart);

            // Select the correct video channel before Seek raises the shared
            // PlaybackService.Seeked event.
            VideoPointRequested?.Invoke(channelIndex, record.StartSecond);
            _playback.Seek(record.StartSecond);
            PlaybackSecond = record.StartSecond;
            HighlightedChannelIndex = channelIndex;

            CaptureStatus =
                $"Opened saved seizure {record.SeizureNumber}: " +
                $"Ch {channelIndex + 1} ({record.AnimalId}), " +
                $"{record.StartSecond}s to {record.EndSecond}s.";

            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));
            RaiseFastDetectionSelectionPropertiesChanged();
            CommandManager.InvalidateRequerySuggested();
            return true;
        }

        /// <summary>
        /// Permanently deletes selected seizure rows, their individual text files,
        /// DAT snippets, and video snippets. It then reloads the saved-selection
        /// overlay so deleted red boxes disappear immediately.
        /// </summary>
        public SeizureCaptureService.DeleteSeizuresResult DeleteSavedSeizures(
            IReadOnlyCollection<SavedSeizureReviewRow> rows)
        {
            if (_isSaving)
            {
                return new SeizureCaptureService.DeleteSeizuresResult(
                    rows?.Count ?? 0,
                    0,
                    new[] { "Wait for the current seizure save to finish before deleting seizures." });
            }

            if (rows == null || rows.Count == 0)
            {
                return new SeizureCaptureService.DeleteSeizuresResult(
                    0,
                    0,
                    Array.Empty<string>());
            }

            if (IsSecondaryReview)
                return DeleteSecondaryReviewSeizures(rows);

            _playback.Pause();
            IsPlaying = _playback.IsPlaying;

            SeizureCaptureService.SavedSeizureRecord[] records = rows
                .Where(row => row != null)
                .Select(row => row.SourceRecord)
                .GroupBy(record => record.SummaryLineIndex)
                .Select(group => group.First())
                .ToArray();

            SeizureCaptureService.DeleteSeizuresResult result;

            try
            {
                result = _seizureCaptureService.DeleteSeizures(records);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Could not delete saved seizures: {ex}");
                string errorMessage = ex.Message.Replace('\r', ' ').Replace('\n', ' ');
                result = new SeizureCaptureService.DeleteSeizuresResult(
                    records.Length,
                    0,
                    new[] { $"Could not delete saved seizures: {errorMessage}" });
            }

            if (result.DeletedCount > 0)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                LoadSavedSelectionsFromDisk();
                RefreshSavedSeizureReviewRows();
            }

            if (result.Errors.Count == 0)
            {
                CaptureStatus = result.DeletedCount == 1
                    ? "Deleted 1 saved seizure and its associated files."
                    : $"Deleted {result.DeletedCount} saved seizures and their associated files.";
            }
            else
            {
                string errorText = string.Join(" ", result.Errors.Take(3));
                CaptureStatus =
                    $"Deleted {result.DeletedCount} of {result.RequestedCount} selected seizure(s). " +
                    errorText;
            }

            CommandManager.InvalidateRequerySuggested();
            return result;
        }

        private static string GetBaseAcqName(string acqPath)
        {
            string name = Path.GetFileNameWithoutExtension(acqPath);

            if (name.EndsWith("-000", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);

            return name;
        }

        private int FindChannelIndexByAnimalId(string animalId)
        {
            if (string.IsNullOrWhiteSpace(animalId))
                return -1;

            IReadOnlyList<string> labels = _acqReader.channelLabels;

            for (int i = 0; i < labels.Count; i++)
            {
                string label = EegLabel.Resolve(labels, i);

                if (string.Equals(label, animalId, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }

        private int ResolveSavedChannelIndex(int channelNumber, string animalId)
        {
            int storedChannelIndex = channelNumber - 1;
            if (storedChannelIndex >= 0 && storedChannelIndex < _acqReader.channelLabels.Count)
                return storedChannelIndex;

            // Older debug summaries did not store a channel number. Label
            // matching remains only as a compatibility fallback for those rows.
            return FindChannelIndexByAnimalId(animalId);
        }

        private int GetWindowStartForPlaybackSecond(int playbackSecond)
        {
            if (WindowSecondsSetting <= 0)
                return 0;

            // Page forward from the most recently requested window rather than the
            // displayed one, which may still be waiting for its render to finish.
            int currentWindowStart = _targetWindowStart;
            int currentWindowEnd = currentWindowStart + GetTargetWindowLength();

            if (playbackSecond >= currentWindowEnd)
            {
                // A delayed dispatcher callback must never turn into a multi-page
                // jump. PlaybackService also caps fast-play clock advancement,
                // but keeping this page-selection rule bounded makes the UI safe
                // even if a stale or externally supplied second is far ahead.
                return ClampWindowStart(currentWindowStart + WindowSecondsSetting);
            }

            if (playbackSecond < currentWindowStart)
                return GetSeekWindowStart(playbackSecond);

            return ClampWindowStart(currentWindowStart);
        }

        private int GetSeekWindowStart(int second)
        {
            if (WindowSecondsSetting <= 0)
                return 0;

            int blockStart = (Math.Max(0, second) / WindowSecondsSetting) * WindowSecondsSetting;
            return ClampWindowStart(blockStart);
        }

        private int ClampWindowStart(int startSecond)
            => Math.Max(0, Math.Min(startSecond, SliderMaximum));

        /// <summary>
        /// Length of the most recently requested window. Falls back to the window
        /// setting before the first render has been requested.
        /// </summary>
        private int GetTargetWindowLength()
            => Math.Max(
                1,
                _targetWindowSeconds > 0 ? _targetWindowSeconds : WindowSecondsSetting);

        /// <summary>
        /// Makes the requested window match the window actually on screen. Used when
        /// pending renders are cancelled or a requested render fails, so seek logic
        /// does not keep assuming a window that will never appear.
        /// </summary>
        private void ResetTargetWindowToDisplayed()
        {
            _targetWindowStart = StartSecond;
            _targetWindowSeconds = WindowSecondsValue;
        }

        private void UpdateSliderValueWithoutSeeking(int startSecond)
        {
            int clamped = ClampWindowStart(startSecond);

            if (_sliderValue == clamped)
                return;

            _sliderValue = clamped;
            OnPropertyChanged(nameof(SliderValue));
        }

        private bool CanStartCaptureDrag(SeizureCapturePoint point)
            => point != null && IsSeizureCaptureMode && !_isSaving;

        private bool CanUpdateCaptureDrag(SeizureCapturePoint point)
            => point != null && IsSeizureCaptureMode && !_isSaving && _pendingCaptureStart != null;

        private bool CanCompleteCaptureDrag(SeizureCapturePoint point)
            => point != null && IsSeizureCaptureMode && !_isSaving && _pendingCaptureStart != null;

        /// <summary>Locks the EEG selection to its page and starts the selected channel's video.</summary>
        private void StartCaptureDrag(SeizureCapturePoint point)
        {
            if (!CanStartCaptureDrag(point))
                return;

            _pendingCaptureStart = point;
            KeepCaptureWindowVisible();
            SelectionStartSecond = point.Second;
            SelectionEndSecond = point.Second;
            SelectionChannelIndex = point.ChannelIndex;
            HighlightedChannelIndex = point.ChannelIndex;

            PlayCaptureVideo(point.ChannelIndex, point.Second);

            string label = EegLabel.Resolve(ChannelLabels, point.ChannelIndex);
            CaptureStatus =
                $"Selecting seizure on channel {point.ChannelIndex + 1} ({label}). " +
                "Keep holding the mouse button and drag to the seizure end.";
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>Cancels an unfinished page turn without stopping the shared video clock.</summary>
        private void KeepCaptureWindowVisible()
        {
            Interlocked.Increment(ref _renderRequestVersion);
            _renderDebounceCts?.Cancel();
            _pendingRenderStartSecond = null;
            _pendingRenderRequestVersion = 0;
            CancelPendingPrefetches();
            ResetTargetWindowToDisplayed();
            UpdateSliderValueWithoutSeeking(StartSecond);
        }

        /// <summary>Plays the selected channel at real time while EEG paging is held for capture.</summary>
        private void PlayCaptureVideo(int channelIndex, int second)
        {
            _playback.SetRealTimeMode();
            VideoPointRequested?.Invoke(channelIndex, second);
            _playback.Seek(second);
            _playback.Play();
            IsPlaying = _playback.IsPlaying;
        }

        /// <summary>Previews the selected event during classification and exits capture on cancellation.</summary>
        private SeizureDetails? RequestSeizureDetails(SeizureDetailsRequest request)
        {
            _isSeizureDetailsOpen = true;

            try
            {
                PlayCaptureVideo(request.ChannelIndex, request.StartSecond);
                SeizureDetails? details = SeizureDetailsRequested?.Invoke(request);

                if (details == null)
                {
                    IsSeizureCaptureMode = false;
                    _pendingCaptureStart = null;
                    ClearSelection();
                    ClearHighlightedChannel();
                    CaptureStatus = "Seizure details were cancelled. Seizure capture off. Click EEG signal to jump video.";
                }

                return details;
            }
            finally
            {
                _isSeizureDetailsOpen = false;
                FollowPlaybackWindow(_playback.CurrentSecond);
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void UpdateCaptureDrag(SeizureCapturePoint point)
        {
            if (!CanUpdateCaptureDrag(point))
                return;

            // The channel is locked to the row where the drag began. Only the time changes.
            SelectionEndSecond = point.Second;
        }

        private void CompleteCaptureDrag(SeizureCapturePoint point)
        {
            if (!CanCompleteCaptureDrag(point) || _pendingCaptureStart == null)
                return;

            SeizureCapturePoint start = _pendingCaptureStart;

            if (point.WindowStartSecond != start.WindowStartSecond)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                CaptureStatus =
                    "The EEG page changed during the drag, so the selection was cancelled.";
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            // Each displayed second is an inclusive bin. The save helper
            // normalizes either drag direction, then converts the last selected
            // bin to the exclusive end boundary used by DAT/MP4 export and the
            // summary file. A same-bin drag is therefore a valid one-second
            // seizure rather than an empty selection.
            CompleteCaptureSelection(start,
                new SeizureCapturePoint(start.ChannelIndex, point.Second, point.WindowStartSecond));
        }

        /// <summary>
        /// Seizure capture save workflow. Drag start/update are handled by the
        /// dedicated drag commands; this method performs the final save when the
        /// mouse button is released. It also remains the normal click-to-video
        /// command while seizure capture mode is off.
        ///
        /// </summary>
        private void CapturePoint(SeizureCapturePoint point)
        {
            if (!IsSeizureCaptureMode)
            {
                if (IsSpectrogramChannelSelectionMode)
                {
                    SelectSpectrogramChannel(point.ChannelIndex);
                    return;
                }

                JumpToVideoPoint(point.ChannelIndex, point.Second);
                return;
            }

            // ── First click ───────────────────────────────────────────────────
            if (_pendingCaptureStart == null)
            {
                StartCaptureDrag(point);
                return;
            }

            // ── Second click on wrong channel — cancel ────────────────────────
            if (point.ChannelIndex != _pendingCaptureStart.ChannelIndex)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                CaptureStatus =
                    "Second click was on a different channel — selection cancelled. " +
                    "Click the seizure start again.";
                return;
            }

            // CompleteCaptureDrag performs this check for the current UI, and
            // keeping it here also protects compatibility callers that invoke
            // CapturePointCommand directly while capture mode is active.
            if (point.WindowStartSecond != _pendingCaptureStart.WindowStartSecond)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                CaptureStatus =
                    "The EEG page changed during the drag, so the selection was cancelled.";
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            // ── Second click on same channel — complete the inclusive bin range ──
            SeizureCapturePoint start = _pendingCaptureStart;
            CompleteCaptureSelection(start, point);
        }

        /// <summary>
        /// Converts the two inclusive display bins to the half-open range used
        /// by storage and export: [first selected bin, last selected bin + 1).
        /// Keeping the active overlay in inclusive-bin form makes its right edge
        /// agree with the release cursor while the save range remains precise.
        /// </summary>
        private async void CompleteCaptureSelection(
            SeizureCapturePoint start,
            SeizureCapturePoint end)
        {
            int firstSelectedBin = Math.Min(start.Second, end.Second);
            int lastSelectedBin = Math.Max(start.Second, end.Second);

            int recordingDurationSeconds = _acqReader.durationSeconds;

            int endSecondExclusive = lastSelectedBin == int.MaxValue
                ? int.MaxValue
                : lastSelectedBin + 1;

            endSecondExclusive = Math.Min(
                endSecondExclusive,
                recordingDurationSeconds);

            // The two endpoints have now been captured. Clear the pending start
            // before showing the details dialog so a later click begins a new selection.
            _pendingCaptureStart = null;

            if (recordingDurationSeconds <= 0 ||
                endSecondExclusive <= firstSelectedBin)
            {
                ClearSelection();
                ClearHighlightedChannel();

                CaptureStatus =
                    "The selected seizure range was outside the recording and was cancelled.";

                CommandManager.InvalidateRequerySuggested();
                return;
            }

            // Keep the visible selection in inclusive-bin form.
            SelectionStartSecond = firstSelectedBin;
            SelectionEndSecond = lastSelectedBin;
            SelectionChannelIndex = start.ChannelIndex;
            HighlightedChannelIndex = start.ChannelIndex;

            // Create this ONCE. Do not declare detailsRequest or
            // endSecondExclusive anywhere else in this method.
            SeizureDetailsRequest detailsRequest =
                CreateSeizureDetailsRequest(
                    start.ChannelIndex,
                    firstSelectedBin,
                    endSecondExclusive);

            SeizureDetails? details = RequestSeizureDetails(detailsRequest);

            if (details == null)
                return;

            // -----------------------------------------------------------------
            // SECONDARY REVIEW
            // -----------------------------------------------------------------
            //
            // Secondary-review seizures are intentionally NOT sent through
            // SaveSeizureAsync(). They remain in memory until the secondary
            // review reaches the end of the recording, where they are compared
            // against the primary review and written to *_disc.txt.
            //
            if (IsSecondaryReview)
            {
                // Match the normal one-shot seizure-selection behavior.
                IsSeizureCaptureMode = false;
                _pendingCaptureStart = null;
                ClearHighlightedChannel();
                ClearSelection();

                // Set the status first so a discrepancy-file rewrite error
                // (only possible after the end was reached) is appended, not lost.
                CaptureStatus =
                    $"Saved seizure: channel {detailsRequest.ChannelIndex + 1}, " +
                    $"{detailsRequest.StartSecond}s to {detailsRequest.EndSecond}s.\n" +
                    "Seizure capture off. Click EEG signal to jump video.";

                AddSecondaryReviewSeizure(
                    detailsRequest.ChannelIndex,
                    detailsRequest.StartSecond,
                    detailsRequest.EndSecond,
                    details.SeizureType,
                    details.Notes);

                MarkCurrentFastDetectionCandidateConfirmedIfNeeded();
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            // -----------------------------------------------------------------
            // NORMAL / PRIMARY REVIEW
            // -----------------------------------------------------------------

            _isSaving = true;
            CommandManager.InvalidateRequerySuggested();

            bool savedSuccessfully = false;

            try
            {
                CaptureStatus = "Saving seizure…";

                SeizureCaptureService.SaveSeizureResult saveResult =
                    await _seizureCaptureService.SaveSeizureAsync(
                        detailsRequest.ChannelIndex,
                        detailsRequest.StartSecond,
                        detailsRequest.EndSecond,
                        details.SeizureType,
                        details.Notes);

                // Record the confirmed primary seizure so EEGPlot can redraw it.
                AddSavedSelection(
                    detailsRequest.ChannelIndex,
                    detailsRequest.StartSecond,
                    detailsRequest.EndSecond);

                // A completed seizure selection is a one-shot action.
                IsSeizureCaptureMode = false;
                _pendingCaptureStart = null;
                ClearHighlightedChannel();

                savedSuccessfully = true;

                string datStatusLine = saveResult.DatSnippetSaved
                    ? $"Saved DAT snippet: {saveResult.DatSnippetPath}\n"
                    : "The seizure was recorded, but the DAT snippet could not be created.\n" +
                      $"DAT error: {saveResult.DatErrorMessage}\n";

                string videoStatusLine = saveResult.VideoSnippetSaved
                    ? $"Saved video snippet: {saveResult.VideoSnippetPath}\n"
                    : "The seizure was recorded, but the video snippet could not be created.\n" +
                      $"Video error: {saveResult.VideoErrorMessage}\n";

                CaptureStatus =
                    $"Saved seizure file: {saveResult.TextSnippetPath}\n" +
                    datStatusLine +
                    videoStatusLine +
                    "Seizure capture off. Click EEG signal to jump video.";

                MarkCurrentFastDetectionCandidateConfirmedIfNeeded();
            }
            catch (Exception ex)
            {
                CaptureStatus =
                    $"Could not save seizure: {ex.Message}";
            }
            finally
            {
                _isSaving = false;
                CommandManager.InvalidateRequerySuggested();

                if (savedSuccessfully)
                    ClearSelection();
            }
        }

        private void MarkCurrentFastDetectionCandidateConfirmedIfNeeded()
        {
            if (!IsFastDetectionSelectionReviewMode)
                return;

            FastDetectionRecord? record = GetCurrentFastDetectionReviewRecord();

            if (record == null)
                return;

            _temporaryFastDetectionSelectionIds.Remove(record.DetectionId);
            FastDetectionReviewStatus = $"Confirmed and saved fast review candidate at {record.MiddleSecond}s.";
            ContinueFastDetectionReviewAfterSelectionChanged();
        }

        private SeizureDetailsRequest CreateSeizureDetailsRequest(
            int channelIndex,
            int firstSecond,
            int secondSecond)
        {
            return new SeizureDetailsRequest(
                channelIndex,
                EegLabel.Resolve(ChannelLabels, channelIndex),
                firstSecond,
                secondSecond);
        }

        /// <summary>Nulls all three selection overlay properties → EEGPlot hides the overlay.</summary>
        private void ClearSelection()
        {
            SelectionStartSecond = null;
            SelectionEndSecond = null;
            SelectionChannelIndex = null;
        }

        private void ClearHighlightedChannel()
        {
            HighlightedChannelIndex = null;
        }

        public void SetAllowChannelOverlap(bool allowOverlap)
        {
            AllowChannelOverlap = allowOverlap;
        }

        // Compatibility-only no-op for older window coordinators. Remove the
        // subscription when the corresponding legacy UI source is updated.
        public void SetSignalNormalization(bool useNormalization)
        {
        }

        /// <summary>
        /// Updates both plots when Auto Zoom is toggled or a manual slider disables it.
        /// Only display scaling changes; samples are reused.
        /// </summary>
        public void SetAutoZoomEnabled(bool isEnabled)
        {
            if (_isSessionClosed || _isAutoZoomEnabled == isEnabled)
                return;

            _isAutoZoomEnabled = isEnabled;
            OnPropertyChanged(nameof(IsAutoZoomEnabled));
            OnPropertyChanged(nameof(FastDetectionZoomFactors));
        }

        /// <summary>Enables automatic peak fitting in both EEG plot controls.</summary>
        public bool IsAutoZoomEnabled => _isAutoZoomEnabled;

        /// <summary>
        /// Selects the hourly automatic factor at the detection center, or the
        /// channel's current manual factor. Automatic factors are not capped at 32x.
        /// </summary>
        private double GetFastDetectionZoomFactor(FastDetectionSnippet snippet)
        {
            int channelIndex = snippet.ChannelIndex;
            if (channelIndex < 0 || channelIndex >= _acqReader.channelCount)
                return DefaultChannelZoomFactor;

            if (_isAutoZoomEnabled && _hourlyAutoZoomFactors.Length > 0)
            {
                int hourIndex = Math.Min(
                    Math.Max(0, snippet.MiddleSecond) / (60 * 60),
                    _hourlyAutoZoomFactors.Length - 1);
                double[] hourlyFactors = _hourlyAutoZoomFactors[hourIndex];

                return channelIndex < hourlyFactors.Length
                    ? SanitizeAutoZoomFactor(hourlyFactors[channelIndex])
                    : DefaultChannelZoomFactor;
            }

            return channelIndex < ChannelZoomFactors.Length
                ? SanitizeZoomFactor(ChannelZoomFactors[channelIndex])
                : DefaultChannelZoomFactor;
        }

        public void SetChannelZoomFactors(double[]? zoomFactors)
        {
            int channelCount = _acqReader.isOpen
                ? Math.Max(0, _acqReader.channelCount)
                : Math.Max(0, zoomFactors?.Length ?? 0);

            if (channelCount == 0)
            {
                ChannelZoomFactors = Array.Empty<double>();
                return;
            }

            double[] sanitized = CreateDefaultChannelZoomFactors(channelCount);

            if (zoomFactors != null)
            {
                int copyCount = Math.Min(channelCount, zoomFactors.Length);

                for (int i = 0; i < copyCount; i++)
                    sanitized[i] = SanitizeZoomFactor(zoomFactors[i]);
            }

            // EEGPlot already receives ChannelZoomFactors through the existing
            // XAML binding. Carrying the RMS-limited reference as a final non-channel
            // element keeps the calculation and renderer synchronized without
            // requiring a new binding in older MainWindow.xaml versions.
            double[] plotPayload = new double[channelCount + 1];
            Array.Copy(sanitized, plotPayload, channelCount);
            plotPayload[channelCount] = Math.Max(
                1.0,
                _autoZoomDisplayReferenceAmplitude);
            ChannelZoomFactors = plotPayload;
        }

        /// <summary>
        /// Returns the startup-prepared per-hour zoom schedule. Each row is one
        /// complete recording hour and each column is one physical ACQ channel.
        /// The caller receives a copy so UI slider changes cannot mutate the
        /// cached analysis.
        /// </summary>
        public double[][] GetHourlyAutoZoomFactors()
        {
            double[][] copy = new double[_hourlyAutoZoomFactors.Length][];

            for (int hourIndex = 0; hourIndex < copy.Length; hourIndex++)
            {
                double[] source = _hourlyAutoZoomFactors[hourIndex];
                copy[hourIndex] = new double[source.Length];
                Array.Copy(source, copy[hourIndex], source.Length);
            }

            return copy;
        }

        /// <summary>Applies channel checkboxes to both EEG views and the selected-detection review list.</summary>
        public void SetChannelVisibility(bool[]? visibility)
        {
            int channelCount = _acqReader.isOpen
                ? Math.Max(0, _acqReader.channelCount)
                : Math.Max(0, visibility?.Length ?? 0);

            bool[] sanitized = CreateDefaultChannelVisibility(channelCount);

            if (visibility != null)
            {
                int copyCount = Math.Min(channelCount, visibility.Length);

                for (int i = 0; i < copyCount; i++)
                    sanitized[i] = visibility[i];
            }

            if (ChannelVisibility.SequenceEqual(sanitized))
                return;

            int? currentDetectionId = IsFastDetectionSelectionReviewMode
                ? GetCurrentFastDetectionReviewRecord()?.DetectionId
                : null;

            ChannelVisibility = sanitized;

            if (HighlightedChannelIndex is int highlightedIndex &&
                highlightedIndex >= 0 &&
                highlightedIndex < sanitized.Length &&
                !sanitized[highlightedIndex])
            {
                ClearHighlightedChannel();
            }

            RefreshFastDetectionAfterChannelVisibilityChanged(currentDetectionId);
        }

        /// <summary>Refreshes pages and review navigation immediately after a channel checkbox changes.</summary>
        private void RefreshFastDetectionAfterChannelVisibilityChanged(int? currentDetectionId)
        {
            RebuildVisibleFastDetectionRecords();

            if (IsFastDetectionMode)
            {
                // Clear old rows immediately; a cancelled background build must not restore them.
                FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
                ApplyFastDetectionPage(allowReviewCompletion: false);
            }
            else if (IsFastDetectionSelectionReviewMode)
            {
                IReadOnlyList<FastDetectionRecord> selectedRecords = GetSelectedFastDetectionRecords();

                if (selectedRecords.Count == 0)
                {
                    _playback.Pause();
                    IsSeizureCaptureMode = false;
                    _pendingCaptureStart = null;
                    ClearSelection();
                    ClearHighlightedChannel();
                    ResetFastDetectionReviewProgress();
                    IsFastDetectionSelectionReviewMode = false;
                    IsFastDetectionMode = true;
                    _fastDetectionReviewIndex = 0;
                    FastDetectionReviewStatus = "No selected detections on the checked channels.";
                    FastDetectionSnippets = Array.Empty<FastDetectionSnippet>();
                    ApplyFastDetectionPage(allowReviewCompletion: false);
                }
                else
                {
                    int currentIndex = -1;

                    for (int i = 0; i < selectedRecords.Count; i++)
                    {
                        FastDetectionRecord record = selectedRecords[i];
                        _fastDetectionReviewSelectionIds.Add(record.DetectionId);

                        if (record.DetectionId == currentDetectionId)
                            currentIndex = i;
                    }

                    if (currentIndex >= 0)
                    {
                        // A different channel changed; keep the current candidate and playback position.
                        _fastDetectionReviewIndex = currentIndex;
                    }
                    else
                    {
                        _pendingCaptureStart = null;
                        ClearSelection();
                        _fastDetectionReviewIndex = Math.Min(_fastDetectionReviewIndex, selectedRecords.Count - 1);
                        ShowCurrentFastDetectionReviewCandidate(allowReviewCompletion: false);
                    }
                }
            }

            RaiseFastDetectionPagePropertiesChanged();
        }

        private bool[] CreateDefaultChannelVisibility(int channelCount)
        {
            bool[] visibility = new bool[Math.Max(0, channelCount)];

            for (int i = 0; i < visibility.Length; i++)
            {
                string label = _acqReader.isOpen && i < _acqReader.channelLabels.Count
                    ? _acqReader.channelLabels[i]
                    : string.Empty;

                // Only a label that is exactly "E" (case-insensitive, ignoring
                // surrounding whitespace) is treated as an empty channel. Labels
                // such as E51 or E56 are normal animal channels and stay visible.
                visibility[i] = !string.Equals(
                    label?.Trim(),
                    "E",
                    StringComparison.OrdinalIgnoreCase);
            }

            return visibility;
        }

        private static double[] CreateDefaultChannelZoomFactors(int channelCount)
        {
            double[] factors = new double[Math.Max(0, channelCount)];

            for (int i = 0; i < factors.Length; i++)
                factors[i] = DefaultChannelZoomFactor;

            return factors;
        }

        private double[][] BuildHourlyAutoZoomFactors()
        {
            double[][] hourlyRms = _acqReader.calculateHourlyRms();
            double[][] hourlyPeaks = _acqReader.calculateHourlyAbsolutePeaks();
            double[][] zoomSchedule = new double[hourlyRms.Length][];
            double recordingReferenceAmplitude = 0.0;

            // Preserve the existing RMS-limited recording reference for manual zoom.
            // Automatic factors below use the full hourly peak so a seizure peak
            // above this reference is still given enough room to fit.
            for (int hourIndex = 0; hourIndex < hourlyRms.Length; hourIndex++)
            {
                double[] rmsByChannel = hourlyRms[hourIndex] ?? Array.Empty<double>();
                double[] peaksByChannel = hourIndex < hourlyPeaks.Length
                    ? hourlyPeaks[hourIndex] ?? Array.Empty<double>()
                    : Array.Empty<double>();

                for (int channelIndex = 0; channelIndex < rmsByChannel.Length; channelIndex++)
                {
                    if (IsEmptyChannel(channelIndex))
                        continue;

                    double rms = rmsByChannel[channelIndex];
                    double peak = channelIndex < peaksByChannel.Length
                        ? peaksByChannel[channelIndex]
                        : 0.0;
                    double displayAmplitude = CalculateRobustDisplayAmplitude(rms, peak);

                    if (!double.IsNaN(displayAmplitude) &&
                        !double.IsInfinity(displayAmplitude) &&
                        displayAmplitude > recordingReferenceAmplitude)
                    {
                        recordingReferenceAmplitude = displayAmplitude;
                    }
                }
            }

            _autoZoomDisplayReferenceAmplitude = Math.Max(
                1.0,
                recordingReferenceAmplitude);

            for (int hourIndex = 0; hourIndex < hourlyRms.Length; hourIndex++)
            {
                double[] rmsByChannel = hourlyRms[hourIndex] ?? Array.Empty<double>();
                double[] peaksByChannel = hourIndex < hourlyPeaks.Length
                    ? hourlyPeaks[hourIndex] ?? Array.Empty<double>()
                    : Array.Empty<double>();
                double[] factors = CreateDefaultChannelZoomFactors(_acqReader.channelCount);

                for (int channelIndex = 0; channelIndex < factors.Length; channelIndex++)
                {
                    if (IsEmptyChannel(channelIndex))
                        continue;

                    double rms = channelIndex < rmsByChannel.Length
                        ? rmsByChannel[channelIndex]
                        : 0.0;
                    double peak = channelIndex < peaksByChannel.Length
                        ? peaksByChannel[channelIndex]
                        : 0.0;
                    double hourlyDisplayAmplitude = peak > 0.0 &&
                                                    !double.IsNaN(peak) &&
                                                    !double.IsInfinity(peak)
                        ? peak
                        : CalculateRobustDisplayAmplitude(rms, peak);

                    double requestedFactor = hourlyDisplayAmplitude > 0.0 &&
                                             !double.IsNaN(hourlyDisplayAmplitude) &&
                                             !double.IsInfinity(hourlyDisplayAmplitude)
                        ? AutoZoomReferenceFactor *
                          AutoZoomTargetFillFraction *
                          _autoZoomDisplayReferenceAmplitude / hourlyDisplayAmplitude
                        : DefaultChannelZoomFactor;

                    // Leave a margin around the full hourly peak. Both renderers
                    // also check the displayed, mean-centered samples, since a
                    // local baseline or FIR filtering can enlarge their excursion.
                    factors[channelIndex] = SanitizeAutoZoomFactor(requestedFactor);
                }

                zoomSchedule[hourIndex] = factors;
            }

            return zoomSchedule;
        }

        private static double CalculateRobustDisplayAmplitude(double rms, double peak)
        {
            if (double.IsNaN(rms) || double.IsInfinity(rms) || rms <= 0.0)
                return 0.0;

            double rmsArtifactLimit = rms * AutoZoomRmsArtifactLimitMultiplier;

            if (double.IsNaN(rmsArtifactLimit) ||
                double.IsInfinity(rmsArtifactLimit) ||
                rmsArtifactLimit <= 0.0)
            {
                return 0.0;
            }

            if (double.IsNaN(peak) || double.IsInfinity(peak) || peak <= 0.0)
                return rmsArtifactLimit;

            return Math.Min(peak, rmsArtifactLimit);
        }

        private bool IsEmptyChannel(int channelIndex)
        {
            string label = channelIndex >= 0 && channelIndex < _channelLabelsSnapshot.Length
                ? _channelLabelsSnapshot[channelIndex]
                : string.Empty;

            return string.Equals(
                label?.Trim(),
                "E",
                StringComparison.OrdinalIgnoreCase);
        }

        private static double SanitizeAutoZoomFactor(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return DefaultChannelZoomFactor;

            return Math.Max(ChannelZoomSetting.MinimumZoomFactor, value);
        }

        private static double SanitizeZoomFactor(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return DefaultChannelZoomFactor;

            return Math.Max(
                ChannelZoomSetting.MinimumZoomFactor,
                value);
        }

        /// <summary>
        /// Builds and applies the first EEG screen before the real windows are
        /// revealed. Startup already runs behind an independently animated
        /// loading window, so completing this work synchronously gives the
        /// caller an exact readiness boundary without changing normal seeks.
        /// </summary>
        private void RenderInitialWindowSynchronously()
        {
            if (!_acqReader.isOpen || _acqReader.durationSeconds <= 0)
                return;

            int startSecond = ClampWindowStart(0);
            int available = Math.Max(1, _acqReader.durationSeconds - startSecond);
            int secondsToRead = Math.Min(WindowSecondsSetting, available);
            bool suppressSixtyHz = IsSixtyHzSuppressorEnabled;

            try
            {
                RenderedEegWindow renderedWindow = CreateRenderedWindow(
                    startSecond,
                    secondsToRead,
                    suppressSixtyHz,
                    CancellationToken.None);

                StoreCachedWindow(renderedWindow);
                ApplyRenderedWindow(renderedWindow);
            }
            catch (Exception ex)
            {
                CaptureStatus = $"Could not read EEG window: {ex.Message}";
            }
        }


        /// <summary>
        /// Prepares one EEG window away from the dispatcher. With an in-memory
        /// ACQ, the work is limited to contiguous array copies and optional
        /// filtering; oversized-file disk fallback is also kept off the UI.
        /// </summary>
        private async void RenderAtSecond(int startSecond, bool debounce = true)
        {
            if (_isSessionClosed || IsCaptureWindowLocked)
                return;

            if (_acqReader.durationSeconds <= 0)
                return;

            startSecond = ClampWindowStart(startSecond);

            int available = Math.Max(1, _acqReader.durationSeconds - startSecond);
            int secondsToRead = Math.Min(WindowSecondsSetting, available);
            bool suppressSixtyHz = IsSixtyHzSuppressorEnabled;

            // Record the request before any await. A Seek raised immediately
            // after this call must see the window that is coming, not the one
            // still on screen.
            _targetWindowStart = startSecond;
            _targetWindowSeconds = secondsToRead;

            // Back/forward navigation and prefetched playback boundaries should
            // swap an already prepared window immediately, without a fixed delay.
            if (TryGetCachedWindow(
                    startSecond,
                    secondsToRead,
                    suppressSixtyHz,
                    out RenderedEegWindow? cachedWindow) &&
                cachedWindow != null)
            {
                Interlocked.Increment(ref _renderRequestVersion);
                _renderDebounceCts?.Cancel();
                _pendingRenderStartSecond = null;
                _pendingRenderRequestVersion = 0;
                CancelPendingPrefetches();
                ApplyRenderedWindow(cachedWindow);
                return;
            }

            int currentRequestVersion = Volatile.Read(ref _renderRequestVersion);

            if (_pendingRenderStartSecond == startSecond &&
                _pendingRenderRequestVersion == currentRequestVersion)
            {
                return;
            }

            // Do not let a no-longer-relevant speculative filter occupy the
            // CPU while the user is asking for a different window.
            if (!_prefetchTasks.ContainsKey(startSecond))
                CancelPendingPrefetches();

            int requestVersion = Interlocked.Increment(ref _renderRequestVersion);
            _pendingRenderStartSecond = startSecond;
            _pendingRenderRequestVersion = requestVersion;
            CancellationTokenSource? previousCts = _renderDebounceCts;
            CancellationTokenSource cts = new CancellationTokenSource();
            _renderDebounceCts = cts;
            previousCts?.Cancel();

            try
            {
                // Keep a short coalescing delay for slider drags. RAM-backed
                // recordings use a much smaller delay than disk fallback.
                if (debounce)
                {
                    int delayMilliseconds = _acqReader.isDataCachedInMemory
                        ? MemoryRenderDebounceMilliseconds
                        : DiskRenderDebounceMilliseconds;

                    await Task.Delay(delayMilliseconds, cts.Token);
                }

                if (cts.IsCancellationRequested || requestVersion != _renderRequestVersion)
                    return;

                RenderedEegWindow? renderedWindow = null;

                // Reuse a matching in-flight prefetch instead of allocating and
                // copying the same window a second time.
                if (_prefetchTasks.TryGetValue(
                        startSecond,
                        out Task<RenderedEegWindow?>? prefetchTask))
                {
                    try
                    {
                        renderedWindow = await prefetchTask;
                    }
                    catch
                    {
                        renderedWindow = null;
                    }

                    if (renderedWindow?.WindowSeconds != secondsToRead ||
                        renderedWindow?.IsSixtyHzSuppressed != suppressSixtyHz)
                    {
                        renderedWindow = null;
                    }
                }

                if (renderedWindow == null)
                {
                    renderedWindow = await Task.Run(() =>
                    {
                        try
                        {
                            if (cts.IsCancellationRequested || requestVersion != _renderRequestVersion)
                                return null;

                            return CreateRenderedWindow(
                                startSecond,
                                secondsToRead,
                                suppressSixtyHz,
                                cts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            return null;   // superseded by a newer slider position
                        }
                    }, cts.Token);
                }

                if (renderedWindow == null ||
                    cts.IsCancellationRequested ||
                    requestVersion != _renderRequestVersion)
                {
                    return;
                }

                StoreCachedWindow(renderedWindow);
                ApplyRenderedWindow(renderedWindow);
            }
            catch (OperationCanceledException)
            {
                // A newer seek or display-setting change superseded this work.
            }
            catch (Exception ex)
            {
                if (!cts.IsCancellationRequested && requestVersion == _renderRequestVersion)
                {
                    // The requested window will not appear. The displayed window is
                    // still the one the reviewer sees, so follow-up seeks use it.
                    ResetTargetWindowToDisplayed();
                    CaptureStatus = $"Could not read EEG window: {ex.Message}";
                }
            }
            finally
            {
                if (ReferenceEquals(_renderDebounceCts, cts))
                    _renderDebounceCts = null;

                if (_pendingRenderStartSecond == startSecond &&
                    _pendingRenderRequestVersion == requestVersion)
                {
                    _pendingRenderStartSecond = null;
                    _pendingRenderRequestVersion = 0;
                }

                cts.Dispose();
            }
        }

        private RenderedEegWindow CreateRenderedWindow(
            int startSecond,
            int secondsToRead,
            bool suppressSixtyHz,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int[][] data = suppressSixtyHz
                ? ReadFirFilteredChannels(
                    startSecond,
                    secondsToRead,
                    SampleRate,
                    cancellationToken)
                : _acqReader.readChannels(startSecond, secondsToRead);

            cancellationToken.ThrowIfCancellationRequested();

            return new RenderedEegWindow(
                startSecond,
                secondsToRead,
                suppressSixtyHz,
                data);
        }

        private int[] ReadAcqChannel(
            int channelIndex,
            int startSecond,
            int lengthSeconds)
        {
            return _acqReader.readChannel(channelIndex, startSecond, lengthSeconds);
        }

        private bool TryGetCachedWindow(
            int startSecond,
            int secondsToRead,
            bool suppressSixtyHz,
            out RenderedEegWindow? renderedWindow)
        {
            if (_renderCache.TryGetValue(startSecond, out renderedWindow) &&
                renderedWindow.WindowSeconds == secondsToRead &&
                renderedWindow.IsSixtyHzSuppressed == suppressSixtyHz)
            {
                return true;
            }

            renderedWindow = null;
            return false;
        }

        private void StoreCachedWindow(RenderedEegWindow renderedWindow)
        {
            _renderCache[renderedWindow.StartSecond] = renderedWindow;

            if (_renderCache.Count <= MaxCachedWindows)
                return;

            foreach (int key in _renderCache.Keys.ToArray())
            {
                if (key == renderedWindow.StartSecond)
                    continue;

                _renderCache.Remove(key);

                if (_renderCache.Count <= MaxCachedWindows)
                    break;
            }
        }

        private void ClearRenderCache()
        {
            Interlocked.Increment(ref _renderCacheGeneration);
            Interlocked.Increment(ref _renderRequestVersion);
            _renderCache.Clear();
            CancelPendingPrefetches(forceNewGeneration: true);
            _pendingRenderStartSecond = null;
            _pendingRenderRequestVersion = 0;
            _renderDebounceCts?.Cancel();

            // Every pending render was just cancelled. Until the caller requests a
            // new window, the requested window is the one on screen.
            ResetTargetWindowToDisplayed();

            CancellationTokenSource previousGenerationCts = _renderGenerationCts;
            _renderGenerationCts = new CancellationTokenSource();
            previousGenerationCts.Cancel();

            // Do not dispose here. An in-flight prefetch may have captured the
            // old token and may still be linking or observing it. The source is
            // intentionally left for GC after all token snapshots become dead.
        }

        private void CancelPendingPrefetches(bool forceNewGeneration = false)
        {
            if (!forceNewGeneration && _prefetchTasks.Count == 0)
                return;

            Interlocked.Increment(ref _prefetchGeneration);
            _prefetchTasks.Clear();

            CancellationTokenSource previousPrefetchCts = _prefetchCts;
            _prefetchCts = new CancellationTokenSource();
            previousPrefetchCts.Cancel();

            // As above, cancellation is immediate but disposal must not race
            // CreateLinkedTokenSource in QueueNextWindowPrefetch.
        }

        private void ApplyRenderedWindow(RenderedEegWindow renderedWindow)
        {
            if (_isSessionClosed)
                return;

            StartSecond = renderedWindow.StartSecond;
            WindowSecondsValue = renderedWindow.WindowSeconds;
            ChannelData = renderedWindow.ChannelData;

            // Only the latest request reaches this point, so the displayed and
            // requested windows are now the same. This also covers the startup
            // render, which does not go through RenderAtSecond.
            _targetWindowStart = renderedWindow.StartSecond;
            _targetWindowSeconds = renderedWindow.WindowSeconds;

            // Confirm the page only after its data has been applied. In fast
            // mode PlaybackService starts the configured dwell interval here,
            // so asynchronous rendering cannot shorten the time reviewers have
            // to inspect this screen.
            _playback.SetWindowStart(renderedWindow.StartSecond);

            QueueNextWindowPrefetch(renderedWindow.StartSecond);
        }

        /// <summary>
        /// Reads the next EEG screen while the current one is visible. Fast play
        /// can therefore swap screens from memory as soon as the marker reaches
        /// the right edge instead of waiting for a disk read at that moment.
        /// </summary>
        private void QueueNextWindowPrefetch(int currentStartSecond)
        {
            if (_isSessionClosed)
                return;

            if (!_acqReader.isOpen || _acqReader.durationSeconds <= 0 || WindowSecondsSetting <= 0)
                return;

            int nextStartSecond = ClampWindowStart(currentStartSecond + WindowSecondsSetting);

            if (nextStartSecond <= currentStartSecond)
                return;

            int available = Math.Max(1, _acqReader.durationSeconds - nextStartSecond);
            int secondsToRead = Math.Min(WindowSecondsSetting, available);
            bool suppressSixtyHz = IsSixtyHzSuppressorEnabled;

            if (TryGetCachedWindow(
                    nextStartSecond,
                    secondsToRead,
                    suppressSixtyHz,
                    out _))
                return;

            if (_prefetchTasks.ContainsKey(nextStartSecond))
                return;

            int cacheGeneration = _renderCacheGeneration;
            int prefetchGeneration = _prefetchGeneration;
            CancellationToken generationToken = _renderGenerationCts.Token;
            CancellationToken prefetchToken = _prefetchCts.Token;
            CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                generationToken,
                prefetchToken);
            CancellationToken prefetchWorkToken = linkedCts.Token;

            Task<RenderedEegWindow?> prefetchTask = Task.Run(() =>
            {
                try
                {
                    prefetchWorkToken.ThrowIfCancellationRequested();

                    if (cacheGeneration != Volatile.Read(ref _renderCacheGeneration) ||
                        prefetchGeneration != Volatile.Read(ref _prefetchGeneration) ||
                        !_acqReader.isOpen)
                    {
                        return null;
                    }

                    return CreateRenderedWindow(
                        nextStartSecond,
                        secondsToRead,
                        suppressSixtyHz,
                        prefetchWorkToken);
                }
                catch (OperationCanceledException)
                {
                    return null;   // prefetch no longer needed
                }
            }, prefetchWorkToken);

            _prefetchTasks[nextStartSecond] = prefetchTask;
            _ = CompleteWindowPrefetchAsync(
                nextStartSecond,
                cacheGeneration,
                prefetchGeneration,
                prefetchTask,
                linkedCts);
        }

        private async Task CompleteWindowPrefetchAsync(
            int startSecond,
            int cacheGeneration,
            int prefetchGeneration,
            Task<RenderedEegWindow?> prefetchTask,
            CancellationTokenSource linkedCts)
        {
            try
            {
                RenderedEegWindow? renderedWindow = await prefetchTask;

                if (renderedWindow != null &&
                    cacheGeneration == _renderCacheGeneration &&
                    prefetchGeneration == _prefetchGeneration)
                {
                    StoreCachedWindow(renderedWindow);
                }
            }
            catch
            {
                // Prefetch is an optimization only. A normal foreground render
                // will report any actual read error if this window is requested.
            }
            finally
            {
                linkedCts.Dispose();

                if (_prefetchTasks.TryGetValue(startSecond, out Task<RenderedEegWindow?>? currentTask) &&
                    ReferenceEquals(currentTask, prefetchTask))
                {
                    _prefetchTasks.Remove(startSecond);
                }
            }
        }

        /// <summary>
        /// Reads enough neighboring data to keep the long 0.01 Hz FIR response
        /// away from the visible window, filters all channels, then returns only
        /// the requested samples. ACQ RAM mode keeps the larger read inexpensive.
        /// </summary>
        private int[][] ReadFirFilteredChannels(
            int startSecond,
            int lengthSeconds,
            int sampleRate,
            CancellationToken cancellationToken)
        {
            GetFirContextRange(
                startSecond,
                lengthSeconds,
                out int contextStartSecond,
                out int contextLengthSeconds);

            cancellationToken.ThrowIfCancellationRequested();
            int[][] contextData = _acqReader.readChannels(
                contextStartSecond,
                contextLengthSeconds);

            int[][] filteredContext = ApplyEegFirFilterPipeline(
                contextData,
                sampleRate,
                cancellationToken);

            int cropOffsetSamples = checked(
                (startSecond - contextStartSecond) * sampleRate);
            int outputSampleCount = checked(lengthSeconds * sampleRate);

            return CropChannels(
                filteredContext,
                cropOffsetSamples,
                outputSampleCount,
                cancellationToken);
        }

        private int[] ReadFirFilteredChannel(
            int channelIndex,
            int startSecond,
            int lengthSeconds,
            int sampleRate,
            CancellationToken cancellationToken)
        {
            GetFirContextRange(
                startSecond,
                lengthSeconds,
                out int contextStartSecond,
                out int contextLengthSeconds);

            cancellationToken.ThrowIfCancellationRequested();
            int[] contextData = _acqReader.readChannel(
                channelIndex,
                contextStartSecond,
                contextLengthSeconds);

            int[] filteredContext = ApplyEegFirFilterPipeline(
                contextData,
                sampleRate,
                cancellationToken);

            int cropOffsetSamples = checked(
                (startSecond - contextStartSecond) * sampleRate);
            int outputSampleCount = checked(lengthSeconds * sampleRate);

            return CropSamples(
                filteredContext,
                cropOffsetSamples,
                outputSampleCount);
        }

        private void GetFirContextRange(
            int startSecond,
            int lengthSeconds,
            out int contextStartSecond,
            out int contextLengthSeconds)
        {
            int durationSeconds = _acqReader.durationSeconds;
            contextStartSecond = Math.Max(
                0,
                startSecond - FirFilterContextSeconds);

            long requestedEndSecond =
                (long)startSecond + lengthSeconds + FirFilterContextSeconds;
            int contextEndSecond = (int)Math.Min(
                durationSeconds,
                requestedEndSecond);

            contextLengthSeconds = Math.Max(
                1,
                contextEndSecond - contextStartSecond);
        }

        private static int[][] CropChannels(
            int[][] channels,
            int sourceOffset,
            int sampleCount,
            CancellationToken cancellationToken)
        {
            int[][] cropped = new int[channels.Length][];

            for (int channelIndex = 0; channelIndex < channels.Length; channelIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cropped[channelIndex] = CropSamples(
                    channels[channelIndex],
                    sourceOffset,
                    sampleCount);
            }

            return cropped;
        }

        private static int[] CropSamples(
            int[] samples,
            int sourceOffset,
            int sampleCount)
        {
            if (sampleCount <= 0)
                return Array.Empty<int>();

            int[] cropped = new int[sampleCount];

            if (sourceOffset < 0 || sourceOffset >= samples.Length)
                return cropped;

            int copyCount = Math.Min(sampleCount, samples.Length - sourceOffset);

            if (copyCount > 0)
                Array.Copy(samples, sourceOffset, cropped, 0, copyCount);

            return cropped;
        }

        private static int[][] ApplyEegFirFilterPipeline(
            int[][] channelData,
            int sampleRate,
            CancellationToken cancellationToken = default)
        {
            if (channelData == null || channelData.Length == 0)
                return Array.Empty<int[]>();

            cancellationToken.ThrowIfCancellationRequested();
            int[][] filtered = new int[channelData.Length][];
            ParallelOptions options = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Max(
                    1,
                    Math.Min(channelData.Length, Environment.ProcessorCount))
            };

            Parallel.For(
                0,
                channelData.Length,
                options,
                channelIndex =>
                {
                    filtered[channelIndex] = ApplyEegFirFilterPipeline(
                        channelData[channelIndex],
                        sampleRate,
                        cancellationToken);
                });

            return filtered;
        }

        /// <summary>
        /// Applies a zero-phase, frequency-sampled FIR pipeline. A real and even
        /// frequency response produces a finite, symmetric impulse response:
        /// first a narrow 60 Hz notch, then a 0.01-100 Hz bandpass. The input is
        /// reflection-padded before the FFT and the original center is returned,
        /// avoiding the phase shift and recursive state of the removed IIR filter.
        /// </summary>
        private static int[] ApplyEegFirFilterPipeline(
            int[] samples,
            int sampleRate,
            CancellationToken cancellationToken = default)
        {
            if (samples == null || samples.Length == 0)
                return Array.Empty<int>();

            if (sampleRate <= 0)
                return samples.ToArray();

            cancellationToken.ThrowIfCancellationRequested();

            int transformLength = GetFirTransformLength(
                samples.Length,
                sampleRate);
            int leftPadding = (transformLength - samples.Length) / 2;
            double[] real = ArrayPool<double>.Shared.Rent(transformLength);
            double[] imaginary = ArrayPool<double>.Shared.Rent(transformLength);

            try
            {
                Array.Clear(imaginary, 0, transformLength);

                for (int i = 0; i < transformLength; i++)
                {
                    if ((i & 0x3FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    int sourceIndex = ReflectIndex(
                        i - leftPadding,
                        samples.Length);
                    real[i] = samples[sourceIndex];
                }

                TransformRadix2(
                    real,
                    imaginary,
                    transformLength,
                    inverse: false,
                    cancellationToken: cancellationToken);

                double nyquistHz = sampleRate / 2.0;
                double frequencyStepHz = sampleRate / (double)transformLength;
                int highestUniqueBin = transformLength / 2;

                for (int bin = 0; bin <= highestUniqueBin; bin++)
                {
                    if ((bin & 0x3FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    double frequencyHz = bin * frequencyStepHz;

                    // The two requested FIR stages are deliberately kept separate
                    // here even though their frequency-domain gains are multiplied.
                    double gain = GetSixtyHzNotchGain(frequencyHz, nyquistHz);
                    gain *= GetBandpassGain(frequencyHz, nyquistHz);

                    ApplyGain(real, imaginary, bin, gain);

                    int mirrorBin = transformLength - bin;
                    if (bin > 0 && mirrorBin != bin)
                        ApplyGain(real, imaginary, mirrorBin, gain);
                }

                TransformRadix2(
                    real,
                    imaginary,
                    transformLength,
                    inverse: true,
                    cancellationToken: cancellationToken);

                int[] filtered = new int[samples.Length];
                for (int i = 0; i < filtered.Length; i++)
                {
                    if ((i & 0x3FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    filtered[i] = ClampToInt(real[leftPadding + i]);
                }

                return filtered;
            }
            finally
            {
                ArrayPool<double>.Shared.Return(real, clearArray: false);
                ArrayPool<double>.Shared.Return(imaginary, clearArray: false);
            }
        }

        private static int GetFirTransformLength(
            int sampleCount,
            int sampleRate)
        {
            long doubledInputLength = checked((long)sampleCount * 2L);
            long minimumAnalysisLength = checked(
                (long)sampleRate * FirMinimumAnalysisSeconds);
            long requiredLength = Math.Max(
                doubledInputLength,
                minimumAnalysisLength);

            int transformLength = 1;
            while (transformLength < requiredLength)
            {
                if (transformLength > (1 << 29))
                {
                    throw new InvalidOperationException(
                        "The EEG window is too large for the FIR filter workspace.");
                }

                transformLength <<= 1;
            }

            return transformLength;
        }

        private static int ReflectIndex(int index, int length)
        {
            if (length <= 1)
                return 0;

            int period = checked((length - 1) * 2);
            int reflected = index % period;

            if (reflected < 0)
                reflected += period;

            return reflected < length
                ? reflected
                : period - reflected;
        }

        private static double GetSixtyHzNotchGain(
            double frequencyHz,
            double nyquistHz)
        {
            if (FirNotchCenterHz > nyquistHz)
                return 1.0;

            double distanceFromCenterHz = Math.Abs(
                frequencyHz - FirNotchCenterHz);

            if (distanceFromCenterHz <= FirNotchStopbandHalfWidthHz)
                return 0.0;

            double transitionEndHz =
                FirNotchStopbandHalfWidthHz + FirNotchTransitionWidthHz;

            if (distanceFromCenterHz >= transitionEndHz)
                return 1.0;

            double transitionFraction =
                (distanceFromCenterHz - FirNotchStopbandHalfWidthHz) /
                FirNotchTransitionWidthHz;

            return RaisedCosine(transitionFraction);
        }

        private static double GetBandpassGain(
            double frequencyHz,
            double nyquistHz)
        {
            // A 0-0.02 Hz raised-cosine transition places the requested
            // 0.01 Hz lower cutoff at the midpoint of the FIR transition.
            double lowerGain = RaisedCosine(
                frequencyHz / (2.0 * FirBandpassLowCutoffHz));

            if (FirBandpassHighCutoffHz >= nyquistHz)
                return lowerGain;

            double upperTransitionHalfWidthHz = Math.Min(
                2.0,
                nyquistHz - FirBandpassHighCutoffHz);

            if (upperTransitionHalfWidthHz <= 0.0)
                return lowerGain;

            double upperTransitionStartHz =
                FirBandpassHighCutoffHz - upperTransitionHalfWidthHz;
            double upperTransitionEndHz =
                FirBandpassHighCutoffHz + upperTransitionHalfWidthHz;

            double upperTransitionFraction =
                (frequencyHz - upperTransitionStartHz) /
                (upperTransitionEndHz - upperTransitionStartHz);
            double upperGain = 1.0 - RaisedCosine(
                upperTransitionFraction);

            return lowerGain * upperGain;
        }

        private static double RaisedCosine(double fraction)
        {
            if (fraction <= 0.0)
                return 0.0;

            if (fraction >= 1.0)
                return 1.0;

            return 0.5 - 0.5 * Math.Cos(Math.PI * fraction);
        }

        private static void ApplyGain(
            double[] real,
            double[] imaginary,
            int bin,
            double gain)
        {
            real[bin] *= gain;
            imaginary[bin] *= gain;
        }

        private static void TransformRadix2(
            double[] real,
            double[] imaginary,
            int length,
            bool inverse,
            CancellationToken cancellationToken)
        {
            if (length <= 0 ||
                length > real.Length ||
                length > imaginary.Length ||
                (length & (length - 1)) != 0)
            {
                throw new ArgumentException(
                    "FIR transform length must fit both arrays and be a power of two.");
            }

            for (int i = 1, reversed = 0; i < length; i++)
            {
                int bit = length >> 1;

                while ((reversed & bit) != 0)
                {
                    reversed ^= bit;
                    bit >>= 1;
                }

                reversed ^= bit;

                if (i < reversed)
                {
                    (real[i], real[reversed]) = (real[reversed], real[i]);
                    (imaginary[i], imaginary[reversed]) =
                        (imaginary[reversed], imaginary[i]);
                }

                if ((i & 0x3FFF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
            }

            for (int blockLength = 2; blockLength <= length; blockLength <<= 1)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int halfBlockLength = blockLength / 2;
                double angle = (inverse ? 2.0 : -2.0) *
                    Math.PI /
                    blockLength;
                double stepReal = Math.Cos(angle);
                double stepImaginary = Math.Sin(angle);

                for (int blockStart = 0;
                     blockStart < length;
                     blockStart += blockLength)
                {
                    double twiddleReal = 1.0;
                    double twiddleImaginary = 0.0;

                    for (int offset = 0;
                         offset < halfBlockLength;
                         offset++)
                    {
                        // Repeated complex multiplication slowly moves the
                        // twiddle away from the unit circle in very large FFT
                        // stages. Re-seed it from the exact angle frequently
                        // enough to bound that drift without paying for trig
                        // functions on every butterfly.
                        if (offset > 0 &&
                            offset % FftTwiddleReseedInterval == 0)
                        {
                            double exactTwiddleAngle = angle * offset;
                            twiddleReal = Math.Cos(exactTwiddleAngle);
                            twiddleImaginary = Math.Sin(exactTwiddleAngle);
                        }

                        int evenIndex = blockStart + offset;
                        int oddIndex = evenIndex + halfBlockLength;

                        double oddReal =
                            real[oddIndex] * twiddleReal -
                            imaginary[oddIndex] * twiddleImaginary;
                        double oddImaginary =
                            real[oddIndex] * twiddleImaginary +
                            imaginary[oddIndex] * twiddleReal;

                        double evenReal = real[evenIndex];
                        double evenImaginary = imaginary[evenIndex];

                        real[evenIndex] = evenReal + oddReal;
                        imaginary[evenIndex] = evenImaginary + oddImaginary;
                        real[oddIndex] = evenReal - oddReal;
                        imaginary[oddIndex] = evenImaginary - oddImaginary;

                        double nextTwiddleReal =
                            twiddleReal * stepReal -
                            twiddleImaginary * stepImaginary;
                        twiddleImaginary =
                            twiddleReal * stepImaginary +
                            twiddleImaginary * stepReal;
                        twiddleReal = nextTwiddleReal;
                    }

                    if ((blockStart & 0x3FFFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                }

                if (blockLength == length)
                    break;
            }

            if (!inverse)
                return;

            double scale = 1.0 / length;
            for (int i = 0; i < length; i++)
            {
                if ((i & 0x3FFF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                real[i] *= scale;
                imaginary[i] *= scale;
            }
        }

        private static int ClampToInt(double value)
        {
            if (double.IsNaN(value))
                return 0;

            if (value > int.MaxValue)
                return int.MaxValue;

            if (value < int.MinValue)
                return int.MinValue;

            return (int)Math.Round(value);
        }

        private void ToggleSpeed()
        {
            _playback.ToggleSpeed();

            if (_playback.IsFastMode)
            {
                // If the user presses Fast Play while paused, immediately start
                // the shared clock using the current fast-play settings.
                if (!_playback.IsPlaying)
                    _playback.Play();

                IsPlaying = _playback.IsPlaying;
                CaptureStatus = IsSeizureCaptureMode
                    ? "Fast play running. Click and drag across a seizure to select it."
                    : "Fast play running. Click Seizure Capture when you need to mark a seizure.";
            }

            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));
            CommandManager.InvalidateRequerySuggested();
        }


        private bool CanToggleSpectrogram()
        {
            return !_isSaving && !IsFastDetectionMode;
        }

        private void ToggleSpectrogram()
        {
            if (IsSpectrogramChannelSelectionMode)
            {
                IsSpectrogramChannelSelectionMode = false;
                CaptureStatus = "Spectrogram channel selection cancelled. All channels are showing EEG traces.";
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            if (SpectrogramChannelIndex.HasValue)
            {
                SpectrogramChannelIndex = null;
                CaptureStatus = "Spectrogram hidden. All channels are showing EEG traces.";
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            // A channel click cannot simultaneously begin a seizure drag and pick
            // a spectrogram row, so leave seizure-capture mode before prompting.
            if (IsSeizureCaptureMode)
                IsSeizureCaptureMode = false;

            _pendingCaptureStart = null;
            ClearSelection();
            ClearHighlightedChannel();
            IsSpectrogramChannelSelectionMode = true;
            CaptureStatus =
                "Spectrogram channel selection is on. Click one EEG channel row. " +
                "The selected channel will show as a large spectrogram with its EEG signal below.";

            CommandManager.InvalidateRequerySuggested();
        }

        private void SelectSpectrogramChannel(int channelIndex)
        {
            if (channelIndex < 0 || channelIndex >= ChannelData.Length)
                return;

            SpectrogramChannelIndex = channelIndex;
            IsSpectrogramChannelSelectionMode = false;
            ClearHighlightedChannel();

            string label = EegLabel.Resolve(ChannelLabels, channelIndex);
            CaptureStatus =
                $"Showing a MATLAB-jet spectrogram for channel {channelIndex + 1} ({label}) " +
                $"with its EEG signal below, using the current " +
                $"{Math.Max(1, WindowSecondsValue)}-second window.";

            CommandManager.InvalidateRequerySuggested();
        }

        private bool CanToggleSeizureCaptureMode()
        {
            return !_isSaving;
        }

        private void ToggleSeizureCaptureMode()
        {
            IsSeizureCaptureMode = !IsSeizureCaptureMode;

            if (IsSeizureCaptureMode)
                IsSpectrogramChannelSelectionMode = false;

            if (!IsSeizureCaptureMode)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                CaptureStatus = "Seizure capture off. Click EEG signal to jump video.";
            }
            else
            {
                CaptureStatus = "Seizure capture on. Click and drag across one channel, then release to save.";
            }
        }

        private void JumpToVideoPoint(int channelIndex, int second)
        {
            _pendingCaptureStart = null;
            ClearSelection();

            // A plot click with seizure capture OFF selects both a channel-specific
            // video sequence and an absolute recording second.
            _playback.SetRealTimeMode();

            // Fire before Seek so the video VM knows which channel to use when the
            // shared PlaybackService raises its Seeked event.
            VideoPointRequested?.Invoke(channelIndex, second);
            _playback.Seek(second);

            if (!_playback.IsPlaying)
                _playback.Play();

            IsPlaying = _playback.IsPlaying;

            // Set this after Play(). On the first channel click after app startup,
            // Play() raises PlaybackStateChanged. Setting the highlight here keeps
            // the selected channel highlighted after playback starts.
            HighlightedChannelIndex = channelIndex;
            _selectedNavigationSecond = _playback.CurrentSecond;

            string label = EegLabel.Resolve(ChannelLabels, channelIndex);
            CaptureStatus = $"Video jumped to channel {channelIndex + 1} ({label}) at {second}s.";
            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));

            CommandManager.InvalidateRequerySuggested();
        }

        // ─────────────────────────────────────────────────────────────────────
        // SECONDARY REVIEW
        //
        // To the reviewer, a secondary review looks exactly like a normal one:
        // red boxes, the Saved Seizures popup, opening and deleting seizures all
        // behave the same. The difference is where the data lives. Selections
        // are kept in _secondaryReviewSeizures (memory only) and are never
        // written to the primary seizure summary, DAT, or MP4 files. When the
        // end of the recording is reached, they are compared against the
        // primary summary and the differences are written to *_disc.txt.
        // ─────────────────────────────────────────────────────────────────────

        public void BeginSecondaryReview(
            string secondaryReviewerInitials,
            string primaryReviewerInitials)
        {
            string secondary =
                (secondaryReviewerInitials ?? string.Empty)
                    .Trim()
                    .ToUpperInvariant();

            string primary =
                (primaryReviewerInitials ?? string.Empty)
                    .Trim()
                    .ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(secondary))
                throw new ArgumentException(
                    "Secondary reviewer initials are required.",
                    nameof(secondaryReviewerInitials));

            if (string.Equals(
                    secondary,
                    primary,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "The secondary reviewer must use different initials.",
                    nameof(secondaryReviewerInitials));
            }

            _primaryReviewerInitials = primary;
            _secondaryReviewerInitials = secondary;

            _secondaryReviewSeizures.Clear();
            _nextSecondaryReviewSeizureId = 1;
            _secondaryReviewFinalized = false;

            IsSecondaryReview = true;

            // Make sure no unfinished primary seizure selection is carried into
            // the secondary review.
            _pendingCaptureStart = null;
            ClearSelection();
            ClearHighlightedChannel();

            // The primary review's red boxes were loaded during startup. Replace
            // them with the (empty) secondary set so the second reviewer is not
            // influenced by the first reviewer's selections.
            LoadSavedSelectionsFromDisk();
            RefreshSavedSeizureReviewRows();
        }

        public void EndSecondaryReview()
        {
            _secondaryReviewSeizures.Clear();
            _nextSecondaryReviewSeizureId = 1;

            _primaryReviewerInitials = string.Empty;
            _secondaryReviewerInitials = string.Empty;

            _secondaryReviewFinalized = false;
            IsSecondaryReview = false;

            _pendingCaptureStart = null;
            ClearSelection();
            ClearHighlightedChannel();

            if (_acqReader.isOpen)
            {
                LoadSavedSelectionsFromDisk();
                RefreshSavedSeizureReviewRows();
            }
        }

        /// <summary>
        /// Called when the secondary reviewer reaches the end of the recording.
        /// Writes *_disc.txt and returns its path. After this, any further add or
        /// delete rewrites the file automatically.
        /// </summary>
        public string FinalizeSecondaryReview()
        {
            if (!IsSecondaryReview)
                throw new InvalidOperationException(
                    "The current session is not a secondary review.");

            string path = WriteSecondaryReviewDiscrepancyFile();
            _secondaryReviewFinalized = true;
            return path;
        }

        private string WriteSecondaryReviewDiscrepancyFile()
        {
            // The primary review is always re-read from disk at comparison time.
            IReadOnlyList<SeizureCaptureService.SavedSeizureRecord> primaryRecords =
                _seizureCaptureService.LoadSavedSeizureRecords();

            SeizureCaptureService.ReviewComparisonPoint[] secondaryRecords =
                BuildSecondaryReviewRecords()
                    .Select(record =>
                        new SeizureCaptureService.ReviewComparisonPoint(
                            record.ChannelNumber,
                            record.AnimalId,
                            record.StartSecond,
                            record.EndSecond,
                            record.SeizureNumber,
                            record.SeizureType,
                            record.Notes))
                    .ToArray();

            return _seizureCaptureService.WriteSecondaryReviewDiscrepancyFile(
                _primaryReviewerInitials,
                _secondaryReviewerInitials,
                primaryRecords,
                secondaryRecords,
                SecondaryReviewHitboxToleranceSeconds);
        }

        private void RewriteDiscrepancyFileIfFinalized()
        {
            if (!IsSecondaryReview || !_secondaryReviewFinalized)
                return;

            try
            {
                WriteSecondaryReviewDiscrepancyFile();
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Could not update secondary review discrepancies: {ex}");
                string errorMessage = ex.Message.Replace('\r', ' ').Replace('\n', ' ');
                CaptureStatus =
                    $"{CaptureStatus}\nCould not update the discrepancy file ({errorMessage}).";
            }
        }

        /// <summary>
        /// Presents the in-memory secondary selections as SavedSeizureRecords so
        /// the existing popup, open, and delete code can use them unchanged.
        /// Seizure numbers are assigned per animal in the order they were marked,
        /// and close up after deletions, matching the primary summary behavior.
        /// </summary>
        private IReadOnlyList<SeizureCaptureService.SavedSeizureRecord> BuildSecondaryReviewRecords()
        {
            if (!_acqReader.isOpen)
                return Array.Empty<SeizureCaptureService.SavedSeizureRecord>();

            string baseFileName = GetBaseAcqName(_acqReader.filePath);
            Dictionary<string, int> countByAnimal =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            List<SeizureCaptureService.SavedSeizureRecord> records = new();

            foreach (SecondaryReviewSeizure seizure in _secondaryReviewSeizures)
            {
                countByAnimal.TryGetValue(seizure.AnimalId, out int count);
                int seizureNumber = count + 1;
                countByAnimal[seizure.AnimalId] = seizureNumber;

                records.Add(new SeizureCaptureService.SavedSeizureRecord(
                    summaryLineIndex: seizure.Id,
                    rawSummaryLine: $"secondary-review:{seizure.Id}",
                    fileName: baseFileName,
                    channelNumber: seizure.ChannelNumber,
                    animalId: seizure.AnimalId,
                    seizureNumber: seizureNumber,
                    startSecond: seizure.StartSecond,
                    endSecond: seizure.EndSecond,
                    durationSeconds: Math.Max(1, seizure.EndSecond - seizure.StartSecond),
                    seizureType: seizure.SeizureType,
                    notes: seizure.Notes,
                    snippetFile: string.Empty,
                    datFile: string.Empty,
                    datStatus: string.Empty,
                    videoFile: string.Empty,
                    videoStatus: string.Empty));
            }

            return records;
        }

        private void AddSecondaryReviewSeizure(
            int channelIndex,
            int startSecond,
            int endSecond,
            string seizureType,
            string notes)
        {
            string animalId = EegLabel.Resolve(ChannelLabels, channelIndex);

            SecondaryReviewSeizure seizure = new SecondaryReviewSeizure(
                _nextSecondaryReviewSeizureId++,
                channelIndex,
                animalId,
                startSecond,
                endSecond,
                seizureType,
                notes);

            _secondaryReviewSeizures.Add(seizure);

            // Draw the red box exactly as a saved primary seizure would be drawn.
            _savedSelections.Add(new SavedSeizureSelection(
                seizure.ChannelIndex,
                seizure.StartSecond,
                seizure.EndSecond,
                seizure.Id));
            SavedSelections = _savedSelections.ToArray();

            RefreshSavedSeizureReviewRows();
            RewriteDiscrepancyFileIfFinalized();
        }

        private void RebuildSecondarySavedSelections()
        {
            _savedSelections.Clear();

            foreach (SecondaryReviewSeizure seizure in _secondaryReviewSeizures)
            {
                _savedSelections.Add(new SavedSeizureSelection(
                    seizure.ChannelIndex,
                    seizure.StartSecond,
                    seizure.EndSecond,
                    seizure.Id));
            }

            SavedSelections = _savedSelections.ToArray();
        }

        private void LoadSecondaryReviewSelections()
        {
            RebuildSecondarySavedSelections();

            CaptureStatus = _savedSelections.Count > 0
                ? $"Loaded {_savedSelections.Count} previously marked seizure(s). " +
                  "Seizure capture off. Click EEG signal to jump video."
                : "No previous seizure selections found. " +
                  "Seizure capture off. Click EEG signal to jump video.";
        }

        private SeizureCaptureService.DeleteSeizuresResult DeleteSecondaryReviewSeizures(
            IReadOnlyCollection<SavedSeizureReviewRow> rows)
        {
            HashSet<int> ids = rows
                .Where(row => row != null)
                .Select(row => row.SourceRecord.SummaryLineIndex)
                .ToHashSet();

            int removedCount = _secondaryReviewSeizures.RemoveAll(
                seizure => ids.Contains(seizure.Id));

            List<string> errors = new();

            if (removedCount < ids.Count)
            {
                errors.Add(
                    $"{ids.Count - removedCount} selected seizure(s) could not be found.");
            }

            if (removedCount > 0)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                RebuildSecondarySavedSelections();
                RefreshSavedSeizureReviewRows();
            }

            if (errors.Count == 0)
            {
                CaptureStatus = removedCount == 1
                    ? "Deleted 1 saved seizure and its associated files."
                    : $"Deleted {removedCount} saved seizures and their associated files.";
            }
            else
            {
                CaptureStatus = string.Join(" ", errors);
            }

            if (removedCount > 0)
                RewriteDiscrepancyFileIfFinalized();

            CommandManager.InvalidateRequerySuggested();

            return new SeizureCaptureService.DeleteSeizuresResult(
                ids.Count,
                removedCount,
                errors);
        }
    }
}
