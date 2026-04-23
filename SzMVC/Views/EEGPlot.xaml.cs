using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SzMVC.Views
{
    public partial class EEGPlot : UserControl
    {
        private const double LabelColumnWidth = 48;
        private const double AmplitudeScale = 0.45;

        public static readonly DependencyProperty ChannelDataProperty =
            DependencyProperty.Register(nameof(ChannelData), typeof(int[][]), typeof(EEGPlot),
                new PropertyMetadata(Array.Empty<int[]>(), OnPlotDataChanged));

        public static readonly DependencyProperty ChannelLabelsProperty =
            DependencyProperty.Register(nameof(ChannelLabels), typeof(string[]), typeof(EEGPlot),
                new PropertyMetadata(Array.Empty<string>(), OnPlotDataChanged));

        public static readonly DependencyProperty SampleRateProperty =
            DependencyProperty.Register(nameof(SampleRate), typeof(int), typeof(EEGPlot),
                new PropertyMetadata(0, OnPlotDataChanged));

        public static readonly DependencyProperty StartSecondProperty =
            DependencyProperty.Register(nameof(StartSecond), typeof(int), typeof(EEGPlot),
                new PropertyMetadata(0, OnPlotDataChanged));

        public static readonly DependencyProperty WindowSecondsProperty =
            DependencyProperty.Register(nameof(WindowSeconds), typeof(int), typeof(EEGPlot),
                new PropertyMetadata(0, OnPlotDataChanged));

        public int[][] ChannelData
        {
            get => (int[][])GetValue(ChannelDataProperty);
            set => SetValue(ChannelDataProperty, value);
        }

        public string[] ChannelLabels
        {
            get => (string[])GetValue(ChannelLabelsProperty);
            set => SetValue(ChannelLabelsProperty, value);
        }

        public int SampleRate
        {
            get => (int)GetValue(SampleRateProperty);
            set => SetValue(SampleRateProperty, value);
        }

        public int StartSecond
        {
            get => (int)GetValue(StartSecondProperty);
            set => SetValue(StartSecondProperty, value);
        }

        public int WindowSeconds
        {
            get => (int)GetValue(WindowSecondsProperty);
            set => SetValue(WindowSecondsProperty, value);
        }

        private static void OnPlotDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((EEGPlot)d).Redraw();

        public EEGPlot()
        {
            InitializeComponent();
            PlotCanvas.SizeChanged += (_, __) => Redraw();
        }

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
            double xStep = plotWidth / Math.Max(1, samples.Length - 1);

            PointCollection points = new PointCollection(samples.Length);

            for (int i = 0; i < samples.Length; i++)
            {
                double x = LabelColumnWidth + i * xStep;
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
                    StrokeThickness = 0.8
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
    }
}