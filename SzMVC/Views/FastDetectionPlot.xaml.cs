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
        private const double LabelColumnWidth = 180;
        private const double AutoZoomReferenceFactor = 1.5;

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

        public static readonly DependencyProperty SnippetZoomFactorsProperty =
            DependencyProperty.Register(
                nameof(SnippetZoomFactors),
                typeof(double[]),
                typeof(FastDetectionPlot),
                new PropertyMetadata(Array.Empty<double>(), OnPlotDataChanged));

        public static readonly DependencyProperty DisplayReferenceAmplitudeProperty =
            DependencyProperty.Register(
                nameof(DisplayReferenceAmplitude),
                typeof(double),
                typeof(FastDetectionPlot),
                new PropertyMetadata(1.0, OnPlotDataChanged));

        public static readonly DependencyProperty IsAutoZoomEnabledProperty =
            DependencyProperty.Register(
                nameof(IsAutoZoomEnabled), typeof(bool), typeof(FastDetectionPlot),
                new PropertyMetadata(false, OnPlotDataChanged));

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

        /// <summary>
        /// One zoom factor per displayed row, allowing detections from different
        /// hours on the same page to use their own automatic scale.
        /// </summary>
        public double[] SnippetZoomFactors
        {
            get => (double[])GetValue(SnippetZoomFactorsProperty);
            set => SetValue(SnippetZoomFactorsProperty, value);
        }

        /// <summary>
        /// Recording-wide raw amplitude reference shared with the normal EEG plot.
        /// </summary>
        public double DisplayReferenceAmplitude
        {
            get => (double)GetValue(DisplayReferenceAmplitudeProperty);
            set => SetValue(DisplayReferenceAmplitudeProperty, value);
        }

        /// <summary>Fits visible peaks within the row only while automatic zoom is enabled.</summary>
        public bool IsAutoZoomEnabled
        {
            get => (bool)GetValue(IsAutoZoomEnabledProperty);
            set => SetValue(IsAutoZoomEnabledProperty, value);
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
                DrawTrace(snippet, i, rowCenter, rowHeight, plotWidth);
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

        /// <summary>Shows the channel, displayed time range, and selection status centered within the row.</summary>
        private void DrawSnippetLabel(FastDetectionSnippet snippet, double rowTop, double traceHeight)
        {
            string labelText = $"{snippet.StackedDisplayText}\n{snippet.StartSecond}-{snippet.EndSecond} seconds";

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
                TextWrapping = TextWrapping.Wrap,
                IsHitTestVisible = false
            };

            label.Measure(new System.Windows.Size(label.Width, double.PositiveInfinity));
            Canvas.SetLeft(label, 8);
            Canvas.SetTop(label, rowTop + Math.Max(2, (traceHeight - label.DesiredSize.Height) / 2.0));
            PlotCanvas.Children.Add(label);
        }

        /// <summary>
        /// Centers raw samples and applies the normal EEG amplitude scale. Dense
        /// snippets connect their first, minimum, maximum, and last samples in
        /// time order, so peaks remain visible without gaps between columns.
        /// Automatic zoom fits the full displayed peak inside its row.
        /// </summary>
        private void DrawTrace(FastDetectionSnippet snippet, int snippetIndex, double rowCenter, double rowHeight, double plotWidth)
        {
            int[] samples = snippet.Samples;
            if (samples == null || samples.Length == 0)
                return;

            double zoomFactor = GetSnippetZoomFactor(snippetIndex, snippet.ChannelIndex);
            double rowTop = rowCenter - rowHeight / 2.0;
            double rowBottom = rowTop + rowHeight;
            double usableHalfHeight = Math.Max(1.0, rowHeight / 2.0 - 1.0);
            double reference = DisplayReferenceAmplitude;

            if (double.IsNaN(reference) || double.IsInfinity(reference) || reference < 1.0)
                reference = 1.0;

            // Center only the displayed values. Double arithmetic also handles
            // saturated Int32 samples without subtraction/range overflow.
            double mean = 0.0;
            int minimum = samples[0];
            int maximum = samples[0];
            for (int i = 0; i < samples.Length; i++)
            {
                mean += (samples[i] - mean) / (i + 1.0);
                if (samples[i] < minimum) minimum = samples[i];
                if (samples[i] > maximum) maximum = samples[i];
            }

            if (IsAutoZoomEnabled)
                zoomFactor = EegTraceRenderer.LimitAutoZoom(zoomFactor, reference, mean, minimum, maximum);

            double ToY(int sample)
            {
                double centeredValue = (sample - mean) / reference;
                double y = rowCenter - centeredValue * usableHalfHeight * zoomFactor / AutoZoomReferenceFactor;
                return Math.Max(rowTop + 1, Math.Min(rowBottom - 1, y));
            }

            StreamGeometry geometry = EegTraceRenderer.CreateGeometry(samples, LabelColumnWidth, plotWidth, ToY);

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

        /// <summary>
        /// Prefers the row-specific automatic/manual factor supplied by the view
        /// model. The channel factors remain a fallback; neither path caps auto zoom.
        /// </summary>
        private double GetSnippetZoomFactor(int snippetIndex, int channelIndex)
        {
            double[] snippetFactors = SnippetZoomFactors;
            double[] channelFactors = ChannelZoomFactors;
            double factor = AutoZoomReferenceFactor;

            if (snippetFactors != null && snippetIndex >= 0 && snippetIndex < snippetFactors.Length)
                factor = snippetFactors[snippetIndex];
            else if (channelFactors != null && channelIndex >= 0 && channelIndex < channelFactors.Length)
                factor = channelFactors[channelIndex];

            if (double.IsNaN(factor) || double.IsInfinity(factor))
                return AutoZoomReferenceFactor;

            return Math.Max(ChannelZoomSetting.MinimumZoomFactor, factor);
        }
    }
}
