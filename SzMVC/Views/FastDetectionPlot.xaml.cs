/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// This class helps plot the seizures detected by the FastDetectionService. It is a WPF 
/// UserControl that displays a list of FastDetectionSnippet objects, each representing a 
/// snippet of EEG data around a detected seizure event. The control allows for zooming in 
/// on specific channels and toggling the selection of snippets via mouse clicks.
/// </summary>

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SzMVC.ViewModels;
using UserControl = System.Windows.Controls.UserControl;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using Line = System.Windows.Shapes.Line;
using Path = System.Windows.Shapes.Path;
using Rectangle = System.Windows.Shapes.Rectangle;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;

namespace SzMVC.Views
{
    public partial class FastDetectionPlot : UserControl
    {
        private const double LabelColumnWidth = 135;
        private const double AmplitudeScale = 0.42;

        private static readonly System.Windows.Media.Brush DarkPlotSurfaceBrush = CreateFrozenBrush(Color.FromRgb(0x0C, 0x12, 0x20));
        private static readonly System.Windows.Media.Brush LightPlotSurfaceBrush = CreateFrozenBrush(Colors.White);
        private static readonly System.Windows.Media.Brush DarkOddRowFill = CreateFrozenBrush(Color.FromRgb(0x16, 0x20, 0x2E));
        private static readonly System.Windows.Media.Brush LightOddRowFill = CreateFrozenBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
        private static readonly System.Windows.Media.Brush DarkSelectedRowFill = CreateFrozenBrush(Color.FromArgb(48, 0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightSelectedRowFill = CreateFrozenBrush(Color.FromRgb(0xDD, 0xDD, 0xDD));
        private static readonly System.Windows.Media.Brush DarkRowSeparatorBrush = CreateFrozenBrush(Color.FromArgb(70, 0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightRowSeparatorBrush = CreateFrozenBrush(Color.FromRgb(0xB8, 0xB8, 0xB8));
        private static readonly System.Windows.Media.Brush DarkSignalStrokeBrush = CreateFrozenBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightSignalStrokeBrush = CreateFrozenBrush(Colors.Black);
        private static readonly System.Windows.Media.Brush DarkBrightTextBrush = CreateFrozenBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        private static readonly System.Windows.Media.Brush LightBrightTextBrush = CreateFrozenBrush(Colors.Black);
        private static readonly System.Windows.Media.Brush DarkMutedTextBrush = CreateFrozenBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        private static readonly System.Windows.Media.Brush LightMutedTextBrush = CreateFrozenBrush(Color.FromRgb(0x55, 0x55, 0x55));
        private static readonly System.Windows.Media.Brush DarkSelectedTextBrush = CreateFrozenBrush(Color.FromRgb(0x67, 0xE8, 0xF9));
        private static readonly System.Windows.Media.Brush LightSelectedTextBrush = CreateFrozenBrush(Colors.Black);

        private System.Windows.Media.Brush PlotSurfaceBrush => IsLightMode ? LightPlotSurfaceBrush : DarkPlotSurfaceBrush;
        private System.Windows.Media.Brush OddRowFill => IsLightMode ? LightOddRowFill : DarkOddRowFill;
        private System.Windows.Media.Brush SelectedRowFill => IsLightMode ? LightSelectedRowFill : DarkSelectedRowFill;
        private System.Windows.Media.Brush RowSeparatorBrush => IsLightMode ? LightRowSeparatorBrush : DarkRowSeparatorBrush;
        private System.Windows.Media.Brush SignalStrokeBrush => IsLightMode ? LightSignalStrokeBrush : DarkSignalStrokeBrush;
        private System.Windows.Media.Brush BrightTextBrush => IsLightMode ? LightBrightTextBrush : DarkBrightTextBrush;
        private System.Windows.Media.Brush MutedTextBrush => IsLightMode ? LightMutedTextBrush : DarkMutedTextBrush;
        private System.Windows.Media.Brush SelectedTextBrush => IsLightMode ? LightSelectedTextBrush : DarkSelectedTextBrush;

        public static readonly DependencyProperty SnippetsProperty =
            DependencyProperty.Register(
                nameof(Snippets),
                typeof(FastDetectionSnippet[]),
                typeof(FastDetectionPlot),
                new PropertyMetadata(Array.Empty<FastDetectionSnippet>(), OnPlotDataChanged));

        public static readonly DependencyProperty ChannelZoomFactorsProperty =
            DependencyProperty.Register(
                nameof(ChannelZoomFactors),
                typeof(double[]),
                typeof(FastDetectionPlot),
                new PropertyMetadata(Array.Empty<double>(), OnPlotDataChanged));

        public static readonly DependencyProperty ToggleSelectionCommandProperty =
            DependencyProperty.Register(
                nameof(ToggleSelectionCommand),
                typeof(ICommand),
                typeof(FastDetectionPlot),
                new PropertyMetadata(null));

        public static readonly DependencyProperty IsLightModeProperty =
            DependencyProperty.Register(
                nameof(IsLightMode), typeof(bool), typeof(FastDetectionPlot),
                new PropertyMetadata(false, OnThemeChanged));

        public FastDetectionSnippet[] Snippets
        {
            get => (FastDetectionSnippet[])GetValue(SnippetsProperty);
            set => SetValue(SnippetsProperty, value);
        }

        public double[] ChannelZoomFactors
        {
            get => (double[])GetValue(ChannelZoomFactorsProperty);
            set => SetValue(ChannelZoomFactorsProperty, value);
        }

        public ICommand? ToggleSelectionCommand
        {
            get => (ICommand?)GetValue(ToggleSelectionCommandProperty);
            set => SetValue(ToggleSelectionCommandProperty, value);
        }

        public bool IsLightMode
        {
            get => (bool)GetValue(IsLightModeProperty);
            set => SetValue(IsLightModeProperty, value);
        }

        public FastDetectionPlot()
        {
            InitializeComponent();
            PlotCanvas.Background = PlotSurfaceBrush;
            PlotCanvas.SizeChanged += (_, __) => Redraw();
            PlotCanvas.MouseLeftButtonDown += OnPlotMouseLeftButtonDown;
        }

        private static void OnPlotDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((FastDetectionPlot)d).Redraw();

        private static void OnThemeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            FastDetectionPlot plot = (FastDetectionPlot)d;
            plot.Background = plot.PlotSurfaceBrush;
            plot.PlotCanvas.Background = plot.PlotSurfaceBrush;
            plot.Redraw();
        }

        private void OnPlotMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            FastDetectionSnippet[] snippets = Snippets ?? Array.Empty<FastDetectionSnippet>();

            if (snippets.Length == 0)
                return;

            double canvasHeight = PlotCanvas.ActualHeight;

            if (canvasHeight <= 0)
                return;

            Point point = e.GetPosition(PlotCanvas);
            double rowHeight = canvasHeight / snippets.Length;
            int rowIndex = Math.Max(0, Math.Min((int)(point.Y / rowHeight), snippets.Length - 1));
            FastDetectionSnippet snippet = snippets[rowIndex];

            if (ToggleSelectionCommand?.CanExecute(snippet) == true)
                ToggleSelectionCommand.Execute(snippet);
        }

        private void Redraw()
        {
            PlotCanvas.Children.Clear();

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;

            if (canvasWidth <= 0 || canvasHeight <= 0)
                return;

            FastDetectionSnippet[] snippets = Snippets ?? Array.Empty<FastDetectionSnippet>();

            if (snippets.Length == 0)
            {
                TextBlock emptyText = new TextBlock
                {
                    Text = "No fast detection snippets loaded.",
                    FontSize = 18,
                    FontFamily = new FontFamily("Segoe UI"),
                    Foreground = MutedTextBrush
                };

                Canvas.SetLeft(emptyText, 20);
                Canvas.SetTop(emptyText, 20);
                PlotCanvas.Children.Add(emptyText);
                return;
            }

            double plotWidth = canvasWidth - LabelColumnWidth;
            if (plotWidth <= 0)
                return;

            double rowHeight = canvasHeight / snippets.Length;

            for (int i = 0; i < snippets.Length; i++)
            {
                FastDetectionSnippet snippet = snippets[i];
                double rowTop = i * rowHeight;
                double rowCenter = rowTop + rowHeight / 2.0;

                DrawRowBackground(snippet, i, rowTop, canvasWidth, rowHeight);
                DrawRowDivider(rowTop, canvasWidth);
                DrawSnippetLabel(snippet, rowTop, rowHeight);
                DrawTrace(snippet, rowCenter, rowHeight, plotWidth);
            }
        }

        private void DrawRowBackground(FastDetectionSnippet snippet, int rowIndex, double rowTop, double canvasWidth, double rowHeight)
        {
            bool drawBackground = rowIndex % 2 == 1 || snippet.IsTemporarilySelected;

            if (!drawBackground)
                return;

            Rectangle background = new Rectangle
            {
                Width = canvasWidth,
                Height = rowHeight,
                Fill = snippet.IsTemporarilySelected ? SelectedRowFill : OddRowFill,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(background, 0);
            Canvas.SetTop(background, rowTop);
            PlotCanvas.Children.Add(background);
        }

        private void DrawRowDivider(double rowTop, double canvasWidth)
        {
            if (rowTop <= 0)
                return;

            PlotCanvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = canvasWidth,
                Y1 = rowTop,
                Y2 = rowTop,
                Stroke = RowSeparatorBrush,
                StrokeThickness = 0.7,
                IsHitTestVisible = false
            });
        }

        private void DrawSnippetLabel(FastDetectionSnippet snippet, double rowTop, double traceHeight)
        {
            string labelText = snippet.StackedDisplayText;

            if (snippet.IsTemporarilySelected)
                labelText += "\nTEMP SELECTED";

            TextBlock label = new TextBlock
            {
                Text = labelText,
                FontSize = 12,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                Foreground = snippet.IsTemporarilySelected ? SelectedTextBrush : BrightTextBrush,
                Width = LabelColumnWidth - 10,
                TextWrapping = TextWrapping.Wrap
            };

            Canvas.SetLeft(label, 8);
            Canvas.SetTop(label, rowTop + Math.Max(2, traceHeight / 2.0 - 28));
            PlotCanvas.Children.Add(label);
        }

        private void DrawTrace(FastDetectionSnippet snippet, double rowCenter, double rowHeight, double plotWidth)
        {
            int[] samples = snippet.Samples;
            if (samples == null || samples.Length == 0)
                return;

            double zoomFactor = GetChannelZoomFactor(snippet.ChannelIndex);
            double rowTop = rowCenter - rowHeight / 2.0;
            double rowBottom = rowTop + rowHeight;

            int min = samples[0];
            int max = samples[0];

            foreach (int value in samples)
            {
                if (value < min) min = value;
                if (value > max) max = value;
            }

            // Use long/double arithmetic, matching EEGPlot. For saturated or
            // near-full-scale Int32 data, max - min and sample - min can exceed
            // int.MaxValue and wrap to negative values, which draws nonsense traces.
            long range = (long)max - min;
            bool flat = range == 0;

            double ToY(int sample)
            {
                double normalized = flat ? 0.0 : (sample - (double)min) / range - 0.5;
                double y = rowCenter - normalized * rowHeight * AmplitudeScale * zoomFactor;
                return Math.Max(rowTop + 1, Math.Min(rowBottom - 1, y));
            }

            int visibleColumns = Math.Max(2, (int)Math.Ceiling(plotWidth));

            StreamGeometry geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                if (samples.Length > visibleColumns * 2)
                {
                    int columnCount = Math.Min(visibleColumns, samples.Length);

                    int BucketAverage(int start, int end)
                    {
                        if (end <= start)
                            end = Math.Min(samples.Length, start + 1);

                        long sum = 0;
                        int count = 0;

                        for (int i = start; i < end; i++)
                        {
                            sum += samples[i];
                            count++;
                        }

                        return count > 0 ? (int)(sum / count) : samples[start];
                    }

                    int firstEnd = Math.Max(1, samples.Length / columnCount);
                    context.BeginFigure(
                        new Point(LabelColumnWidth, ToY(BucketAverage(0, firstEnd))),
                        isFilled: false,
                        isClosed: false);

                    for (int column = 1; column < columnCount; column++)
                    {
                        int start = (int)((long)column * samples.Length / columnCount);
                        int end = (int)((long)(column + 1) * samples.Length / columnCount);

                        double x = LabelColumnWidth +
                                   column / (double)Math.Max(1, columnCount - 1) * plotWidth;

                        context.LineTo(
                            new Point(x, ToY(BucketAverage(start, end))),
                            isStroked: true,
                            isSmoothJoin: false);
                    }
                }
                else
                {
                    double xStep = plotWidth / Math.Max(1, samples.Length - 1);
                    context.BeginFigure(new Point(LabelColumnWidth, ToY(samples[0])), isFilled: false, isClosed: false);

                    for (int sampleIndex = 1; sampleIndex < samples.Length; sampleIndex++)
                    {
                        context.LineTo(
                            new Point(LabelColumnWidth + sampleIndex * xStep, ToY(samples[sampleIndex])),
                            isStroked: true,
                            isSmoothJoin: false);
                    }
                }
            }

            geometry.Freeze();

            PlotCanvas.Children.Add(new Path
            {
                Data = geometry,
                Stroke = SignalStrokeBrush,
                StrokeThickness = 1.1,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            });
        }

        private static System.Windows.Media.Brush CreateFrozenBrush(Color color)
        {
            SolidColorBrush brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private double GetChannelZoomFactor(int channelIndex)
        {
            double[] factors = ChannelZoomFactors;

            if (factors == null || channelIndex < 0 || channelIndex >= factors.Length)
                return 1.0;

            double factor = factors[channelIndex];

            if (double.IsNaN(factor) || double.IsInfinity(factor))
                return 1.0;

            return Math.Max(
                ChannelZoomSetting.MinimumZoomFactor,
                Math.Min(ChannelZoomSetting.ManualMaximumZoomFactor, factor));
        }
    }
}
