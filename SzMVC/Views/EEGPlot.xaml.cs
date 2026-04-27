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
/// </summary>

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SzMVC.Views
{
    public partial class EEGPlot : UserControl
    {
        /// <summary>
        /// Pixel width reserved on the left side of the canvas for channel labels.
        /// All waveform drawing begins at this x offset.
        /// </summary>
        private const double LabelColumnWidth = 48;

        /// <summary>
        /// Fraction of each row's height used as the peak-to-peak amplitude range.
        /// 0.45 means the waveform uses 90% of the row height (0.45 above and
        /// below centre), leaving a small margin between adjacent channel rows.
        /// </summary>
        private const double AmplitudeScale = 0.45;

        public static readonly DependencyProperty ChannelDataProperty =
            DependencyProperty.Register(
                nameof(ChannelData),           // property name as string (must match CLR property)
                typeof(int[][]),               // type of the property value
                typeof(EEGPlot),              // type of the control that owns this property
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

        /// <summary>
        /// Raw EEG sample data indexed as [channel][sample]. 
        /// Triggers a full redraw.
        /// </summary>
        public int[][] ChannelData
        {
            get => (int[][])GetValue(ChannelDataProperty);
            set => SetValue(ChannelDataProperty, value);
        }

        /// <summary>
        /// Channel label strings from the ACQ file header.
        /// Drawn in the label column on the left of each channel row.
        /// </summary>
        public string[] ChannelLabels
        {
            get => (string[])GetValue(ChannelLabelsProperty);
            set => SetValue(ChannelLabelsProperty, value);
        }

        /// <summary>
        /// Samples per second. 
        /// </summary>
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
        /// Used to space time-axis tick marks correctly.
        /// </summary>
        public int WindowSeconds
        {
            get => (int)GetValue(WindowSecondsProperty);
            set => SetValue(WindowSecondsProperty, value);
        }

        /// <summary>
        /// Called by WPF whenever any registered DependencyProperty value changes.
        /// Casts the sender to EEGPlot and triggers a full canvas redraw.
        /// This single callback handles all five properties so that a redraw
        /// occurs regardless of which property changed.
        /// </summary>
        private static void OnPlotDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((EEGPlot)d).Redraw();

        /// <summary>
        /// Initializes the UserControl and wires a redraw on canvas resize.
        /// </summary>
        public EEGPlot()
        {
            InitializeComponent();
            PlotCanvas.SizeChanged += (_, __) => Redraw();
        }

        /// <summary>
        /// Clears and redraws the entire canvas.
        ///
        /// Layout: the canvas is divided into equal-height rows, one per channel.
        /// Each row contains a label on the left and a waveform polyline on the right.
        /// A time axis with tick marks and second labels runs along the bottom.
        ///
        /// Returns early if there is no data or if the canvas has not been
        /// laid out yet (ActualWidth/Height are 0 during initialisation).
        /// </summary>
        private void Redraw()
        {
            PlotCanvas.Children.Clear();

            int[][] data = ChannelData;
            if (data == null || data.Length == 0) return;

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;
            if (canvasWidth <= 0 || canvasHeight <= 0) return;

            int channelCount = data.Length;
            double rowHeight = canvasHeight / channelCount;

            // plotWidth is the drawable area after subtracting the label column.
            // All x-coordinates for waveform points start at LabelColumnWidth.
            double plotWidth = canvasWidth - LabelColumnWidth;

            for (int c = 0; c < channelCount; c++)
            {
                double rowTop = c * rowHeight;
                double rowCenter = rowTop + rowHeight / 2.0;

                DrawRowDivider(rowTop, canvasWidth);
                DrawChannelLabel(c, rowCenter);
                DrawChannelTrace(data[c], rowCenter, rowHeight, plotWidth);
            }

            DrawTimeAxis(canvasWidth, canvasHeight, plotWidth);
        }

        /// <summary>
        /// Draws the channel label (e.g. "G5", "CH0") in the label column.
        /// Falls back to "CH{index}" if the label array is shorter than expected.
        /// Positioned to be roughly vertically centred in the row.
        /// </summary>
        private void DrawChannelLabel(int channelIndex, double rowCenter)
        {
            string[] labels = ChannelLabels;
            string label = labels != null && channelIndex < labels.Length
                ? labels[channelIndex]
                : $"CH{channelIndex}";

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
        /// Builds and adds a Polyline for one channel's samples.
        ///
        /// Normalisation: each channel is normalised independently using its own
        /// min and max, so every trace fills its row regardless of absolute
        /// amplitude. This is a display-only normalisation — the raw sample values
        /// in ChannelData are not modified.
        ///
        /// Flat channels (all samples identical) are drawn as a horizontal line
        /// through the row centre to avoid division by zero.
        ///
        /// Single-pass min/max: the array is scanned once to find both min and
        /// max. Using LINQ Min() and Max() would scan the array twice.
        /// </summary>
        /// <param name="samples">Raw Int32 samples for this channel.</param>
        /// <param name="rowCenter">Y coordinate of the row's centre line.</param>
        /// <param name="rowHeight">Total pixel height of this channel's row.</param>
        /// <param name="plotWidth">Pixel width available for the waveform.</param>
        private void DrawChannelTrace(int[] samples, double rowCenter, double rowHeight, double plotWidth)
        {
            if (samples == null || samples.Length == 0) return;

            int min = samples[0];
            int max = samples[0];
            foreach (int v in samples)
            {
                if (v < min) min = v;
                if (v > max) max = v;
            }

            int range = max - min;
            bool flat = range == 0;

            // xStep is the horizontal distance between consecutive samples.
            // Divides plotWidth evenly across all samples.
            double xStep = plotWidth / Math.Max(1, samples.Length - 1);

            PointCollection points = new PointCollection(samples.Length);

            for (int i = 0; i < samples.Length; i++)
            {
                double x = LabelColumnWidth + i * xStep;

                // Normalise to [-0.5, +0.5] so the waveform is centred on the row.
                // Multiply by rowHeight * AmplitudeScale to convert to pixels.
                // Y is inverted (subtracted from rowCenter) because canvas Y
                // increases downward but signal amplitude increases upward.
                double normalised = flat ? 0.0 : (samples[i] - min) / (double)range - 0.5;
                double y = rowCenter - normalised * rowHeight * AmplitudeScale;

                points.Add(new Point(x, y));
            }

            PlotCanvas.Children.Add(new Polyline
            {
                Points = points,
                Stroke = Brushes.DarkBlue,
                StrokeThickness = 0.8
            });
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
                StrokeThickness = 0.5
            });
        }

        /// <summary>
        /// Draws a time axis along the bottom of the canvas.
        /// A short vertical tick mark is drawn at every second.
        /// A text label showing the absolute recording time is drawn every 10 seconds
        /// to avoid crowding (at typical window widths, per-second labels overlap).
        ///
        /// Absolute time = StartSecond + s, so labels remain correct regardless
        /// of where in the recording the current window starts.
        /// </summary>
        private void DrawTimeAxis(double canvasWidth, double canvasHeight, double plotWidth)
        {
            if (WindowSeconds <= 0) return;

            // pixelsPerSecond converts a time offset in seconds to an x offset in pixels.
            double pixelsPerSecond = plotWidth / WindowSeconds;

            for (int s = 0; s <= WindowSeconds; s++)
            {
                double x = LabelColumnWidth + s * pixelsPerSecond;

                // Tick mark at every second.
                PlotCanvas.Children.Add(new Line
                {
                    X1 = x,
                    Y1 = canvasHeight - 14,
                    X2 = x,
                    Y2 = canvasHeight,
                    Stroke = Brushes.Gray,
                    StrokeThickness = 0.8
                });

                // Text label every 10 seconds.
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
    }
}
