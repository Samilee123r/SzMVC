using System;
using System.Windows.Threading;

namespace SzMVC.Models
{
    /// <summary>
    /// Owns the playback timer and current position so that multiple
    /// windows (EEG and video) can stay in sync by sharing one instance.
    /// Inject this via constructor into any ViewModel that needs it.
    /// </summary>
    public sealed class PlaybackService
    {
        private readonly DispatcherTimer _timer;

        /// <summary>Current playback position in whole seconds.</summary>
        public int CurrentSecond { get; private set; }

        /// <summary>Upper bound set by the caller (total recording seconds).</summary>
        public int DurationSeconds { get; private set; }

        public bool IsPlaying => _timer.IsEnabled;

        /// <summary>
        /// Fired every tick with the new CurrentSecond value.
        /// Both the EEG ViewModel and the Video ViewModel subscribe here.
        /// </summary>
        public event EventHandler<int>? Tick;

        public PlaybackService()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += OnTick;
        }

        /// <summary>Must be called once the recording duration is known.</summary>
        public void SetDuration(int durationSeconds)
        {
            DurationSeconds = durationSeconds;
        }

        public void Seek(int second)
        {
            CurrentSecond = Math.Max(0, Math.Min(second, DurationSeconds));
        }

        public void Play()
        {
            if (!_timer.IsEnabled) _timer.Start();
        }

        public void Pause()
        {
            if (_timer.IsEnabled) _timer.Stop();
        }

        public void TogglePlayPause()
        {
            if (_timer.IsEnabled) Pause(); else Play();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (CurrentSecond >= DurationSeconds)
            {
                Pause();
                return;
            }

            CurrentSecond++;
            Tick?.Invoke(this, CurrentSecond);
        }
    }
}