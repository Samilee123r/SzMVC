using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using SzMVC.Models;

namespace SzMVC.ViewModels
{
    public sealed class ChannelZoomSetting : BaseViewModel
    {
        private double zoomFactor = 1.0;

        public int ChannelIndex { get; }

        public int ChannelNumber => ChannelIndex + 1;

        public string ChannelText => $"Ch {ChannelNumber}";

        public double ZoomFactor
        {
            get => zoomFactor;
            set
            {
                double newValue = ClampZoom(value);

                if (SetProperty(ref zoomFactor, newValue))
                    ZoomFactorChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? ZoomFactorChanged;

        public ChannelZoomSetting(int channelIndex)
        {
            ChannelIndex = channelIndex;
        }

        private static double ClampZoom(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 1.0;

            return Math.Max(0.25, Math.Min(4.0, value));
        }
    }

    public sealed class VideoWindowViewModel : BaseViewModel
    {
        private readonly PlaybackService playback;
        private ChannelVideoCatalog videoCatalog = ChannelVideoCatalog.Empty;

        private int currentSecond;
        private int? selectedChannelIndex;
        private int screenChangeDelaySeconds;
        private int windowSecondsSetting;

        public event Action? PlaybackStateChanged;
        public event Action? SpeedChanged;
        public event Action<int, int>? PlaybackSettingsChanged;
        public event Action<double[]>? ChannelZoomFactorsChanged;

        public event Action<int, int>? ChannelVideoRequested;
        public event Action<int>? PlaybackSecondChanged;

        public ObservableCollection<ChannelZoomSetting> ChannelZoomSettings { get; } = new();

        public int CurrentSecond
        {
            get => currentSecond;
            private set => SetProperty(ref currentSecond, value);
        }

        public int? SelectedChannelIndex
        {
            get => selectedChannelIndex;
            private set
            {
                if (SetProperty(ref selectedChannelIndex, value))
                    OnPropertyChanged(nameof(SelectedChannelText));
            }
        }

        public string SelectedChannelText => SelectedChannelIndex is int channelIndex
            ? $"Video channel: {channelIndex + 1} (_{channelIndex:D3})"
            : "No video channel selected.";

        public bool IsPlaying => playback.IsPlaying;

        public bool IsFastMode => playback.IsFastMode;

        public int ScreenChangeDelaySeconds
        {
            get => screenChangeDelaySeconds;
            set
            {
                int newValue = Math.Max(1, value);

                if (SetProperty(ref screenChangeDelaySeconds, newValue))
                    PlaybackSettingsChanged?.Invoke(ScreenChangeDelaySeconds, WindowSecondsSetting);
            }
        }

        public int WindowSecondsSetting
        {
            get => windowSecondsSetting;
            set
            {
                int newValue = Math.Max(1, value);

                if (SetProperty(ref windowSecondsSetting, newValue))
                    PlaybackSettingsChanged?.Invoke(ScreenChangeDelaySeconds, WindowSecondsSetting);
            }
        }

        public VideoWindowViewModel(PlaybackService playback)
        {
            this.playback = playback ?? throw new ArgumentNullException(nameof(playback));
            screenChangeDelaySeconds = this.playback.ScreenChangeDelaySeconds;
            windowSecondsSetting = this.playback.WindowSeconds;

            for (int channelIndex = 0; channelIndex < 12; channelIndex++)
            {
                ChannelZoomSetting setting = new ChannelZoomSetting(channelIndex);
                setting.ZoomFactorChanged += (_, __) => RaiseChannelZoomFactorsChanged();
                ChannelZoomSettings.Add(setting);
            }

            this.playback.Tick += (_, second) =>
            {
                CurrentSecond = second;
                PlaybackSecondChanged?.Invoke(second);
            };

            this.playback.Seeked += (_, second) =>
            {
                CurrentSecond = second;

                if (SelectedChannelIndex is int channelIndex)
                    ChannelVideoRequested?.Invoke(channelIndex, second);
            };

            this.playback.PlaybackStateChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(IsPlaying));
                PlaybackStateChanged?.Invoke();
            };

            this.playback.SpeedChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(IsFastMode));

                if (this.playback.IsFastMode)
                    ClearSelectedChannel();

                SpeedChanged?.Invoke();
            };
        }

        public void Initialize(string acqPath)
        {
            videoCatalog = ChannelVideoCatalog.FromAcqPath(acqPath);
        }

        public IReadOnlyList<ChannelVideoFile> GetVideoFilesForChannel(int channelIndex)
            => videoCatalog.GetFilesForChannel(channelIndex);

        public void SelectChannelAndRequestVideo(int channelIndex, int second)
        {
            // MainWindowViewModel calls this immediately before PlaybackService.Seek().
            // Only select the channel here; the Seeked event will request the video
            // once with the selected channel. This avoids duplicate VLC loads/parses
            // for every EEG click.
            SelectedChannelIndex = channelIndex;
            CurrentSecond = second;
        }

        public void ClearSelectedChannel()
        {
            SelectedChannelIndex = null;
        }

        public double[] GetChannelZoomFactors()
        {
            double[] factors = new double[ChannelZoomSettings.Count];

            for (int i = 0; i < ChannelZoomSettings.Count; i++)
                factors[i] = ChannelZoomSettings[i].ZoomFactor;

            return factors;
        }

        private void RaiseChannelZoomFactorsChanged()
        {
            ChannelZoomFactorsChanged?.Invoke(GetChannelZoomFactors());
        }
    }
}
