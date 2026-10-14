/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class manages the video playback settings and state for the VideoWindow in the 
/// SzMVC application. It provides properties and commands for controlling playback, 
/// selecting channels, adjusting zoom factors, and handling events related to video playback and user interactions.
/// </summary>

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;
using SzMVC.Models;

namespace SzMVC.ViewModels
{
    public sealed class ChannelZoomSetting : BaseViewModel
    {
        public const double MinimumZoomFactor = 0.25;
        public const double DefaultZoomFactor = 1.5;
        public const double ManualMaximumZoomFactor = 32.0;

        private double zoomFactor = DefaultZoomFactor;
        private double zoomSliderMaximum = ManualMaximumZoomFactor;
        private bool isVisible;

        public int ChannelIndex { get; }

        public int ChannelNumber => ChannelIndex + 1;

        public string ChannelLabel { get; }

        public string ChannelText => $"Ch {ChannelNumber}";

        public string VisibilityText => string.IsNullOrWhiteSpace(ChannelLabel)
            ? $"Ch {ChannelNumber}"
            : $"Ch {ChannelNumber} ({ChannelLabel})";

        public bool IsEmptyChannel => IsEmptyChannelLabel(ChannelLabel);

        public double ZoomFactor
        {
            get => zoomFactor;
            set
            {
                double newValue = SanitizeZoom(value);

                // Auto Zoom is intentionally not capped by the manual slider.
                // Expand this channel's slider first so WPF cannot coerce an
                // exact automatic factor back down to 32x.
                EnsureSliderCanRepresent(newValue);

                if (SetProperty(ref zoomFactor, newValue))
                    ZoomFactorChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public double ZoomSliderMaximum
        {
            get => zoomSliderMaximum;
            private set => SetProperty(ref zoomSliderMaximum, value);
        }

        /// <summary>
        /// Controls whether this physical ACQ channel is drawn on the normal EEG
        /// signal screen. Hiding a channel does not change its physical index.
        /// </summary>
        public bool IsVisible
        {
            get => isVisible;
            set
            {
                if (SetProperty(ref isVisible, value))
                    VisibilityChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? ZoomFactorChanged;
        public event EventHandler? VisibilityChanged;

        public ChannelZoomSetting(int channelIndex, string channelLabel, bool isVisible)
        {
            ChannelIndex = channelIndex;
            ChannelLabel = channelLabel ?? string.Empty;
            this.isVisible = isVisible;
        }

        public static bool IsEmptyChannelLabel(string? label)
            => string.Equals(label?.Trim(), "E", StringComparison.OrdinalIgnoreCase);

        public void ResetZoomSliderMaximum()
        {
            ZoomSliderMaximum = ManualMaximumZoomFactor;
        }

        private void EnsureSliderCanRepresent(double value)
        {
            if (value <= ZoomSliderMaximum)
                return;

            double roundedToSliderTick = Math.Ceiling(value * 4.0) / 4.0;
            ZoomSliderMaximum = double.IsInfinity(roundedToSliderTick)
                ? value
                : roundedToSliderTick;
        }

        private static double SanitizeZoom(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return DefaultZoomFactor;

            return Math.Max(MinimumZoomFactor, value);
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
        private double allChannelZoomFactor = ChannelZoomSetting.DefaultZoomFactor;
        private bool allowChannelOverlap;
        private bool suppressChannelZoomEvents;
        private bool suppressChannelVisibilityEvents;
        private bool requestNextSelectedChannelSeekImmediately;
        private bool channelZoomNotificationScheduled;
        private bool channelZoomNotificationDirty;
        private int channelVideoRequestVersion;
        private int channelZoomChangeVersion;
        private double[][] hourlyAutoZoomFactors = Array.Empty<double[]>();
        private bool isAutoZoomEnabled;
        private bool isLightMode;
        private bool isFastDetectionActive;
        private bool isHotkeyHelpOpen;
        private int activeAutoZoomHourIndex = -1;
        private string? initializedAcqPath;

        private const int VideoSeekDebounceMilliseconds = 40;
        private const int ZoomChangeDebounceMilliseconds = 16;
        private const int AutoZoomHourSeconds = 60 * 60;

        public event Action? PlaybackStateChanged;
        public event Action? SpeedChanged;
        public event Action<int, int>? PlaybackSettingsChanged;
        public event Action<double[]>? ChannelZoomFactorsChanged;
        public event Action<bool[]>? ChannelVisibilityChanged;
        public event Action<bool>? ChannelOverlapChanged;

        // Compatibility-only event for older window coordinators. Signal
        // normalization is permanently removed, so handlers are never stored
        // or invoked. This can be deleted with the old UI wiring.
        public event Action<bool>? SignalNormalizationChanged
        {
            add { }
            remove { }
        }

        public event Action? FastDetectionRequested;

        public event Action? ScreenSwapRequested;

        /// <summary>
        /// Raised when the reviewer explicitly changes the application theme.
        /// The theme is intentionally not read from Windows and is not persisted,
        /// so every new application run starts in dark mode.
        /// </summary>
        public event Action<bool>? ThemeChanged;

        public event Func<int, int, Task>? ChannelVideoRequested;
        public event Action<int>? PlaybackSecondChanged;
        public event Action? VideoUnloadRequested;

        public ObservableCollection<ChannelZoomSetting> ChannelZoomSettings { get; } = new();

        public ICommand FastDetectionCommand { get; }

        /// <summary>Disables entry while the fast-detection list or selected-event review is displayed.</summary>
        public bool IsFastDetectionActive
        {
            get => isFastDetectionActive;
            set
            {
                if (SetProperty(ref isFastDetectionActive, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>Tracks the help window's lifetime so its button is disabled until the window closes.</summary>
        public bool IsHotkeyHelpOpen
        {
            get => isHotkeyHelpOpen;
            set
            {
                if (SetProperty(ref isHotkeyHelpOpen, value))
                    OnPropertyChanged(nameof(CanOpenHotkeyHelp));
            }
        }

        public bool CanOpenHotkeyHelp => !IsHotkeyHelpOpen;

        public ICommand ScreenSwapCommand { get; }

        public ICommand ToggleThemeCommand { get; }

        public ICommand ToggleChannelOverlapCommand { get; }

        public ICommand ToggleAutoZoomCommand { get; }

        // Compatibility-only no-op command for older XAML. New XAML should
        // remove the normalization control entirely.
        public ICommand ToggleSignalNormalizationCommand { get; }

        public int CurrentSecond
        {
            get => currentSecond;
            private set
            {
                int newValue = Math.Max(0, value);

                if (SetProperty(ref currentSecond, newValue))
                    ApplyAutoZoomForSecond(newValue);
            }
        }

        /// <summary>
        /// Exact shared playback position, including the sub-second portion.
        /// The video window uses this after LibVLC finishes opening or
        /// buffering so its final seek matches the current EEG clock.
        /// </summary>
        public double CurrentPlaybackPositionSeconds
            => playback.GetCurrentPositionSeconds();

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

        /// <summary>
        /// False keeps the current contained-row EEG display. True allows zoomed
        /// traces to overlap neighboring visible channel rows without row divider lines.
        /// </summary>
        public bool AllowChannelOverlap
        {
            get => allowChannelOverlap;
            set
            {
                if (SetProperty(ref allowChannelOverlap, value))
                {
                    OnPropertyChanged(nameof(ChannelOverlapButtonText));
                    ChannelOverlapChanged?.Invoke(value);
                }
            }
        }

        /// <summary>
        /// Text shown on the video-side overlap button. The wording always
        /// describes the EEG display mode that is currently active.
        /// </summary>
        public string ChannelOverlapButtonText => AllowChannelOverlap
            ? "Signal Display: Overlap"
            : "Signal Display: Contained";

        public bool IsAutoZoomEnabled
        {
            get => isAutoZoomEnabled;
            private set
            {
                if (SetProperty(ref isAutoZoomEnabled, value))
                    OnPropertyChanged(nameof(AutoZoomButtonText));
            }
        }

        public string AutoZoomButtonText => IsAutoZoomEnabled
            ? "Auto Zoom: On"
            : "Auto Zoom: Off";

        public bool IsLightMode
        {
            get => isLightMode;
            private set
            {
                if (SetProperty(ref isLightMode, value))
                {
                    OnPropertyChanged(nameof(ThemeButtonText));
                    ThemeChanged?.Invoke(value);
                }
            }
        }

        public string ThemeButtonText => IsLightMode
            ? "Dark Mode"
            : "Light Mode";

        // Compatibility-only raw-mode surface. No normalization state or
        // rendering path remains in the application.
        public bool UseSignalNormalization
        {
            get => false;
            set { }
        }

        public string SignalNormalizationButtonText => "Signal Scale: Raw";

        public double AllChannelZoomFactor
        {
            get => allChannelZoomFactor;
            set
            {
                double newValue = ClampManualZoom(value);

                if (SetProperty(ref allChannelZoomFactor, newValue))
                {
                    DisableAutoZoomForManualAdjustment();
                    ApplyAllChannelZoom(newValue);
                }
            }
        }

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
            FastDetectionCommand = new RelayCommand(RequestFastDetection, () => !IsFastDetectionActive);
            ScreenSwapCommand = new RelayCommand(() => ScreenSwapRequested?.Invoke());
            ToggleThemeCommand = new RelayCommand(() => IsLightMode = !IsLightMode);
            ToggleChannelOverlapCommand = new RelayCommand(() => AllowChannelOverlap = !AllowChannelOverlap);
            ToggleAutoZoomCommand = new RelayCommand(ToggleAutoZoom, CanToggleAutoZoom);
            ToggleSignalNormalizationCommand = new RelayCommand(() => { });

            this.playback.Tick += (_, second) =>
            {
                CurrentSecond = second;
                PlaybackSecondChanged?.Invoke(second);
            };

            this.playback.Seeked += async (_, second) =>
            {
                CurrentSecond = second;

                if (SelectedChannelIndex is int channelIndex)
                {
                    if (requestNextSelectedChannelSeekImmediately)
                    {
                        requestNextSelectedChannelSeekImmediately = false;
                        channelVideoRequestVersion++;
                        await RaiseChannelVideoRequestedSafely(channelIndex, second);
                    }
                    else
                    {
                        QueueChannelVideoRequest(channelIndex, second);
                    }
                }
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

        /// <summary>Starts fast detection only when its list and review screens are closed.</summary>
        private void RequestFastDetection()
        {
            if (!IsFastDetectionActive)
                FastDetectionRequested?.Invoke();
        }

        public void Initialize(string acqPath)
        {
            string fullAcqPath = Path.GetFullPath(acqPath);
            bool preserveVisibility = string.Equals(
                initializedAcqPath,
                fullAcqPath,
                StringComparison.OrdinalIgnoreCase);

            // Cancel old delayed seeks and release the prior LibVLC media before
            // the catalog is replaced.
            UnloadVideo();
            SetAutoZoomSchedule(null);

            videoCatalog = ChannelVideoCatalog.FromAcqPath(fullAcqPath);
            string[] channelLabels = ReadAcqChannelLabels(fullAcqPath);
            int channelCount = channelLabels.Length;

            if (channelCount <= 0 && videoCatalog.AvailableChannels.Count > 0)
            {
                int highestChannelIndex = -1;

                foreach (int channelIndex in videoCatalog.AvailableChannels)
                    highestChannelIndex = Math.Max(highestChannelIndex, channelIndex);

                channelCount = highestChannelIndex + 1;
                channelLabels = new string[channelCount];
            }

            ConfigureChannelZoomSettings(
                channelCount,
                channelLabels,
                preserveVisibility);

            initializedAcqPath = fullAcqPath;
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
            requestNextSelectedChannelSeekImmediately = true;
        }

        public void ClearSelectedChannel()
        {
            channelVideoRequestVersion++;
            requestNextSelectedChannelSeekImmediately = false;
            SelectedChannelIndex = null;
        }

        /// <summary>
        /// Releases the currently loaded video before seizure files are deleted.
        /// This prevents LibVLC from keeping the selected MP4 file open on Windows.
        /// </summary>
        public void UnloadVideo()
        {
            ClearSelectedChannel();
            VideoUnloadRequested?.Invoke();
        }

        public double[] GetChannelZoomFactors()
        {
            double[] factors = new double[ChannelZoomSettings.Count];

            for (int i = 0; i < ChannelZoomSettings.Count; i++)
                factors[i] = ChannelZoomSettings[i].ZoomFactor;

            return factors;
        }

        /// <summary>
        /// Installs the startup-calculated hourly channel zoom schedule. Auto zoom
        /// remains off until the user presses the video-window button.
        /// </summary>
        public void SetAutoZoomSchedule(double[][]? hourlyFactors)
        {
            IsAutoZoomEnabled = false;
            activeAutoZoomHourIndex = -1;
            int channelCount = ChannelZoomSettings.Count;

            if (hourlyFactors == null || hourlyFactors.Length == 0 || channelCount == 0)
            {
                hourlyAutoZoomFactors = Array.Empty<double[]>();
                CommandManager.InvalidateRequerySuggested();
                return;
            }

            double[][] sanitizedSchedule = new double[hourlyFactors.Length][];

            for (int hourIndex = 0; hourIndex < hourlyFactors.Length; hourIndex++)
            {
                double[] source = hourlyFactors[hourIndex] ?? Array.Empty<double>();
                double[] sanitized = new double[channelCount];

                for (int channelIndex = 0; channelIndex < channelCount; channelIndex++)
                {
                    sanitized[channelIndex] = channelIndex < source.Length
                        ? SanitizeAutoZoom(source[channelIndex])
                        : ChannelZoomSetting.DefaultZoomFactor;
                }

                sanitizedSchedule[hourIndex] = sanitized;
            }

            hourlyAutoZoomFactors = sanitizedSchedule;
            CommandManager.InvalidateRequerySuggested();
        }

        public bool[] GetChannelVisibility()
        {
            bool[] visibility = new bool[ChannelZoomSettings.Count];

            for (int i = 0; i < ChannelZoomSettings.Count; i++)
                visibility[i] = ChannelZoomSettings[i].IsVisible;

            return visibility;
        }

        private static string[] ReadAcqChannelLabels(string acqPath)
        {
            try
            {
                using AcqReader reader = new AcqReader();
                reader.open(acqPath, preloadSamples: false);

                string[] labels = new string[Math.Max(0, reader.channelCount)];

                for (int i = 0; i < labels.Length; i++)
                {
                    labels[i] = i < reader.channelLabels.Count
                        ? reader.channelLabels[i] ?? string.Empty
                        : string.Empty;
                }

                return labels;
            }
            catch
            {
                // The video catalog fallback can still provide the channel count.
                // Without ACQ labels, all fallback channels default to visible.
                return Array.Empty<string>();
            }
        }

        private void ConfigureChannelZoomSettings(
            int channelCount,
            IReadOnlyList<string>? channelLabels,
            bool preserveVisibility)
        {
            channelCount = Math.Max(0, channelCount);
            channelZoomChangeVersion++;
            channelZoomNotificationDirty = false;
            double[] previousFactors = GetChannelZoomFactors();
            bool[] previousVisibility = GetChannelVisibility();

            suppressChannelZoomEvents = true;
            suppressChannelVisibilityEvents = true;

            try
            {
                ChannelZoomSettings.Clear();

                for (int channelIndex = 0; channelIndex < channelCount; channelIndex++)
                {
                    string label = channelLabels != null && channelIndex < channelLabels.Count
                        ? channelLabels[channelIndex] ?? string.Empty
                        : string.Empty;

                    bool defaultVisible = !ChannelZoomSetting.IsEmptyChannelLabel(label);
                    bool isVisible = preserveVisibility && channelIndex < previousVisibility.Length
                        ? previousVisibility[channelIndex]
                        : defaultVisible;

                    ChannelZoomSetting setting = new ChannelZoomSetting(
                        channelIndex,
                        label,
                        isVisible)
                    {
                        ZoomFactor = channelIndex < previousFactors.Length
                            ? previousFactors[channelIndex]
                            : AllChannelZoomFactor
                    };

                    setting.ZoomFactorChanged += (_, __) => OnIndividualChannelZoomChanged();
                    setting.VisibilityChanged += (_, __) => OnIndividualChannelVisibilityChanged();
                    ChannelZoomSettings.Add(setting);
                }
            }
            finally
            {
                suppressChannelZoomEvents = false;
                suppressChannelVisibilityEvents = false;
            }

            RaiseChannelZoomFactorsChanged();
            RaiseChannelVisibilityChanged();
        }

        private void OnIndividualChannelZoomChanged()
        {
            if (suppressChannelZoomEvents)
                return;

            DisableAutoZoomForManualAdjustment();
            QueueChannelZoomFactorsChanged();
        }

        private void OnIndividualChannelVisibilityChanged()
        {
            if (suppressChannelVisibilityEvents)
                return;

            RaiseChannelVisibilityChanged();

            // EEGPlot immediately gives the remaining channels taller rows. If
            // Auto Zoom is active, re-publish this hour's exact factors so the
            // visibility change and the 95%-fill redraw stay synchronized.
            if (IsAutoZoomEnabled)
            {
                activeAutoZoomHourIndex = -1;
                ApplyAutoZoomForSecond(CurrentSecond);
            }
        }

        private void ApplyAllChannelZoom(double zoomFactor)
        {
            suppressChannelZoomEvents = true;

            try
            {
                foreach (ChannelZoomSetting setting in ChannelZoomSettings)
                {
                    setting.ZoomFactor = zoomFactor;
                    setting.ResetZoomSliderMaximum();
                }
            }
            finally
            {
                suppressChannelZoomEvents = false;
            }

            channelZoomChangeVersion++;
            channelZoomNotificationDirty = false;
            RaiseChannelZoomFactorsChanged();
        }

        private bool CanToggleAutoZoom()
            => hourlyAutoZoomFactors.Length > 0 && ChannelZoomSettings.Count > 0;

        private void ToggleAutoZoom()
        {
            if (!CanToggleAutoZoom())
                return;

            if (IsAutoZoomEnabled)
            {
                IsAutoZoomEnabled = false;
                activeAutoZoomHourIndex = -1;
                ResetAllChannelsToDefaultZoom();
                return;
            }

            IsAutoZoomEnabled = true;
            activeAutoZoomHourIndex = -1;
            ApplyAutoZoomForSecond(CurrentSecond);
        }

        private void ResetAllChannelsToDefaultZoom()
        {
            if (allChannelZoomFactor != ChannelZoomSetting.DefaultZoomFactor)
            {
                allChannelZoomFactor = ChannelZoomSetting.DefaultZoomFactor;
                OnPropertyChanged(nameof(AllChannelZoomFactor));
            }

            ApplyAllChannelZoom(ChannelZoomSetting.DefaultZoomFactor);
        }

        private void DisableAutoZoomForManualAdjustment()
        {
            if (!IsAutoZoomEnabled)
                return;

            IsAutoZoomEnabled = false;
            activeAutoZoomHourIndex = -1;
        }

        private void ApplyAutoZoomForSecond(int second)
        {
            if (!IsAutoZoomEnabled || hourlyAutoZoomFactors.Length == 0)
                return;

            int requestedHourIndex = Math.Max(0, second) / AutoZoomHourSeconds;
            int scheduleIndex = Math.Min(
                requestedHourIndex,
                hourlyAutoZoomFactors.Length - 1);

            if (scheduleIndex == activeAutoZoomHourIndex)
                return;

            double[] factors = hourlyAutoZoomFactors[scheduleIndex];
            suppressChannelZoomEvents = true;

            try
            {
                for (int channelIndex = 0; channelIndex < ChannelZoomSettings.Count; channelIndex++)
                {
                    double scheduledFactor = channelIndex < factors.Length
                        ? factors[channelIndex]
                        : ChannelZoomSetting.DefaultZoomFactor;

                    ChannelZoomSettings[channelIndex].ZoomFactor = scheduledFactor;
                }
            }
            finally
            {
                suppressChannelZoomEvents = false;
            }

            activeAutoZoomHourIndex = scheduleIndex;
            channelZoomChangeVersion++;
            channelZoomNotificationDirty = false;
            RaiseChannelZoomFactorsChanged();
        }

        private void RaiseChannelZoomFactorsChanged()
        {
            ChannelZoomFactorsChanged?.Invoke(GetChannelZoomFactors());
        }

        private void RaiseChannelVisibilityChanged()
        {
            ChannelVisibilityChanged?.Invoke(GetChannelVisibility());
        }

        /// <summary>
        /// Coalesces rapid slider seeks so LibVLC receives only the final video
        /// request instead of reopening/parsing media for every drag increment.
        /// </summary>
        private async void QueueChannelVideoRequest(int channelIndex, int second)
        {
            int requestVersion = ++channelVideoRequestVersion;
            await Task.Delay(VideoSeekDebounceMilliseconds);

            if (requestVersion != channelVideoRequestVersion ||
                SelectedChannelIndex != channelIndex)
            {
                return;
            }

            await RaiseChannelVideoRequestedSafely(channelIndex, second);
        }

        private async Task RaiseChannelVideoRequestedSafely(int channelIndex, int second)
        {
            Func<int, int, Task>? handlers = ChannelVideoRequested;

            if (handlers == null)
                return;

            foreach (Func<int, int, Task> handler in handlers.GetInvocationList())
            {
                try
                {
                    await handler(channelIndex, second);
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"Could not request channel video: {ex}");
                }
            }
        }

        /// <summary>
        /// Publishes the latest zoom values at most once per display frame while
        /// a slider is moving, without waiting for the drag to stop.
        /// </summary>
        private async void QueueChannelZoomFactorsChanged()
        {
            channelZoomNotificationDirty = true;

            if (channelZoomNotificationScheduled)
                return;

            channelZoomNotificationScheduled = true;
            int requestVersion = channelZoomChangeVersion;

            try
            {
                do
                {
                    channelZoomNotificationDirty = false;
                    await Task.Delay(ZoomChangeDebounceMilliseconds);

                    if (requestVersion != channelZoomChangeVersion)
                        return;

                    RaiseChannelZoomFactorsChanged();
                }
                while (channelZoomNotificationDirty);
            }
            finally
            {
                channelZoomNotificationScheduled = false;

                if (channelZoomNotificationDirty)
                    QueueChannelZoomFactorsChanged();
            }
        }

        private static double ClampManualZoom(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return ChannelZoomSetting.DefaultZoomFactor;

            return Math.Max(
                ChannelZoomSetting.MinimumZoomFactor,
                Math.Min(ChannelZoomSetting.ManualMaximumZoomFactor, value));
        }

        private static double SanitizeAutoZoom(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return ChannelZoomSetting.DefaultZoomFactor;

            return Math.Max(ChannelZoomSetting.MinimumZoomFactor, value);
        }
    }
}
