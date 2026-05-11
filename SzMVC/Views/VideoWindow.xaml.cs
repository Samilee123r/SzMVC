using System;
using System.Windows;
using LibVLCSharp.Shared;
using SzMVC.ViewModels;

namespace SzMVC.Views
{
    public partial class VideoWindow : Window
    {
        private LibVLC? libVlc;
        private MediaPlayer? mediaPlayer;
        private Media? media;

        public VideoWindow()
        {
            InitializeComponent();

            Core.Initialize();

            Loaded += OnLoaded;
            Closed += OnClosed;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is not VideoWindowViewModel vm)
                return;

            libVlc = new LibVLC();
            mediaPlayer = new MediaPlayer(libVlc);
            VideoView.MediaPlayer = mediaPlayer;

            media = new Media(libVlc, vm.VideoPath, FromType.FromPath);
            mediaPlayer.Media = media;

            vm.PlaybackStateChanged += OnPlaybackStateChanged;
            vm.SpeedChanged += OnSpeedChanged;
            vm.SeekRequested += OnSeekRequested;

            ApplySpeed(vm);
        }

        private void OnPlaybackStateChanged()
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            ApplySpeed(vm);

            if (vm.IsPlaying)
                mediaPlayer.Play();
            else
                mediaPlayer.Pause();
        }

        private void OnSpeedChanged()
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            ApplySpeed(vm);
        }

        private void OnSeekRequested(int eegSecond)
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (!vm.IsFastMode)
                return;

            mediaPlayer.Time = eegSecond * 1000L;
        }

        private void ApplySpeed(VideoWindowViewModel vm)
        {
            if (mediaPlayer == null)
                return;

            if (vm.IsFastMode)
                mediaPlayer.SetRate(4.0f);
            else
                mediaPlayer.SetRate(1.0f);
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            if (DataContext is VideoWindowViewModel vm)
            {
                vm.PlaybackStateChanged -= OnPlaybackStateChanged;
                vm.SpeedChanged -= OnSpeedChanged;
                vm.SeekRequested -= OnSeekRequested;
            }

            mediaPlayer?.Stop();

            media?.Dispose();
            mediaPlayer?.Dispose();
            libVlc?.Dispose();
        }
    }
}