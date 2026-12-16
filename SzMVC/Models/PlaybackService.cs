/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines the shared playback clock used to keep the EEG and video windows in sync.
/// PlaybackService owns the application's single DispatcherTimer. Normal playback
/// publishes stopwatch-derived time; fast playback commits one page boundary per
/// completed display cycle.
///
/// In normal mode, playback position is derived from a monotonic Stopwatch anchor:
/// anchor recording position + elapsed real time. In fast mode, each timer tick
/// advances at most one EEG page and discards any dispatcher overrun. When the
/// requested page is actually displayed, its start becomes the new stopwatch
/// anchor so rendering time does not shorten the configured on-screen pause.
///
/// Event contract
/// GetCurrentPositionSeconds() is the single source of truth for "where are we".
/// Any view that draws a moving playhead must read it every frame rather than
/// re-deriving position from a private clock of its own.
///
///   Tick            routine whole-second (or fast-window) publication
///   PositionChanged the whole second moved because of a pause, speed change,
///                   setting change, or fast-page display - not a user jump
///   Seeked          the user or a command jumped the clock somewhere new
///
/// Pause and speed changes deliberately do NOT raise Seeked. They are position
/// commits, not seeks, and treating them as seeks caused the EEG window and the
/// playback marker to jump on every speed keystroke.
/// </summary>

using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace SzMVC.Models
{
    public sealed class PlaybackService
    {
        /// <summary>Starting window length shared by the EEG and fast detection screens.</summary>
        public const int DefaultWindowSeconds = 120;

        private const double PositionEpsilon = 0.000001;
        private const double MinimumTimerIntervalMilliseconds = 10.0;

        /// <summary>The single application-wide playback notification timer.</summary>
        private readonly DispatcherTimer _timer;

        /// <summary>
        /// Monotonic elapsed time since <see cref="_anchorPositionSeconds"/> was
        /// captured. Normal-mode ticks leave this running continuously. Fast-mode
        /// page turns restart it so dispatcher or rendering delays cannot skip a
        /// page or consume the next page's configured display time.
        /// </summary>
        private readonly Stopwatch _playbackClock = new Stopwatch();

        private int _stepSeconds = DefaultWindowSeconds;

        /// <summary>
        /// Exact recording position paired with elapsed zero on
        /// <see cref="_playbackClock"/>. While paused this is the frozen position.
        /// </summary>
        private double _anchorPositionSeconds;

        /// <summary>
        /// Recording seconds advanced per real second for the active anchor.
        /// Keeping this value with the anchor lets timing-setting changes first
        /// commit elapsed time using the old rate.
        /// </summary>
        private double _anchorPlaybackRate = 1.0;

        /// <summary>
        /// Raised only for a genuine jump requested by the user or by a command
        /// (slider drag, plot click, saved-seizure navigation). Consumers may
        /// treat this as "the reviewer asked to be somewhere else".
        /// </summary>
        public event EventHandler<int>? Seeked;

        /// <summary>
        /// Raised when the published whole second changed because playback was
        /// paused, re-rated, or re-anchored to a newly displayed fast-play page,
        /// not because the reviewer asked to move. Consumers should follow the
        /// position but must not treat it as a user intent.
        /// </summary>
        public event EventHandler<int>? PositionChanged;

        /// <summary>
        /// Current readable recording-second bin. When the recording has data,
        /// this is always in the range 0 through DurationSeconds - 1, including
        /// when the exact playback position is the terminal DurationSeconds
        /// boundary. Timeline progress and moving playheads must use
        /// <see cref="GetCurrentPositionSeconds"/> when that boundary matters.
        /// </summary>
        public int CurrentSecond { get; private set; }

        /// <summary>Total duration of the recording in seconds.</summary>
        public int DurationSeconds { get; private set; }

        public int ScreenChangeDelaySeconds { get; private set; } = 2;

        public int StepSeconds
        {
            get => _stepSeconds;
            set
            {
                int newValue = Math.Max(1, value);

                if (newValue == _stepSeconds)
                    return;

                int oldCurrentSecond = CurrentSecond;
                _stepSeconds = newValue;

                // Re-anchor using the old stored rate before the new fast-play
                // rate is installed, so changing the step cannot rewind playback.
                ApplyTimerInterval();

                if (CurrentSecond != oldCurrentSecond)
                    PositionChanged?.Invoke(this, CurrentSecond);
            }
        }

        public int WindowSeconds { get; private set; } = DefaultWindowSeconds;

        /// <summary>Start second of the EEG window currently displayed.</summary>
        public int WindowStartSecond { get; private set; }

        public bool IsFastMode { get; private set; }

        public event EventHandler? SpeedChanged;

        public event EventHandler? PlaybackStateChanged;

        public bool IsPlaying => _timer.IsEnabled;

        /// <summary>
        /// Fired when the dispatcher observes that the playback clock has reached
        /// the next normal-mode second or fast-mode EEG-window boundary. The event
        /// argument is the current readable whole-second bin, not a fixed
        /// increment. At the terminal boundary it is the final readable bin.
        /// </summary>
        public event EventHandler<int>? Tick;

        public PlaybackService()
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(ScreenChangeDelaySeconds)
            };

            _timer.Tick += OnTick;
            ConfigurePlaybackAnchor();
        }

        public void SetDuration(int durationSeconds)
        {
            bool wasPlaying = IsPlaying;
            double currentPosition = wasPlaying
                ? GetCurrentPositionSeconds()
                : _anchorPositionSeconds;

            if (wasPlaying)
                _timer.Stop();

            _playbackClock.Reset();
            DurationSeconds = Math.Max(0, durationSeconds);
            _anchorPositionSeconds = ClampPosition(currentPosition);
            UpdateWholeSecond(_anchorPositionSeconds);
            ConfigurePlaybackAnchor();

            if (wasPlaying && _anchorPositionSeconds < DurationSeconds)
            {
                _playbackClock.Restart();
                _timer.Start();
            }
            else if (wasPlaying)
            {
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Returns the exact current recording position. While playback is
        /// running, every caller reads the same stopwatch anchor. Normal mode is
        /// continuous; fast mode deliberately re-anchors at page boundaries so
        /// dispatcher overruns cannot skip unseen EEG. While paused this returns
        /// the frozen anchor, so a playhead drawn from this value stays exactly
        /// where the reviewer stopped it.
        /// </summary>
        public double GetCurrentPositionSeconds()
        {
            double position = _anchorPositionSeconds;

            if (_timer.IsEnabled && _playbackClock.IsRunning)
            {
                position += _playbackClock.Elapsed.TotalSeconds *
                            _anchorPlaybackRate;
            }

            return ClampPosition(position);
        }

        public void Seek(int second)
        {
            bool wasPlaying = IsPlaying;

            if (wasPlaying)
                _timer.Stop();

            _playbackClock.Reset();
            _anchorPositionSeconds = ClampPosition(second);
            UpdateWholeSecond(_anchorPositionSeconds);
            ConfigurePlaybackAnchor();

            if (wasPlaying && _anchorPositionSeconds < DurationSeconds)
            {
                _playbackClock.Restart();
                _timer.Start();
            }
            else if (wasPlaying)
            {
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            }

            Seeked?.Invoke(this, CurrentSecond);
        }

        public void Play()
        {
            if (_timer.IsEnabled)
                return;

            if (DurationSeconds <= 0)
            {
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (_anchorPositionSeconds >= DurationSeconds - PositionEpsilon)
            {
                // A Play command at the terminal boundary means replay. Publish
                // the jump before starting so EEG and video consumers realign to
                // zero, then publish the actual stopped -> playing transition.
                _playbackClock.Reset();
                _anchorPositionSeconds = 0.0;
                UpdateWholeSecond(_anchorPositionSeconds);
                ConfigurePlaybackAnchor();
                Seeked?.Invoke(this, CurrentSecond);
            }

            // The anchor already holds the exact fractional position the reviewer
            // paused on. Restarting the stopwatch from that anchor resumes from
            // the same point instead of rewinding to a whole second.
            ConfigurePlaybackAnchor();
            _playbackClock.Restart();
            _timer.Start();
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Pause()
        {
            if (!_timer.IsEnabled)
                return;

            // Capture the exact stopwatch-derived point before stopping. The
            // elapsed fraction and any dispatcher delay are both retained.
            int oldCurrentSecond = CurrentSecond;
            CommitAnchoredPosition();

            _timer.Stop();
            _playbackClock.Reset();

            // Pausing is not a seek. Publishing it as one made the EEG window and
            // the playback marker jump every time fast play was paused.
            if (CurrentSecond != oldCurrentSecond)
                PositionChanged?.Invoke(this, CurrentSecond);

            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void TogglePlayPause()
        {
            if (_timer.IsEnabled)
                Pause();
            else
                Play();
        }

        public void SetWindowSeconds(int seconds)
        {
            int newValue = Math.Max(1, seconds);

            if (newValue == WindowSeconds)
                return;

            WindowSeconds = newValue;
            RescheduleNextNotification();
        }

        public void SetWindowStart(int startSecond)
        {
            int newValue = Math.Max(0, Math.Min(startSecond, DurationSeconds));

            if (newValue == WindowStartSecond)
                return;

            int oldCurrentSecond = CurrentSecond;
            WindowStartSecond = newValue;

            if (IsFastMode && IsPlaying)
            {
                // This method is called when the EEG page has actually been
                // applied, not when its asynchronous render was merely requested.
                // Start the configured pause now so render time cannot consume
                // part (or all) of the page's on-screen dwell time.
                // While paused, preserve the selected timer position instead;
                // manual navigation may have placed it at the page's right edge.
                bool wasPlaying = _timer.IsEnabled;
                _playbackClock.Reset();
                _anchorPositionSeconds = ClampPosition(newValue);
                UpdateWholeSecond(_anchorPositionSeconds);
                ConfigurePlaybackAnchor();

                if (wasPlaying &&
                    _anchorPositionSeconds < DurationSeconds - PositionEpsilon)
                {
                    _playbackClock.Start();
                }

                if (CurrentSecond != oldCurrentSecond)
                    PositionChanged?.Invoke(this, CurrentSecond);
            }
        }

        public void SetScreenChangeDelay(int seconds)
        {
            int newValue = Math.Max(2, seconds);

            if (newValue == ScreenChangeDelaySeconds)
                return;

            int oldCurrentSecond = CurrentSecond;
            ScreenChangeDelaySeconds = newValue;
            ApplyTimerInterval();

            if (CurrentSecond != oldCurrentSecond)
                PositionChanged?.Invoke(this, CurrentSecond);
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (!_timer.IsEnabled)
                return;

            double currentPosition;

            if (IsFastMode)
            {
                // DispatcherTimer callbacks can arrive one or several screen
                // intervals late. A stopwatch-derived position would then jump
                // across unseen pages. Advance only when the anchor still belongs
                // to the displayed page. If an asynchronous render has not yet
                // confirmed the next page through SetWindowStart, remain on the
                // same boundary instead of advancing again.
                double displayedWindowStart = Math.Max(0.0, WindowStartSecond);
                double displayedWindowEnd = Math.Min(
                    DurationSeconds,
                    displayedWindowStart + Math.Max(1, StepSeconds));
                bool anchorIsInDisplayedWindow =
                    _anchorPositionSeconds >= displayedWindowStart - PositionEpsilon &&
                    _anchorPositionSeconds < displayedWindowEnd - PositionEpsilon;

                currentPosition = anchorIsInDisplayedWindow
                    ? displayedWindowEnd
                    : ClampPosition(_anchorPositionSeconds);

                _anchorPositionSeconds = currentPosition;
                _playbackClock.Restart();
            }
            else
            {
                currentPosition = GetCurrentPositionSeconds();
            }

            UpdateWholeSecond(currentPosition);

            bool reachedEnd =
                currentPosition >= DurationSeconds - PositionEpsilon;

            if (reachedEnd)
            {
                _anchorPositionSeconds = DurationSeconds;
                _timer.Stop();
                _playbackClock.Reset();
                UpdateWholeSecond(_anchorPositionSeconds);
            }
            else
            {
                // In normal mode the original stopwatch anchor keeps running. In
                // fast mode the anchor was reset above to this single page turn.
                ConfigureNextTimerNotification(currentPosition);
            }

            Tick?.Invoke(this, CurrentSecond);

            if (reachedEnd)
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ToggleSpeed() => SetFastMode(!IsFastMode);

        public void SetRealTimeMode() => SetFastMode(false);

        /// <summary>
        /// Single entry point for every speed change. The old rate is committed
        /// before the new one is installed, and the resulting position is
        /// published as a position change rather than as a seek.
        /// </summary>
        public void SetFastMode(bool fastMode)
        {
            if (fastMode == IsFastMode)
                return;

            int oldCurrentSecond = CurrentSecond;

            // ApplyTimerInterval first commits the old anchor using its stored
            // playback rate, then installs the rate for the new mode.
            IsFastMode = fastMode;
            ApplyTimerInterval();
            SpeedChanged?.Invoke(this, EventArgs.Empty);

            if (CurrentSecond != oldCurrentSecond)
                PositionChanged?.Invoke(this, CurrentSecond);
        }

        /// <summary>
        /// Freezes the exact stopwatch-derived point from the active anchor.
        /// This is used only for a real state or rate change, never for a routine
        /// dispatcher tick.
        /// </summary>
        private bool CommitAnchoredPosition()
        {
            if (!_timer.IsEnabled || !_playbackClock.IsRunning)
                return false;

            double oldPosition = _anchorPositionSeconds;
            _anchorPositionSeconds = GetCurrentPositionSeconds();
            UpdateWholeSecond(_anchorPositionSeconds);

            return Math.Abs(_anchorPositionSeconds - oldPosition) > PositionEpsilon;
        }

        /// <summary>
        /// Rebuilds the stopwatch anchor after a seek or a playback-rate change.
        /// Elapsed time is committed with the old stored rate before the new rate
        /// is calculated, so no recording time is lost or replayed.
        /// </summary>
        private void ApplyTimerInterval()
        {
            bool wasPlaying = _timer.IsEnabled;

            if (wasPlaying)
            {
                CommitAnchoredPosition();
                _timer.Stop();
            }

            _playbackClock.Reset();
            ConfigurePlaybackAnchor();

            if (!wasPlaying)
                return;

            if (_anchorPositionSeconds < DurationSeconds - PositionEpsilon)
            {
                _playbackClock.Restart();
                _timer.Start();
            }
            else
            {
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Moves only the next dispatcher notification. Changing
        /// DispatcherTimer.Interval restarts the countdown but does not touch the
        /// stopwatch, so the reported position is unaffected. Use this whenever
        /// the boundary moved but the playback rate did not.
        /// </summary>
        private void RescheduleNextNotification()
            => ConfigureNextTimerNotification(GetCurrentPositionSeconds());

        /// <summary>
        /// Installs the playback rate for a new anchor and schedules its first
        /// dispatcher notification.
        /// </summary>
        private void ConfigurePlaybackAnchor()
        {
            _anchorPlaybackRate = GetPlaybackRate();
            ConfigureNextTimerNotification(_anchorPositionSeconds);
        }

        private double GetPlaybackRate()
        {
            if (!IsFastMode)
                return 1.0;

            return Math.Max(
                PositionEpsilon,
                StepSeconds / (double)Math.Max(1, ScreenChangeDelaySeconds));
        }

        private void ConfigureNextTimerNotification(double currentPosition)
        {
            _timer.Interval = GetTimerCycleForPosition(currentPosition);
        }

        private TimeSpan GetTimerCycleForPosition(double currentPosition)
        {
            double position = ClampPosition(currentPosition);
            double remainingRecordingSeconds =
                Math.Max(0.0, DurationSeconds - position);

            if (remainingRecordingSeconds <= PositionEpsilon)
                return TimeSpan.FromMilliseconds(MinimumTimerIntervalMilliseconds);

            double nextPosition;

            if (!IsFastMode)
            {
                nextPosition = Math.Min(
                    DurationSeconds,
                    Math.Floor(position) + 1.0);
            }
            else
            {
                double windowStart = Math.Max(0.0, WindowStartSecond);
                double windowEnd = Math.Min(
                    DurationSeconds,
                    windowStart + StepSeconds);

                if (position >= windowStart - PositionEpsilon &&
                    position < windowEnd - PositionEpsilon)
                {
                    nextPosition = windowEnd;
                }
                else
                {
                    // The displayed window can briefly lag while its asynchronous
                    // render is being handled. Keep notifying at one-page
                    // intervals; OnTick caps every notification to the one next
                    // displayed-page boundary until SetWindowStart confirms it.
                    nextPosition = Math.Min(
                        DurationSeconds,
                        position + StepSeconds);
                }
            }

            double recordingSecondsUntilNotification = Math.Max(
                PositionEpsilon,
                nextPosition - position);

            double realSecondsUntilNotification =
                recordingSecondsUntilNotification /
                Math.Max(PositionEpsilon, _anchorPlaybackRate);

            return CreateTimerInterval(realSecondsUntilNotification);
        }

        private static TimeSpan CreateTimerInterval(double seconds)
        {
            double milliseconds = Math.Max(
                MinimumTimerIntervalMilliseconds,
                seconds * 1000.0);

            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private double ClampPosition(double position)
        {
            if (double.IsNaN(position) || double.IsInfinity(position))
                return 0.0;

            return Math.Max(0.0, Math.Min(position, DurationSeconds));
        }

        private void UpdateWholeSecond(double position)
        {
            double clamped = ClampPosition(position);
            int wholeSecond = (int)Math.Floor(clamped + PositionEpsilon);
            int maximumReadableSecond = Math.Max(0, DurationSeconds - 1);
            CurrentSecond = Math.Max(0, Math.Min(wholeSecond, maximumReadableSecond));
        }
    }
}
