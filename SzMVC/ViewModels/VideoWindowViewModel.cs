using System;
using SzMVC.Models;

namespace SzMVC.ViewModels
{
    public sealed class VideoWindowViewModel : BaseViewModel
    {
        private readonly PlaybackService playback;

        private int currentSecond;

        public event Action? PlaybackStateChanged;
        public event Action? SpeedChanged;
        public event Action<int>? SeekRequested;

        public int CurrentSecond
        {
            get => currentSecond;
            private set => SetProperty(ref currentSecond, value);
        }

        public bool IsPlaying => playback.IsPlaying;

        public bool IsFastMode => playback.IsFastMode;

        public string VideoPath { get; }

        public VideoWindowViewModel(PlaybackService playback, string videoPath)
        {
            this.playback = playback;
            VideoPath = videoPath;

            this.playback.Tick += (_, second) =>
            {
                CurrentSecond = second;
            };

            this.playback.Seeked += (_, second) =>
            {
                CurrentSecond = second;
                SeekRequested?.Invoke(second);
            };

            this.playback.PlaybackStateChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(IsPlaying));
                PlaybackStateChanged?.Invoke();
            };

            this.playback.SpeedChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(IsFastMode));
                SpeedChanged?.Invoke();
            };

        }
    }
}