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

            if (vm.IsPlaying)
            {
                if (vm.IsFastMode)
                {
                    // Fast mode: stop rendering entirely → blank screen.
                    mediaPlayer.Stop();
                }
                else
                {
                    // Real-time: seek to current second and let VLC play continuously.
                    mediaPlayer.Time = vm.CurrentSecond * 1000L;
                    mediaPlayer.Play();
                }
            }
            else
            {
                mediaPlayer.Pause();
            }
        }

        private void OnSpeedChanged()
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (vm.IsFastMode)
            {
                // Switched to fast mode — blank the screen immediately.
                mediaPlayer.Stop();
            }
            else if (vm.IsPlaying)
            {
                // Switched back to real-time while playing — sync video and resume.
                mediaPlayer.Time = vm.CurrentSecond * 1000L;
                mediaPlayer.Play();
            }
        }

        private void OnSeekRequested(int eegSecond)
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            long targetTime = eegSecond * 1000L;

            if (vm.IsPlaying && !vm.IsFastMode)
            {
                if (!mediaPlayer.IsPlaying)
                    mediaPlayer.Play();

                mediaPlayer.Time = targetTime;
                return;
            }

            mediaPlayer.Time = targetTime;
        }

        private void ApplySpeed(VideoWindowViewModel vm)
        {
            if (mediaPlayer == null)
                return;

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