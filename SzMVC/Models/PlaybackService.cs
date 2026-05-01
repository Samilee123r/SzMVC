/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines a shared playback clock used to keep multiple windows in sync.
///
/// PlaybackService owns the single DispatcherTimer for the entire application.
/// Both the EEG ViewModel and the Video ViewModel subscribe to the Tick event
/// here rather than each owning their own timer. This guarantees that the EEG
/// display and the video display always advance to the same second together,
/// because they are driven by the same clock signal.
/// </summary>

using System;
using System.Windows.Threading;

namespace SzMVC.Models
{
    public sealed class PlaybackService
    {
        /// <summary>
        /// The single application-wide playback timer.
        /// Fires once per second on the UI thread.
        /// </summary>
        private readonly DispatcherTimer _timer;

        /// <summary>
        /// Current playback position in whole seconds.
        /// Updated on every tick or when Seek() is called.
        /// </summary>
        public int CurrentSecond { get; private set; }

        /// <summary>
        /// Total duration of the recording in seconds.
        /// Must be set via SetDuration() before playback begins.
        /// Playback stops automatically when CurrentSecond reaches this value.
        /// </summary>
        public int DurationSeconds { get; private set; }

        public int ScreenChangeDelaySeconds { get; private set; } = 2;

        public int StepSeconds { get; set; } = 30;

        /// <summary>
        /// True when the timer is running (playing), false when stopped (paused).
        /// ViewModels bind their IsPlaying property to this via TogglePlayPause().
        /// </summary>
        public bool IsPlaying => _timer.IsEnabled;

        /// <summary>
        /// Fired once per screen-change interval while playing, with the new CurrentSecond value.
        /// 
        /// Both the EEG ViewModel and the Video ViewModel subscribe here.
        /// Each subscriber updates its own bound properties independently.
        /// This is the mechanism that keeps multiple windows in sync without
        /// either window knowing the other exists.
        /// </summary>
        public event EventHandler<int>? Tick;

        /// <summary>
        /// Constructs the service and wires the internal timer callback.
        /// The timer is not started here — call Play() or TogglePlayPause()
        /// to begin playback.
        /// </summary>
        public PlaybackService()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ScreenChangeDelaySeconds) };
            _timer.Tick += OnTick;
        }

        /// <summary>
        /// Sets the total recording duration.
        /// Must be called once after the ACQ file is opened and before
        /// playback begins, so the timer knows when to stop.
        /// </summary>
        /// <param name="durationSeconds">Total seconds in the recording.</param>
        public void SetDuration(int durationSeconds)
        {
            DurationSeconds = durationSeconds;
        }

        /// <summary>
        /// Moves the playback position to a specific second.
        /// Clamps the value to [0, DurationSeconds] so callers do not need
        /// to guard against out-of-range seeks.
        /// </summary>
        /// <param name="second">Target playback position in seconds.</param>
        public void Seek(int second)
        {
            CurrentSecond = Math.Max(0, Math.Min(second, DurationSeconds));
        }

        /// <summary>
        /// Starts the playback timer if it is not already running.
        /// </summary>
        public void Play()
        {
            if (!_timer.IsEnabled) _timer.Start();
        }

        /// <summary>
        /// Stops the playback timer if it is currently running.
        /// </summary>
        public void Pause()
        {
            if (_timer.IsEnabled) _timer.Stop();
        }

        /// <summary>
        /// Switches between playing and paused.
        /// </summary>
        public void TogglePlayPause()
        {
            if (_timer.IsEnabled) Pause(); else Play();
        }

        public void SetScreenChangeDelay(int seconds)
        {
            ScreenChangeDelaySeconds = Math.Max(1, seconds);
            _timer.Interval = TimeSpan.FromSeconds(ScreenChangeDelaySeconds);
        }

        /// <summary>
        /// Timer callback — fires once per second on the UI thread.
        /// Increments CurrentSecond and notifies all subscribers via the Tick event.
        /// Stops automatically when the end of the recording is reached.
        /// </summary>
        private void OnTick(object? sender, EventArgs e)
        {
            if (CurrentSecond >= DurationSeconds)
            {
                // Reached the end of the recording — stop without firing Tick.
                Pause();
                return;
            }
            CurrentSecond = Math.Min(CurrentSecond + StepSeconds, DurationSeconds);
            Tick?.Invoke(this, CurrentSecond);
        }
    }
}
