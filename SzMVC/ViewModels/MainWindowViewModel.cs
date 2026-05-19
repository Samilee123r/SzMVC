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
using System.Linq;
using System.Collections.Generic;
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

        private int _screenChangeDelaySeconds = 2;

        private readonly object _acqReadLock = new();
        private readonly Dictionary<int, RenderedEegWindow> _renderCache = new();
        private int _renderRequestVersion;
        private int? _pendingRenderStartSecond;
        private CancellationTokenSource? _renderDebounceCts;

        private const int MaxCachedWindows = 8;

        private sealed class RenderedEegWindow
        {
            public int StartSecond { get; }
            public int WindowSeconds { get; }
            public int SampleRate { get; }
            public string[] ChannelLabels { get; }
            public int[][] ChannelData { get; }

            public RenderedEegWindow(
                int startSecond,
                int windowSeconds,
                int sampleRate,
                string[] channelLabels,
                int[][] channelData)
            {
                StartSecond = startSecond;
                WindowSeconds = windowSeconds;
                SampleRate = sampleRate;
                ChannelLabels = channelLabels;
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

        public event Action<int, int>? VideoPointRequested;
        public event Func<SeizureDetails?>? SeizureDetailsRequested;

        private readonly List<SavedSeizureSelection> _savedSelections = new();

        private SavedSeizureSelection[] _savedSelectionsSnapshot = Array.Empty<SavedSeizureSelection>();

        public bool PlaybackMarkerRunning => IsPlaying;

        public bool IsFastMode => _playback.IsFastMode;

        public string SpeedText => IsFastMode ? "Real Time" : "Fast Play";

        public string SeizureCaptureModeText => IsSeizureCaptureMode ? "Seizure Capture: On" : "Seizure Capture: Off";

        public int PlaybackMarkerDurationSeconds => IsFastMode ? ScreenChangeDelaySeconds : WindowSecondsSetting;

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
            set
            {
                int newValue = ClampWindowStart(value);

                if (SetProperty(ref _sliderValue, newValue))
                {
                    RenderAtSecond(newValue);
                    _playback.Seek(newValue);
                }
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
        private int _windowSecondsSetting = 60;
        /// <summary>
        /// Number of seconds actually loaded and displayed in this render pass.
        /// Usually equals WindowSeconds (60), but may be shorter near the end
        /// of the recording.
        /// </summary>
        public int WindowSecondsValue
        {
            get => _windowSecondsValue;
            private set => SetProperty(ref _windowSecondsValue, value);
        }

        private string _captureStatus = "Click a channel to mark seizure start.";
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
        /// Absolute second of the first capture click.
        /// null when no selection is active. Bound to EEGPlot.SelectionStartSecond.
        /// </summary>
        public int? SelectionStartSecond
        {
            get => _selectionStartSecond;
            private set => SetProperty(ref _selectionStartSecond, value);
        }

        private int? _selectionEndSecond;
        /// <summary>
        /// Absolute second of the second capture click.
        /// null while waiting for it — view draws a single line instead of a box.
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

        private double[] _channelZoomFactors = CreateDefaultChannelZoomFactors();
        /// <summary>
        /// Per-channel display zoom factors. Index 0 controls channel 1.
        /// These values only affect EEGPlot rendering; they do not modify raw data
        /// or saved seizure files.
        /// </summary>
        public double[] ChannelZoomFactors
        {
            get => _channelZoomFactors;
            private set => SetProperty(ref _channelZoomFactors, value);
        }

        public bool IsSeizureCaptureMode
        {
            get => _isSeizureCaptureMode;
            private set
            {
                if (SetProperty(ref _isSeizureCaptureMode, value))
                    OnPropertyChanged(nameof(SeizureCaptureModeText));
            }
        }

        public int ScreenChangeDelaySeconds
        {
            get => _screenChangeDelaySeconds;
            set
            {
                if (SetProperty(ref _screenChangeDelaySeconds, Math.Max(1, value)))
                {
                    _playback.SetScreenChangeDelay(_screenChangeDelaySeconds);
                    OnPropertyChanged(nameof(PlaybackMarkerDurationSeconds));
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
                    OnPropertyChanged(nameof(PlaybackMarkerDurationSeconds));

                    if (SliderValue > SliderMaximum)
                        SliderValue = SliderMaximum;
                    else
                        RenderAtSecond(SliderValue);
                }
            }
        }

        public ICommand ToggleSpeedCommand { get; }

        /// <summary>Moves the window back by one WindowSeconds step.</summary>
        public ICommand SkipBackwardCommand { get; }

        /// <summary>Moves the window forward by one WindowSeconds step.</summary>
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

        public ICommand ToggleSeizureCaptureModeCommand { get; }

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
            _playback.SetScreenChangeDelay(ScreenChangeDelaySeconds);
            _playback.StepSeconds = Math.Max(1, WindowSecondsSetting);
            _playback.SetWindowSeconds(WindowSecondsSetting);

            // Service depends on _acqReader — initialise before commands.
            _seizureCaptureService = new SeizureCaptureService(_acqReader);

            // Wire commands to their private implementation methods.
            SkipBackwardCommand = new RelayCommand(SkipBackward);
            SkipForwardCommand = new RelayCommand(SkipForward);
            TogglePlaybackCommand = new RelayCommand(TogglePlayback);
            CapturePointCommand = new RelayCommand<SeizureCapturePoint>(CapturePoint, CanAcceptPlotClick);
            ToggleSeizureCaptureModeCommand = new RelayCommand(
                ToggleSeizureCaptureMode,
                CanToggleSeizureCaptureMode);

            // Subscribe to the shared playback clock.
            // Update _sliderValue directly (bypassing the setter's Seek call)
            // because the clock is already at the correct position.
            _playback.Tick += (_, second) => SyncPlaybackTick(second);
            _playback.Seeked += (_, second) => SyncPlaybackSeek(second);

            ToggleSpeedCommand = new RelayCommand(ToggleSpeed);

            _playback.SpeedChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(IsFastMode));
                OnPropertyChanged(nameof(SpeedText));
                OnPropertyChanged(nameof(PlaybackMarkerDurationSeconds));
            };

            _playback.PlaybackStateChanged += (_, __) =>
            {
                IsPlaying = _playback.IsPlaying;

                if (IsPlaying)
                {
                    IsSeizureCaptureMode = false;
                    _pendingCaptureStart = null;
                    ClearSelection();

                    // Do not clear HighlightedChannelIndex here. A normal video
                    // channel click can start playback from paused, and the
                    // selected channel should remain highlighted in that case.
                    CaptureStatus = "Playback is running. Pause before marking a seizure.";
                }

                CommandManager.InvalidateRequerySuggested();
            };
        }

        /// <summary>
        /// Opens the ACQ file and configures the ViewModel for the recording.
        /// Must be called once after construction, before the window is shown.
        /// </summary>
        /// <param name="acqPath">Full path to the .acq file to open.</param>
        public void Initialize(string acqPath)
        {
            _acqReader.open(acqPath);

            _playback.SetDuration(_acqReader.durationSeconds);
            ClearRenderCache();

            SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSecondsSetting);
            PlaybackSecond = 0;

            LoadSavedSelectionsFromDisk();

            SliderValue = 0;
            RenderAtSecond(0);
        }

        /// <summary>Jumps back one full window. Clamped to 0 so it cannot go negative.</summary>
        private void SkipBackward() =>
            SliderValue = Math.Max(0, SliderValue - WindowSecondsSetting);

        /// <summary>Jumps forward one full window.</summary>
        private void SkipForward() =>
            SliderValue = Math.Min(SliderMaximum, SliderValue + WindowSecondsSetting);
        /// <summary>
        /// Delegates to the shared PlaybackService, then syncs IsPlaying
        /// so the Play/Pause button label updates via the converter binding.
        /// </summary>
        private void TogglePlayback()
        {
            _playback.TogglePlayPause();
            IsPlaying = _playback.IsPlaying;

            if (IsPlaying)
            {
                bool hadPendingCapture = _pendingCaptureStart != null;

                _pendingCaptureStart = null;
                ClearSelection();

                if (hadPendingCapture)
                    ClearHighlightedChannel();

                CaptureStatus = "Playback is running. Pause before marking a seizure.";
            }
            CommandManager.InvalidateRequerySuggested();
        }

        private bool CanAcceptPlotClick(SeizureCapturePoint _)
        {
            if (_isSaving)
                return false;

            // With seizure capture OFF, an EEG click means "seek/play video here".
            // That must remain available while video is already playing.
            if (!IsSeizureCaptureMode)
                return true;

            // With seizure capture ON, keep the existing safety behavior:
            // do not mark seizure start/end while playback is running.
            return !IsPlaying;
        }

        private void SyncPlaybackTick(int second)
        {
            PlaybackSecond = second;

            int windowStart = GetWindowStartForPlaybackSecond(second);

            if (windowStart != StartSecond)
                RenderAtSecond(windowStart);

            UpdateSliderValueWithoutSeeking(windowStart);
        }

        private void SyncPlaybackSeek(int second)
        {
            PlaybackSecond = second;

            if (_acqReader.durationSeconds <= 0 || WindowSecondsSetting <= 0)
                return;

            int visibleLength = Math.Max(1, WindowSecondsValue > 0 ? WindowSecondsValue : WindowSecondsSetting);
            int visibleEnd = StartSecond + visibleLength;

            // Seeking within the visible window should only move the green marker.
            // Seeking outside the visible window should load the containing window.
            if (second < StartSecond || second >= visibleEnd)
            {
                int seekWindowStart = GetSeekWindowStart(second);
                RenderAtSecond(seekWindowStart);
                UpdateSliderValueWithoutSeeking(seekWindowStart);
            }
        }

        private void LoadSavedSelectionsFromDisk()
        {
            _savedSelections.Clear();

            IReadOnlyList<SeizureCaptureService.ExistingSeizureRecord> existingSeizures =
                _seizureCaptureService.LoadExistingSeizures();

            int skippedCount = 0;

            foreach (SeizureCaptureService.ExistingSeizureRecord record in existingSeizures)
            {
                int channelIndex = FindChannelIndexByAnimalId(record.AnimalId);

                if (channelIndex < 0)
                {
                    skippedCount++;
                    continue;
                }

                _savedSelections.Add(
                    new SavedSeizureSelection(
                        channelIndex,
                        record.StartSecond,
                        record.EndSecond));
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
                    $"Skipped {skippedCount} seizure(s) because their animal ID did not match a current channel label.";
            }
            else
            {
                CaptureStatus =
                    "No previous seizure selections found. " +
                    "Seizure capture off. Click EEG signal to jump video.";
            }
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

        private int GetWindowStartForPlaybackSecond(int playbackSecond)
        {
            if (WindowSecondsSetting <= 0)
                return 0;

            int currentWindowStart = StartSecond;
            int visibleLength = Math.Max(1, WindowSecondsValue > 0 ? WindowSecondsValue : WindowSecondsSetting);
            int currentWindowEnd = currentWindowStart + visibleLength;

            if (playbackSecond >= currentWindowEnd)
            {
                int windowsAhead = Math.Max(1, (playbackSecond - currentWindowStart) / WindowSecondsSetting);
                return ClampWindowStart(currentWindowStart + windowsAhead * WindowSecondsSetting);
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

        private void UpdateSliderValueWithoutSeeking(int startSecond)
        {
            int clamped = ClampWindowStart(startSecond);

            if (_sliderValue == clamped)
                return;

            _sliderValue = clamped;
            OnPropertyChanged(nameof(SliderValue));
        }

        /// <summary>
        /// Seizure capture state machine — called on every canvas click.
        ///
        /// First click: stores the point and prompts for a second click.
        /// Second click on a different channel: cancels and resets.
        /// Second click on the same channel: saves the seizure asynchronously.
        ///
        /// </summary>
        private async void CapturePoint(SeizureCapturePoint point)
        {
            if (!IsSeizureCaptureMode)
            {
                JumpToVideoPoint(point.ChannelIndex, point.Second);
                return;
            }

            if (IsPlaying)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                CaptureStatus = "Pause playback before marking a seizure.";
                return;
            }

            // ── First click ───────────────────────────────────────────────────
            if (_pendingCaptureStart == null)
            {
                _pendingCaptureStart = point;

                SelectionStartSecond = point.Second;
                SelectionEndSecond = null;
                SelectionChannelIndex = point.ChannelIndex;
                HighlightedChannelIndex = point.ChannelIndex;

                string label = EegLabel.Resolve(ChannelLabels, point.ChannelIndex);
                CaptureStatus =
                    $"Start marked: channel {point.ChannelIndex} ({label}) at {point.Second}s. " +
                    "Click again on the same channel to mark the end.";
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

            // ── Second click on same channel — show full box, collect details, then save ────────
            SelectionEndSecond = point.Second;

            // Capture start and null the field before opening the details window.
            // Any later click starts a fresh first-click cycle instead of firing
            // a duplicate save.
            SeizureCapturePoint start = _pendingCaptureStart;
            _pendingCaptureStart = null;

            SeizureDetails? details = SeizureDetailsRequested?.Invoke();

            if (details == null)
            {
                ClearSelection();
                ClearHighlightedChannel();
                CaptureStatus =
                    "Seizure details were cancelled. " +
                    "Seizure capture is still on. Click a channel to mark seizure start.";
                return;
            }

            _isSaving = true;
            CommandManager.InvalidateRequerySuggested();

            try
            {
                CaptureStatus = "Saving seizure…";

                string savedPath = await _seizureCaptureService.SaveSeizureAsync(
                    start.ChannelIndex,
                    start.Second,
                    point.Second,
                    details.SeizureType,
                    details.Notes);

                // Record the confirmed selection so EEGPlot can redraw it.
                int trueStart = Math.Min(start.Second, point.Second);
                int trueEnd = Math.Max(start.Second, point.Second);
                _savedSelections.Add(new SavedSeizureSelection(start.ChannelIndex, trueStart, trueEnd));
                SavedSelections = _savedSelections.ToArray();

                // A completed seizure selection should be a one-shot action.
                // Seizures are rare, so automatically leave capture mode after a successful save.
                IsSeizureCaptureMode = false;
                _pendingCaptureStart = null;
                ClearHighlightedChannel();

                CaptureStatus =
                    $"Saved: {savedPath}\n" +
                    "Seizure capture off. Click EEG signal to jump video.";
            }
            catch (Exception ex)
            {
                CaptureStatus = $"Could not save seizure: {ex.Message}";
            }
            finally
            {
                _isSaving = false;
                CommandManager.InvalidateRequerySuggested();
                ClearSelection();
            }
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

        public void SetChannelZoomFactors(double[]? zoomFactors)
        {
            if (zoomFactors == null || zoomFactors.Length == 0)
            {
                ChannelZoomFactors = CreateDefaultChannelZoomFactors();
                return;
            }

            double[] sanitized = new double[zoomFactors.Length];

            for (int i = 0; i < zoomFactors.Length; i++)
                sanitized[i] = ClampZoomFactor(zoomFactors[i]);

            ChannelZoomFactors = sanitized;
        }

        private static double[] CreateDefaultChannelZoomFactors()
        {
            double[] factors = new double[12];

            for (int i = 0; i < factors.Length; i++)
                factors[i] = 1.0;

            return factors;
        }

        private static double ClampZoomFactor(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 1.0;

            return Math.Max(0.25, Math.Min(4.0, value));
        }


        /// <summary>
        /// Queues a render of one EEG window. The ACQ disk read runs on a
        /// background thread so button clicks, slider changes, and playback
        /// state changes do not freeze the WPF UI thread.
        /// </summary>
        private async void RenderAtSecond(int startSecond)
        {
            if (_acqReader.durationSeconds <= 0) return;

            startSecond = ClampWindowStart(startSecond);

            int available = Math.Max(1, _acqReader.durationSeconds - startSecond);
            int secondsToRead = Math.Min(WindowSecondsSetting, available);

            if (_pendingRenderStartSecond == startSecond)
                return;

            _pendingRenderStartSecond = startSecond;

            int requestVersion = ++_renderRequestVersion;

            _renderDebounceCts?.Cancel();

            CancellationTokenSource cts = new CancellationTokenSource();
            _renderDebounceCts = cts;

            try
            {
                // Coalesce rapid interactions, especially slider drags and repeated
                // skip clicks, into the final requested window.
                await Task.Delay(35, cts.Token);

                if (!TryGetCachedWindow(startSecond, secondsToRead, out RenderedEegWindow? renderedWindow))
                {
                    renderedWindow = await Task.Run(() =>
                    {
                        cts.Token.ThrowIfCancellationRequested();

                        // AcqReader owns one FileStream/BinaryReader pair. Protect it
                        // because background renders and seizure saves can both read.
                        lock (_acqReadLock)
                        {
                            cts.Token.ThrowIfCancellationRequested();

                            int[][] data = _acqReader.readChannels(startSecond, secondsToRead);
                            string[] labels = _acqReader.channelLabels.ToArray();
                            int sampleRate = _acqReader.sampleRate;

                            return new RenderedEegWindow(
                                startSecond,
                                secondsToRead,
                                sampleRate,
                                labels,
                                data);
                        }
                    }, cts.Token);

                    StoreCachedWindow(renderedWindow);
                }

                if (renderedWindow == null)
                    return;

                if (cts.Token.IsCancellationRequested || requestVersion != _renderRequestVersion)
                    return;

                ApplyRenderedWindow(renderedWindow);
            }
            catch (OperationCanceledException)
            {
                // A newer render request replaced this one. Ignore it.
            }
            catch (Exception ex)
            {
                if (requestVersion == _renderRequestVersion)
                    CaptureStatus = $"Could not read EEG window: {ex.Message}";
            }
            finally
            {
                if (ReferenceEquals(_renderDebounceCts, cts))
                    _renderDebounceCts = null;

                if (_pendingRenderStartSecond == startSecond)
                    _pendingRenderStartSecond = null;

                cts.Dispose();
            }
        }

        private bool TryGetCachedWindow(
            int startSecond,
            int secondsToRead,
            out RenderedEegWindow? renderedWindow)
        {
            if (_renderCache.TryGetValue(startSecond, out renderedWindow) &&
                renderedWindow.WindowSeconds == secondsToRead)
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
            _renderCache.Clear();
            _pendingRenderStartSecond = null;
            _renderDebounceCts?.Cancel();
        }

        private void ApplyRenderedWindow(RenderedEegWindow renderedWindow)
        {
            StartSecond = renderedWindow.StartSecond;
            WindowSecondsValue = renderedWindow.WindowSeconds;
            SampleRate = renderedWindow.SampleRate;
            ChannelLabels = renderedWindow.ChannelLabels;
            ChannelData = renderedWindow.ChannelData;
        }

        private void ToggleSpeed()
        {
            _playback.ToggleSpeed();

            if (_playback.IsFastMode)
            {
                // Fast play is a screen-scanning mode, not a channel-specific
                // video review mode. Clear any selected-channel highlight and
                // cancel any in-progress seizure first-click selection.
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();

                // If the user presses Fast Play while paused, immediately start
                // the shared clock using the current fast-play settings.
                if (!_playback.IsPlaying)
                    _playback.Play();

                IsPlaying = _playback.IsPlaying;
                CaptureStatus = "Fast play running. Pause before marking a seizure.";
            }

            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));
            OnPropertyChanged(nameof(PlaybackMarkerDurationSeconds));
            CommandManager.InvalidateRequerySuggested();
        }


        private bool CanToggleSeizureCaptureMode()
        {
            return !IsPlaying && !_isSaving;
        }

        private void ToggleSeizureCaptureMode()
        {
            IsSeizureCaptureMode = !IsSeizureCaptureMode;

            if (!IsSeizureCaptureMode)
            {
                _pendingCaptureStart = null;
                ClearSelection();
                ClearHighlightedChannel();
                CaptureStatus = "Seizure capture off. Click EEG signal to jump video.";
            }
            else
            {
                CaptureStatus = "Seizure capture on. Click a channel to mark seizure start.";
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

            string label = EegLabel.Resolve(ChannelLabels, channelIndex);
            CaptureStatus = $"Video jumped to channel {channelIndex + 1} ({label}) at {second}s.";

            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));
            OnPropertyChanged(nameof(PlaybackMarkerDurationSeconds));

            CommandManager.InvalidateRequerySuggested();
        }
    }
}
