using System;
using System.Linq;
using System.Windows.Input;
using SzMVC.Models;

namespace SzMVC.ViewModels
{
    public sealed class MainWindowViewModel : BaseViewModel
    {
        private readonly AcqReader _acqReader;
        private readonly PlaybackService _playback;

        private const int WindowSeconds = 60;

        private int _sliderMaximum;
        public int SliderMaximum
        {
            get => _sliderMaximum;
            private set => SetProperty(ref _sliderMaximum, value);
        }

        private int _sliderValue;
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
        public bool IsPlaying
        {
            get => _isPlaying;
            private set => SetProperty(ref _isPlaying, value);
        }

        private int[][] _channelData = Array.Empty<int[]>();
        public int[][] ChannelData
        {
            get => _channelData;
            private set => SetProperty(ref _channelData, value);
        }

        private string[] _channelLabels = Array.Empty<string>();
        public string[] ChannelLabels
        {
            get => _channelLabels;
            private set => SetProperty(ref _channelLabels, value);
        }

        private int _sampleRate;
        public int SampleRate
        {
            get => _sampleRate;
            private set => SetProperty(ref _sampleRate, value);
        }

        private int _startSecond;
        public int StartSecond
        {
            get => _startSecond;
            private set => SetProperty(ref _startSecond, value);
        }

        private int _windowSeconds;
        public int WindowSecondsValue
        {
            get => _windowSeconds;
            private set => SetProperty(ref _windowSeconds, value);
        }

        public ICommand SkipBackwardCommand { get; }
        public ICommand SkipForwardCommand { get; }
        public ICommand TogglePlaybackCommand { get; }

        public MainWindowViewModel(AcqReader acqReader, PlaybackService playback)
        {
            _acqReader = acqReader ?? throw new ArgumentNullException(nameof(acqReader));
            _playback = playback ?? throw new ArgumentNullException(nameof(playback));

            SkipBackwardCommand = new RelayCommand(SkipBackward);
            SkipForwardCommand = new RelayCommand(SkipForward);
            TogglePlaybackCommand = new RelayCommand(TogglePlayback);

            _playback.Tick += (_, second) =>
            {
                _sliderValue = second;
                OnPropertyChanged(nameof(SliderValue));
                RenderAtSecond(second);
            };
        }

        public void Initialize(string acqPath)
        {
            _acqReader.open(acqPath);
            _playback.SetDuration(_acqReader.durationSeconds);

            SliderMaximum = Math.Max(0, _acqReader.durationSeconds - WindowSeconds);
            SliderValue = 0;

            RenderAtSecond(0);
        }

        private void SkipBackward()
        {
            SliderValue = Math.Max(0, SliderValue - WindowSeconds);
        }

        private void SkipForward()
        {
            SliderValue = Math.Min(SliderMaximum, SliderValue + WindowSeconds);
        }

        private void TogglePlayback()
        {
            _playback.TogglePlayPause();
            IsPlaying = _playback.IsPlaying;
        }

        private void RenderAtSecond(int startSecond)
        {
            if (_acqReader.durationSeconds <= 0) return;

            int available = Math.Max(1, _acqReader.durationSeconds - startSecond);
            int secondsToRead = Math.Min(WindowSeconds, available);

            ChannelData = _acqReader.readChannels(startSecond, secondsToRead);
            ChannelLabels = _acqReader.channelLabels.ToArray();
            SampleRate = _acqReader.sampleRate;
            StartSecond = startSecond;
            WindowSecondsValue = secondsToRead;
        }
    }
}