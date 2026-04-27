/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines the ViewModel for the main EEG window.
/// </summary>

using System;
using System.Linq;
using System.Windows.Input;
using SzMVC.Models;

namespace SzMVC.ViewModels
{
    public sealed class MainWindowViewModel : BaseViewModel
    {
        /// <summary>
        /// Reads raw EEG sample data from the opened ACQ file.
        /// </summary>
        private readonly AcqReader _acqReader;

        /// <summary>
        /// Shared playback clock.
        /// </summary>
        private readonly PlaybackService _playback;

        /// <summary>
        /// Number of seconds shown in one display window.
        /// Skip buttons advance or retreat by this amount.//////////////////////////////////////
        /// </summary>
        private const int WindowSeconds = 60;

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
        /// Bound two-way to the slider's Value in XAML, meaning:
        ///   - When the user drags the slider, WPF sets this property.
        ///   - When playback ticks, this property is updated and WPF moves
        ///     the slider to match.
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
                    // Keep the shared clock in sync when the user scrubs.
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
            private set => SetProperty(ref _isPlaying, value);
        }

        private int[][] _channelData = Array.Empty<int[]>();
        /// <summary>
        /// Raw EEG sample data for the current window, indexed as [channel][sample].
        /// Bound to EEGPlot.ChannelData (a DependencyProperty on the custom control).
        /// When this changes, the plot redraws itself automatically via its
        /// OnPlotDataChanged callback.
        /// </summary>
        public int[][] ChannelData
        {
            get => _channelData;
            private set => SetProperty(ref _channelData, value);
        }

        private string[] _channelLabels = Array.Empty<string>();
        /// <summary>
        /// Channel label strings read from the ACQ file header (e.g. "G5", "E").
        /// Bound to EEGPlot.ChannelLabels. Drawn on the left side of each row.
        /// </summary>
        public string[] ChannelLabels
        {
            get => _channelLabels;
            private set => SetProperty(ref _channelLabels, value);
        }

        private int _sampleRate;
        /// <summary>
        /// Samples per second for this recording.
        /// </summary>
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

        private int _windowSeconds;
        /// <summary>
        /// Number of seconds actually loaded and displayed in this render pass.
        /// Usually equals WindowSeconds (60), but may be shorter near the end
        /// of the recording. 
        /// </summary>
        public int WindowSecondsValue
        {
            get => _windowSeconds;
            private set => SetProperty(ref _windowSeconds, value);
        }


        /// <summary>
        /// Moves the window back by one WindowSeconds step.
        /// </summary>
        public ICommand SkipBackwardCommand { get; }

        /// <summary>
        /// Moves the window forward by one WindowSeconds step.
        /// </summary>
        public ICommand SkipForwardCommand { get; }

        /// <summary>
        /// Starts or stops playback. Updates IsPlaying when done.
        /// </summary>
        public ICommand TogglePlaybackCommand { get; }

      
        /// <summary>
        /// Constructs the ViewModel with injected Model dependencies.
        /// </summary>
        /// <param name="acqReader">Open-capable ACQ file reader.</param>
        /// <param name="playback">Shared application-wide playback clock.</param>
        public MainWindowViewModel(AcqReader acqReader, PlaybackService playback)
        {
            _acqReader = acqReader ?? throw new ArgumentNullException(nameof(acqReader));
            _playback = playback ?? throw new ArgumentNullException(nameof(playback));

            // Wire each command to its private implementation method.
            SkipBackwardCommand = new RelayCommand(SkipBackward);
            SkipForwardCommand = new RelayCommand(SkipForward);
            TogglePlaybackCommand = new RelayCommand(TogglePlayback);

            // Subscribe to the shared playback clock.
            // When the timer fires, update the slider display and re-render.
            // We update _sliderValue directly (bypassing the setter's Seek call)
            // because the clock is already at the correct position
            _playback.Tick += (_, second) =>
            {
                _sliderValue = second;
                OnPropertyChanged(nameof(SliderValue));
                RenderAtSecond(second);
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

            // Tell the shared clock how long this recording is so it knows
            // when to stop ticking automatically.
            _playback.SetDuration(_acqReader.durationSeconds);

            // The slider maximum is the last valid start position, not the
            // full duration. If the recording is 600 seconds and the window
            // is 60 seconds, the slider maximum is 540 so the last window
            // is always a full 60 seconds.
            SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSeconds);
            SliderValue = 0;

            RenderAtSecond(0);
        }

        /// <summary>
        /// Jumps back one full window. Clamped to 0 so it cannot go negative.
        /// </summary>
        private void SkipBackward()
        {
            SliderValue = Math.Max(0, SliderValue - WindowSeconds);
        }

        /// <summary>
        /// Jumps forward one full window. 
        /// </summary>
        private void SkipForward()
        {
            SliderValue = Math.Min(SliderMaximum, SliderValue + WindowSeconds);
        }

        /// <summary>
        /// Delegates to the shared PlaybackService, then syncs IsPlaying
        /// so the Play/Pause button label updates via the converter binding.
        /// </summary>
        private void TogglePlayback()
        {
            _playback.TogglePlayPause();
            IsPlaying = _playback.IsPlaying;
        }

        /// <summary>
        /// Reads a window of EEG data starting at startSecond and pushes it
        /// to all bound EEGPlot properties.
        ///
        /// This is the single render path — every navigation action (skip,
        /// seek, tick) routes through here. 
        /// </summary>
        /// <param name="startSecond">Start of the window to display.</param>
        private void RenderAtSecond(int startSecond)
        {
            // Do nothing if the file has not been opened yet or is empty.
            if (_acqReader.durationSeconds <= 0) return;

            // At the end of the recording there may be fewer than WindowSeconds
            // seconds remaining. Read only what is available; never read past
            // the end of the file. Minimum of 1 second to avoid a zero-length read.
            int available = Math.Max(1, _acqReader.durationSeconds - startSecond);
            int secondsToRead = Math.Min(WindowSeconds, available);

            // Returns a jagged array [channel][sample].
            ChannelData = _acqReader.readChannels(startSecond, secondsToRead);
            ChannelLabels = _acqReader.channelLabels.ToArray();
            SampleRate = _acqReader.sampleRate;
            StartSecond = startSecond;
            WindowSecondsValue = secondsToRead;
        }
    }
}
