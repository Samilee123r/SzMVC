/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class manages the video playback window, including loading video files, handling
/// playback controls, and synchronizing with the EEG display. It uses LibVLCSharp for video
/// playback and supports multiple channels and segments of video files.
///
/// Threading
/// LibVLC's MediaPlayer.Stop() is synchronous: it waits for the input and video-output
/// threads to shut down. The video output renders into a window owned by the WPF UI
/// thread and can need that thread's message pump while it shuts down, so calling Stop()
/// on the UI thread can freeze the application. Every Stop() (and every media swap or
/// disposal that follows one) therefore runs on a worker thread.
///
/// All operations that change the player's state are serialized through playerGate so a
/// background Stop() can never race a Play(), a seek, a pause, or disposal. The gate is
/// only ever awaited (or tried with Wait(0)); it is never blocked on from the UI thread.
/// </summary>

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LibVLCSharp.Shared;
using SzMVC.Models;
using SzMVC.ViewModels;

namespace SzMVC.Views
{
    [SupportedOSPlatform("windows7.0")]
    public partial class VideoWindow : Window
    {
        private const long VideoDriftCorrectionThresholdMilliseconds = 300;
        private const int VideoReadyTimeoutMilliseconds = 10_000;

        private LibVLC? libVlc;
        private MediaPlayer? mediaPlayer;
        private Media? media;
        private ChannelVideoTimelineSegment? currentSegment;
        private int requestVersion;

        /// <summary>
        /// Serializes every operation that changes LibVLC player state. Held across the
        /// background Stop() so the next Play(), seek, pause, or disposal waits for it.
        /// </summary>
        private readonly SemaphoreSlim playerGate = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Set when the window closes. Asynchronous continuations check this after every
        /// await so they never touch a player that is being disposed.
        /// </summary>
        private bool isClosed;

        public void ApplyTheme(bool useLightMode)
        {
            SetThemeBrush("WindowBackgroundBrush", useLightMode ? "#FFFFFF" : "#0A0C10");
            SetThemeBrush("ViewportBackgroundBrush", useLightMode ? "#FFFFFF" : "#07090C");
            SetThemeBrush("SidebarBackgroundBrush", useLightMode ? "#FFFFFF" : "#10141B");
            SetThemeBrush("SurfaceBrush", useLightMode ? "#FAFAFA" : "#141820");
            SetThemeBrush("ElevatedSurfaceBrush", useLightMode ? "#F3F3F3" : "#161C24");
            SetThemeBrush("ControlBackgroundBrush", useLightMode ? "#FFFFFF" : "#1E293B");
            SetThemeBrush("BorderBrush", useLightMode ? "#707070" : "#222936");
            SetThemeBrush("HoverBorderBrush", useLightMode ? "#000000" : "#3A475B");
            SetThemeBrush("TrackBrush", useLightMode ? "#B8B8B8" : "#252E3D");
            SetThemeBrush("PrimaryTextBrush", useLightMode ? "#000000" : "#F1F5F9");
            SetThemeBrush("SecondaryTextBrush", useLightMode ? "#222222" : "#CBD5E1");
            SetThemeBrush("MutedTextBrush", useLightMode ? "#666666" : "#64748B");
            SetThemeBrush("AccentBrush", useLightMode ? "#000000" : "#38BDF8");
            SetThemeBrush("AccentTextBrush", useLightMode ? "#000000" : "#7DD3FC");
            SetThemeBrush("ButtonBorderBrush", useLightMode ? "#000000" : "#334155");
            SetThemeBrush("HoverSurfaceBrush", useLightMode ? "#E5E5E5" : "#263347");
            SetThemeBrush("PressedSurfaceBrush", useLightMode ? "#D5D5D5" : "#0C4A6E");
            SetThemeBrush("ModeSurfaceBrush", useLightMode ? "#FFFFFF" : "#111A28");
            SetThemeBrush("ModeBorderBrush", useLightMode ? "#000000" : "#2B3C55");
            SetThemeBrush("ComboSurfaceBrush", useLightMode ? "#FFFFFF" : "#102A43");
            SetThemeBrush("ComboBorderBrush", useLightMode ? "#000000" : "#2C7DA0");
            SetThemeBrush("ComboTextBrush", useLightMode ? "#000000" : "#67E8F9");
            SetThemeBrush("ComboArrowSurfaceBrush", useLightMode ? "#E8E8E8" : "#143B56");
            SetThemeBrush("ComboHoverSurfaceBrush", useLightMode ? "#E5E5E5" : "#163A56");
            SetThemeBrush("ComboActiveBorderBrush", useLightMode ? "#000000" : "#22D3EE");
            SetThemeBrush("DisabledComboSurfaceBrush", useLightMode ? "#F2F2F2" : "#102033");
            SetThemeBrush("DisabledComboBorderBrush", useLightMode ? "#A0A0A0" : "#28465B");
            SetThemeBrush("DisabledComboTextBrush", useLightMode ? "#777777" : "#5F9FB5");
            SetThemeBrush("PopupSurfaceBrush", useLightMode ? "#FFFFFF" : "#0B1D2D");
            SetThemeBrush("ComboHoverTextBrush", useLightMode ? "#000000" : "#A5F3FC");
            SetThemeBrush("ComboHighlightSurfaceBrush", useLightMode ? "#E0E0E0" : "#164E63");
            SetThemeBrush("ComboHighlightTextBrush", useLightMode ? "#000000" : "#CFFAFE");
            SetThemeBrush("ComboSelectedSurfaceBrush", useLightMode ? "#D5D5D5" : "#075985");
            SetThemeBrush("ComboSelectedTextBrush", useLightMode ? "#000000" : "#E0F2FE");
            SetThemeBrush("ThumbSurfaceBrush", useLightMode ? "#000000" : "#CBD5E1");
            SetThemeBrush("WhiteBrush", "#FFFFFF");
            SetThemeBrush("CardSurfaceBrush", useLightMode ? "#FFFFFF" : "#141922");
            SetThemeBrush("CardInnerSurfaceBrush", useLightMode ? "#F1F1F1" : "#18202C");
            SetThemeBrush("BlueTextBrush", useLightMode ? "#000000" : "#60A5FA");
            SetThemeBrush("VideoSurfaceBrush", useLightMode ? "#FFFFFF" : "#080A0D");
            SetThemeBrush("VideoPlaceholderSurfaceBrush", useLightMode ? "#F4F4F4" : "#111827");
            SetThemeBrush("VideoPlaceholderBorderBrush", useLightMode ? "#707070" : "#26344A");
            SetThemeBrush("VideoPlaceholderTextBrush", useLightMode ? "#555555" : "#4D78B6");
            SetThemeBrush("StatusSurfaceBrush", useLightMode ? "#F2F2F2" : "#0D2138");
            SetThemeBrush("StatusBorderBrush", useLightMode ? "#000000" : "#143A5C");
        }

        private void SetThemeBrush(string resourceKey, string colorText)
        {
            object? converted = System.Windows.Media.ColorConverter.ConvertFromString(colorText);

            if (converted is System.Windows.Media.Color color)
                Resources[resourceKey] = new System.Windows.Media.SolidColorBrush(color);
        }

        public VideoWindow()
        {
            InitializeComponent();

            Core.Initialize();

            Loaded += OnLoaded;
            Closed += OnClosed;
        }

        /// <summary>
        /// Starts the confirmation flow for opening a new recording.
        /// </summary>
        private void OpenNewFile_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed)
                return;

            if (global::System.Windows.Application.Current is global::SzMVC.App app)
                app.OpenNewFile(this);
        }

        /// <summary>
        /// Shows the shared shortcut help on the video window's monitor.
        /// </summary>
        private void HotkeyHelp_Click(object sender, RoutedEventArgs e)
        {
            if (!isClosed &&
                global::System.Windows.Application.Current.MainWindow is global::SzMVC.MainWindow mainWindow)
            {
                mainWindow.ShowHotkeyHelp(this);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (isClosed || DataContext is not VideoWindowViewModel vm)
                return;

            libVlc = new LibVLC();
            mediaPlayer = new MediaPlayer(libVlc);
            mediaPlayer.EndReached += OnMediaEnded;
            VideoView.MediaPlayer = mediaPlayer;

            vm.PlaybackStateChanged += OnPlaybackStateChanged;
            vm.SpeedChanged += OnSpeedChanged;
            vm.ChannelVideoRequested += OnChannelVideoRequested;
            vm.PlaybackSecondChanged += OnPlaybackSecondChanged;
            vm.VideoUnloadRequested += OnVideoUnloadRequested;
            vm.ThemeChanged += ApplyTheme;

            ApplyTheme(vm.IsLightMode);

            ApplySpeed(vm);
        }

        private async void OnPlaybackStateChanged()
        {
            if (isClosed || mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (vm.IsPlaying)
            {
                if (vm.IsFastMode)
                {
                    await StopPlayerKeepingMediaAsync();
                }
                else if (vm.SelectedChannelIndex is int channelIndex)
                {
                    // Route resumes through the same readiness path as a new
                    // video load. A paused/stopped VLC player can buffer again,
                    // so its final seek must also use the clock at Playing time.
                    await PlayChannelAtPositionAsync(
                        channelIndex,
                        vm.CurrentPlaybackPositionSeconds);
                }
            }
            else
            {
                await PausePlayerAsync();
            }
        }

        private async void OnSpeedChanged()
        {
            if (isClosed || mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (vm.IsFastMode)
            {
                await StopPlayerKeepingMediaAsync();
            }
            else if (vm.IsPlaying && vm.SelectedChannelIndex is int channelIndex)
            {
                await PlayChannelAtPositionAsync(
                    channelIndex,
                    vm.CurrentPlaybackPositionSeconds);
            }
        }

        private async Task OnChannelVideoRequested(int channelIndex, int absoluteSecond)
        {
            await PlayChannelAtPositionAsync(channelIndex, absoluteSecond);
        }

        private async void OnVideoUnloadRequested()
        {
            // Invalidate every in-flight load immediately. The blocking stop and
            // media release then run off the UI thread.
            requestVersion++;
            currentSegment = null;

            await StopLoadedMediaAsync(version: null);
        }

        private async void OnPlaybackSecondChanged(int _)
        {
            if (isClosed || mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            if (!vm.IsPlaying ||
                vm.IsFastMode ||
                vm.SelectedChannelIndex is not int channelIndex)
            {
                return;
            }

            double expectedAbsoluteSeconds = vm.CurrentPlaybackPositionSeconds;

            if (currentSegment == null)
            {
                await PlayChannelAtPositionAsync(
                    channelIndex,
                    expectedAbsoluteSeconds);
                return;
            }

            if (expectedAbsoluteSeconds < currentSegment.StartSeconds ||
                expectedAbsoluteSeconds >= currentSegment.EndSeconds)
            {
                await PlayChannelAtPositionAsync(
                    channelIndex,
                    expectedAbsoluteSeconds);
                return;
            }

            // LibVLC normally advances at real time, but decoding and UI load can
            // still move it away from the stopwatch-backed EEG clock. Correct only
            // meaningful drift so tiny timestamp jitter does not cause seek churn.
            CorrectVideoDrift(expectedAbsoluteSeconds);
        }

        private async Task PlayChannelAtPositionAsync(
            int channelIndex,
            double absolutePositionSeconds)
        {
            if (isClosed || libVlc == null || mediaPlayer == null || DataContext is not VideoWindowViewModel vm)
                return;

            int version = ++requestVersion;
            IReadOnlyList<ChannelVideoTimelineSegment> segments;

            try
            {
                segments = await GetTimelineForChannelAsync(vm, channelIndex);
            }
            catch (Exception ex)
            {
                // Failed probes are deliberately not cached by the shared
                // timeline service. Keep EEG playback alive and allow the next
                // request to retry after a transient ffprobe/file-write failure.
                if (!isClosed && version == requestVersion)
                {
                    Trace.TraceWarning(
                        $"Could not prepare video channel {channelIndex + 1}: {ex.Message}");
                    await StopLoadedMediaAsync(version);
                }

                return;
            }

            if (isClosed || version != requestVersion)
                return;

            if (segments.Count == 0)
            {
                await StopLoadedMediaAsync(version);
                return;
            }

            // Timeline probing can take time on the first request. If playback
            // remained active, seek to where the shared clock is now rather than
            // the position captured before the await.
            double effectivePositionSeconds =
                vm.IsPlaying &&
                !vm.IsFastMode &&
                vm.SelectedChannelIndex == channelIndex
                    ? vm.CurrentPlaybackPositionSeconds
                    : absolutePositionSeconds;

            ChannelVideoTimelineSegment? segment = FindSegment(
                segments,
                effectivePositionSeconds);

            // No file covers a known initial/intermediate timeline gap.
            if (segment == null)
            {
                await StopLoadedMediaAsync(version);
                return;
            }

            long localMilliseconds = GetLocalTargetMilliseconds(
                segment,
                effectivePositionSeconds);

            bool shouldPlay = vm.IsPlaying && !vm.IsFastMode;

            await LoadSegmentAsync(
                segment,
                localMilliseconds,
                shouldPlay,
                vm,
                channelIndex,
                segments,
                version);
        }

        private static Task<IReadOnlyList<ChannelVideoTimelineSegment>> GetTimelineForChannelAsync(
            VideoWindowViewModel vm,
            int channelIndex)
        {
            IReadOnlyList<ChannelVideoFile> files =
                vm.GetVideoFilesForChannel(channelIndex);
            return VideoSnippetExportService.GetTimelineAsync(files);
        }

        private static ChannelVideoTimelineSegment? FindSegment(
            IReadOnlyList<ChannelVideoTimelineSegment> segments,
            double absoluteSeconds)
        {
            foreach (ChannelVideoTimelineSegment segment in segments)
            {
                if (absoluteSeconds >= segment.StartSeconds &&
                    absoluteSeconds < segment.EndSeconds)
                {
                    return segment;
                }
            }

            return null;
        }

        private async Task LoadSegmentAsync(
            ChannelVideoTimelineSegment segment,
            long localMilliseconds,
            bool shouldPlay,
            VideoWindowViewModel vm,
            int channelIndex,
            IReadOnlyList<ChannelVideoTimelineSegment> segments,
            int version)
        {
            Task<bool>? playbackReadyTask = null;
            bool playbackRequested;

            await playerGate.WaitAsync();

            try
            {
                LibVLC? vlc = libVlc;
                MediaPlayer? player = mediaPlayer;

                if (isClosed || vlc == null || player == null || version != requestVersion)
                    return;

                // The shared clock may have paused or switched to fast play while
                // this request waited behind another player operation.
                playbackRequested = shouldPlay && vm.IsPlaying && !vm.IsFastMode;

                long targetTime = ClampLocalTargetMilliseconds(
                    segment,
                    localMilliseconds);

                bool sameMedia = currentSegment != null &&
                                 string.Equals(
                                     currentSegment.Source.FilePath,
                                     segment.Source.FilePath,
                                     StringComparison.OrdinalIgnoreCase);

                // A stopped VLC player ignores Time. Recreate media whenever it
                // must be initialized (including pause/resume), and give VLC the
                // start position before playback begins. This also avoids
                // reusing :start-paused when the user later presses Play.
                bool recreateMedia =
                    !sameMedia ||
                    !playbackRequested ||
                    !player.IsPlaying;

                if (recreateMedia)
                {
                    Media? previousMedia = media;
                    media = null;

                    // Stop the previous input and release its managed Media off
                    // the UI thread. The player keeps its own native reference to
                    // the media until a new one is assigned, so this is safe.
                    await RunBlockingPlayerCallAsync(() =>
                    {
                        player.Stop();
                        previousMedia?.Dispose();
                    });

                    // A newer request, an unload, or a close may have arrived while
                    // the stop was running. Leave the player stopped for it.
                    if (isClosed || version != requestVersion)
                        return;

                    string startTimeOption = CreateStartTimeOption(targetTime);
                    Media newMedia = playbackRequested
                        ? new Media(
                            vlc,
                            segment.Source.FilePath,
                            FromType.FromPath,
                            startTimeOption)
                        : new Media(
                            vlc,
                            segment.Source.FilePath,
                            FromType.FromPath,
                            startTimeOption,
                            ":start-paused");

                    media = newMedia;

                    // The previous input is already stopped, so this assignment
                    // does not have to wait for a running input thread.
                    player.Media = newMedia;
                    currentSegment = segment;
                }

                ApplySpeed(vm);

                if (recreateMedia && playbackRequested)
                {
                    // Subscribe before Play(). LibVLC starts and buffers
                    // asynchronously. The media option supplies the initial
                    // position; the Playing event is used for the final clock
                    // correction. The subscription happens synchronously inside
                    // this call, before the method's first await.
                    playbackReadyTask = WaitForPlaybackReadyAsync(
                        player,
                        version,
                        requireNextPlayingEvent: true);
                }

                if (recreateMedia)
                {
                    // Play is required even for a paused load: :start-paused
                    // initializes the new media at :start-time without allowing
                    // its clock to advance. Play() does not block.
                    player.Play();
                }
                else
                {
                    // The player is already active, so an in-file seek is valid.
                    player.Time = targetTime;
                }
            }
            finally
            {
                playerGate.Release();
            }

            if (!playbackRequested)
                return;

            // Wait for the Playing event outside the gate so a slow or failing
            // video cannot hold up pauses, unloads, or newer requests.
            if (playbackReadyTask != null &&
                !await playbackReadyTask)
            {
                return;
            }

            await AlignLoadedVideoWithCurrentClockAsync(
                vm,
                channelIndex,
                segments,
                segment,
                version);
        }

        private static string CreateStartTimeOption(long targetMilliseconds)
        {
            double targetSeconds = Math.Max(0, targetMilliseconds) / 1000.0;
            return ":start-time=" + targetSeconds.ToString(
                "0.###",
                CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Waits until LibVLC reports that the requested media has actually
        /// entered playback. The timeout prevents a failed or unsupported video
        /// from retaining an event handler indefinitely.
        /// </summary>
        private async Task<bool> WaitForPlaybackReadyAsync(
            MediaPlayer player,
            int version,
            bool requireNextPlayingEvent)
        {
            if (!requireNextPlayingEvent && player.IsPlaying)
                return version == requestVersion;

            TaskCompletionSource<bool> ready =
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

            EventHandler<EventArgs> playingHandler =
                (_, __) => ready.TrySetResult(true);
            player.Playing += playingHandler;

            try
            {
                // Close the small race between the first IsPlaying check and
                // subscribing to the event.
                if (!requireNextPlayingEvent && player.IsPlaying)
                    return version == requestVersion;

                Task completed = await Task.WhenAny(
                    ready.Task,
                    Task.Delay(VideoReadyTimeoutMilliseconds));

                return !isClosed &&
                       completed == ready.Task &&
                       version == requestVersion;
            }
            finally
            {
                await RemovePlayingHandlerAsync(player, playingHandler);
            }
        }

        /// <summary>
        /// Unsubscribes under the player gate so the handler is never removed from a
        /// player that the close path is disposing on a worker thread.
        /// </summary>
        private async Task RemovePlayingHandlerAsync(
            MediaPlayer player,
            EventHandler<EventArgs> handler)
        {
            await playerGate.WaitAsync();

            try
            {
                // After close the player is being disposed and the handler is
                // released with it.
                if (!isClosed)
                    player.Playing -= handler;
            }
            catch (ObjectDisposedException)
            {
                // Defensive only; disposal is serialized through the gate.
            }
            finally
            {
                playerGate.Release();
            }
        }

        /// <summary>
        /// Performs the authoritative seek after VLC finishes opening/buffering.
        /// The requested position may now be several seconds old, so the target
        /// is rebuilt from the live shared playback clock.
        /// </summary>
        private async Task AlignLoadedVideoWithCurrentClockAsync(
            VideoWindowViewModel vm,
            int channelIndex,
            IReadOnlyList<ChannelVideoTimelineSegment> segments,
            ChannelVideoTimelineSegment loadedSegment,
            int version)
        {
            if (isClosed ||
                mediaPlayer == null ||
                version != requestVersion ||
                !vm.IsPlaying ||
                vm.IsFastMode ||
                vm.SelectedChannelIndex != channelIndex)
            {
                return;
            }

            double currentPositionSeconds =
                vm.CurrentPlaybackPositionSeconds;
            ChannelVideoTimelineSegment? targetSegment = FindSegment(
                segments,
                currentPositionSeconds);

            if (targetSegment == null)
            {
                await StopLoadedMediaAsync(version);
                return;
            }

            if (!string.Equals(
                    targetSegment.Source.FilePath,
                    loadedSegment.Source.FilePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                // Playback can cross a video-file boundary while VLC is
                // buffering. Load the segment containing the current clock
                // position instead of seeking beyond the old file.
                await PlayChannelAtPositionAsync(
                    channelIndex,
                    currentPositionSeconds);
                return;
            }

            await playerGate.WaitAsync();

            try
            {
                MediaPlayer? player = mediaPlayer;

                if (isClosed ||
                    player == null ||
                    version != requestVersion ||
                    !vm.IsPlaying ||
                    vm.IsFastMode ||
                    currentSegment == null ||
                    !string.Equals(
                        currentSegment.Source.FilePath,
                        loadedSegment.Source.FilePath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Re-read the clock: the gate may have been busy for a moment.
                player.Time = GetLocalTargetMilliseconds(
                    loadedSegment,
                    vm.CurrentPlaybackPositionSeconds);
            }
            finally
            {
                playerGate.Release();
            }
        }

        private void CorrectVideoDrift(double expectedAbsoluteSeconds)
        {
            // Drift correction runs once per second. If a load or stop currently
            // owns the player, skip this pass instead of waiting for it.
            if (!playerGate.Wait(0))
                return;

            try
            {
                MediaPlayer? player = mediaPlayer;
                ChannelVideoTimelineSegment? segment = currentSegment;

                // Use the tracked Media field rather than player.Media, which
                // would create a new managed Media wrapper on every call.
                if (isClosed ||
                    player == null ||
                    media == null ||
                    segment == null)
                {
                    return;
                }

                long targetTime = GetLocalTargetMilliseconds(
                    segment,
                    expectedAbsoluteSeconds);
                long actualTime = player.Time;

                if (actualTime < 0 ||
                    Math.Abs(actualTime - targetTime) >
                    VideoDriftCorrectionThresholdMilliseconds)
                {
                    player.Time = targetTime;
                }
            }
            finally
            {
                playerGate.Release();
            }
        }

        private static long GetLocalTargetMilliseconds(
            ChannelVideoTimelineSegment segment,
            double absoluteSeconds)
        {
            long localMilliseconds = ToMilliseconds(
                Math.Max(0, absoluteSeconds - segment.StartSeconds));

            return ClampLocalTargetMilliseconds(
                segment,
                localMilliseconds);
        }

        private static long ClampLocalTargetMilliseconds(
            ChannelVideoTimelineSegment segment,
            long localMilliseconds)
        {
            long clamped = Math.Max(0, localMilliseconds);
            long durationMilliseconds = Math.Max(
                1,
                ToMilliseconds(segment.DurationSeconds));

            clamped = Math.Min(
                clamped,
                durationMilliseconds - 1);

            return clamped;
        }

        private static long ToMilliseconds(double seconds)
        {
            if (double.IsNaN(seconds) ||
                double.IsInfinity(seconds) ||
                seconds <= 0)
            {
                return 0;
            }

            double milliseconds = seconds * 1000.0;

            return milliseconds >= long.MaxValue
                ? long.MaxValue
                : (long)Math.Round(
                    milliseconds,
                    MidpointRounding.AwayFromZero);
        }

        private void OnMediaEnded(object? sender, EventArgs e)
        {
            // Raised on a LibVLC thread. Never call back into LibVLC from here.
            Dispatcher.BeginInvoke(new Action(() => _ = PlayNextSegmentAsync()));
        }

        private async Task PlayNextSegmentAsync()
        {
            if (isClosed ||
                mediaPlayer == null ||
                currentSegment == null ||
                DataContext is not VideoWindowViewModel vm)
            {
                return;
            }

            if (!vm.IsPlaying ||
                vm.IsFastMode ||
                vm.SelectedChannelIndex is not int channelIndex)
            {
                return;
            }

            int version = ++requestVersion;
            string endedFilePath = currentSegment.Source.FilePath;
            IReadOnlyList<ChannelVideoTimelineSegment> segments;

            try
            {
                segments = await GetTimelineForChannelAsync(vm, channelIndex);
            }
            catch (Exception ex)
            {
                if (!isClosed && version == requestVersion)
                {
                    Trace.TraceWarning(
                        $"Could not continue video channel {channelIndex + 1}: {ex.Message}");
                    await StopLoadedMediaAsync(version);
                }

                return;
            }

            if (isClosed || version != requestVersion)
                return;

            int currentIndex = -1;

            for (int index = 0; index < segments.Count; index++)
            {
                if (string.Equals(
                        segments[index].Source.FilePath,
                        endedFilePath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    currentIndex = index;
                    break;
                }
            }

            if (currentIndex < 0 || currentIndex + 1 >= segments.Count)
                return;

            ChannelVideoTimelineSegment nextSegment = segments[currentIndex + 1];
            double expectedAbsoluteSeconds = vm.CurrentPlaybackPositionSeconds;

            if (expectedAbsoluteSeconds >= nextSegment.EndSeconds)
            {
                // The EEG clock can advance across more than one short file
                // while VLC raises and dispatches EndReached.
                await PlayChannelAtPositionAsync(
                    channelIndex,
                    expectedAbsoluteSeconds);
                return;
            }

            if (expectedAbsoluteSeconds +
                    VideoDriftCorrectionThresholdMilliseconds / 1000.0 <
                nextSegment.StartSeconds)
            {
                // A missing sequence creates a genuine no-video interval.
                // Wait for the EEG clock to reach the next available segment.
                await StopLoadedMediaAsync(version);
                return;
            }

            long localMilliseconds = GetLocalTargetMilliseconds(
                nextSegment,
                Math.Max(expectedAbsoluteSeconds, nextSegment.StartSeconds));

            await LoadSegmentAsync(
                nextSegment,
                localMilliseconds,
                true,
                vm,
                channelIndex,
                segments,
                version);
        }

        /// <summary>
        /// Stops playback and detaches the loaded media, off the UI thread.
        /// Pass the caller's request version to skip the stop when a newer request
        /// has already loaded different media; pass null to stop unconditionally.
        /// </summary>
        private async Task StopLoadedMediaAsync(int? version)
        {
            await playerGate.WaitAsync();

            try
            {
                if (isClosed)
                    return;

                if (version.HasValue && version.Value != requestVersion)
                    return;

                currentSegment = null;

                MediaPlayer? player = mediaPlayer;
                Media? loadedMedia = media;
                media = null;

                if (player == null)
                {
                    loadedMedia?.Dispose();
                    return;
                }

                await RunBlockingPlayerCallAsync(() =>
                {
                    player.Stop();
                    player.Media = null;
                    loadedMedia?.Dispose();
                });
            }
            finally
            {
                playerGate.Release();
            }
        }

        /// <summary>
        /// Stops playback but keeps the current media assigned (fast-play mode),
        /// off the UI thread.
        /// </summary>
        private async Task StopPlayerKeepingMediaAsync()
        {
            await playerGate.WaitAsync();

            try
            {
                MediaPlayer? player = mediaPlayer;

                if (isClosed || player == null)
                    return;

                await RunBlockingPlayerCallAsync(() => player.Stop());
            }
            finally
            {
                playerGate.Release();
            }
        }

        private async Task PausePlayerAsync()
        {
            await playerGate.WaitAsync();

            try
            {
                MediaPlayer? player = mediaPlayer;

                if (isClosed || player == null)
                    return;

                // Playback may have resumed while this pause waited behind a load
                // or stop. The resume has already queued its own request.
                if (DataContext is VideoWindowViewModel vm && vm.IsPlaying)
                    return;

                // SetPause does not block, so it can run on the UI thread.
                player.SetPause(true);
            }
            finally
            {
                playerGate.Release();
            }
        }

        /// <summary>
        /// Runs a blocking LibVLC call on a thread-pool thread so the WPF dispatcher
        /// keeps pumping messages the video output may need while it shuts down.
        /// Failures are logged rather than surfaced as application error dialogs.
        /// </summary>
        private static Task RunBlockingPlayerCallAsync(Action action)
        {
            return Task.Run(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"LibVLC player call failed: {ex.Message}");
                }
            });
        }

        private void ApplySpeed(VideoWindowViewModel vm)
        {
            if (mediaPlayer == null)
                return;

            mediaPlayer.SetRate(1.0f);
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            isClosed = true;
            requestVersion++;
            currentSegment = null;

            if (DataContext is VideoWindowViewModel vm)
            {
                vm.PlaybackStateChanged -= OnPlaybackStateChanged;
                vm.SpeedChanged -= OnSpeedChanged;
                vm.ChannelVideoRequested -= OnChannelVideoRequested;
                vm.PlaybackSecondChanged -= OnPlaybackSecondChanged;
                vm.VideoUnloadRequested -= OnVideoUnloadRequested;
                vm.ThemeChanged -= ApplyTheme;
            }

            MediaPlayer? player = mediaPlayer;
            Media? loadedMedia = media;
            LibVLC? vlc = libVlc;

            // Clear the fields first so no later continuation can reach these
            // objects through the window.
            mediaPlayer = null;
            media = null;
            libVlc = null;

            if (player != null)
                player.EndReached -= OnMediaEnded;

            _ = ReleasePlayerAsync(player, loadedMedia, vlc);
        }

        /// <summary>
        /// Waits for any in-progress load or stop to finish, then stops and disposes
        /// the LibVLC objects on a worker thread. If the whole application is exiting,
        /// the process may end before this completes; the OS releases the resources.
        /// </summary>
        private async Task ReleasePlayerAsync(
            MediaPlayer? player,
            Media? loadedMedia,
            LibVLC? vlc)
        {
            await playerGate.WaitAsync().ConfigureAwait(false);

            try
            {
                await RunBlockingPlayerCallAsync(() =>
                {
                    player?.Stop();
                    loadedMedia?.Dispose();
                    player?.Dispose();
                    vlc?.Dispose();
                }).ConfigureAwait(false);
            }
            finally
            {
                playerGate.Release();
            }
        }
    }
}
