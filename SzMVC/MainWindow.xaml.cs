/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This is the main application window for the SzMVC program. It manages the user 
/// interface for reviewing EEG data, handling user interactions, and coordinating with 
/// the underlying services and view models.
/// </summary>

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using WpfControls = global::System.Windows.Controls;
using WpfInput = global::System.Windows.Input;
using WpfHorizontalAlignment = global::System.Windows.HorizontalAlignment;
using WpfApplication = global::System.Windows.Application;
using Debug = global::System.Diagnostics.Debug;
using WpfMessageBox = global::System.Windows.MessageBox;
using WpfMessageBoxResult = global::System.Windows.MessageBoxResult;
using WpfMessageBoxButton = global::System.Windows.MessageBoxButton;
using WpfMessageBoxImage = global::System.Windows.MessageBoxImage;
using SzMVC.Models;
using SzMVC.ViewModels;
using WinFormsScreen = global::System.Windows.Forms.Screen;
using WindowInteropHelper = global::System.Windows.Interop.WindowInteropHelper;

namespace SzMVC
{
    public partial class MainWindow : Window
    {
        private AcqReader? acqReader;
        private ReviewSessionService? reviewSessionService;
        private MainWindowViewModel? mainViewModel;
        private VideoWindowViewModel? videoViewModel;
        private Views.VideoWindow? videoWindow;
        private bool areApplicationScreensSwapped;
        private string currentReviewerInitials = string.Empty;
        private bool reviewStartupDialogShown;
        private Views.StartupLoadingController? startupLoadingController;
        private TaskCompletionSource<bool>? startupVideoWindowReady;
        private ReviewSessionState? startupReviewSessionState;
        private string startupReviewSessionWarning = string.Empty;
        private bool startupCompletionStarted;
        private bool startupIsClosing;
        private bool reviewCompletionErrorShown;
        private Window? hotkeyHelpWindow;
        private MainWindowViewModel.SavedSeizureReviewRow[] selectedSavedSeizureRows =
            Array.Empty<MainWindowViewModel.SavedSeizureReviewRow>();

        /// <summary>
        /// The hotkey-help window documents the complete keyboard command set for
        /// the EEG screen. Handle keys at the window's preview stage so a control
        /// that retained focus after a mouse click cannot reinterpret Space,
        /// Enter, or another unlisted key as a second click. The four unmodified
        /// arrow keys are dispatched here as the only application hotkeys.
        /// System-key combinations such as Alt+F4 remain available to Windows.
        /// </summary>
        private void MainWindow_PreviewKeyDown(
            object sender,
            WpfInput.KeyEventArgs e)
        {
            if (e.Key == WpfInput.Key.System)
                return;

            e.Handled = true;

            if (WpfInput.Keyboard.Modifiers != WpfInput.ModifierKeys.None ||
                mainViewModel == null)
            {
                return;
            }

            WpfInput.ICommand? command = e.Key switch
            {
                WpfInput.Key.Right => mainViewModel.RightArrowHotKeyCommand,
                WpfInput.Key.Left => mainViewModel.LeftArrowHotKeyCommand,
                WpfInput.Key.Up => mainViewModel.UpArrowHotKeyCommand,
                WpfInput.Key.Down => mainViewModel.DownArrowHotKeyCommand,
                _ => null
            };

            if (command?.CanExecute(null) == true)
                command.Execute(null);
        }

        private sealed class ReviewStartupChoice
        {
            public ReviewSessionState State { get; }
            public bool ShouldResume { get; }
            public bool IsCompletedFromSettings { get; }

            public ReviewStartupChoice(ReviewSessionState state, bool shouldResume, bool isCompletedFromSettings)
            {
                State = state;
                ShouldResume = shouldResume;
                IsCompletedFromSettings = isCompletedFromSettings;
            }
        }

        public MainWindow()
        {
            InitializeComponent();
            ConfigureHiddenStartupSurface();

            string? acqPath = PromptForAcqFilePath();

            if (string.IsNullOrWhiteSpace(acqPath))
            {
                CloseAfterStartup();
                return;
            }

            Views.StartupLoadingController loading =
                Views.StartupLoadingController.Start();

            InitializeWorkspace(acqPath, loading);
        }

        /// <summary>
        /// Application-controlled startup path. App shows the loading window
        /// before constructing either of the real application windows.
        /// </summary>
        internal MainWindow(
            string acqPath,
            Views.StartupLoadingController loading)
        {
            if (string.IsNullOrWhiteSpace(acqPath))
                throw new ArgumentException("ACQ path cannot be empty.", nameof(acqPath));

            InitializeComponent();
            ConfigureHiddenStartupSurface();
            InitializeWorkspace(acqPath, loading);
        }

        private void ConfigureHiddenStartupSurface()
        {
            // These windows are allowed to render so WPF and LibVLC can finish
            // initialization, but they cannot become visible or steal focus while
            // the independently animated loading window is active.
            if (WpfApplication.Current != null)
                WpfApplication.Current.MainWindow = this;

            Opacity = 0;
            ShowInTaskbar = false;
            ShowActivated = false;
            Closing += OnMainWindowClosing;
            Closed += OnMainWindowClosed;
        }

        private void InitializeWorkspace(
            string acqPath,
            Views.StartupLoadingController loading)
        {
            startupLoadingController = loading;

            try
            {
                loading.Report("Creating playback services...", 4);

                AcqReader createdAcqReader = new AcqReader();
                acqReader = createdAcqReader;
                PlaybackService playback = new PlaybackService();

                MainWindowViewModel vm = new MainWindowViewModel(createdAcqReader, playback);
                mainViewModel = vm;
                DataContext = vm;

                loading.Report("Locating review session settings...", 7);
                ReviewSessionService sessionService = new ReviewSessionService(acqPath);
                reviewSessionService = sessionService;
                vm.ReviewCompletionReached += OnReviewCompletionReached;

                loading.Report("Indexing video channels and labels...", 11);
                var videoVm = new VideoWindowViewModel(playback);
                videoViewModel = videoVm;
                videoVm.Initialize(acqPath);

                loading.Report("Connecting EEG and video controls...", 17);

                // Arrow-key speed changes originate in the main EEG ViewModel. Keep
                // the video-window pause setting visually synchronized with them.
                vm.ScreenChangeDelayChanged += seconds =>
                    videoVm.ScreenChangeDelaySeconds = seconds;

                // Main VM knows which EEG row was clicked; video VM knows how to
                // turn that row into the matching channel-specific video sequence.
                vm.VideoPointRequested += videoVm.SelectChannelAndRequestVideo;
                vm.SeizureDetailsRequested += ShowSeizureDetailsDialog;

                // The settings controls now live on the video window, but the main
                // EEG ViewModel still owns the EEG render/slider updates that happen
                // when those settings change.
                videoVm.PlaybackSettingsChanged += (pauseBetweenScreens, windowSizeSeconds) =>
                {
                    vm.ScreenChangeDelaySeconds = pauseBetweenScreens;
                    vm.WindowSecondsSetting = windowSizeSeconds;
                };

                // The zoom sliders also live on the video window. They only affect
                // how the EEG traces are drawn; the raw EEG data is unchanged.
                videoVm.ChannelZoomFactorsChanged += vm.SetChannelZoomFactors;
                vm.SetChannelZoomFactors(videoVm.GetChannelZoomFactors());

                // Channel visibility is generated dynamically from the ACQ channel list.
                // Physical channels labeled exactly "E" default to hidden, while the user
                // can show or hide any channel from the video-side checkboxes.
                videoVm.ChannelVisibilityChanged += vm.SetChannelVisibility;
                vm.SetChannelVisibility(videoVm.GetChannelVisibility());

                // Overlap mode is also controlled from the video-side display settings.
                // It changes rendering only; the EEG samples and saved data are untouched.
                videoVm.ChannelOverlapChanged += vm.SetAllowChannelOverlap;
                vm.SetAllowChannelOverlap(videoVm.AllowChannelOverlap);

                // Keep the existing compatibility wiring. Signal normalization remains
                // disabled in the current ViewModels.
                videoVm.SignalNormalizationChanged += vm.SetSignalNormalization;
                vm.SetSignalNormalization(videoVm.UseSignalNormalization);

                // The Fast Detection button lives on the video window, but the main
                // EEG ViewModel owns the signal screen, file reading, and paging.
                videoVm.FastDetectionRequested += vm.EnterFastDetectionMode;
                videoVm.ScreenSwapRequested += OnScreenSwapRequested;

                loading.Report("Loading the selected recording...", 20);
                vm.Initialize(acqPath, loading.Report);
                videoVm.SetAutoZoomSchedule(vm.GetHourlyAutoZoomFactors());

                loading.Report("Reading review session history...", 98);
                try
                {
                    startupReviewSessionState = sessionService.Load(vm.RecordingDurationSeconds);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Could not load review session settings: {ex}");
                    startupReviewSessionState = CreateFallbackReviewSessionState(sessionService);
                    startupReviewSessionWarning =
                        "The review settings file could not be read. The recording will " +
                        $"open with blank review status.\n\n{ex.Message}";
                }

                loading.Report("Preparing application displays...", 99);
                Views.VideoWindow createdVideoWindow = new Views.VideoWindow
                {
                    DataContext = videoVm,
                    Opacity = 0,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                videoWindow = createdVideoWindow;
                startupVideoWindowReady = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                createdVideoWindow.ContentRendered += OnStartupVideoWindowContentRendered;
                createdVideoWindow.Closed += OnStartupVideoWindowClosed;

                ApplyApplicationScreenLayout();
                createdVideoWindow.Show();

                // Both real windows render invisibly first. ContentRendered then
                // reveals them together and removes the loading screen before the
                // existing review-session dialog is shown.
                ContentRendered += OnMainWindowContentRendered;
            }
            catch
            {
                startupLoadingController = null;
                startupReviewSessionState = null;
                DisposeAcqReader();
                loading?.Dispose();
                videoWindow?.Close();

                // Already closed. App closes this window next, and its Closed
                // handler must not try to close the video window a second time.
                videoWindow = null;
                throw;
            }
        }

        private void OnScreenSwapRequested()
        {
            WinFormsScreen[] screens = GetOrderedApplicationScreens();

            if (screens.Length < 2 || videoWindow == null)
            {
                Window messageOwner = this;

                if (videoWindow != null && videoWindow.IsVisible)
                    messageOwner = videoWindow;

                WpfMessageBox.Show(
                    messageOwner,
                    "Screen Swap requires two detected monitors. Both windows remain fully usable on this display.",
                    "Screen Swap",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Information);
                return;
            }

            areApplicationScreensSwapped = !areApplicationScreensSwapped;
            ApplyDualScreenLayout(screens);
        }

        private void ApplyApplicationScreenLayout()
        {
            WinFormsScreen[] screens = GetOrderedApplicationScreens();
            Views.VideoWindow? currentVideoWindow = videoWindow;

            if (screens.Length < 2 || currentVideoWindow == null)
            {
                ResizeMode = ResizeMode.CanResize;

                if (currentVideoWindow != null)
                    currentVideoWindow.ResizeMode = ResizeMode.CanResize;

                return;
            }

            ApplyDualScreenLayout(screens);
        }

        private void ApplyDualScreenLayout(WinFormsScreen[] orderedScreens)
        {
            Views.VideoWindow? currentVideoWindow = videoWindow;

            if (currentVideoWindow == null || orderedScreens.Length < 2)
                return;

            WinFormsScreen firstScreen = orderedScreens[0];
            WinFormsScreen secondScreen = orderedScreens[orderedScreens.Length - 1];
            WinFormsScreen signalScreen = areApplicationScreensSwapped
                ? secondScreen
                : firstScreen;
            WinFormsScreen selectedVideoScreen = areApplicationScreensSwapped
                ? firstScreen
                : secondScreen;

            LockWindowToScreen(this, signalScreen);
            LockWindowToScreen(currentVideoWindow, selectedVideoScreen);
        }

        private static WinFormsScreen[] GetOrderedApplicationScreens()
        {
            return WinFormsScreen.AllScreens
                .OrderBy(screen => screen.Bounds.Left)
                .ThenBy(screen => screen.Bounds.Top)
                .ToArray();
        }

        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoOwnerZOrder = 0x0200;

        [global::System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        [return: global::System.Runtime.InteropServices.MarshalAs(
            global::System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        /// <summary>
        /// Places a window on the requested monitor and maximizes it there.
        ///
        /// Screen.WorkingArea is in physical pixels, while WPF Left/Top/Width/Height
        /// are device-independent units. Assigning one to the other puts windows on
        /// the wrong monitor, or partly off-screen, whenever display scaling is not
        /// 100%. Dividing by a DPI factor is not reliable either: which DPI WPF uses
        /// for that conversion depends on the process's DPI-awareness mode and, in
        /// per-monitor mode, on the monitor the window is currently on, not the one
        /// it is moving to.
        ///
        /// Instead, the window's native handle is moved with SetWindowPos. The
        /// Screen API and SetWindowPos both use the calling thread's pixel coordinate
        /// space, so the rectangle is correct at any scaling and in any awareness
        /// mode. WPF then maximizes the window on the monitor it now occupies, and
        /// handles any DPI change itself.
        /// </summary>
        private static void LockWindowToScreen(Window window, WinFormsScreen screen)
        {
            var workingArea = screen.WorkingArea;

            // Restore first so WPF uses the requested monitor when Maximize is
            // applied. CanMinimize keeps each application window assigned to its
            // display until the user intentionally uses Screen Swap.
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowState = WindowState.Normal;

            // Manual must be set before the handle is created. WPF applies the
            // startup location while creating the handle, and any other value
            // would re-center the window after it has been moved.
            window.WindowStartupLocation = WindowStartupLocation.Manual;

            // Both windows are placed during startup, before they are shown.
            // EnsureHandle creates the native window without showing it, so it
            // can be positioned now and then appears maximized on this monitor.
            IntPtr handle = new WindowInteropHelper(window).EnsureHandle();

            bool moved = handle != IntPtr.Zero &&
                         SetWindowPos(
                             handle,
                             IntPtr.Zero,
                             workingArea.Left,
                             workingArea.Top,
                             Math.Max(1, workingArea.Width),
                             Math.Max(1, workingArea.Height),
                             SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);

            if (!moved)
            {
                // Read the error code before building the message. A "global::"
                // qualifier cannot go inside an interpolation hole, because the
                // compiler treats its colon as the start of a format specifier.
                int win32Error =
                    global::System.Runtime.InteropServices.Marshal.GetLastWin32Error();

                Debug.WriteLine(
                    "Could not move the window to the requested monitor. " +
                    $"Win32 error: {win32Error}");
            }

            window.WindowState = WindowState.Maximized;
            window.ResizeMode = ResizeMode.CanMinimize;
        }

        internal static string? PromptForAcqFilePath()
        {
            Views.RecordingBrowserWindow browser = new Views.RecordingBrowserWindow();
            return browser.ShowDialog() == true
                ? browser.SelectedAcqPath
                : null;
        }

        private void CloseAfterStartup()
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(Close));
        }

        private void OnMainWindowContentRendered(object? sender, EventArgs e)
        {
            ContentRendered -= OnMainWindowContentRendered;

            if (startupCompletionStarted || startupIsClosing)
                return;

            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(CompleteStartupAndShowReviewDialog));
        }

        private void OnStartupVideoWindowContentRendered(object? sender, EventArgs e)
        {
            if (sender is Window renderedWindow)
                renderedWindow.ContentRendered -= OnStartupVideoWindowContentRendered;

            startupVideoWindowReady?.TrySetResult(true);
        }

        private void OnStartupVideoWindowClosed(object? sender, EventArgs e)
        {
            if (sender is Window closedWindow)
            {
                closedWindow.ContentRendered -= OnStartupVideoWindowContentRendered;
                closedWindow.Closed -= OnStartupVideoWindowClosed;
            }

            TaskCompletionSource<bool>? videoReady = startupVideoWindowReady;

            if (videoReady == null || videoReady.Task.IsCompleted)
                return;

            if (startupIsClosing)
            {
                videoReady.TrySetCanceled();
                return;
            }

            videoReady.TrySetException(new InvalidOperationException(
                "The video window closed before its first frame was ready."));
        }

        private async void CompleteStartupAndShowReviewDialog()
        {
            if (startupCompletionStarted || startupIsClosing)
                return;

            startupCompletionStarted = true;
            Views.StartupLoadingController? loading = startupLoadingController;
            Exception? startupError = null;

            try
            {
                TaskCompletionSource<bool>? videoReady = startupVideoWindowReady;

                if (videoReady != null)
                    await videoReady.Task;

                if (videoWindow == null || !videoWindow.IsVisible)
                {
                    throw new InvalidOperationException(
                        "The video window closed before startup completed.");
                }

                if (startupIsClosing)
                    return;

                // The first ChannelData snapshot is already applied by Initialize.
                // Yield at idle priority so WPF can finish data binding and the EEG
                // control's first OnRender pass before either real window is revealed.
                await Dispatcher.InvokeAsync(
                    () => { },
                    DispatcherPriority.ContextIdle);

                if (startupIsClosing)
                    return;

                loading?.Report("Finalizing application windows...", 99);

                if (loading != null)
                    await loading.CompleteAndCloseAsync();

                if (videoWindow == null || !videoWindow.IsVisible)
                {
                    throw new InvalidOperationException(
                        "The video window closed before startup completed.");
                }
            }
            catch (OperationCanceledException) when (startupIsClosing)
            {
                return;
            }
            catch (Exception ex)
            {
                startupError = ex;
            }
            finally
            {
                if (videoWindow != null)
                    videoWindow.Closed -= OnStartupVideoWindowClosed;

                startupLoadingController = null;
                startupVideoWindowReady = null;
                loading?.Dispose();
            }

            if (startupIsClosing)
                return;

            if (startupError != null &&
                WpfApplication.Current is global::SzMVC.App app)
            {
                // Do not reveal a half-prepared workspace. App closes both windows
                // and shows the recording browser again with this error.
                app.ReturnToRecordingBrowser(
                    this,
                    $"The application could not finish preparing the display.\n\n{startupError.Message}");
                return;
            }

            if (videoWindow?.IsVisible == true)
            {
                videoWindow.ShowInTaskbar = true;
                videoWindow.Opacity = 1;
            }

            ShowInTaskbar = true;
            Opacity = 1;

            Activate();

            if (startupError != null)
            {
                WpfMessageBox.Show(
                    this,
                    $"The application could not finish preparing the display.\n\n{startupError.Message}",
                    "Startup Error",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Error);
                return;
            }

            ShowReviewStartupDialogOnce();
            StartVideoTimelineAudit();
        }

        /// <summary>
        /// Warms and audits video timelines only after the application is fully
        /// visible and the startup review dialog has closed. Awaiting the probe
        /// sweep keeps the dispatcher free while ffprobe processes run.
        /// </summary>
        private async void StartVideoTimelineAudit()
        {
            MainWindowViewModel? vm = mainViewModel;

            if (vm == null || startupIsClosing)
                return;

            try
            {
                string warning = await vm.AuditVideoTimelinesAfterStartupAsync();

                if (startupIsClosing || string.IsNullOrWhiteSpace(warning))
                    return;

                WpfMessageBox.Show(
                    this,
                    warning,
                    "EEG/Video Timing Warning",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                // The ViewModel converts expected probe/tool failures to a user
                // warning. This guard prevents an unexpected audit failure from
                // affecting EEG review after startup has already succeeded.
                Debug.WriteLine($"Unexpected background video audit failure: {ex}");
            }
        }

        private void ShowReviewStartupDialogOnce()
        {
            if (reviewStartupDialogShown)
                return;

            reviewStartupDialogShown = true;

            if (reviewSessionService == null || mainViewModel == null)
                return;

            ReviewSessionState? preloadedState = startupReviewSessionState;
            startupReviewSessionState = null;

            if (!string.IsNullOrWhiteSpace(startupReviewSessionWarning))
            {
                WpfMessageBox.Show(
                    this,
                    startupReviewSessionWarning,
                    "Review Settings Warning",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Warning);
                startupReviewSessionWarning = string.Empty;
            }

            ReviewStartupChoice choice = ShowReviewStartupDialog(
                reviewSessionService,
                mainViewModel.RecordingDurationSeconds,
                preloadedState);

            currentReviewerInitials = choice.State.Initials;
            mainViewModel.SetReviewProgressEnabled(choice.State.IsReviewing);

            // The completion checkbox is based only on the saved Complete value.
            // Choosing Start From Beginning changes the timeline position only.
            mainViewModel.SetReviewCompletionStatus(choice.IsCompletedFromSettings || choice.State.IsCompleted);

            if (choice.ShouldResume)
            {
                mainViewModel.JumpToReviewProgress(choice.State.CompletePercent);
            }
            else
            {
                mainViewModel.SliderValue = 0;
            }
        }

        private ReviewStartupChoice ShowReviewStartupDialog(
            ReviewSessionService sessionService,
            int durationSeconds,
            ReviewSessionState? preloadedState = null)
        {
            ReviewSessionState previousState;

            try
            {
                previousState = preloadedState ?? sessionService.Load(durationSeconds);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not load review session settings: {ex}");
                previousState = CreateFallbackReviewSessionState(sessionService);

                WpfMessageBox.Show(
                    this,
                    "The review settings file could not be read. The recording will " +
                    $"remain open with blank review status.\n\n{ex.Message}",
                    "Review Settings Warning",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Warning);
            }
            ReviewSessionState savedState = previousState;
            bool shouldResume = true;
            bool isCompletedFromSettings = previousState.IsCompleted;

            global::System.Windows.Media.SolidColorBrush MakeBrush(byte red, byte green, byte blue)
            {
                var brush = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(red, green, blue));
                brush.Freeze();
                return brush;
            }

            string GetUnitText(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return "Unit";

                int searchStart = 0;

                while (searchStart < path.Length)
                {
                    int unitIndex = path.IndexOf("UNIT", searchStart, StringComparison.OrdinalIgnoreCase);
                    if (unitIndex < 0)
                        break;

                    int numberStart = unitIndex + 4;
                    while (numberStart < path.Length &&
                           (path[numberStart] == '-' ||
                            path[numberStart] == '_' ||
                            char.IsWhiteSpace(path[numberStart])))
                    {
                        numberStart++;
                    }

                    int numberEnd = numberStart;
                    while (numberEnd < path.Length && char.IsDigit(path[numberEnd]))
                        numberEnd++;

                    if (numberEnd > numberStart)
                        return $"Unit {path.Substring(numberStart, numberEnd - numberStart)}";

                    searchStart = unitIndex + 4;
                }

                return "Unit";
            }

            WpfControls.ControlTemplate CreateRoundedButtonTemplate(
                double cornerRadius,
                global::System.Windows.Media.Brush hoverBackground,
                global::System.Windows.Media.Brush pressedBackground)
            {
                var borderFactory = new FrameworkElementFactory(typeof(WpfControls.Border));
                borderFactory.SetValue(
                    WpfControls.Border.BackgroundProperty,
                    new TemplateBindingExtension(WpfControls.Control.BackgroundProperty));
                borderFactory.SetValue(
                    WpfControls.Border.BorderBrushProperty,
                    new TemplateBindingExtension(WpfControls.Control.BorderBrushProperty));
                borderFactory.SetValue(
                    WpfControls.Border.BorderThicknessProperty,
                    new TemplateBindingExtension(WpfControls.Control.BorderThicknessProperty));
                borderFactory.SetValue(
                    WpfControls.Border.PaddingProperty,
                    new TemplateBindingExtension(WpfControls.Control.PaddingProperty));
                borderFactory.SetValue(
                    WpfControls.Border.CornerRadiusProperty,
                    new CornerRadius(cornerRadius));
                borderFactory.SetValue(WpfControls.Border.SnapsToDevicePixelsProperty, true);

                var contentFactory = new FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.HorizontalAlignmentProperty,
                    WpfHorizontalAlignment.Center);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.VerticalAlignmentProperty,
                    VerticalAlignment.Center);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.RecognizesAccessKeyProperty,
                    true);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.ContentSourceProperty,
                    "Content");
                borderFactory.AppendChild(contentFactory);

                var template = new WpfControls.ControlTemplate(typeof(WpfControls.Button))
                {
                    VisualTree = borderFactory
                };

                var hoverTrigger = new Trigger
                {
                    Property = WpfControls.Button.IsMouseOverProperty,
                    Value = true
                };
                hoverTrigger.Setters.Add(new Setter(
                    WpfControls.Button.BackgroundProperty,
                    hoverBackground));
                template.Triggers.Add(hoverTrigger);

                var pressedTrigger = new Trigger
                {
                    Property = WpfControls.Button.IsPressedProperty,
                    Value = true
                };
                pressedTrigger.Setters.Add(new Setter(
                    WpfControls.Button.BackgroundProperty,
                    pressedBackground));
                template.Triggers.Add(pressedTrigger);

                var disabledTrigger = new Trigger
                {
                    Property = WpfControls.Button.IsEnabledProperty,
                    Value = false
                };
                disabledTrigger.Setters.Add(new Setter(
                    WpfControls.Button.OpacityProperty,
                    0.45));
                template.Triggers.Add(disabledTrigger);

                return template;
            }

            WpfControls.Button CreateDialogButton(
                object content,
                double width,
                global::System.Windows.Media.Brush background,
                global::System.Windows.Media.Brush hoverBackground,
                global::System.Windows.Media.Brush pressedBackground,
                global::System.Windows.Media.Brush foreground,
                global::System.Windows.Media.Brush borderBrush)
            {
                return new WpfControls.Button
                {
                    Content = content,
                    Width = width,
                    Height = 36,
                    Padding = new Thickness(14, 0, 14, 0),
                    Background = background,
                    Foreground = foreground,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    FontFamily = new global::System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Cursor = WpfInput.Cursors.Hand,
                    Template = CreateRoundedButtonTemplate(
                        8,
                        hoverBackground,
                        pressedBackground)
                };
            }

            WpfControls.Border CreateBadge(
                string text,
                global::System.Windows.Media.Brush background,
                global::System.Windows.Media.Brush borderBrush,
                global::System.Windows.Media.Brush foreground,
                bool showDot = false)
            {
                var content = new WpfControls.StackPanel
                {
                    Orientation = WpfControls.Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };

                if (showDot)
                {
                    content.Children.Add(new global::System.Windows.Shapes.Ellipse
                    {
                        Width = 6,
                        Height = 6,
                        Margin = new Thickness(0, 0, 6, 0),
                        Fill = foreground,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                content.Children.Add(new WpfControls.TextBlock
                {
                    Text = text,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = foreground,
                    VerticalAlignment = VerticalAlignment.Center
                });

                return new WpfControls.Border
                {
                    Height = 27,
                    Padding = new Thickness(10, 0, 10, 0),
                    Background = background,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = content,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            WpfControls.TextBlock CreateValueText(string text)
            {
                return new WpfControls.TextBlock
                {
                    Text = text,
                    Margin = new Thickness(12, 0, 0, 0),
                    FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = MakeBrush(220, 228, 238),
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            WpfControls.Border CreateStatusRow(
                string icon,
                string label,
                FrameworkElement valueElement,
                global::System.Windows.Media.Brush rowBackground,
                global::System.Windows.Media.Brush borderBrush,
                global::System.Windows.Media.Brush secondaryText,
                global::System.Windows.Media.Brush mutedText)
            {
                var rowGrid = new WpfControls.Grid
                {
                    Margin = new Thickness(13, 0, 13, 0)
                };
                rowGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
                {
                    Width = GridLength.Auto
                });
                rowGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star)
                });
                rowGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
                {
                    Width = GridLength.Auto
                });

                var iconText = new WpfControls.TextBlock
                {
                    Text = icon,
                    Width = 16,
                    Margin = new Thickness(0, 0, 7, 0),
                    FontFamily = icon == "•"
                        ? new global::System.Windows.Media.FontFamily("Segoe UI")
                        : new global::System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                    FontSize = icon == "•" ? 16 : 13,
                    Foreground = mutedText,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                WpfControls.Grid.SetColumn(iconText, 0);
                rowGrid.Children.Add(iconText);

                var labelText = new WpfControls.TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    Foreground = secondaryText,
                    VerticalAlignment = VerticalAlignment.Center
                };
                WpfControls.Grid.SetColumn(labelText, 1);
                rowGrid.Children.Add(labelText);

                valueElement.VerticalAlignment = VerticalAlignment.Center;
                WpfControls.Grid.SetColumn(valueElement, 2);
                rowGrid.Children.Add(valueElement);

                return new WpfControls.Border
                {
                    Background = rowBackground,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Child = rowGrid
                };
            }

            global::System.Windows.Media.SolidColorBrush windowBackground = MakeBrush(8, 17, 31);
            global::System.Windows.Media.SolidColorBrush headerBackground = MakeBrush(8, 19, 33);
            global::System.Windows.Media.SolidColorBrush footerBackground = MakeBrush(6, 13, 23);
            global::System.Windows.Media.SolidColorBrush panelBackground = MakeBrush(13, 26, 44);
            global::System.Windows.Media.SolidColorBrush rowBackground = MakeBrush(12, 24, 41);
            global::System.Windows.Media.SolidColorBrush insetBackground = MakeBrush(6, 13, 24);
            global::System.Windows.Media.SolidColorBrush border = MakeBrush(22, 40, 61);
            global::System.Windows.Media.SolidColorBrush borderLight = MakeBrush(31, 56, 84);
            global::System.Windows.Media.SolidColorBrush primaryText = MakeBrush(248, 250, 252);
            global::System.Windows.Media.SolidColorBrush secondaryText = MakeBrush(148, 163, 184);
            global::System.Windows.Media.SolidColorBrush mutedText = MakeBrush(100, 116, 139);
            global::System.Windows.Media.SolidColorBrush accent = MakeBrush(34, 211, 238);
            global::System.Windows.Media.SolidColorBrush accentBackground = MakeBrush(7, 51, 68);
            global::System.Windows.Media.SolidColorBrush accentBorder = MakeBrush(14, 116, 144);
            global::System.Windows.Media.SolidColorBrush success = MakeBrush(52, 211, 153);
            global::System.Windows.Media.SolidColorBrush successBackground = MakeBrush(5, 46, 43);
            global::System.Windows.Media.SolidColorBrush successBorder = MakeBrush(8, 127, 91);
            global::System.Windows.Media.SolidColorBrush warning = MakeBrush(251, 191, 36);
            global::System.Windows.Media.SolidColorBrush warningBackground = MakeBrush(58, 40, 5);
            global::System.Windows.Media.SolidColorBrush warningBorder = MakeBrush(138, 93, 8);
            global::System.Windows.Media.SolidColorBrush neutralBackground = MakeBrush(23, 35, 55);
            global::System.Windows.Media.SolidColorBrush neutralBorder = MakeBrush(51, 65, 85);
            global::System.Windows.Media.SolidColorBrush secondaryButtonHover = MakeBrush(34, 50, 73);
            global::System.Windows.Media.SolidColorBrush secondaryButtonPressed = MakeBrush(17, 28, 45);
            global::System.Windows.Media.SolidColorBrush primaryButton = MakeBrush(8, 145, 178);
            global::System.Windows.Media.SolidColorBrush primaryButtonHover = MakeBrush(6, 182, 212);
            global::System.Windows.Media.SolidColorBrush primaryButtonPressed = MakeBrush(14, 116, 144);

            Window dialog = new Window
            {
                Title = "File Review Status",
                Width = 968,
                Height = 411,
                SizeToContent = SizeToContent.Manual,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = global::System.Windows.Media.Brushes.Transparent,
                FontFamily = new global::System.Windows.Media.FontFamily("Segoe UI"),
                Foreground = primaryText,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            // Do not set Owner on the startup review dialog. Showing it after
            // ContentRendered already guarantees the main application appears
            // first, and omitting Owner completely avoids the WPF exception:
            // "Cannot set Owner property to a Window that has not been shown previously."

            var root = new WpfControls.Grid();
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(62)
            });
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(1, GridUnitType.Star)
            });
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(64)
            });

            var header = new WpfControls.Grid
            {
                Background = headerBackground
            };
            header.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ChangedButton != WpfInput.MouseButton.Left)
                    return;

                try
                {
                    dialog.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // The mouse can be released before WPF begins dragging.
                }
            };
            WpfControls.Grid.SetRow(header, 0);
            root.Children.Add(header);

            var headerAccentBrush = new global::System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new global::System.Windows.Point(0, 0),
                EndPoint = new global::System.Windows.Point(1, 0)
            };
            headerAccentBrush.GradientStops.Add(new global::System.Windows.Media.GradientStop(
                global::System.Windows.Media.Colors.Transparent,
                0));
            headerAccentBrush.GradientStops.Add(new global::System.Windows.Media.GradientStop(
                global::System.Windows.Media.Color.FromArgb(110, 34, 211, 238),
                0.5));
            headerAccentBrush.GradientStops.Add(new global::System.Windows.Media.GradientStop(
                global::System.Windows.Media.Colors.Transparent,
                1));

            var headerAccent = new WpfControls.Border
            {
                Height = 2,
                VerticalAlignment = VerticalAlignment.Top,
                Background = headerAccentBrush
            };
            header.Children.Add(headerAccent);

            var headerLayout = new WpfControls.Grid
            {
                Margin = new Thickness(18, 0, 14, 0)
            };
            headerLayout.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            headerLayout.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            headerLayout.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            headerLayout.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            header.Children.Add(headerLayout);

            var documentIcon = new WpfControls.Border
            {
                Width = 34,
                Height = 34,
                Margin = new Thickness(0, 0, 13, 0),
                Background = accentBackground,
                BorderBrush = accentBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new WpfControls.TextBlock
                {
                    Text = "\uE8A5",
                    FontFamily = new global::System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                    FontSize = 16,
                    Foreground = accent,
                    HorizontalAlignment = WpfHorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            WpfControls.Grid.SetColumn(documentIcon, 0);
            headerLayout.Children.Add(documentIcon);

            var headerTitle = new WpfControls.TextBlock
            {
                Text = "File Review Status",
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Foreground = primaryText,
                VerticalAlignment = VerticalAlignment.Center
            };
            WpfControls.Grid.SetColumn(headerTitle, 1);
            headerLayout.Children.Add(headerTitle);

            string completionText = previousState.IsCompleted
                ? $"Completed {previousState.CompletePercent:0.###}%"
                : $"Not Completed {previousState.CompletePercent:0.###}%";
            WpfControls.Border completionBadge = CreateBadge(
                completionText,
                previousState.IsCompleted ? successBackground : warningBackground,
                previousState.IsCompleted ? successBorder : warningBorder,
                previousState.IsCompleted ? success : warning,
                showDot: true);
            completionBadge.Margin = new Thickness(0, 0, 14, 0);
            WpfControls.Grid.SetColumn(completionBadge, 2);
            headerLayout.Children.Add(completionBadge);

            WpfControls.Button closeButton = CreateDialogButton(
                new WpfControls.TextBlock
                {
                    Text = "\uE711",
                    FontFamily = new global::System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                    FontSize = 13
                },
                30,
                global::System.Windows.Media.Brushes.Transparent,
                neutralBackground,
                secondaryButtonPressed,
                mutedText,
                global::System.Windows.Media.Brushes.Transparent);
            closeButton.Height = 30;
            closeButton.Padding = new Thickness(0);
            closeButton.ToolTip = "Close";
            closeButton.Click += (_, __) => dialog.Close();
            WpfControls.Grid.SetColumn(closeButton, 3);
            headerLayout.Children.Add(closeButton);

            header.Children.Add(new WpfControls.Border
            {
                Height = 1,
                Background = border,
                VerticalAlignment = VerticalAlignment.Bottom
            });

            var body = new WpfControls.Grid
            {
                Margin = new Thickness(18, 24, 18, 24)
            };
            body.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            body.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(20)
            });
            body.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            WpfControls.Grid.SetRow(body, 1);
            root.Children.Add(body);

            var filePanel = new WpfControls.Border
            {
                Padding = new Thickness(21, 18, 21, 18),
                Background = panelBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12)
            };
            WpfControls.Grid.SetColumn(filePanel, 0);
            body.Children.Add(filePanel);

            var filePanelGrid = new WpfControls.Grid();
            filePanelGrid.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = GridLength.Auto
            });
            filePanelGrid.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(1)
            });
            filePanelGrid.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(1, GridUnitType.Star)
            });
            filePanel.Child = filePanelGrid;

            var fileTitleGrid = new WpfControls.Grid
            {
                Margin = new Thickness(0, 0, 0, 17)
            };
            fileTitleGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            fileTitleGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            WpfControls.Grid.SetRow(fileTitleGrid, 0);
            filePanelGrid.Children.Add(fileTitleGrid);

            var fileNamePanel = new WpfControls.Grid();
            fileNamePanel.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            fileNamePanel.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            fileNamePanel.Children.Add(new WpfControls.TextBlock
            {
                Text = "#",
                Margin = new Thickness(0, 0, 9, 0),
                FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                FontSize = 23,
                FontWeight = FontWeights.Bold,
                Foreground = accent,
                VerticalAlignment = VerticalAlignment.Center
            });
            var fileNameText = new WpfControls.TextBlock
            {
                Text = previousState.FileName,
                FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                Foreground = primaryText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            WpfControls.Grid.SetColumn(fileNameText, 1);
            fileNamePanel.Children.Add(fileNameText);
            WpfControls.Grid.SetColumn(fileNamePanel, 0);
            fileTitleGrid.Children.Add(fileNamePanel);

            WpfControls.Border unitBadge = CreateBadge(
                GetUnitText(previousState.SettingsPath),
                accentBackground,
                accentBorder,
                accent);
            unitBadge.Height = 28;
            unitBadge.Margin = new Thickness(12, 0, 0, 0);
            WpfControls.Grid.SetColumn(unitBadge, 1);
            fileTitleGrid.Children.Add(unitBadge);

            var filePanelDivider = new WpfControls.Border
            {
                Height = 1,
                Background = border
            };
            WpfControls.Grid.SetRow(filePanelDivider, 1);
            filePanelGrid.Children.Add(filePanelDivider);

            var settingsArea = new WpfControls.Grid
            {
                Margin = new Thickness(0, 15, 0, 0)
            };
            settingsArea.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = GridLength.Auto
            });
            settingsArea.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(10)
            });
            settingsArea.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(44)
            });
            WpfControls.Grid.SetRow(settingsArea, 2);
            filePanelGrid.Children.Add(settingsArea);

            var settingsHeader = new WpfControls.Grid();
            settingsHeader.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            settingsHeader.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            WpfControls.Grid.SetRow(settingsHeader, 0);
            settingsArea.Children.Add(settingsHeader);

            var settingsLabel = new WpfControls.StackPanel
            {
                Orientation = WpfControls.Orientation.Horizontal
            };
            settingsLabel.Children.Add(new WpfControls.TextBlock
            {
                Text = "\uE8B7",
                Margin = new Thickness(0, 0, 7, 0),
                FontFamily = new global::System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                FontSize = 13,
                Foreground = accent,
                VerticalAlignment = VerticalAlignment.Center
            });
            settingsLabel.Children.Add(new WpfControls.TextBlock
            {
                Text = "Settings File Path",
                FontSize = 12,
                Foreground = secondaryText,
                VerticalAlignment = VerticalAlignment.Center
            });
            WpfControls.Grid.SetColumn(settingsLabel, 0);
            settingsHeader.Children.Add(settingsLabel);

            bool settingsFileExists = previousState.SettingsFileExists;
            var settingsVerifiedText = new WpfControls.TextBlock
            {
                Text = settingsFileExists ? "✓ File Verified" : "File Not Found",
                FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = settingsFileExists ? success : warning,
                VerticalAlignment = VerticalAlignment.Center
            };
            WpfControls.Grid.SetColumn(settingsVerifiedText, 1);
            settingsHeader.Children.Add(settingsVerifiedText);

            var settingsPathBorder = new WpfControls.Border
            {
                Height = 44,
                Padding = new Thickness(12, 0, 12, 0),
                Background = insetBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Child = new WpfControls.TextBlock
                {
                    Text = previousState.SettingsPath,
                    FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 11,
                    Foreground = MakeBrush(203, 213, 225),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = previousState.SettingsPath,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            WpfControls.Grid.SetRow(settingsPathBorder, 2);
            settingsArea.Children.Add(settingsPathBorder);

            var statusGrid = new WpfControls.Grid();
            for (int rowIndex = 0; rowIndex < 7; rowIndex++)
            {
                statusGrid.RowDefinitions.Add(new WpfControls.RowDefinition
                {
                    Height = rowIndex % 2 == 0
                        ? new GridLength(1, GridUnitType.Star)
                        : new GridLength(9)
                });
            }
            WpfControls.Grid.SetColumn(statusGrid, 2);
            body.Children.Add(statusGrid);

            WpfControls.Border openedBadge = CreateBadge(
                previousState.HasEverBeenOpened ? "✓ Yes" : "No",
                previousState.HasEverBeenOpened ? accentBackground : neutralBackground,
                previousState.HasEverBeenOpened ? accentBorder : neutralBorder,
                previousState.HasEverBeenOpened ? accent : secondaryText);
            openedBadge.Height = 24;
            WpfControls.Border openedRow = CreateStatusRow(
                "•",
                "Previously Opened",
                openedBadge,
                rowBackground,
                border,
                secondaryText,
                mutedText);
            WpfControls.Grid.SetRow(openedRow, 0);
            statusGrid.Children.Add(openedRow);

            WpfControls.Border lastOpenRow = CreateStatusRow(
                "\uE823",
                "Last Open",
                CreateValueText(EmptyText(previousState.LastOpenText)),
                rowBackground,
                border,
                secondaryText,
                mutedText);
            WpfControls.Grid.SetRow(lastOpenRow, 2);
            statusGrid.Children.Add(lastOpenRow);

            WpfControls.Border lastReviewedRow = CreateStatusRow(
                "\uE787",
                "Last Reviewed",
                CreateValueText(EmptyText(previousState.LastReviewedText)),
                rowBackground,
                border,
                secondaryText,
                mutedText);
            WpfControls.Grid.SetRow(lastReviewedRow, 4);
            statusGrid.Children.Add(lastReviewedRow);

            WpfControls.Border reviewerBadge = CreateBadge(
                EmptyText(previousState.Initials),
                neutralBackground,
                neutralBorder,
                accent);
            reviewerBadge.Height = 24;
            WpfControls.Border previousReviewerRow = CreateStatusRow(
                "\uE77B",
                "Previous Reviewer",
                reviewerBadge,
                rowBackground,
                border,
                secondaryText,
                mutedText);
            WpfControls.Grid.SetRow(previousReviewerRow, 6);
            statusGrid.Children.Add(previousReviewerRow);

            var footer = new WpfControls.Border
            {
                Background = footerBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(0, 1, 0, 0)
            };
            WpfControls.Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            var footerGrid = new WpfControls.Grid
            {
                Margin = new Thickness(18, 0, 18, 0)
            };
            footerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            footerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(20)
            });
            footerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            footerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            footerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            footer.Child = footerGrid;

            var initialsPanel = new WpfControls.StackPanel
            {
                Orientation = WpfControls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            initialsPanel.Children.Add(new WpfControls.TextBlock
            {
                Text = "INITIALS",
                Margin = new Thickness(0, 0, 12, 0),
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = MakeBrush(199, 209, 222),
                VerticalAlignment = VerticalAlignment.Center
            });

            WpfControls.TextBox initialsTextBox = new WpfControls.TextBox
            {
                Padding = new Thickness(12, 5, 12, 5),
                Text = string.Empty,
                CharacterCasing = WpfControls.CharacterCasing.Upper,
                Background = global::System.Windows.Media.Brushes.Transparent,
                Foreground = MakeBrush(15, 23, 42),
                BorderThickness = new Thickness(0),
                FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                VerticalContentAlignment = VerticalAlignment.Center
            };

            var initialsInputGrid = new WpfControls.Grid();
            initialsInputGrid.Children.Add(initialsTextBox);

            var initialsPlaceholder = new WpfControls.TextBlock
            {
                Text = "INITIALS",
                Margin = new Thickness(12, 0, 0, 0),
                FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = mutedText,
                IsHitTestVisible = false,
                Visibility = string.IsNullOrEmpty(initialsTextBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Center
            };
            initialsTextBox.TextChanged += (_, __) =>
            {
                initialsPlaceholder.Visibility = string.IsNullOrEmpty(initialsTextBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            };
            initialsInputGrid.Children.Add(initialsPlaceholder);

            var initialsInputBorder = new WpfControls.Border
            {
                Width = 133,
                Height = 36,
                Background = primaryText,
                BorderBrush = MakeBrush(168, 179, 194),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Child = initialsInputGrid
            };
            initialsPanel.Children.Add(initialsInputBorder);
            WpfControls.Grid.SetColumn(initialsPanel, 0);
            footerGrid.Children.Add(initialsPanel);

            WpfControls.CheckBox reviewingCheckBox = new WpfControls.CheckBox
            {
                Content = "Reviewing",
                // Reviewing is always opt-in for the current session. Leaving
                // this unchecked preserves the Complete value in settings, but
                // it never disables seizure capture or seizure-file saving.
                IsChecked = false,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = MakeBrush(215, 222, 232),
                Cursor = WpfInput.Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center
            };
            WpfControls.Grid.SetColumn(reviewingCheckBox, 2);
            footerGrid.Children.Add(reviewingCheckBox);

            WpfControls.StackPanel buttonPanel = new WpfControls.StackPanel
            {
                Orientation = WpfControls.Orientation.Horizontal,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            WpfControls.Grid.SetColumn(buttonPanel, 4);
            footerGrid.Children.Add(buttonPanel);

            WpfControls.Button startFromBeginningButton = CreateDialogButton(
                "Start From Beginning",
                164,
                neutralBackground,
                secondaryButtonHover,
                secondaryButtonPressed,
                MakeBrush(203, 213, 225),
                neutralBorder);
            startFromBeginningButton.Margin = new Thickness(0, 0, 12, 0);

            void TryMarkOpened(bool resume)
            {
                try
                {
                    // A blank box means "keep the saved reviewer", not "erase
                    // the reviewer". ReviewSessionService also preserves blank
                    // initials, but resolving it here makes the dialog contract
                    // explicit and keeps currentReviewerInitials populated.
                    string reviewerInitials = string.IsNullOrWhiteSpace(initialsTextBox.Text)
                        ? previousState.Initials
                        : initialsTextBox.Text;

                    savedState = sessionService.MarkOpened(
                        reviewerInitials,
                        reviewingCheckBox.IsChecked == true,
                        durationSeconds);

                    shouldResume = resume;
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Could not save review-open settings: {ex}");
                    WpfMessageBox.Show(
                        dialog,
                        "The review settings could not be saved. The file may be " +
                        $"open in another program.\n\n{ex.Message}",
                        "Review Settings Error",
                        WpfMessageBoxButton.OK,
                        WpfMessageBoxImage.Warning);
                }
            }

            startFromBeginningButton.Click += (_, __) =>
            {
                TryMarkOpened(resume: false);
            };

            WpfControls.Button resumeButton = CreateDialogButton(
                "Resume",
                100,
                primaryButton,
                primaryButtonHover,
                primaryButtonPressed,
                global::System.Windows.Media.Brushes.White,
                accent);
            resumeButton.IsDefault = true;

            resumeButton.Click += (_, __) =>
            {
                TryMarkOpened(resume: true);
            };

            buttonPanel.Children.Add(startFromBeginningButton);
            buttonPanel.Children.Add(resumeButton);

            var dialogBorder = new WpfControls.Border
            {
                Margin = new Thickness(8),
                Background = windowBackground,
                BorderBrush = borderLight,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(15),
                Child = root,
                Effect = new global::System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = global::System.Windows.Media.Color.FromRgb(2, 8, 23),
                    BlurRadius = 28,
                    ShadowDepth = 8,
                    Opacity = 0.85
                }
            };

            dialog.Content = dialogBorder;

            bool accepted = dialog.ShowDialog() == true;

            if (!accepted)
            {
                try
                {
                    savedState = sessionService.MarkOpened(
                        previousState.Initials,
                        false,
                        durationSeconds);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Could not save review-close settings: {ex}");
                    savedState = previousState;

                    WpfMessageBox.Show(
                        this,
                        "The review settings could not be updated, but the recording " +
                        $"will remain open.\n\n{ex.Message}",
                        "Review Settings Warning",
                        WpfMessageBoxButton.OK,
                        WpfMessageBoxImage.Warning);
                }

                shouldResume = true;
            }

            return new ReviewStartupChoice(savedState, shouldResume, isCompletedFromSettings);
        }

        private static ReviewSessionState CreateFallbackReviewSessionState(
            ReviewSessionService sessionService)
        {
            string settingsPath = sessionService.SettingsPath;
            string fileName = Path.GetFileNameWithoutExtension(settingsPath);

            if (fileName.EndsWith("_Settings", StringComparison.OrdinalIgnoreCase))
                fileName = fileName.Substring(0, fileName.Length - "_Settings".Length);

            return new ReviewSessionState
            {
                FileName = fileName,
                SettingsPath = settingsPath,
                SettingsFileExists = false
            };
        }

        private void OnReviewCompletionReached(int currentSecond, int durationSeconds)
        {
            if (reviewSessionService == null || mainViewModel == null)
                return;

            if (!mainViewModel.IsReviewProgressEnabled)
                return;

            try
            {
                ReviewSessionState savedState = reviewSessionService.MarkCompleted(
                    currentReviewerInitials,
                    currentSecond,
                    durationSeconds);

                currentReviewerInitials = savedState.Initials;
                mainViewModel.SetReviewCompletionStatus(savedState.IsCompleted);
                reviewCompletionErrorShown = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not mark review complete: {ex}");

                // Allow the next timer tick to retry after the file is unlocked.
                mainViewModel.SetReviewCompletionStatus(false);

                if (reviewCompletionErrorShown)
                    return;

                reviewCompletionErrorShown = true;
                WpfMessageBox.Show(
                    this,
                    "The recording remains open, but review completion could not " +
                    $"be saved. Close the settings file in other programs and playback will retry.\n\n{ex.Message}",
                    "Review Settings Warning",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Warning);
            }
        }

        private void OnMainWindowClosing(object? sender, CancelEventArgs e)
        {
            if (mainViewModel?.IsSaving == true)
            {
                e.Cancel = true;

                WpfMessageBox.Show(
                    this,
                    "A seizure is still being saved. Wait for the DAT and video export to finish before closing the application.",
                    "Seizure Save in Progress",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Information);

                return;
            }

            startupIsClosing = true;
            startupVideoWindowReady?.TrySetCanceled();
            startupReviewSessionState = null;

            if (videoWindow != null)
            {
                videoWindow.ContentRendered -= OnStartupVideoWindowContentRendered;
                videoWindow.Closed -= OnStartupVideoWindowClosed;
            }

            startupLoadingController?.Dispose();
            startupLoadingController = null;

            hotkeyHelpWindow?.Close();
            hotkeyHelpWindow = null;

            if (videoViewModel != null)
                videoViewModel.ScreenSwapRequested -= OnScreenSwapRequested;

            if (reviewSessionService == null || mainViewModel == null)
                return;

            int durationSeconds = mainViewModel.RecordingDurationSeconds;

            if (durationSeconds <= 0)
                return;

            if (!mainViewModel.IsReviewProgressEnabled)
                return;

            try
            {
                ReviewSessionState savedState = reviewSessionService.MarkProgress(
                    currentReviewerInitials,
                    mainViewModel.CurrentReviewSecond,
                    durationSeconds);

                currentReviewerInitials = savedState.Initials;
                mainViewModel.SetReviewCompletionStatus(savedState.IsCompleted);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not save review progress: {ex.Message}");
            }
        }

        private void OnMainWindowClosed(object? sender, EventArgs e)
        {
            Closed -= OnMainWindowClosed;

            // Close the video window together with the EEG window. On a normal exit
            // the application would close it anyway, but after a failed startup the
            // application keeps running and returns to the recording browser, and
            // the video window must not be left open by itself.
            Views.VideoWindow? windowToClose = videoWindow;
            videoWindow = null;

            if (windowToClose != null)
            {
                try
                {
                    windowToClose.Close();
                }
                catch (InvalidOperationException ex)
                {
                    Debug.WriteLine($"Could not close the video window: {ex.Message}");
                }
            }

            DisposeAcqReader();
        }

        private void DisposeAcqReader()
        {
            AcqReader? readerToDispose = acqReader;
            acqReader = null;

            if (readerToDispose == null)
                return;

            try
            {
                readerToDispose.Dispose();
            }
            catch (Exception ex)
            {
                // Closing must continue even if the operating system reports an
                // unexpected error while releasing the ACQ file handle.
                Debug.WriteLine($"Could not dispose the ACQ reader: {ex}");
            }
        }

        private void SavedSeizuresGrid_SelectionChanged(
            object sender,
            WpfControls.SelectionChangedEventArgs e)
        {
            if (sender is not WpfControls.DataGrid grid)
            {
                selectedSavedSeizureRows =
                    Array.Empty<MainWindowViewModel.SavedSeizureReviewRow>();
                OpenSavedSeizureButton.IsEnabled = false;
                return;
            }

            selectedSavedSeizureRows = grid.SelectedItems
                .OfType<MainWindowViewModel.SavedSeizureReviewRow>()
                .ToArray();
            OpenSavedSeizureButton.IsEnabled = selectedSavedSeizureRows.Length == 1;
        }

        private void SavedSeizuresGrid_MouseDoubleClick(
            object sender,
            WpfInput.MouseButtonEventArgs e)
        {
            if (sender is not WpfControls.DataGrid grid)
                return;

            MainWindowViewModel.SavedSeizureReviewRow[] selectedRows =
                grid.SelectedItems
                    .OfType<MainWindowViewModel.SavedSeizureReviewRow>()
                    .ToArray();

            if (selectedRows.Length == 1)
                OpenSavedSeizure(selectedRows[0]);
        }

        private void OpenSavedSeizure_Click(object sender, RoutedEventArgs e)
        {
            MainWindowViewModel.SavedSeizureReviewRow[] selectedRows =
                GetSelectedSavedSeizureRows(sender);

            if (selectedRows.Length == 1)
                OpenSavedSeizure(selectedRows[0]);
        }

        private MainWindowViewModel.SavedSeizureReviewRow[] GetSelectedSavedSeizureRows(
            object sender)
        {
            // The button Tag is bound to the DataGrid in XAML. Keeping a cached
            // selection is a fallback and also avoids relying on generated XAML fields.
            if (sender is WpfControls.Button button &&
                button.Tag is WpfControls.DataGrid grid)
            {
                return grid.SelectedItems
                    .OfType<MainWindowViewModel.SavedSeizureReviewRow>()
                    .ToArray();
            }

            return selectedSavedSeizureRows;
        }

        private void OpenSavedSeizure(MainWindowViewModel.SavedSeizureReviewRow row)
        {
            if (mainViewModel == null)
                return;

            if (mainViewModel.OpenSavedSeizure(row))
                SavedSeizuresToggle.IsChecked = false;
        }

        private void DeleteSavedSeizures_Click(object sender, RoutedEventArgs e)
        {
            if (mainViewModel == null)
                return;

            MainWindowViewModel.SavedSeizureReviewRow[] selectedRows =
                GetSelectedSavedSeizureRows(sender);

            if (selectedRows.Length == 0)
                return;

            string itemText = selectedRows.Length == 1
                ? "this saved seizure"
                : $"these {selectedRows.Length} saved seizures";

            WpfMessageBoxResult confirmation = WpfMessageBox.Show(
                this,
                $"Permanently delete {itemText}?\n\n" +
                "This removes the row from the seizure summary file and deletes " +
                "the associated DAT and MP4 files.",
                "Delete Saved Seizures",
                WpfMessageBoxButton.YesNo,
                WpfMessageBoxImage.Warning,
                WpfMessageBoxResult.No);

            if (confirmation != WpfMessageBoxResult.Yes)
                return;

            // Release the LibVLC media object first so Windows does not keep the
            // selected MP4 file locked while it is being deleted.
            videoViewModel?.UnloadVideo();

            SeizureCaptureService.DeleteSeizuresResult result =
                mainViewModel.DeleteSavedSeizures(selectedRows);

            if (sender is WpfControls.Button button &&
                button.Tag is WpfControls.DataGrid grid)
            {
                grid.SelectedItems.Clear();
            }

            selectedSavedSeizureRows =
                Array.Empty<MainWindowViewModel.SavedSeizureReviewRow>();

            if (result.Errors.Count == 0)
            {
                WpfMessageBox.Show(
                    this,
                    result.DeletedCount == 1
                        ? "The saved seizure and its associated files were deleted."
                        : $"{result.DeletedCount} saved seizures and their associated files were deleted.",
                    "Saved Seizures",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Information);
            }
            else
            {
                WpfMessageBox.Show(
                    this,
                    $"Deleted {result.DeletedCount} of {result.RequestedCount} selected seizure(s).\n\n" +
                    string.Join(Environment.NewLine, result.Errors),
                    "Saved Seizure Deletion",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Warning);
            }
        }

        private void EegPlot_SavedSeizureDeleteRequested(
            object sender,
            Views.SavedSeizureDeleteRequestedEventArgs e)
        {
            if (mainViewModel == null)
                return;

            MainWindowViewModel.SavedSeizureReviewRow? row =
                mainViewModel.FindSavedSeizure(e.Selection);

            if (row == null)
            {
                WpfMessageBox.Show(
                    this,
                    "The saved seizure could not be found. Reload the recording and try again.",
                    "Saved Seizure Deletion",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Error);
                return;
            }

            // Direct box deletion intentionally has no confirmation or success
            // popup. Errors are still reported so a failed disk operation is not
            // mistaken for a completed deletion.
            videoViewModel?.UnloadVideo();

            SeizureCaptureService.DeleteSeizuresResult result =
                mainViewModel.DeleteSavedSeizures(new[] { row });

            SavedSeizuresGrid.SelectedItems.Clear();
            selectedSavedSeizureRows =
                Array.Empty<MainWindowViewModel.SavedSeizureReviewRow>();

            if (result.Errors.Count > 0)
            {
                WpfMessageBox.Show(
                    this,
                    string.Join(Environment.NewLine, result.Errors),
                    "Saved Seizure Deletion Failed",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Error);
            }
        }

        private void EegPlot_PreviewMouseWheel(
            object sender,
            WpfInput.MouseWheelEventArgs e)
        {
            if (mainViewModel?.ScrollSignalWindow(e.Delta) == true)
                e.Handled = true;
        }


        private void HotkeyHelp_Click(object sender, RoutedEventArgs e)
        {
            if (hotkeyHelpWindow != null && hotkeyHelpWindow.IsVisible)
            {
                if (hotkeyHelpWindow.WindowState == WindowState.Minimized)
                    hotkeyHelpWindow.WindowState = WindowState.Normal;

                hotkeyHelpWindow.Activate();
                return;
            }

            global::System.Windows.Media.SolidColorBrush MakeHelpBrush(
                byte red,
                byte green,
                byte blue)
            {
                var brush = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(red, green, blue));
                brush.Freeze();
                return brush;
            }

            global::System.Windows.Media.SolidColorBrush windowBackground =
                MakeHelpBrush(8, 17, 31);
            global::System.Windows.Media.SolidColorBrush headerBackground =
                MakeHelpBrush(8, 19, 33);
            global::System.Windows.Media.SolidColorBrush footerBackground =
                MakeHelpBrush(6, 13, 23);
            global::System.Windows.Media.SolidColorBrush panelBackground =
                MakeHelpBrush(13, 26, 44);
            global::System.Windows.Media.SolidColorBrush border =
                MakeHelpBrush(31, 56, 84);
            global::System.Windows.Media.SolidColorBrush primaryText =
                MakeHelpBrush(248, 250, 252);
            global::System.Windows.Media.SolidColorBrush secondaryText =
                MakeHelpBrush(148, 163, 184);
            global::System.Windows.Media.SolidColorBrush accent =
                MakeHelpBrush(34, 211, 238);
            global::System.Windows.Media.SolidColorBrush buttonBackground =
                MakeHelpBrush(8, 145, 178);
            global::System.Windows.Media.SolidColorBrush neutralBackground =
                MakeHelpBrush(23, 35, 55);

            Window dialog = new Window
            {
                Title = "Hotkey Help",
                Width = 570,
                Height = 500,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = global::System.Windows.Media.Brushes.Transparent,
                Foreground = primaryText,
                FontFamily = new global::System.Windows.Media.FontFamily("Segoe UI"),
                ShowInTaskbar = false,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            var root = new WpfControls.Grid();
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(62)
            });
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(1, GridUnitType.Star)
            });
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(64)
            });

            var header = new WpfControls.Grid
            {
                Background = headerBackground
            };
            header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            header.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ChangedButton != WpfInput.MouseButton.Left)
                    return;

                try
                {
                    dialog.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // The mouse may be released before dragging begins.
                }
            };
            WpfControls.Grid.SetRow(header, 0);
            root.Children.Add(header);

            var headerText = new WpfControls.StackPanel
            {
                Margin = new Thickness(20, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            headerText.Children.Add(new WpfControls.TextBlock
            {
                Text = "KEYBOARD SHORTCUTS",
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Foreground = primaryText
            });
            headerText.Children.Add(new WpfControls.TextBlock
            {
                Text = "Normal, paused, and fast playback controls",
                Margin = new Thickness(0, 3, 0, 0),
                FontSize = 11,
                Foreground = secondaryText
            });
            header.Children.Add(headerText);

            WpfControls.Button headerCloseButton = new WpfControls.Button
            {
                Content = "✕",
                Width = 38,
                Height = 32,
                Margin = new Thickness(0, 0, 14, 0),
                Background = neutralBackground,
                Foreground = secondaryText,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                Style = (Style)FindResource("DarkButtonStyle"),
                Cursor = WpfInput.Cursors.Hand
            };
            headerCloseButton.Click += (_, __) => dialog.Close();
            WpfControls.Grid.SetColumn(headerCloseButton, 1);
            header.Children.Add(headerCloseButton);

            WpfControls.StackPanel content = new WpfControls.StackPanel
            {
                Margin = new Thickness(20, 18, 20, 6)
            };

            content.Children.Add(CreateHelpSection(
                "Normal or paused mode",
                "Right Arrow  - Next EEG screen\n" +
                "Left Arrow   - Previous EEG screen\n" +
                "Up Arrow     - Switch to fast mode\n" +
                "Down Arrow   - Play or pause"));

            content.Children.Add(CreateHelpSection(
                "Fast mode",
                "Right Arrow  - Increase fast speed\n" +
                "Left Arrow   - Decrease fast speed\n" +
                "Up Arrow     - Return to normal time\n" +
                "Down Arrow   - Play or pause"));

            content.Children.Add(new WpfControls.TextBlock
            {
                Text = "The main EEG window must be active for these shortcuts to work.",
                TextWrapping = TextWrapping.Wrap,
                FontStyle = FontStyles.Italic,
                Foreground = secondaryText,
                Margin = new Thickness(2, 1, 0, 0)
            });

            var contentScroller = new WpfControls.ScrollViewer
            {
                Background = panelBackground,
                VerticalScrollBarVisibility = WpfControls.ScrollBarVisibility.Auto,
                Content = content
            };
            WpfControls.Grid.SetRow(contentScroller, 1);
            root.Children.Add(contentScroller);

            var footer = new WpfControls.Border
            {
                Background = footerBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(0, 1, 0, 0)
            };
            WpfControls.Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            WpfControls.Button closeButton = new WpfControls.Button
            {
                Content = "Close",
                Width = 92,
                Height = 36,
                Margin = new Thickness(0, 0, 18, 0),
                Padding = new Thickness(14, 0, 14, 0),
                Background = buttonBackground,
                Foreground = global::System.Windows.Media.Brushes.White,
                BorderBrush = accent,
                BorderThickness = new Thickness(1),
                Style = (Style)FindResource("AccentButtonStyle"),
                FontWeight = FontWeights.SemiBold,
                Cursor = WpfInput.Cursors.Hand,
                IsDefault = true,
                IsCancel = false,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };

            closeButton.Click += (_, __) => dialog.Close();
            footer.Child = closeButton;

            dialog.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == WpfInput.Key.Escape)
                    dialog.Close();
            };

            dialog.Content = new WpfControls.Border
            {
                Margin = new Thickness(8),
                Background = windowBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13),
                Child = root,
                Effect = new global::System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = global::System.Windows.Media.Color.FromRgb(2, 8, 23),
                    BlurRadius = 24,
                    ShadowDepth = 7,
                    Opacity = 0.8
                }
            };

            hotkeyHelpWindow = dialog;

            dialog.Closed += (_, __) =>
            {
                if (ReferenceEquals(hotkeyHelpWindow, dialog))
                    hotkeyHelpWindow = null;
            };

            dialog.Show();
            dialog.Activate();
        }

        private static WpfControls.Border CreateHelpSection(string title, string body)
        {
            WpfControls.StackPanel panel = new WpfControls.StackPanel();

            panel.Children.Add(new WpfControls.TextBlock
            {
                Text = title,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(248, 250, 252)),
                Margin = new Thickness(0, 0, 0, 6)
            });

            panel.Children.Add(new WpfControls.TextBlock
            {
                Text = body,
                FontFamily = new global::System.Windows.Media.FontFamily("Consolas"),
                FontSize = 13,
                Foreground = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(203, 213, 225)),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 21
            });

            return new WpfControls.Border
            {
                BorderBrush = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(31, 56, 84)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Background = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(12, 24, 41)),
                Padding = new Thickness(14, 11, 14, 11),
                Margin = new Thickness(0, 0, 0, 12),
                Child = panel
            };
        }

        private static string EmptyText(string value)
            => string.IsNullOrWhiteSpace(value) ? "Not recorded" : value;

        private static void ConfigureDialogOwnership(Window dialog)
        {
            // Do not set dialog.Owner. Some WPF startup paths can still reach
            // dialog creation before MainWindow is fully shown, and setting
            // Owner in that state throws:
            // "Cannot set Owner property to a Window that has not been shown previously."
            // CenterScreen is safe for both startup review and later seizure dialogs.
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        private MainWindowViewModel.SeizureDetails? ShowSeizureDetailsDialog(
            MainWindowViewModel.SeizureDetailsRequest selection)
        {
            if (selection == null)
                throw new ArgumentNullException(nameof(selection));

            string? selectedSeizureType = null;
            MainWindowViewModel.SeizureDetails? result = null;

            global::System.Windows.Media.SolidColorBrush MakeDialogBrush(
                byte red,
                byte green,
                byte blue)
            {
                var brush = new global::System.Windows.Media.SolidColorBrush(
                    global::System.Windows.Media.Color.FromRgb(red, green, blue));
                brush.Freeze();
                return brush;
            }

            global::System.Windows.Media.SolidColorBrush windowBackground =
                MakeDialogBrush(8, 17, 31);
            global::System.Windows.Media.SolidColorBrush headerBackground =
                MakeDialogBrush(8, 19, 33);
            global::System.Windows.Media.SolidColorBrush footerBackground =
                MakeDialogBrush(6, 13, 23);
            global::System.Windows.Media.SolidColorBrush panelBackground =
                MakeDialogBrush(13, 26, 44);
            global::System.Windows.Media.SolidColorBrush insetBackground =
                MakeDialogBrush(6, 13, 24);
            global::System.Windows.Media.SolidColorBrush border =
                MakeDialogBrush(31, 56, 84);
            global::System.Windows.Media.SolidColorBrush primaryText =
                MakeDialogBrush(248, 250, 252);
            global::System.Windows.Media.SolidColorBrush secondaryText =
                MakeDialogBrush(148, 163, 184);
            global::System.Windows.Media.SolidColorBrush accent =
                MakeDialogBrush(34, 211, 238);
            global::System.Windows.Media.SolidColorBrush accentBackground =
                MakeDialogBrush(7, 51, 68);
            global::System.Windows.Media.SolidColorBrush accentBorder =
                MakeDialogBrush(14, 116, 144);
            global::System.Windows.Media.SolidColorBrush neutralBackground =
                MakeDialogBrush(23, 35, 55);
            global::System.Windows.Media.SolidColorBrush neutralHover =
                MakeDialogBrush(34, 50, 73);
            global::System.Windows.Media.SolidColorBrush neutralPressed =
                MakeDialogBrush(17, 28, 45);
            global::System.Windows.Media.SolidColorBrush primaryButton =
                MakeDialogBrush(8, 145, 178);
            global::System.Windows.Media.SolidColorBrush primaryButtonHover =
                MakeDialogBrush(6, 182, 212);
            global::System.Windows.Media.SolidColorBrush primaryButtonPressed =
                MakeDialogBrush(14, 116, 144);

            WpfControls.ControlTemplate CreateButtonTemplate(
                global::System.Windows.Media.Brush hoverBackground,
                global::System.Windows.Media.Brush pressedBackground)
            {
                var borderFactory = new FrameworkElementFactory(typeof(WpfControls.Border));
                borderFactory.SetValue(
                    WpfControls.Border.BackgroundProperty,
                    new TemplateBindingExtension(WpfControls.Control.BackgroundProperty));
                borderFactory.SetValue(
                    WpfControls.Border.BorderBrushProperty,
                    new TemplateBindingExtension(WpfControls.Control.BorderBrushProperty));
                borderFactory.SetValue(
                    WpfControls.Border.BorderThicknessProperty,
                    new TemplateBindingExtension(WpfControls.Control.BorderThicknessProperty));
                borderFactory.SetValue(
                    WpfControls.Border.CornerRadiusProperty,
                    new CornerRadius(7));
                borderFactory.SetValue(
                    WpfControls.Border.PaddingProperty,
                    new TemplateBindingExtension(WpfControls.Control.PaddingProperty));

                var contentFactory = new FrameworkElementFactory(
                    typeof(WpfControls.ContentPresenter));
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.HorizontalAlignmentProperty,
                    WpfHorizontalAlignment.Center);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.VerticalAlignmentProperty,
                    VerticalAlignment.Center);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.ContentSourceProperty,
                    "Content");
                borderFactory.AppendChild(contentFactory);

                var template = new WpfControls.ControlTemplate(typeof(WpfControls.Button))
                {
                    VisualTree = borderFactory
                };

                var hoverTrigger = new Trigger
                {
                    Property = WpfControls.Button.IsMouseOverProperty,
                    Value = true
                };
                hoverTrigger.Setters.Add(new Setter(
                    WpfControls.Button.BackgroundProperty,
                    hoverBackground));
                template.Triggers.Add(hoverTrigger);

                var pressedTrigger = new Trigger
                {
                    Property = WpfControls.Button.IsPressedProperty,
                    Value = true
                };
                pressedTrigger.Setters.Add(new Setter(
                    WpfControls.Button.BackgroundProperty,
                    pressedBackground));
                template.Triggers.Add(pressedTrigger);

                var disabledTrigger = new Trigger
                {
                    Property = WpfControls.Button.IsEnabledProperty,
                    Value = false
                };
                disabledTrigger.Setters.Add(new Setter(
                    WpfControls.Button.OpacityProperty,
                    0.42));
                template.Triggers.Add(disabledTrigger);

                return template;
            }

            WpfControls.Button CreateDialogButton(
                string text,
                double width,
                global::System.Windows.Media.Brush background,
                global::System.Windows.Media.Brush hoverBackground,
                global::System.Windows.Media.Brush pressedBackground,
                global::System.Windows.Media.Brush foreground,
                global::System.Windows.Media.Brush buttonBorder)
            {
                return new WpfControls.Button
                {
                    Content = text,
                    Width = width,
                    Height = 36,
                    Padding = new Thickness(14, 0, 14, 0),
                    Background = background,
                    Foreground = foreground,
                    BorderBrush = buttonBorder,
                    BorderThickness = new Thickness(1),
                    FontFamily = new global::System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Cursor = WpfInput.Cursors.Hand,
                    Template = CreateButtonTemplate(hoverBackground, pressedBackground)
                };
            }

            WpfControls.ControlTemplate CreateChoiceTemplate()
            {
                var borderFactory = new FrameworkElementFactory(typeof(WpfControls.Border));
                borderFactory.SetValue(
                    WpfControls.Border.BackgroundProperty,
                    new TemplateBindingExtension(WpfControls.Control.BackgroundProperty));
                borderFactory.SetValue(
                    WpfControls.Border.BorderBrushProperty,
                    new TemplateBindingExtension(WpfControls.Control.BorderBrushProperty));
                borderFactory.SetValue(
                    WpfControls.Border.BorderThicknessProperty,
                    new TemplateBindingExtension(WpfControls.Control.BorderThicknessProperty));
                borderFactory.SetValue(
                    WpfControls.Border.CornerRadiusProperty,
                    new CornerRadius(15));
                borderFactory.SetValue(
                    WpfControls.Border.PaddingProperty,
                    new TemplateBindingExtension(WpfControls.Control.PaddingProperty));

                var contentFactory = new FrameworkElementFactory(
                    typeof(WpfControls.ContentPresenter));
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.HorizontalAlignmentProperty,
                    WpfHorizontalAlignment.Center);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.VerticalAlignmentProperty,
                    VerticalAlignment.Center);
                contentFactory.SetValue(
                    WpfControls.ContentPresenter.ContentSourceProperty,
                    "Content");
                borderFactory.AppendChild(contentFactory);

                var template = new WpfControls.ControlTemplate(typeof(WpfControls.RadioButton))
                {
                    VisualTree = borderFactory
                };

                var hoverTrigger = new Trigger
                {
                    Property = WpfControls.RadioButton.IsMouseOverProperty,
                    Value = true
                };
                hoverTrigger.Setters.Add(new Setter(
                    WpfControls.RadioButton.BackgroundProperty,
                    neutralHover));
                template.Triggers.Add(hoverTrigger);

                var checkedTrigger = new Trigger
                {
                    Property = WpfControls.RadioButton.IsCheckedProperty,
                    Value = true
                };
                checkedTrigger.Setters.Add(new Setter(
                    WpfControls.RadioButton.BackgroundProperty,
                    accentBackground));
                checkedTrigger.Setters.Add(new Setter(
                    WpfControls.RadioButton.BorderBrushProperty,
                    accent));
                checkedTrigger.Setters.Add(new Setter(
                    WpfControls.RadioButton.ForegroundProperty,
                    accent));
                template.Triggers.Add(checkedTrigger);

                return template;
            }

            Window dialog = new Window
            {
                Title = "Seizure Details",
                Width = 560,
                Height = 520,
                SizeToContent = SizeToContent.Manual,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = global::System.Windows.Media.Brushes.Transparent,
                Foreground = primaryText,
                FontFamily = new global::System.Windows.Media.FontFamily("Segoe UI"),
                ShowInTaskbar = false,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            ConfigureDialogOwnership(dialog);

            var root = new WpfControls.Grid();
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(62)
            });
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(1, GridUnitType.Star)
            });
            root.RowDefinitions.Add(new WpfControls.RowDefinition
            {
                Height = new GridLength(68)
            });

            var header = new WpfControls.Grid
            {
                Background = headerBackground
            };
            header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition
            {
                Width = GridLength.Auto
            });
            header.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ChangedButton != WpfInput.MouseButton.Left)
                    return;

                try
                {
                    dialog.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // The mouse may be released before dragging begins.
                }
            };
            WpfControls.Grid.SetRow(header, 0);
            root.Children.Add(header);

            var titlePanel = new WpfControls.StackPanel
            {
                Margin = new Thickness(20, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            titlePanel.Children.Add(new WpfControls.TextBlock
            {
                Text = "SEIZURE DETAILS",
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Foreground = primaryText
            });
            titlePanel.Children.Add(new WpfControls.TextBlock
            {
                Text = "Classify the selected event before saving",
                Margin = new Thickness(0, 3, 0, 0),
                FontSize = 11,
                Foreground = secondaryText
            });
            header.Children.Add(titlePanel);

            WpfControls.Button closeButton = CreateDialogButton(
                "✕",
                38,
                headerBackground,
                neutralHover,
                neutralPressed,
                secondaryText,
                headerBackground);
            closeButton.Height = 32;
            closeButton.Margin = new Thickness(0, 0, 14, 0);
            closeButton.IsCancel = true;
            WpfControls.Grid.SetColumn(closeButton, 1);
            header.Children.Add(closeButton);

            var contentBorder = new WpfControls.Border
            {
                Background = panelBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(22, 18, 22, 18)
            };
            WpfControls.Grid.SetRow(contentBorder, 1);
            root.Children.Add(contentBorder);

            WpfControls.StackPanel content = new WpfControls.StackPanel
            {
                Orientation = WpfControls.Orientation.Vertical
            };
            contentBorder.Child = content;

            content.Children.Add(new WpfControls.TextBlock
            {
                Text = "SELECTED RANGE",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = secondaryText,
                Margin = new Thickness(0, 0, 0, 9)
            });

            string channelText = string.IsNullOrWhiteSpace(selection.ChannelLabel)
                ? $"Channel {selection.ChannelNumber}"
                : $"Channel {selection.ChannelNumber} ({selection.ChannelLabel})";

            var selectionSummary = new WpfControls.TextBlock
            {
                Text =
                    $"{channelText}\n" +
                    $"Start: {selection.StartSecond}s     " +
                    $"End: {selection.EndSecond}s     " +
                    $"Duration: {selection.DurationSeconds}s",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = primaryText,
                TextWrapping = TextWrapping.Wrap
            };

            content.Children.Add(new WpfControls.Border
            {
                Background = insetBackground,
                BorderBrush = accentBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 16),
                Child = selectionSummary
            });

            content.Children.Add(new WpfControls.TextBlock
            {
                Text = "CLASSIFICATION",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = secondaryText,
                Margin = new Thickness(0, 0, 0, 9)
            });

            WpfControls.Button okButton = CreateDialogButton(
                "Save",
                92,
                primaryButton,
                primaryButtonHover,
                primaryButtonPressed,
                global::System.Windows.Media.Brushes.White,
                accentBorder);
            okButton.IsDefault = true;
            okButton.IsEnabled = false;

            WpfControls.WrapPanel bubblePanel = new WpfControls.WrapPanel
            {
                Margin = new Thickness(0, 0, 0, 18)
            };

            WpfControls.ControlTemplate choiceTemplate = CreateChoiceTemplate();

            string[] seizureTypes =
            {
                "Non-Seizure",
                "1",
                "2",
                "3",
                "4",
                "5",
                "Popcorn"
            };

            foreach (string seizureType in seizureTypes)
            {
                WpfControls.RadioButton radioButton = new WpfControls.RadioButton
                {
                    Content = seizureType,
                    GroupName = "SeizureType",
                    Height = 32,
                    MinWidth = seizureType.Length > 3 ? 82 : 46,
                    Padding = new Thickness(12, 0, 12, 0),
                    Margin = new Thickness(0, 0, 8, 7),
                    Background = neutralBackground,
                    Foreground = primaryText,
                    BorderBrush = border,
                    BorderThickness = new Thickness(1),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Cursor = WpfInput.Cursors.Hand,
                    Template = choiceTemplate
                };

                radioButton.Checked += (_, __) =>
                {
                    selectedSeizureType = seizureType;
                    okButton.IsEnabled = true;
                };

                bubblePanel.Children.Add(radioButton);
            }

            content.Children.Add(bubblePanel);

            content.Children.Add(new WpfControls.TextBlock
            {
                Text = "GENERAL NOTES",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = secondaryText,
                Margin = new Thickness(0, 0, 0, 9)
            });

            WpfControls.TextBox notesTextBox = new WpfControls.TextBox
            {
                Height = 112,
                Padding = new Thickness(12, 9, 12, 9),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = WpfControls.ScrollBarVisibility.Auto,
                Background = insetBackground,
                Foreground = primaryText,
                CaretBrush = accent,
                SelectionBrush = accentBorder,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                FontFamily = new global::System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Top
            };

            content.Children.Add(notesTextBox);

            var footer = new WpfControls.Border
            {
                Background = footerBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(0, 1, 0, 0)
            };
            WpfControls.Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            WpfControls.StackPanel buttonPanel = new WpfControls.StackPanel
            {
                Margin = new Thickness(18, 0, 18, 0),
                Orientation = WpfControls.Orientation.Horizontal,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            footer.Child = buttonPanel;

            WpfControls.Button cancelButton = CreateDialogButton(
                "Cancel",
                92,
                neutralBackground,
                neutralHover,
                neutralPressed,
                primaryText,
                border);
            cancelButton.Margin = new Thickness(0, 0, 10, 0);
            cancelButton.IsCancel = true;

            okButton.Click += (_, __) =>
            {
                if (string.IsNullOrWhiteSpace(selectedSeizureType))
                    return;

                result = new MainWindowViewModel.SeizureDetails(
                    selectedSeizureType,
                    notesTextBox.Text);

                dialog.DialogResult = true;
            };

            buttonPanel.Children.Add(cancelButton);
            buttonPanel.Children.Add(okButton);

            dialog.Content = new WpfControls.Border
            {
                Margin = new Thickness(8),
                Background = windowBackground,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13),
                Child = root,
                Effect = new global::System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = global::System.Windows.Media.Color.FromRgb(2, 8, 23),
                    BlurRadius = 24,
                    ShadowDepth = 7,
                    Opacity = 0.8
                }
            };

            return dialog.ShowDialog() == true ? result : null;
        }
    }
}
