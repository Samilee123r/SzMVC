/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Code-behind for the EEGPlot UserControl.
///
/// Rendering Strategy
/// The entire canvas is cleared and redrawn on every data change. This is
/// acceptable for 60-second windows at typical EEG sample rates. When seizure
/// selection overlays are added, a separate overlay canvas should be used so
/// that selection rectangles do not need to be redrawn on every tick.
///
/// Capture Strategy
/// Mouse clicks on the canvas are translated into a (channelIndex, absoluteSecond)
/// pair and forwarded to the ViewModel via CapturePointCommand. The View does
/// no state tracking — first-click vs second-click logic lives entirely in the
/// ViewModel so it can be tested without a UI.
/// </summary>

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SzMVC.ViewModels;
using System.Collections.Generic;
using System.Windows.Threading;
using UserControl = System.Windows.Controls.UserControl;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;

namespace SzMVC.Views
{
    public partial class EEGPlot : UserControl
    {
        // ── Layout constants ──────────────────────────────────────────────────

        /// <summary>
        /// Pixel width reserved on the left side of the canvas for channel labels.
        /// All waveform drawing begins at this x offset.
        /// </summary>
        private const double LabelColumnWidth = 48;

        /// <summary>
        /// Fraction of each row's height used as the peak-to-peak amplitude range.
        /// 0.45 means the waveform uses 90 % of the row height (0.45 above and
        /// below centre), leaving a small margin between adjacent channel rows.
        /// </summary>
        private const double AmplitudeScale = 0.45;

        private static readonly System.Windows.Media.Brush SavedSelectionFill = CreateFrozenBrush(Color.FromArgb(50, 180, 0, 0));
        private static readonly System.Windows.Media.Brush SavedSelectionStroke = CreateFrozenBrush(Color.FromArgb(200, 180, 0, 0));
        private static readonly System.Windows.Media.Brush ActiveSelectionFill = CreateFrozenBrush(Color.FromArgb(60, 220, 50, 50));
        private static readonly System.Windows.Media.Brush HighlightedChannelFill = CreateFrozenBrush(Color.FromArgb(24, 30, 144, 255));
        private static readonly System.Windows.Media.Brush HighlightedChannelStroke = CreateFrozenBrush(Color.FromArgb(230, 30, 144, 255));

        /// <summary>
        /// True while a redraw is queued on the dispatcher but has not yet run.
        /// Prevents the five sequential DP changes from RenderAtSecond from each
        /// firing a full canvas rebuild — only the last-queued pass actually runs.
        /// </summary>
        private bool _redrawPending;
        private bool _overlayRedrawPending;

        private readonly List<UIElement> overlayElements = new();

        private readonly DispatcherTimer playbackMarkerTimer = new DispatcherTimer();

        private DateTime markerStartTime;

        private Line? playbackMarkerLine;

        private int markerAnchorSecond;


        // ── Dependency properties ─────────────────────────────────────────────

        public static readonly DependencyProperty ChannelDataProperty =
            DependencyProperty.Register(
                nameof(ChannelData), typeof(int[][]), typeof(EEGPlot),
                new PropertyMetadata(Array.Empty<int[]>(), OnPlotDataChanged));

        public static readonly DependencyProperty ChannelLabelsProperty =
            DependencyProperty.Register(
                nameof(ChannelLabels), typeof(string[]), typeof(EEGPlot),
                new PropertyMetadata(Array.Empty<string>(), OnPlotDataChanged));

        public static readonly DependencyProperty SampleRateProperty =
            DependencyProperty.Register(
                nameof(SampleRate), typeof(int), typeof(EEGPlot),
                new PropertyMetadata(0, OnPlotDataChanged));

        public static readonly DependencyProperty StartSecondProperty =
            DependencyProperty.Register(
                nameof(StartSecond), typeof(int), typeof(EEGPlot),
                new PropertyMetadata(0, OnPlotDataChanged));

        public static readonly DependencyProperty WindowSecondsProperty =
            DependencyProperty.Register(
                nameof(WindowSeconds), typeof(int), typeof(EEGPlot),
                new PropertyMetadata(0, OnPlotDataChanged));

        public static readonly DependencyProperty ChannelZoomFactorsProperty =
            DependencyProperty.Register(
                nameof(ChannelZoomFactors), typeof(double[]), typeof(EEGPlot),
                new PropertyMetadata(Array.Empty<double>(), OnPlotDataChanged));

        /// <summary>
        /// Command the View calls when the user clicks the canvas.
        /// The ViewModel binds its CapturePointCommand here.
        /// Parameter type is SeizureCapturePoint.
        /// </summary>
        public static readonly DependencyProperty CapturePointCommandProperty =
            DependencyProperty.Register(
                nameof(CapturePointCommand), typeof(ICommand), typeof(EEGPlot),
                new PropertyMetadata(null));

        public static readonly DependencyProperty SelectionStartSecondProperty =
            DependencyProperty.Register(
                nameof(SelectionStartSecond), typeof(int?), typeof(EEGPlot),
                new PropertyMetadata(null, OnOverlayDataChanged));

        public static readonly DependencyProperty SelectionEndSecondProperty =
            DependencyProperty.Register(
                nameof(SelectionEndSecond), typeof(int?), typeof(EEGPlot),
                new PropertyMetadata(null, OnOverlayDataChanged));

        public static readonly DependencyProperty SelectionChannelIndexProperty =
            DependencyProperty.Register(
                nameof(SelectionChannelIndex), typeof(int?), typeof(EEGPlot),
                new PropertyMetadata(null, OnOverlayDataChanged));

        public static readonly DependencyProperty HighlightedChannelIndexProperty =
            DependencyProperty.Register(
                nameof(HighlightedChannelIndex), typeof(int?), typeof(EEGPlot),
                new PropertyMetadata(null, OnOverlayDataChanged));

        public static readonly DependencyProperty SavedSelectionsProperty =
            DependencyProperty.Register(
                nameof(SavedSelections), typeof(SavedSeizureSelection[]), typeof(EEGPlot),
                new PropertyMetadata(null, OnOverlayDataChanged));

        public static readonly DependencyProperty PlaybackMarkerRunningProperty =
            DependencyProperty.Register(
                nameof(PlaybackMarkerRunning),
                typeof(bool),
                typeof(EEGPlot),
                new PropertyMetadata(false, OnPlaybackMarkerChanged));

        public static readonly DependencyProperty PlaybackMarkerDurationSecondsProperty =
            DependencyProperty.Register(
                nameof(PlaybackMarkerDurationSeconds),
                typeof(int),
                typeof(EEGPlot),
                new PropertyMetadata(2, OnPlaybackMarkerTimingChanged));

        public static readonly DependencyProperty PlaybackSecondProperty =
            DependencyProperty.Register(
                nameof(PlaybackSecond),
                typeof(int),
                typeof(EEGPlot),
                new PropertyMetadata(0, OnPlaybackSecondChanged));



        /// <summary>Raw EEG sample data indexed as [channel][sample]. Triggers a full redraw.</summary>
        public int[][] ChannelData
        {
            get => (int[][])GetValue(ChannelDataProperty);
            set => SetValue(ChannelDataProperty, value);
        }

        /// <summary>Channel label strings from the ACQ file header.</summary>
        public string[] ChannelLabels
        {
            get => (string[])GetValue(ChannelLabelsProperty);
            set => SetValue(ChannelLabelsProperty, value);
        }

        public int PlaybackSecond
        {
            get => (int)GetValue(PlaybackSecondProperty);
            set => SetValue(PlaybackSecondProperty, value);
        }

        /// <summary>Samples per second.</summary>
        public int SampleRate
        {
            get => (int)GetValue(SampleRateProperty);
            set => SetValue(SampleRateProperty, value);
        }

        /// <summary>
        /// Absolute recording time (seconds) at the left edge of this window.
        /// Used to label the time axis with correct timestamps.
        /// </summary>
        public int StartSecond
        {
            get => (int)GetValue(StartSecondProperty);
            set => SetValue(StartSecondProperty, value);
        }

        /// <summary>
        /// Number of seconds displayed in this window.
        /// Usually 60, but may be shorter at the end of the recording.
        /// </summary>
        public int WindowSeconds
        {
            get => (int)GetValue(WindowSecondsProperty);
            set => SetValue(WindowSecondsProperty, value);
        }

        /// <summary>
        /// Per-channel display zoom factors. Index 0 controls channel 1.
        /// Missing channels use 1.0x.
        /// </summary>
        public double[] ChannelZoomFactors
        {
            get => (double[])GetValue(ChannelZoomFactorsProperty);
            set => SetValue(ChannelZoomFactorsProperty, value);
        }

        /// <summary>
        /// ViewModel command invoked on each canvas click.
        /// Receives a <see cref="SeizureCapturePoint"/> describing where the user clicked.
        /// </summary>
        public ICommand? CapturePointCommand
        {
            get => (ICommand?)GetValue(CapturePointCommandProperty);
            set => SetValue(CapturePointCommandProperty, value);
        }

        public int? SelectionStartSecond
        {
            get => (int?)GetValue(SelectionStartSecondProperty);
            set => SetValue(SelectionStartSecondProperty, value);
        }

        public int? SelectionEndSecond
        {
            get => (int?)GetValue(SelectionEndSecondProperty);
            set => SetValue(SelectionEndSecondProperty, value);
        }

        public int? SelectionChannelIndex
        {
            get => (int?)GetValue(SelectionChannelIndexProperty);
            set => SetValue(SelectionChannelIndexProperty, value);
        }

        public int? HighlightedChannelIndex
        {
            get => (int?)GetValue(HighlightedChannelIndexProperty);
            set => SetValue(HighlightedChannelIndexProperty, value);
        }

        public bool PlaybackMarkerRunning
        {
            get => (bool)GetValue(PlaybackMarkerRunningProperty);
            set => SetValue(PlaybackMarkerRunningProperty, value);
        }

        public int PlaybackMarkerDurationSeconds
        {
            get => (int)GetValue(PlaybackMarkerDurationSecondsProperty);
            set => SetValue(PlaybackMarkerDurationSecondsProperty, value);
        }

        /// <summary>
        /// All confirmed seizure selections. EEGPlot draws a darker box for
        /// any entry whose time range overlaps the current window.
        /// </summary>
        public SavedSeizureSelection[]? SavedSelections
        {
            get => (SavedSeizureSelection[]?)GetValue(SavedSelectionsProperty);
            set => SetValue(SavedSelectionsProperty, value);
        }

        /// <summary>
        /// Initializes the UserControl, wires a redraw on canvas resize,
        /// and subscribes the mouse handler for seizure capture.
        /// </summary>
        public EEGPlot()
        {
            InitializeComponent();
            PlotCanvas.SizeChanged += (_, __) => ScheduleRedraw();
            PlotCanvas.MouseLeftButtonDown += OnPlotMouseLeftButtonDown;
            playbackMarkerTimer.Interval = TimeSpan.FromMilliseconds(16);
            playbackMarkerTimer.Tick += OnPlaybackMarkerTimerTick;
        }

        /// <summary>
        /// Translates a left-button click on the canvas into a
        /// <see cref="SeizureCapturePoint"/> and forwards it to the ViewModel
        /// via <see cref="CapturePointCommand"/>.
        ///
        /// The View does no first-click / second-click state tracking.
        /// All selection logic lives in the ViewModel.
        /// </summary>
        private void OnPlotMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ChannelData == null || ChannelData.Length == 0) return;
            if (WindowSeconds <= 0) return;

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;
            double plotWidth = canvasWidth - LabelColumnWidth;

            if (plotWidth <= 0 || canvasHeight <= 0) return;

            Point point = e.GetPosition(PlotCanvas);

            // Ignore clicks inside the label column.
            if (point.X < LabelColumnWidth) return;

            // Determine which channel row was clicked.
            int channelCount = ChannelData.Length;
            double rowHeight = canvasHeight / channelCount;
            int channelIndex = Math.Max(0, Math.Min((int)(point.Y / rowHeight), channelCount - 1));

            // Convert x position to an absolute recording second.
            double xInsidePlot = point.X - LabelColumnWidth;
            double secondsInsideWindow = xInsidePlot / plotWidth * WindowSeconds;
            int absoluteSecond = StartSecond + (int)Math.Round(secondsInsideWindow);

            SeizureCapturePoint capturePoint = new SeizureCapturePoint(channelIndex, absoluteSecond);

            if (CapturePointCommand?.CanExecute(capturePoint) == true)
                CapturePointCommand.Execute(capturePoint);
        }

        /// <summary>
        /// Queues a single redraw on the WPF render-priority dispatcher pass.
        /// If called multiple times before the dispatcher runs (e.g. five DP
        /// changes fired in one synchronous call to RenderAtSecond), only one
        /// Redraw() executes.
        /// </summary>
        private void ScheduleRedraw()
        {
            if (_redrawPending) return;
            _redrawPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _redrawPending = false;
                Redraw();
            }));
        }

        /// <summary>
        /// Called by WPF whenever any registered DependencyProperty value changes.
        /// Routes through ScheduleRedraw so that rapid successive DP changes
        /// (e.g. from RenderAtSecond) are coalesced into a single canvas rebuild.
        /// </summary>
        private static void OnPlotDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((EEGPlot)d).ScheduleRedraw();

        private static void OnOverlayDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((EEGPlot)d).ScheduleOverlayRedraw();

        private static System.Windows.Media.Brush CreateFrozenBrush(Color color)
        {
            SolidColorBrush brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private void ScheduleOverlayRedraw()
        {
            if (_redrawPending || _overlayRedrawPending) return;

            _overlayRedrawPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _overlayRedrawPending = false;

                if (_redrawPending)
                    return;

                RedrawOverlayOnly();
            }));
        }

        private void RedrawOverlayOnly()
        {
            int[][] data = ChannelData;
            if (data == null || data.Length == 0) return;

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;
            double plotWidth = canvasWidth - LabelColumnWidth;

            if (canvasWidth <= 0 || canvasHeight <= 0 || plotWidth <= 0) return;

            RemoveOverlayElements();
            DrawSelectionOverlay(canvasWidth, canvasHeight, plotWidth);

            if (PlaybackMarkerRunning)
            {
                EnsurePlaybackMarkerLine();
                UpdatePlaybackMarkerLine();
            }
        }

        private void AddOverlayElement(UIElement element)
        {
            overlayElements.Add(element);
            PlotCanvas.Children.Add(element);
        }

        private void RemoveOverlayElements()
        {
            foreach (UIElement element in overlayElements)
                PlotCanvas.Children.Remove(element);

            overlayElements.Clear();
        }

        /// <summary>
        /// Clears and redraws the entire canvas.
        /// Returns early if there is no data or if the canvas has not been
        /// laid out yet (ActualWidth/Height are 0 during initialisation).
        /// </summary>
        private void Redraw()
        {
            PlotCanvas.Children.Clear();
            overlayElements.Clear();
            playbackMarkerLine = null;

            int[][] data = ChannelData;
            if (data == null || data.Length == 0) return;

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;
            if (canvasWidth <= 0 || canvasHeight <= 0) return;

            int channelCount = data.Length;
            double rowHeight = canvasHeight / channelCount;
            double plotWidth = canvasWidth - LabelColumnWidth;

            for (int c = 0; c < channelCount; c++)
            {
                double rowTop = c * rowHeight;
                double rowCenter = rowTop + rowHeight / 2.0;

                DrawRowDivider(rowTop, canvasWidth);
                DrawChannelLabel(c, rowCenter);
                DrawChannelTrace(data[c], c, rowCenter, rowHeight, plotWidth);
            }

            DrawTimeAxis(canvasWidth, canvasHeight, plotWidth);
            DrawSelectionOverlay(canvasWidth, canvasHeight, plotWidth);

            if (PlaybackMarkerRunning)
            {
                playbackMarkerLine = null;
                EnsurePlaybackMarkerLine();
                UpdatePlaybackMarkerLine();
            }
        }

        /// <summary>
        /// Draws the channel label in the label column.
        /// Uses <see cref="EegLabel.Resolve"/> for the fallback "CH{n}" label
        /// so the logic is not duplicated across the codebase.
        /// </summary>
        private void DrawChannelLabel(int channelIndex, double rowCenter)
        {
            string label = EegLabel.Resolve(ChannelLabels, channelIndex);

            TextBlock tb = new TextBlock
            {
                Text = label,
                FontSize = 10,
                Foreground = Brushes.Black,
                Width = LabelColumnWidth - 4,
                TextAlignment = TextAlignment.Right
            };

            Canvas.SetLeft(tb, 2);
            Canvas.SetTop(tb, rowCenter - 7);
            PlotCanvas.Children.Add(tb);
        }

        /// <summary>
        /// Builds and adds a frozen StreamGeometry path for one channel's samples.
        ///
        /// Normalisation: each channel is normalised independently using its own
        /// min and max, so every trace fills its row regardless of absolute
        /// amplitude. This is a display-only normalisation — the raw sample values
        /// in ChannelData are not modified.
        ///
        /// Flat channels (all samples identical) are drawn as a horizontal line
        /// through the row centre to avoid division by zero.
        ///
        /// Single-pass min/max: the array is scanned once to find both min and max.
        /// Using LINQ Min() and Max() would scan the array twice.
        ///
        /// StreamGeometry + Freeze: faster than Polyline/PointCollection because
        /// WPF skips re-tessellation on frozen geometries and bypasses hit-testing
        /// overhead from the PointCollection change-notification system.
        /// </summary>
        private void DrawChannelTrace(int[] samples, int channelIndex, double rowCenter, double rowHeight, double plotWidth)
        {
            if (samples == null || samples.Length == 0) return;

            double zoomFactor = GetChannelZoomFactor(channelIndex);
            double rowTop = rowCenter - rowHeight / 2.0;
            double rowBottom = rowTop + rowHeight;

            int min = samples[0];
            int max = samples[0];
            foreach (int v in samples)
            {
                if (v < min) min = v;
                if (v > max) max = v;
            }

            int range = max - min;
            bool flat = range == 0;

            double ToY(int sample)
            {
                double normalised = flat ? 0.0 : (sample - min) / (double)range - 0.5;
                double y = rowCenter - normalised * rowHeight * AmplitudeScale * zoomFactor;

                // Keep high zoom values from spilling into neighboring channel rows.
                return Math.Max(rowTop + 1, Math.Min(rowBottom - 1, y));
            }

            int visibleColumns = Math.Max(2, (int)Math.Ceiling(plotWidth));

            StreamGeometry geom = new StreamGeometry();
            using (StreamGeometryContext ctx = geom.Open())
            {
                // Do not draw more horizontal detail than the screen can show.
                // For dense EEG windows this reduces tens of thousands of points
                // per channel down to roughly one min/max envelope per pixel column.
                if (samples.Length > visibleColumns * 2)
                {
                    int columnCount = Math.Min(visibleColumns, samples.Length);

                    for (int column = 0; column < columnCount; column++)
                    {
                        int start = (int)((long)column * samples.Length / columnCount);
                        int end = (int)((long)(column + 1) * samples.Length / columnCount);

                        if (end <= start)
                            end = Math.Min(samples.Length, start + 1);

                        int bucketMin = samples[start];
                        int bucketMax = samples[start];

                        for (int i = start + 1; i < end; i++)
                        {
                            int sample = samples[i];
                            if (sample < bucketMin) bucketMin = sample;
                            if (sample > bucketMax) bucketMax = sample;
                        }

                        double x = LabelColumnWidth +
                                   column / (double)Math.Max(1, columnCount - 1) * plotWidth;

                        ctx.BeginFigure(new Point(x, ToY(bucketMin)), isFilled: false, isClosed: false);
                        ctx.LineTo(new Point(x, ToY(bucketMax)), isStroked: true, isSmoothJoin: false);
                    }
                }
                else
                {
                    double xStep = plotWidth / Math.Max(1, samples.Length - 1);
                    ctx.BeginFigure(new Point(LabelColumnWidth, ToY(samples[0])), isFilled: false, isClosed: false);

                    for (int i = 1; i < samples.Length; i++)
                    {
                        ctx.LineTo(
                            new Point(LabelColumnWidth + i * xStep, ToY(samples[i])),
                            isStroked: true,
                            isSmoothJoin: false);
                    }
                }
            }

            geom.Freeze();

            PlotCanvas.Children.Add(new Path
            {
                Data = geom,
                Stroke = Brushes.DarkBlue,
                StrokeThickness = 0.8,
                IsHitTestVisible = false
            });
        }

        private double GetChannelZoomFactor(int channelIndex)
        {
            double[] factors = ChannelZoomFactors;

            if (factors == null || channelIndex < 0 || channelIndex >= factors.Length)
                return 1.0;

            double factor = factors[channelIndex];

            if (double.IsNaN(factor) || double.IsInfinity(factor))
                return 1.0;

            return Math.Max(0.25, Math.Min(4.0, factor));
        }

        /// <summary>
        /// Draws a thin horizontal line between channel rows.
        /// Skipped for rowTop == 0 (the top of the first row has no row above it).
        /// </summary>
        private void DrawRowDivider(double rowTop, double canvasWidth)
        {
            if (rowTop <= 0) return;

            PlotCanvas.Children.Add(new Line
            {
                X1 = 0,
                Y1 = rowTop,
                X2 = canvasWidth,
                Y2 = rowTop,
                Stroke = Brushes.LightGray,
                StrokeThickness = 0.5,
                IsHitTestVisible = false
            });
        }

        /// <summary>
        /// Draws a time axis along the bottom of the canvas.
        /// A short vertical tick mark is drawn at every second.
        /// A text label is drawn every 10 seconds to avoid crowding.
        /// Absolute time = StartSecond + s so labels remain correct regardless
        /// of where in the recording the current window starts.
        /// </summary>
        private void DrawTimeAxis(double canvasWidth, double canvasHeight, double plotWidth)
        {
            if (WindowSeconds <= 0) return;

            double pixelsPerSecond = plotWidth / WindowSeconds;

            for (int s = 0; s <= WindowSeconds; s++)
            {
                double x = LabelColumnWidth + s * pixelsPerSecond;

                PlotCanvas.Children.Add(new Line
                {
                    X1 = x,
                    Y1 = canvasHeight - 14,
                    X2 = x,
                    Y2 = canvasHeight,
                    Stroke = Brushes.Gray,
                    StrokeThickness = 0.8,
                    IsHitTestVisible = false
                });

                if (s % 10 == 0)
                {
                    TextBlock label = new TextBlock
                    {
                        Text = $"{StartSecond + s}s",
                        FontSize = 9,
                        Foreground = Brushes.Gray
                    };

                    Canvas.SetLeft(label, x + 2);
                    Canvas.SetTop(label, canvasHeight - 13);
                    PlotCanvas.Children.Add(label);
                }
            }
        }

        private void DrawHighlightedChannelOverlay(int channelCount, double rowHeight, double plotWidth)
        {
            if (HighlightedChannelIndex is not int channelIndex)
                return;

            if (channelIndex < 0 || channelIndex >= channelCount)
                return;

            var highlightRect = new Rectangle
            {
                Width = plotWidth,
                Height = rowHeight,
                Fill = HighlightedChannelFill,
                Stroke = HighlightedChannelStroke,
                StrokeThickness = 2.5,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(highlightRect, LabelColumnWidth);
            Canvas.SetTop(highlightRect, channelIndex * rowHeight);
            AddOverlayElement(highlightRect);
        }

        /// <summary>
        /// Draws a translucent red rectangle (or a single vertical line on a
        /// first-click-only selection) over the chosen channel row.
        /// Clips to the visible window so panning doesn't leave orphan boxes.
        /// </summary>
        private void DrawSelectionOverlay(double canvasWidth, double canvasHeight, double plotWidth)
        {

            if (ChannelData == null || ChannelData.Length == 0) return;
            if (WindowSeconds <= 0) return;

            int channelCount = ChannelData.Length;
            double rowHeight = canvasHeight / channelCount;
            double pixelsPerSecond = plotWidth / WindowSeconds;
            int windowEnd = StartSecond + WindowSeconds;

            DrawHighlightedChannelOverlay(channelCount, rowHeight, plotWidth);

            if (SavedSelections != null)
            {
                foreach (SavedSeizureSelection saved in SavedSelections)
                {
                    // Skip if entirely outside the visible window.
                    if (saved.EndSecond <= StartSecond || saved.StartSecond >= windowEnd)
                        continue;

                    if (saved.ChannelIndex < 0 || saved.ChannelIndex >= channelCount)
                        continue;

                    double savedRowTop = saved.ChannelIndex * rowHeight;

                    // Clamp to visible window so partial overlaps don't draw off-canvas.
                    int clampedStart = Math.Max(saved.StartSecond, StartSecond);
                    int clampedEnd = Math.Min(saved.EndSecond, windowEnd);

                    double sx1 = LabelColumnWidth + (clampedStart - StartSecond) * pixelsPerSecond;
                    double sx2 = LabelColumnWidth + (clampedEnd - StartSecond) * pixelsPerSecond;
                    double sWidth = sx2 - sx1;

                    if (sWidth < 1) continue;

                    var savedRect = new Rectangle
                    {
                        Width = sWidth,
                        Height = rowHeight,
                        Fill = SavedSelectionFill,
                        Stroke = SavedSelectionStroke,
                        StrokeThickness = 1.5,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(savedRect, sx1);
                    Canvas.SetTop(savedRect, savedRowTop);
                    AddOverlayElement(savedRect);
                }
            }

            if (SelectionStartSecond == null || SelectionChannelIndex == null) return;

            double rowTop = SelectionChannelIndex.Value * rowHeight;

            int start = SelectionStartSecond.Value;
            int end = SelectionEndSecond ?? start;

            double x1 = LabelColumnWidth + (start - StartSecond) * pixelsPerSecond;
            double x2 = LabelColumnWidth + (end - StartSecond) * pixelsPerSecond;

            double left = Math.Min(x1, x2);
            double right = Math.Max(x1, x2);

            double plotLeft = LabelColumnWidth;
            double plotRight = LabelColumnWidth + plotWidth;
            left = Math.Max(left, plotLeft);
            right = Math.Min(right, plotRight);

            if (right < plotLeft || left > plotRight) return;

            double width = right - left;

            if (width < 2)
            {
                AddOverlayElement(new Line
                {
                    X1 = left,
                    X2 = left,
                    Y1 = rowTop,
                    Y2 = rowTop + rowHeight,
                    Stroke = Brushes.Red,
                    StrokeThickness = 2,
                    IsHitTestVisible = false
                });
                return;
            }

            var rect = new Rectangle
            {
                Width = width,
                Height = rowHeight,
                Fill = ActiveSelectionFill,
                Stroke = Brushes.Red,
                StrokeThickness = 1.2,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, rowTop);
            AddOverlayElement(rect);
        }

        private static void OnPlaybackMarkerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            EEGPlot plot = (EEGPlot)d;

            if ((bool)e.NewValue)
                plot.StartPlaybackMarker();
            else
                plot.StopPlaybackMarker();
        }

        private static void OnPlaybackSecondChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            EEGPlot plot = (EEGPlot)d;

            plot.markerAnchorSecond = (int)e.NewValue;
            plot.markerStartTime = DateTime.Now;
            plot.UpdatePlaybackMarkerLine();
        }

        private static void OnPlaybackMarkerTimingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            EEGPlot plot = (EEGPlot)d;

            plot.markerAnchorSecond = plot.PlaybackSecond;
            plot.markerStartTime = DateTime.Now;
            plot.UpdatePlaybackMarkerLine();
        }

        private void StartPlaybackMarker()
        {
            markerAnchorSecond = PlaybackSecond;
            markerStartTime = DateTime.Now;
            playbackMarkerLine = null;
            EnsurePlaybackMarkerLine();
            UpdatePlaybackMarkerLine();
            playbackMarkerTimer.Start();
        }

        private void StopPlaybackMarker()
        {
            playbackMarkerTimer.Stop();

            if (playbackMarkerLine != null)
                playbackMarkerLine.Visibility = Visibility.Collapsed;
        }

        private void EnsurePlaybackMarkerLine()
        {
            if (playbackMarkerLine != null) return;

            playbackMarkerLine = new Line
            {
                Y1 = 0,
                Y2 = PlotCanvas.ActualHeight,
                Stroke = Brushes.LimeGreen,
                StrokeThickness = 3,
                IsHitTestVisible = false
            };

            PlotCanvas.Children.Add(playbackMarkerLine);
            Panel.SetZIndex(playbackMarkerLine, 999);
        }

        private void OnPlaybackMarkerTimerTick(object? sender, EventArgs e)
            => UpdatePlaybackMarkerLine();

        private void UpdatePlaybackMarkerLine()
        {
            if (!PlaybackMarkerRunning || WindowSeconds <= 0)
                return;

            double canvasHeight = PlotCanvas.ActualHeight;
            double plotWidth = PlotCanvas.ActualWidth - LabelColumnWidth;

            if (canvasHeight <= 0 || plotWidth <= 0)
                return;

            EnsurePlaybackMarkerLine();

            double elapsed = Math.Max(0, (DateTime.Now - markerStartTime).TotalSeconds);
            double secondsIntoWindow;

            // In fast mode PlaybackMarkerDurationSeconds is the short screen-change
            // delay, so sweep across the displayed window during that delay.
            // In real-time mode it equals the window length, so use the absolute
            // PlaybackSecond and keep the marker aligned with the video clock.
            bool fastSweep = PlaybackMarkerDurationSeconds > 0 &&
                             PlaybackMarkerDurationSeconds < WindowSeconds;

            if (fastSweep)
            {
                double progress = elapsed / Math.Max(1, PlaybackMarkerDurationSeconds);
                progress = Math.Max(0, Math.Min(1, progress));
                secondsIntoWindow = progress * WindowSeconds;
            }
            else
            {
                double effectiveSecond = markerAnchorSecond + elapsed;
                secondsIntoWindow = effectiveSecond - StartSecond;
            }

            // Clamp instead of hiding. This prevents the marker from disappearing
            // for a fraction of a second if the UI timer and playback timer are
            // not processed on exactly the same dispatcher frame.
            secondsIntoWindow = Math.Max(0, Math.Min(WindowSeconds, secondsIntoWindow));

            double x = LabelColumnWidth + (secondsIntoWindow / WindowSeconds) * plotWidth;

            playbackMarkerLine!.X1 = x;
            playbackMarkerLine.X2 = x;
            playbackMarkerLine.Y1 = 0;
            playbackMarkerLine.Y2 = canvasHeight;
            playbackMarkerLine.Visibility = Visibility.Visible;

            Panel.SetZIndex(playbackMarkerLine, 999);
        }

    }
}