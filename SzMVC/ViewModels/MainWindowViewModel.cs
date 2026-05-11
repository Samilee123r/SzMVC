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
using System.Security.RightsManagement;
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

        private int _screenChangeDelaySeconds = 2;

        private readonly List<SavedSeizureSelection> _savedSelections = new();

        private SavedSeizureSelection[] _savedSelectionsSnapshot = Array.Empty<SavedSeizureSelection>();

        public bool PlaybackMarkerRunning => IsPlaying;

        public bool IsFastMode => _playback.IsFastMode;

        public string SpeedText => IsFastMode ? "Fast" : "Real Time";

        public int PlaybackMarkerDurationSeconds => ScreenChangeDelaySeconds;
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
                if (SetProperty(ref _sliderValue, value))
                {
                    _playback.Seek(value);
                    RenderAtSecond(value);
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
                if(SetProperty(ref _isPlaying, value))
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

        public int ScreenChangeDelaySeconds
        {
            get => _screenChangeDelaySeconds;
            set
            {
                if(SetProperty(ref _screenChangeDelaySeconds, Math.Max(1, value)))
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
                    _playback.StepSeconds = Math.Max(1, WindowSecondsSetting / 2);

                    SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSecondsSetting);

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
            _playback.StepSeconds = WindowSecondsSetting / 2;

            // Service depends on _acqReader — initialise before commands.
            _seizureCaptureService = new SeizureCaptureService(_acqReader);

            // Wire commands to their private implementation methods.
            SkipBackwardCommand = new RelayCommand(SkipBackward);
            SkipForwardCommand = new RelayCommand(SkipForward);
            TogglePlaybackCommand = new RelayCommand(TogglePlayback);
            CapturePointCommand = new RelayCommand<SeizureCapturePoint>(CapturePoint, _ => !IsPlaying && !_isSaving);

            // Subscribe to the shared playback clock.
            // Update _sliderValue directly (bypassing the setter's Seek call)
            // because the clock is already at the correct position.
            _playback.Tick += (_, second) =>
            {
                _sliderValue = second;
                OnPropertyChanged(nameof(SliderValue));
                RenderAtSecond(second);
            };

            ToggleSpeedCommand = new RelayCommand(ToggleSpeed);

            _playback.SpeedChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(IsFastMode));
                OnPropertyChanged(nameof(SpeedText));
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

            // The slider maximum is the last valid start position, not the
            // full duration: if the recording is 600 s and the window is 60 s,
            // the maximum is 540 so the last window is always a full 60 s.
            SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSecondsSetting);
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
                _pendingCaptureStart = null;
                ClearSelection();
                CaptureStatus = "Playback is running. Pause before marking a seizure.";
            }
            CommandManager.InvalidateRequerySuggested();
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
                CaptureStatus =
                    "Second click was on a different channel — selection cancelled. " +
                    "Click the seizure start again.";
                return;
            }

            // ── Second click on same channel — show full box then save ────────
            SelectionEndSecond = point.Second;

            // Capture start and null the field BEFORE the await.
            // Any click that arrives during the disk write will see null and
            // start a fresh first-click cycle instead of firing a second save.
            SeizureCapturePoint start = _pendingCaptureStart;
            _pendingCaptureStart = null;

            _isSaving = true;
            CommandManager.InvalidateRequerySuggested();

            try
            {
                CaptureStatus = "Saving seizure…";

                string savedPath = await _seizureCaptureService.SaveSeizureAsync(
                    start.ChannelIndex,
                    start.Second,
                    point.Second);

                // Record the confirmed selection so EEGPlot can redraw it.
                int trueStart = Math.Min(start.Second, point.Second);
                int trueEnd = Math.Max(start.Second, point.Second);
                _savedSelections.Add(new SavedSeizureSelection(start.ChannelIndex, trueStart, trueEnd));
                SavedSelections = _savedSelections.ToArray();

                CaptureStatus = $"Saved: {savedPath}";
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


        /// <summary>
        /// Reads a window of EEG data starting at startSecond and pushes it
        /// to all bound EEGPlot properties.
        ///
        /// This is the single render path — every navigation action (skip,
        /// seek, tick) routes through here.
        /// </summary>
        private void RenderAtSecond(int startSecond)
        {
            if (_acqReader.durationSeconds <= 0) return;

            // At the end of the recording there may be fewer than WindowSeconds
            // seconds remaining. Read only what is available; minimum 1 second
            // to avoid a zero-length read.
            int available = Math.Max(1, _acqReader.durationSeconds - startSecond);
            int secondsToRead = Math.Min(WindowSecondsSetting, available);

            ChannelData = _acqReader.readChannels(startSecond, secondsToRead);
            ChannelLabels = _acqReader.channelLabels.ToArray();
            SampleRate = _acqReader.sampleRate;
            StartSecond = startSecond;
            WindowSecondsValue = secondsToRead;
        }

        private void ToggleSpeed()
        {
            _playback.ToggleSpeed();

            OnPropertyChanged(nameof(IsFastMode));
            OnPropertyChanged(nameof(SpeedText));
        }
    }
}
