using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SzMVC.Views
{
    public partial class LoadingWindow : Window
    {
        private const int MouseFrameMilliseconds = 180;

        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly DispatcherTimer elapsedTimer;
        private BitmapSource[] mouseFrames = Array.Empty<BitmapSource>();
        private int mouseFrameIndex = -1;
        private double reportedPercentage;
        private bool allowClose;

        public LoadingWindow()
        {
            InitializeComponent();
            InitializeMouseFrames();

            elapsedTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(50),
                DispatcherPriority.Background,
                OnElapsedTimerTick,
                Dispatcher);

            ProgressTrack.SizeChanged += (_, __) => UpdateProgressWidth(animate: false);
            Closing += OnClosing;
            Closed += (_, __) => elapsedTimer.Stop();
        }

        internal void CloseFromController()
        {
            allowClose = true;
            Close();
        }

        private void OnClosing(object? sender, CancelEventArgs e)
        {
            // The loader represents the active startup operation. Ignore accidental
            // Alt+F4 while the hidden application windows are still being prepared.
            if (!allowClose)
                e.Cancel = true;
        }

        internal void Report(string status, int percentage)
        {
            if (!string.IsNullOrWhiteSpace(status))
                StatusText.Text = status.Trim();

            // Startup milestones must only move forward even if callbacks from
            // adjacent phases arrive very close together.
            reportedPercentage = Math.Max(
                reportedPercentage,
                Math.Max(0.0, Math.Min(100.0, percentage)));
            PercentText.Text = $"{reportedPercentage:0}%";
            UpdateProgressWidth(animate: true);
        }

        private void OnElapsedTimerTick(object? sender, EventArgs e)
        {
            ElapsedText.Text = $"T+{elapsed.Elapsed.TotalSeconds:0.00}s";
            UpdateMouseFrame();
        }

        /// <summary>Loads the two embedded walking poses once on the loading window's dispatcher.</summary>
        private void InitializeMouseFrames()
        {
            List<BitmapSource> frames = new List<BitmapSource>();

            foreach (string assetName in new[] { "LoadingRat.png", "LoadingRatStep.png" })
            {
                try
                {
                    BitmapImage frame = new BitmapImage();
                    frame.BeginInit();
                    frame.CacheOption = BitmapCacheOption.OnLoad;
                    frame.UriSource = new Uri($"pack://application:,,,/Assets/{assetName}", UriKind.Absolute);
                    frame.EndInit();
                    frame.Freeze();

                    // The original PNG already has transparency. Only the new
                    // pose has a white canvas; retain the white fur inside its outline.
                    frames.Add(assetName == "LoadingRatStep.png"
                        ? RemoveOuterWhiteBackground(frame)
                        : frame);
                }
                catch (Exception ex)
                {
                    // A decorative asset must not prevent a recording from opening.
                    // If one frame is unavailable, the other remains a static mouse.
                    Trace.TraceWarning($"Could not load mouse animation frame {assetName}: {ex.Message}");
                }
            }

            mouseFrames = frames.ToArray();
            UpdateMouseFrame();
        }

        /// <summary>Switches poses without decoding another image or starting another timer.</summary>
        private void UpdateMouseFrame()
        {
            if (mouseFrames.Length == 0)
                return;

            int nextFrame = (int)(elapsed.ElapsedMilliseconds / MouseFrameMilliseconds % mouseFrames.Length);

            if (nextFrame == mouseFrameIndex)
                return;

            mouseFrameIndex = nextFrame;
            MouseSprite.Source = mouseFrames[nextFrame];
        }

        /// <summary>Clears only white pixels connected to the canvas edge, preserving enclosed white fur.</summary>
        private static BitmapSource RemoveOuterWhiteBackground(BitmapSource source)
        {
            FormatConvertedBitmap converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = checked(width * 4);
            int pixelCount = checked(width * height);
            byte[] pixels = new byte[checked(stride * height)];
            converted.CopyPixels(pixels, stride, 0);

            bool[] visited = new bool[pixelCount];
            int[] queue = new int[pixelCount];
            int queueStart = 0;
            int queueEnd = 0;

            // Seed every edge so disconnected areas of the white canvas are removed.
            for (int x = 0; x < width; x++)
            {
                QueueBackgroundPixel(x);
                QueueBackgroundPixel((height - 1) * width + x);
            }

            for (int y = 0; y < height; y++)
            {
                QueueBackgroundPixel(y * width);
                QueueBackgroundPixel(y * width + width - 1);
            }

            while (queueStart < queueEnd)
            {
                int index = queue[queueStart++];
                int x = index % width;
                int y = index / width;

                if (x > 0)
                    QueueBackgroundPixel(index - 1);
                if (x + 1 < width)
                    QueueBackgroundPixel(index + 1);
                if (y > 0)
                    QueueBackgroundPixel(index - width);
                if (y + 1 < height)
                    QueueBackgroundPixel(index + width);
            }

            // Keep the complete original canvas. The supplied poses already share
            // the same proportions and position; cropping them separately would jitter.
            BitmapSource transparent = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            transparent.Freeze();
            return transparent;

            // Adds a transparent or near-white neighbor to the background flood fill.
            void QueueBackgroundPixel(int index)
            {
                if (visited[index])
                    return;

                visited[index] = true;
                int offset = index * 4;
                bool isWhite = pixels[offset] >= 245 && pixels[offset + 1] >= 245 && pixels[offset + 2] >= 245;

                if (pixels[offset + 3] != 0 && !isWhite)
                    return;

                pixels[offset] = 0;
                pixels[offset + 1] = 0;
                pixels[offset + 2] = 0;
                pixels[offset + 3] = 0;
                queue[queueEnd++] = index;
            }
        }

        private void UpdateProgressWidth(bool animate)
        {
            double targetWidth = Math.Max(
                0.0,
                ProgressTrack.ActualWidth * reportedPercentage / 100.0);

            if (!animate || ProgressTrack.ActualWidth <= 0.0)
            {
                ProgressFill.BeginAnimation(WidthProperty, null);
                ProgressFill.Width = targetWidth;
                return;
            }

            DoubleAnimation animation = new DoubleAnimation
            {
                From = ProgressFill.ActualWidth,
                To = targetWidth,
                Duration = TimeSpan.FromMilliseconds(260),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                },
                FillBehavior = FillBehavior.HoldEnd
            };

            ProgressFill.BeginAnimation(
                WidthProperty,
                animation,
                HandoffBehavior.SnapshotAndReplace);
        }
    }

    /// <summary>
    /// Hosts the animated loading window on an independent STA dispatcher. The
    /// existing startup work remains synchronous, while the loading animation
    /// continues rendering even during ACQ decoding and video timeline probing.
    /// </summary>
    internal sealed class StartupLoadingController : IDisposable
    {
        private static readonly TimeSpan MinimumVisibleTime =
            TimeSpan.FromMilliseconds(800);

        private readonly ManualResetEventSlim ready = new ManualResetEventSlim(false);
        private readonly Thread windowThread;
        private readonly Stopwatch visibleLifetime = new Stopwatch();

        private Dispatcher? windowDispatcher;
        private LoadingWindow? window;
        private Exception? startupException;
        private int closeRequested;

        private StartupLoadingController()
        {
            windowThread = new Thread(RunWindowThread)
            {
                IsBackground = true,
                Name = "SzPlay startup loading screen"
            };

            windowThread.SetApartmentState(ApartmentState.STA);
        }

        public static StartupLoadingController Start()
        {
            StartupLoadingController controller = new StartupLoadingController();
            controller.windowThread.Start();

            if (!controller.ready.Wait(TimeSpan.FromSeconds(10)))
            {
                controller.Dispose();
                throw new TimeoutException("The startup loading screen did not initialize in time.");
            }

            if (controller.startupException != null)
            {
                Exception exception = controller.startupException;
                controller.Dispose();
                throw new InvalidOperationException(
                    "The startup loading screen could not be created.",
                    exception);
            }

            // The worker signals ready only after its first render/idle pass.
            controller.visibleLifetime.Start();
            return controller;
        }

        public void Report(string status, int percentage)
        {
            Dispatcher? dispatcher = windowDispatcher;

            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            try
            {
                dispatcher.BeginInvoke(
                    DispatcherPriority.Render,
                    new Action(() => window?.Report(status, percentage)));
            }
            catch (OperationCanceledException)
            {
            }
            catch (InvalidOperationException)
            {
                // The loading window was closed between the dispatcher check
                // above and the queued update.
            }
        }

        public async Task CompleteAndCloseAsync()
        {
            Report("Playback workspace ready.", 100);

            TimeSpan remainingVisibleTime =
                MinimumVisibleTime - visibleLifetime.Elapsed;

            if (remainingVisibleTime > TimeSpan.Zero)
                await Task.Delay(remainingVisibleTime);

            // Let the independent loading dispatcher render the completed state
            // before it is replaced by the already-rendered application windows.
            await Task.Delay(220);
            CloseAndWait();
        }

        public void Dispose()
        {
            CloseAndWait();
        }

        private void RunWindowThread()
        {
            bool runDispatcher = false;

            try
            {
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                windowDispatcher = dispatcher;

                LoadingWindow createdWindow = new LoadingWindow();
                window = createdWindow;
                createdWindow.Closed += (_, __) =>
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);

                // A timeout or application close may request shutdown while the
                // XAML is still being constructed. Never flash a late window.
                if (Volatile.Read(ref closeRequested) != 0)
                {
                    createdWindow.CloseFromController();
                    ready.Set();
                    return;
                }

                createdWindow.Show();

                if (Volatile.Read(ref closeRequested) != 0)
                {
                    createdWindow.CloseFromController();
                    ready.Set();
                    return;
                }

                createdWindow.Activate();

                // Do not release application startup until this dispatcher has
                // processed render work and reached idle at least once.
                dispatcher.BeginInvoke(
                    DispatcherPriority.ApplicationIdle,
                    new Action(() => ready.Set()));
                runDispatcher = true;
            }
            catch (Exception ex)
            {
                startupException = ex;
                ready.Set();
                return;
            }

            if (!runDispatcher || window == null || startupException != null)
            {
                ready.Set();
                return;
            }

            try
            {
                Dispatcher.Run();
            }
            finally
            {
                // Also release a waiter if shutdown happened before the idle
                // callback could run.
                ready.Set();
            }
        }

        private void CloseAndWait()
        {
            if (Interlocked.Exchange(ref closeRequested, 1) != 0)
                return;

            Dispatcher? dispatcher = windowDispatcher;

            if (dispatcher != null && !dispatcher.HasShutdownStarted)
            {
                try
                {
                    // Do not synchronously invoke a dispatcher that may still be
                    // constructing the window or may never enter its message loop.
                    dispatcher.BeginInvoke(new Action(() => window?.CloseFromController()));
                }
                catch (OperationCanceledException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }

            if (Thread.CurrentThread != windowThread && windowThread.IsAlive)
                windowThread.Join(TimeSpan.FromSeconds(2));
        }
    }
}
