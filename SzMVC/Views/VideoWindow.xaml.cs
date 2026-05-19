using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using LibVLCSharp.Shared;
using SzMVC.Models;
using SzMVC.ViewModels;

namespace SzMVC.Views
{
    public partial class VideoWindow : Window
    {
        private sealed class PreparedVideoSegment
        {
            public ChannelVideoFile Source { get; }
            public int StartSecond { get; }
            public int DurationSeconds { get; }
            public int EndSecond => StartSecond + DurationSeconds;

            public PreparedVideoSegment(ChannelVideoFile source, int startSecond, int durationSeconds)
            {
                Source = source;
                StartSecond = startSecond;
                DurationSeconds = durationSeconds;
            }
        }

        private readonly Dictionary<int, List<PreparedVideoSegment>> preparedSegmentsByChannel = new();

        private LibVLC? libVlc;
        private MediaPlayer? mediaPlayer;
        private Media? media;
        private PreparedVideoSegment? currentSegment;
        private int requestVersion;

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
            mediaPlayer.EndReached += OnMediaEnded;
            VideoView.MediaPlayer = mediaPlayer;

            vm.PlaybackStateChanged += OnPlaybackStateChanged;
            vm.SpeedChanged += OnSpeedChanged;
            vm.ChannelVideoRequested += OnChannelVideoRequested;
            vm.PlaybackSecondChanged += OnPlaybackSecondChanged;

            ApplySpeed(vm);
        }

        private async void OnPlaybackStateChanged()
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (vm.IsPlaying)
            {
                if (vm.IsFastMode)
                {
                    mediaPlayer.Stop();
                }
                else if (vm.SelectedChannelIndex is int channelIndex)
                {
                    await PlayChannelAtSecondAsync(channelIndex, vm.CurrentSecond);
                }
            }
            else
            {
                mediaPlayer.Pause();
            }
        }

        private async void OnSpeedChanged()
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (vm.IsFastMode)
            {
                mediaPlayer.Stop();
            }
            else if (vm.IsPlaying && vm.SelectedChannelIndex is int channelIndex)
            {
                await PlayChannelAtSecondAsync(channelIndex, vm.CurrentSecond);
            }
        }

        private async void OnChannelVideoRequested(int channelIndex, int absoluteSecond)
        {
            await PlayChannelAtSecondAsync(channelIndex, absoluteSecond);
        }

        private async void OnPlaybackSecondChanged(int absoluteSecond)
        {
            if (mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (vm.IsFastMode || vm.SelectedChannelIndex is not int channelIndex)
                return;

            if (currentSegment == null)
            {
                if (vm.IsPlaying)
                    await PlayChannelAtSecondAsync(channelIndex, absoluteSecond);

                return;
            }

            if (absoluteSecond < currentSegment.StartSecond || absoluteSecond >= currentSegment.EndSecond)
                await PlayChannelAtSecondAsync(channelIndex, absoluteSecond);
        }

        private async Task PlayChannelAtSecondAsync(int channelIndex, int absoluteSecond)
        {
            if (libVlc == null || mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            int version = ++requestVersion;
            List<PreparedVideoSegment> segments = await GetPreparedSegmentsForChannelAsync(vm, channelIndex);

            if (version != requestVersion)
                return;

            if (segments.Count == 0)
            {
                mediaPlayer.Stop();
                currentSegment = null;
                return;
            }

            PreparedVideoSegment segment = FindSegment(segments, absoluteSecond);
            int localSecond = Math.Max(0, absoluteSecond - segment.StartSecond);

            if (segment.DurationSeconds < int.MaxValue / 8)
                localSecond = Math.Min(localSecond, Math.Max(0, segment.DurationSeconds - 1));

            LoadSegment(segment, localSecond, vm.IsPlaying && !vm.IsFastMode);
        }

        private async Task<List<PreparedVideoSegment>> GetPreparedSegmentsForChannelAsync(
            VideoWindowViewModel vm,
            int channelIndex)
        {
            if (preparedSegmentsByChannel.TryGetValue(channelIndex, out List<PreparedVideoSegment>? prepared))
                return prepared;

            IReadOnlyList<ChannelVideoFile> files = vm.GetVideoFilesForChannel(channelIndex);
            List<PreparedVideoSegment> segments = new List<PreparedVideoSegment>();

            int startSecond = 0;

            foreach (ChannelVideoFile file in files)
            {
                long durationMs = await GetDurationMillisecondsAsync(file.FilePath);
                int durationSeconds = durationMs > 0
                    ? Math.Max(1, (int)Math.Ceiling(durationMs / 1000.0))
                    : int.MaxValue / 4;

                segments.Add(new PreparedVideoSegment(file, startSecond, durationSeconds));

                if (durationSeconds >= int.MaxValue / 8)
                    break;

                startSecond += durationSeconds;
            }

            preparedSegmentsByChannel[channelIndex] = segments;
            return segments;
        }

        private async Task<long> GetDurationMillisecondsAsync(string filePath)
        {
            if (libVlc == null)
                return -1;

            try
            {
                using Media probe = new Media(libVlc, filePath, FromType.FromPath);
                await probe.Parse(MediaParseOptions.ParseLocal, timeout: 5000);
                return probe.Duration;
            }
            catch
            {
                return -1;
            }
        }

        private static PreparedVideoSegment FindSegment(
            IReadOnlyList<PreparedVideoSegment> segments,
            int absoluteSecond)
        {
            foreach (PreparedVideoSegment segment in segments)
            {
                if (absoluteSecond >= segment.StartSecond && absoluteSecond < segment.EndSecond)
                    return segment;
            }

            if (absoluteSecond < segments[0].StartSecond)
                return segments[0];

            return segments[segments.Count - 1];
        }

        private void LoadSegment(PreparedVideoSegment segment, int localSecond, bool shouldPlay)
        {
            if (libVlc == null || mediaPlayer == null)
                return;

            bool mediaChanged = currentSegment == null ||
                                !string.Equals(
                                    currentSegment.Source.FilePath,
                                    segment.Source.FilePath,
                                    StringComparison.OrdinalIgnoreCase);

            if (mediaChanged)
            {
                mediaPlayer.Stop();

                media?.Dispose();
                media = new Media(libVlc, segment.Source.FilePath, FromType.FromPath);
                mediaPlayer.Media = media;
                currentSegment = segment;
            }

            ApplySpeed((VideoWindowViewModel)DataContext);

            long targetTime = localSecond * 1000L;

            if (shouldPlay)
            {
                if (!mediaPlayer.IsPlaying)
                    mediaPlayer.Play();

                mediaPlayer.Time = targetTime;
            }
            else
            {
                mediaPlayer.Time = targetTime;
            }
        }

        private void OnMediaEnded(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() => _ = PlayNextSegmentAsync()));
        }

        private async Task PlayNextSegmentAsync()
        {
            if (mediaPlayer == null || currentSegment == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (!vm.IsPlaying || vm.IsFastMode || vm.SelectedChannelIndex is not int channelIndex)
                return;

            List<PreparedVideoSegment> segments = await GetPreparedSegmentsForChannelAsync(vm, channelIndex);
            int currentIndex = segments.FindIndex(segment =>
                string.Equals(
                    segment.Source.FilePath,
                    currentSegment.Source.FilePath,
                    StringComparison.OrdinalIgnoreCase));

            if (currentIndex < 0 || currentIndex + 1 >= segments.Count)
                return;

            LoadSegment(segments[currentIndex + 1], 0, shouldPlay: true);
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
                vm.ChannelVideoRequested -= OnChannelVideoRequested;
                vm.PlaybackSecondChanged -= OnPlaybackSecondChanged;
            }

            if (mediaPlayer != null)
                mediaPlayer.EndReached -= OnMediaEnded;

            mediaPlayer?.Stop();

            media?.Dispose();
            mediaPlayer?.Dispose();
            libVlc?.Dispose();
        }
    }
}
