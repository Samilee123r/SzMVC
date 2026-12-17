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
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SzMVC.ViewModels;
using System.Collections.Generic;
using System.Windows.Threading;
using UserControl = System.Windows.Controls.UserControl;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using Path = System.Windows.Shapes.Path;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using WpfImage = System.Windows.Controls.Image;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;

namespace SzMVC.Views
{
    /// <summary>Shared peak fitting and continuous waveform geometry for both EEG displays.</summary>
    internal static class EegTraceRenderer
    {
        private const double AutoZoomReferenceFactor = 1.5;
        private const double AutoZoomTargetFillFraction = 0.90;

        /// <summary>Reduces automatic magnification when a displayed peak would reach a row boundary.</summary>
        internal static double LimitAutoZoom(double requestedZoom, double referenceAmplitude, double mean, int minimum, int maximum)
        {
            double centeredPeak = Math.Max(Math.Abs(minimum - mean), Math.Abs(maximum - mean));

            if (centeredPeak <= 0.0)
                return requestedZoom;

            double fittingZoom = AutoZoomReferenceFactor * AutoZoomTargetFillFraction * referenceAmplitude / centeredPeak;

            // This is a display-only safeguard. It may go below the manual slider
            // minimum, and scales the entire trace instead of flattening its peaks.
            return Math.Min(requestedZoom, fittingZoom);
        }

        /// <summary>Connects first, minimum, maximum, and last samples per pixel bucket in time order.</summary>
        internal static StreamGeometry CreateGeometry(int[] samples, double plotLeft, double plotWidth, Func<int, double> toY)
        {
            StreamGeometry geometry = new StreamGeometry();

            if (samples.Length == 0 || plotWidth <= 0.0)
            {
                geometry.Freeze();
                return geometry;
            }

            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(new Point(plotLeft, toY(samples[0])), isFilled: false, isClosed: false);

                if (samples.Length == 1)
                {
                    context.LineTo(new Point(plotLeft + plotWidth, toY(samples[0])), isStroked: true, isSmoothJoin: false);
                }
                else
                {
                    int lastSampleIndex = 0;
                    double xStep = plotWidth / (samples.Length - 1.0);

                    // Add a sample once, keeping every segment connected and moving forward in time.
                    void AppendSample(int sampleIndex)
                    {
                        if (sampleIndex <= lastSampleIndex)
                            return;

                        context.LineTo(new Point(plotLeft + sampleIndex * xStep, toY(samples[sampleIndex])), isStroked: true, isSmoothJoin: false);
                        lastSampleIndex = sampleIndex;
                    }

                    int visibleColumns = Math.Max(2, (int)Math.Ceiling(plotWidth));

                    if (samples.Length > visibleColumns * 2)
                    {
                        for (int column = 0; column < visibleColumns; column++)
                        {
                            int start = (int)((long)column * samples.Length / visibleColumns);
                            int end = (int)((long)(column + 1) * samples.Length / visibleColumns);
                            int minimumIndex = start;
                            int maximumIndex = start;

                            for (int i = start + 1; i < end; i++)
                            {
                                if (samples[i] < samples[minimumIndex]) minimumIndex = i;
                                if (samples[i] > samples[maximumIndex]) maximumIndex = i;
                            }

                            AppendSample(start);
                            AppendSample(Math.Min(minimumIndex, maximumIndex));
                            AppendSample(Math.Max(minimumIndex, maximumIndex));
                            AppendSample(end - 1);
                        }
                    }
                    else
                    {
                        for (int i = 1; i < samples.Length; i++)
                            AppendSample(i);
                    }
                }
            }

            geometry.Freeze();
            return geometry;
        }
    }

    public sealed class SavedSeizureDeleteRequestedEventArgs : EventArgs
    {
        public SavedSeizureSelection Selection { get; }

        public SavedSeizureDeleteRequestedEventArgs(SavedSeizureSelection selection)
        {
            Selection = selection ?? throw new ArgumentNullException(nameof(selection));
        }
    }

    public partial class EEGPlot : UserControl
    {
        // ── Layout constants ──────────────────────────────────────────────────

        /// <summary>
        /// Pixel width reserved on the left side of the canvas for channel labels.
        /// All waveform drawing begins at this x offset.
        /// </summary>
        private const double LabelColumnWidth = 48;

        // Auto Zoom defines 1.5x as the factor at which a sample equal to the
        // recording RMS-limited reference reaches the usable row edge.
        private const double AutoZoomReferenceFactor = 1.5;
        private const double RawRmsArtifactLimitMultiplier = 6.0;

        // Dedicated spectrogram-mode layout. The heat map owns most of the canvas,
        // while one contained waveform row remains visible below it.
        private const double SpectrogramPlotLeft = 82.0;
        private const double SpectrogramRightMargin = 12.0;
        private const double SpectrogramTopMargin = 24.0;
        private const double SpectrogramBottomMargin = 38.0;
        private const double SpectrogramPanelGap = 46.0;
        private const double SpectrogramSignalHeightFraction = 0.16;
        private const double SpectrogramSignalMinimumHeight = 64.0;
        private const double SpectrogramSignalMaximumHeight = 110.0;
        private const double SpectrogramDisplayMaximumHz = 100.0;

        // Signal-screen palette. These brushes are frozen because Redraw creates
        // many lightweight shapes while playback advances. Each themed brush has a
        // dark and a light version; the properties below pick one from IsLightMode.
        // Seizure boxes keep the same red in both themes so they always stand out.
        private static readonly System.Windows.Media.Brush DarkPlotSurfaceBrush = CreateFrozenBrush(Color.FromRgb(0x0C, 0x12, 0x20));
        private static readonly System.Windows.Media.Brush LightPlotSurfaceBrush = CreateFrozenBrush(Colors.White);
        private static readonly System.Windows.Media.Brush DarkEvenRowFill = CreateFrozenBrush(Color.FromRgb(0x0B, 0x10, 0x17));
        private static readonly System.Windows.Media.Brush LightEvenRowFill = CreateFrozenBrush(Colors.White);
        private static readonly System.Windows.Media.Brush DarkOddRowFill = CreateFrozenBrush(Color.FromRgb(0x16, 0x20, 0x2E));
        private static readonly System.Windows.Media.Brush LightOddRowFill = CreateFrozenBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
        private static readonly System.Windows.Media.Brush DarkRowSeparatorBrush = CreateFrozenBrush(Color.FromArgb(70, 0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightRowSeparatorBrush = CreateFrozenBrush(Color.FromRgb(0xB8, 0xB8, 0xB8));
        private static readonly System.Windows.Media.Brush DarkTimeGuideBrush = CreateFrozenBrush(Color.FromArgb(72, 0x1E, 0x29, 0x3B));
        private static readonly System.Windows.Media.Brush LightTimeGuideBrush = CreateFrozenBrush(Color.FromArgb(60, 0x00, 0x00, 0x00));
        private static readonly System.Windows.Media.Brush DarkSignalStrokeBrush = CreateFrozenBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightSignalStrokeBrush = CreateFrozenBrush(Colors.Black);
        private static readonly System.Windows.Media.Brush DarkBrightTextBrush = CreateFrozenBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        private static readonly System.Windows.Media.Brush LightBrightTextBrush = CreateFrozenBrush(Colors.Black);
        private static readonly System.Windows.Media.Brush DarkMutedTextBrush = CreateFrozenBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        private static readonly System.Windows.Media.Brush LightMutedTextBrush = CreateFrozenBrush(Color.FromRgb(0x55, 0x55, 0x55));
        private static readonly System.Windows.Media.Brush DarkChannelLabelBackgroundBrush = CreateFrozenBrush(Color.FromArgb(230, 0x0C, 0x12, 0x20));
        private static readonly System.Windows.Media.Brush LightChannelLabelBackgroundBrush = CreateFrozenBrush(Color.FromArgb(230, 0xFF, 0xFF, 0xFF));
        private static readonly System.Windows.Media.Brush DarkPanelBorderBrush = CreateFrozenBrush(Color.FromRgb(0x33, 0x41, 0x55));
        private static readonly System.Windows.Media.Brush LightPanelBorderBrush = CreateFrozenBrush(Color.FromRgb(0x70, 0x70, 0x70));
        private static readonly System.Windows.Media.Brush DarkHighlightedChannelFill = CreateFrozenBrush(Color.FromArgb(28, 0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightHighlightedChannelFill = CreateFrozenBrush(Color.FromArgb(28, 0x00, 0x00, 0x00));
        private static readonly System.Windows.Media.Brush DarkHighlightedChannelStroke = CreateFrozenBrush(Color.FromArgb(210, 0x38, 0xBD, 0xF8));
        private static readonly System.Windows.Media.Brush LightHighlightedChannelStroke = CreateFrozenBrush(Color.FromArgb(210, 0x00, 0x00, 0x00));
        private static readonly System.Windows.Media.Brush DarkPlaybackMarkerBrush = CreateFrozenBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        private static readonly System.Windows.Media.Brush LightPlaybackMarkerBrush = CreateFrozenBrush(Color.FromRgb(0x05, 0x96, 0x69));

        private static readonly System.Windows.Media.Brush SelectionStrokeBrush = CreateFrozenBrush(Color.FromRgb(0xF4, 0x3F, 0x5E));
        private static readonly System.Windows.Media.Brush SavedSelectionFill = CreateFrozenBrush(Color.FromArgb(38, 0xF4, 0x3F, 0x5E));
        private static readonly System.Windows.Media.Brush SavedSelectionStroke = CreateFrozenBrush(Color.FromArgb(225, 0xF4, 0x3F, 0x5E));
        private static readonly System.Windows.Media.Brush ActiveSelectionFill = CreateFrozenBrush(Color.FromArgb(48, 0xF4, 0x3F, 0x5E));

        private System.Windows.Media.Brush PlotSurfaceBrush => IsLightMode ? LightPlotSurfaceBrush : DarkPlotSurfaceBrush;
        private System.Windows.Media.Brush EvenRowFill => IsLightMode ? LightEvenRowFill : DarkEvenRowFill;
        private System.Windows.Media.Brush OddRowFill => IsLightMode ? LightOddRowFill : DarkOddRowFill;
        private System.Windows.Media.Brush RowSeparatorBrush => IsLightMode ? LightRowSeparatorBrush : DarkRowSeparatorBrush;
        private System.Windows.Media.Brush TimeGuideBrush => IsLightMode ? LightTimeGuideBrush : DarkTimeGuideBrush;
        private System.Windows.Media.Brush SignalStrokeBrush => IsLightMode ? LightSignalStrokeBrush : DarkSignalStrokeBrush;
        private System.Windows.Media.Brush BrightTextBrush => IsLightMode ? LightBrightTextBrush : DarkBrightTextBrush;
        private System.Windows.Media.Brush MutedTextBrush => IsLightMode ? LightMutedTextBrush : DarkMutedTextBrush;
        private System.Windows.Media.Brush ChannelLabelBackgroundBrush => IsLightMode ? LightChannelLabelBackgroundBrush : DarkChannelLabelBackgroundBrush;
        private System.Windows.Media.Brush PanelBorderBrush => IsLightMode ? LightPanelBorderBrush : DarkPanelBorderBrush;
        private System.Windows.Media.Brush HighlightedChannelFill => IsLightMode ? LightHighlightedChannelFill : DarkHighlightedChannelFill;
        private System.Windows.Media.Brush HighlightedChannelStroke => IsLightMode ? LightHighlightedChannelStroke : DarkHighlightedChannelStroke;
        private System.Windows.Media.Brush PlaybackMarkerBrush => IsLightMode ? LightPlaybackMarkerBrush : DarkPlaybackMarkerBrush;

        /// <summary>
        /// Black-and-white light palette for the signal screen. Bound to
        /// MainWindowViewModel.IsLightMode. Changing it repaints the whole plot.
        /// </summary>
        public static readonly DependencyProperty IsLightModeProperty =
            DependencyProperty.Register(
                nameof(IsLightMode), typeof(bool), typeof(EEGPlot),
                new PropertyMetadata(false, OnThemeChanged));

        public bool IsLightMode
        {
            get => (bool)GetValue(IsLightModeProperty);
            set => SetValue(IsLightModeProperty, value);
        }

        private static void OnThemeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            EEGPlot plot = (EEGPlot)d;
            plot.PlotCanvas.Background = plot.PlotSurfaceBrush;

            // Redraw rebuilds every shape, including the playback marker line,
            // so all of them pick up the new palette.
            plot.ScheduleRedraw();
        }

        /// <summary>
        /// True while a redraw is queued on the dispatcher but has not yet run.
        /// Prevents the five sequential DP changes from RenderAtSecond from each
        /// firing a full canvas rebuild — only the last-queued pass actually runs.
        /// </summary>
        private bool _redrawPending;
        private bool _overlayRedrawPending;

        private readonly List<UIElement> overlayElements = new();

        public event EventHandler<SavedSeizureDeleteRequestedEventArgs>?
            SavedSeizureDeleteRequested;

        private bool isCaptureDragActive;
        private int captureDragChannelIndex = -1;
        private SeizureCapturePoint? lastCaptureDragPoint;

        private int[]? cachedSpectrogramSamples;
        private int cachedSpectrogramSampleRate;
        private BitmapSource? cachedSpectrogramBitmap;

        // MainWindowViewModel supplies the recording-wide centered, RMS-limited
        // reference as the final non-channel element of ChannelZoomFactors. A
        // centered current-window fallback keeps older coordinators safe until
        // all replacements are installed together.
        private double rawReferenceAmplitude = 1.0;

        private readonly struct SpectrogramLayout
        {
            public Rect SpectrogramBounds { get; }
            public Rect SignalBounds { get; }

            public SpectrogramLayout(Rect spectrogramBounds, Rect signalBounds)
            {
                SpectrogramBounds = spectrogramBounds;
                SignalBounds = signalBounds;
            }
        }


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

        public static readonly DependencyProperty ChannelVisibilityProperty =
            DependencyProperty.Register(
                nameof(ChannelVisibility), typeof(bool[]), typeof(EEGPlot),
                new PropertyMetadata(Array.Empty<bool>(), OnPlotDataChanged));

        public static readonly DependencyProperty IsAutoZoomEnabledProperty =
            DependencyProperty.Register(
                nameof(IsAutoZoomEnabled), typeof(bool), typeof(EEGPlot),
                new PropertyMetadata(false, OnPlotDataChanged));

        public static readonly DependencyProperty AllowChannelOverlapProperty =
            DependencyProperty.Register(
                nameof(AllowChannelOverlap), typeof(bool), typeof(EEGPlot),
                new PropertyMetadata(false, OnPlotDataChanged));

        public static readonly DependencyProperty UseSignalNormalizationProperty =
            DependencyProperty.Register(
                nameof(UseSignalNormalization), typeof(bool), typeof(EEGPlot),
                new PropertyMetadata(false, OnPlotDataChanged));

        public static readonly DependencyProperty SpectrogramChannelIndexProperty =
            DependencyProperty.Register(
                nameof(SpectrogramChannelIndex), typeof(int?), typeof(EEGPlot),
                new PropertyMetadata(null, OnPlotDataChanged));

        /// <summary>
        /// Command the View calls when the user clicks the canvas.
        /// The ViewModel binds its CapturePointCommand here.
        /// Parameter type is SeizureCapturePoint.
        /// </summary>
        public static readonly DependencyProperty CapturePointCommandProperty =
            DependencyProperty.Register(
                nameof(CapturePointCommand), typeof(ICommand), typeof(EEGPlot),
                new PropertyMetadata(null));

        public static readonly DependencyProperty IsSeizureCaptureModeProperty =
            DependencyProperty.Register(
                nameof(IsSeizureCaptureMode), typeof(bool), typeof(EEGPlot),
                new PropertyMetadata(false));

        public static readonly DependencyProperty CaptureDragStartCommandProperty =
            DependencyProperty.Register(
                nameof(CaptureDragStartCommand), typeof(ICommand), typeof(EEGPlot),
                new PropertyMetadata(null));

        public static readonly DependencyProperty CaptureDragUpdateCommandProperty =
            DependencyProperty.Register(
                nameof(CaptureDragUpdateCommand), typeof(ICommand), typeof(EEGPlot),
                new PropertyMetadata(null));

        public static readonly DependencyProperty CaptureDragCompleteCommandProperty =
            DependencyProperty.Register(
                nameof(CaptureDragCompleteCommand), typeof(ICommand), typeof(EEGPlot),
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
        /// Missing channels use the 1.5x application default. A final element after
        /// all physical channels may carry the RMS-limited raw amplitude reference.
        /// </summary>
        public double[] ChannelZoomFactors
        {
            get => (double[])GetValue(ChannelZoomFactorsProperty);
            set => SetValue(ChannelZoomFactorsProperty, value);
        }

        /// <summary>Fits visible peaks within the row only while automatic zoom is enabled.</summary>
        public bool IsAutoZoomEnabled
        {
            get => (bool)GetValue(IsAutoZoomEnabledProperty);
            set => SetValue(IsAutoZoomEnabledProperty, value);
        }

        /// <summary>
        /// Per-physical-channel display visibility. Missing entries default to visible.
        /// Hidden channels are omitted from layout but retain their original indexes.
        /// </summary>
        public bool[] ChannelVisibility
        {
            get => (bool[])GetValue(ChannelVisibilityProperty);
            set => SetValue(ChannelVisibilityProperty, value);
        }

        /// <summary>
        /// False preserves the current display: every trace is clipped to its own row
        /// and the normal row separators are visible. True removes the row separators
        /// and allows zoomed waveforms to cross into neighboring channel rows. The
        /// overall EEG canvas is still the limit.
        /// </summary>
        public bool AllowChannelOverlap
        {
            get => (bool)GetValue(AllowChannelOverlapProperty);
            set => SetValue(AllowChannelOverlapProperty, value);
        }

        /// <summary>
        /// False displays the raw Int32 samples with one fixed shared amplitude
        /// reference. True uses independent min/max normalization for each channel
        /// in the current EEG window. The default is raw display.
        /// </summary>
        public bool UseSignalNormalization
        {
            get => (bool)GetValue(UseSignalNormalizationProperty);
            set => SetValue(UseSignalNormalizationProperty, value);
        }

        /// <summary>
        /// Zero-based channel shown in the dedicated spectrogram view. When set,
        /// the heat map fills the upper canvas and the same channel's EEG trace is
        /// shown below it. null leaves every row in the normal waveform view.
        /// </summary>
        public int? SpectrogramChannelIndex
        {
            get => (int?)GetValue(SpectrogramChannelIndexProperty);
            set => SetValue(SpectrogramChannelIndexProperty, value);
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

        public bool IsSeizureCaptureMode
        {
            get => (bool)GetValue(IsSeizureCaptureModeProperty);
            set => SetValue(IsSeizureCaptureModeProperty, value);
        }

        public ICommand? CaptureDragStartCommand
        {
            get => (ICommand?)GetValue(CaptureDragStartCommandProperty);
            set => SetValue(CaptureDragStartCommandProperty, value);
        }

        public ICommand? CaptureDragUpdateCommand
        {
            get => (ICommand?)GetValue(CaptureDragUpdateCommandProperty);
            set => SetValue(CaptureDragUpdateCommandProperty, value);
        }

        public ICommand? CaptureDragCompleteCommand
        {
            get => (ICommand?)GetValue(CaptureDragCompleteCommandProperty);
            set => SetValue(CaptureDragCompleteCommandProperty, value);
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
            PlotCanvas.Background = PlotSurfaceBrush;
            PlotCanvas.SizeChanged += (_, __) => ScheduleRedraw();
            PlotCanvas.MouseLeftButtonDown += OnPlotMouseLeftButtonDown;
            PlotCanvas.MouseMove += OnPlotMouseMove;
            PlotCanvas.MouseLeftButtonUp += OnPlotMouseLeftButtonUp;
            PlotCanvas.LostMouseCapture += OnPlotLostMouseCapture;
            Unloaded += (_, __) => ReleasePlaybackMarker();
        }

        private void OnPlotMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Point mousePoint = e.GetPosition(PlotCanvas);

            if (!TryCreateCapturePoint(mousePoint, out SeizureCapturePoint capturePoint))
                return;

            if (!IsSeizureCaptureMode)
            {
                if (CapturePointCommand?.CanExecute(capturePoint) == true)
                    CapturePointCommand.Execute(capturePoint);

                return;
            }

            if (CaptureDragStartCommand?.CanExecute(capturePoint) != true)
                return;

            isCaptureDragActive = true;
            captureDragChannelIndex = capturePoint.ChannelIndex;
            lastCaptureDragPoint = capturePoint;

            PlotCanvas.CaptureMouse();
            CaptureDragStartCommand.Execute(capturePoint);
            e.Handled = true;
        }

        private void OnPlotMouseMove(
            object sender,
            global::System.Windows.Input.MouseEventArgs e)
        {
            if (!isCaptureDragActive || e.LeftButton != MouseButtonState.Pressed)
                return;

            Point mousePoint = e.GetPosition(PlotCanvas);

            if (!TryCreateCapturePoint(
                    mousePoint,
                    out SeizureCapturePoint capturePoint,
                    captureDragChannelIndex,
                    clampHorizontalPosition: true))
            {
                return;
            }

            lastCaptureDragPoint = capturePoint;

            if (CaptureDragUpdateCommand?.CanExecute(capturePoint) == true)
                CaptureDragUpdateCommand.Execute(capturePoint);

            e.Handled = true;
        }

        private void OnPlotMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!isCaptureDragActive)
                return;

            Point mousePoint = e.GetPosition(PlotCanvas);
            SeizureCapturePoint? releasePoint = null;

            if (TryCreateCapturePoint(
                    mousePoint,
                    out SeizureCapturePoint currentPoint,
                    captureDragChannelIndex,
                    clampHorizontalPosition: true))
            {
                releasePoint = currentPoint;
            }
            else
            {
                releasePoint = lastCaptureDragPoint;
            }

            FinishCaptureDrag(releasePoint);
            e.Handled = true;
        }

        private void OnPlotLostMouseCapture(
            object sender,
            global::System.Windows.Input.MouseEventArgs e)
        {
            // Any capture loss ends the drag. Capture can be stolen while the
            // button is still down (for example by Alt+Tab or a dialog).
            if (isCaptureDragActive)
                FinishCaptureDrag(lastCaptureDragPoint);
        }

        private void FinishCaptureDrag(SeizureCapturePoint? releasePoint)
        {
            if (!isCaptureDragActive)
                return;

            isCaptureDragActive = false;

            if (PlotCanvas.IsMouseCaptured)
                PlotCanvas.ReleaseMouseCapture();

            captureDragChannelIndex = -1;
            lastCaptureDragPoint = null;

            if (releasePoint != null &&
                CaptureDragCompleteCommand?.CanExecute(releasePoint) == true)
            {
                CaptureDragCompleteCommand.Execute(releasePoint);
            }
        }

        private bool TryCreateCapturePoint(
            Point point,
            out SeizureCapturePoint capturePoint,
            int? fixedChannelIndex = null,
            bool clampHorizontalPosition = false)
        {
            capturePoint = null!;

            if (ChannelData == null || ChannelData.Length == 0)
                return false;

            if (WindowSeconds <= 0)
                return false;

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;
            int channelCount = ChannelData.Length;
            SpectrogramLayout spectrogramLayout = default;
            bool isDedicatedSpectrogramView =
                TryGetSpectrogramChannelIndex(channelCount, out int spectrogramChannelIndex) &&
                TryCreateSpectrogramLayout(canvasWidth, canvasHeight, out spectrogramLayout);
            double plotLeft = isDedicatedSpectrogramView
                ? spectrogramLayout.SpectrogramBounds.Left
                : LabelColumnWidth;
            double plotWidth = isDedicatedSpectrogramView
                ? spectrogramLayout.SpectrogramBounds.Width
                : canvasWidth - LabelColumnWidth;

            if (plotWidth <= 0 || canvasHeight <= 0)
                return false;

            if (!clampHorizontalPosition && point.X < plotLeft)
                return false;

            int channelIndex;

            if (isDedicatedSpectrogramView)
            {
                if (fixedChannelIndex.HasValue &&
                    fixedChannelIndex.Value != spectrogramChannelIndex)
                {
                    return false;
                }

                channelIndex = spectrogramChannelIndex;
            }
            else
            {
                int[] visibleChannels = GetVisibleChannelIndices(channelCount);

                if (visibleChannels.Length == 0)
                    return false;

                if (fixedChannelIndex.HasValue)
                {
                    channelIndex = Math.Max(0, Math.Min(fixedChannelIndex.Value, channelCount - 1));

                    if (GetVisibleRowIndex(channelIndex, visibleChannels) < 0)
                        return false;
                }
                else
                {
                    double rowHeight = canvasHeight / visibleChannels.Length;
                    int visibleRow = Math.Max(
                        0,
                        Math.Min((int)(point.Y / rowHeight), visibleChannels.Length - 1));
                    channelIndex = visibleChannels[visibleRow];
                }
            }

            double xInsidePlot = point.X - plotLeft;

            if (clampHorizontalPosition)
                xInsidePlot = Math.Max(0, Math.Min(xInsidePlot, plotWidth));
            else if (xInsidePlot < 0 || xInsidePlot > plotWidth)
                return false;

            // Treat each displayed second as one equal-width horizontal bin.
            // The right edge belongs to the final visible second, not the
            // first second of the next page.
            int visibleSecondOffset = Math.Min(
                WindowSeconds - 1,
                (int)Math.Floor(xInsidePlot / plotWidth * WindowSeconds));
            int absoluteSecond = StartSecond + Math.Max(0, visibleSecondOffset);

            capturePoint = new SeizureCapturePoint(
                channelIndex,
                absoluteSecond,
                StartSecond);
            return true;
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
        {
            EEGPlot plot = (EEGPlot)d;

            // A new recording clears/replaces its labels before the first data
            // window arrives. Reset only then; ordinary playback windows keep the
            // startup scale fixed.
            if (e.Property == ChannelLabelsProperty)
                plot.ResetRawReferenceAmplitudes();

            plot.ScheduleRedraw();
        }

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

            if (TryGetSpectrogramChannelIndex(data.Length, out _) &&
                TryCreateSpectrogramLayout(canvasWidth, canvasHeight, out SpectrogramLayout layout))
            {
                plotWidth = layout.SpectrogramBounds.Width;
            }

            if (canvasWidth <= 0 || canvasHeight <= 0 || plotWidth <= 0) return;

            RemoveOverlayElements();
            DrawSelectionOverlay(canvasWidth, canvasHeight, plotWidth);

            if (IsPlaybackMarkerVisible)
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
            double plotWidth = canvasWidth - LabelColumnWidth;

            if (!UseSignalNormalization)
                EnsureRawReferenceAmplitudes(data);

            if (TryGetSpectrogramChannelIndex(channelCount, out int spectrogramChannelIndex) &&
                TryCreateSpectrogramLayout(canvasWidth, canvasHeight, out SpectrogramLayout spectrogramLayout))
            {
                DrawDedicatedSpectrogramView(
                    data[spectrogramChannelIndex],
                    spectrogramChannelIndex,
                    spectrogramLayout);
                DrawSelectionOverlay(
                    canvasWidth,
                    canvasHeight,
                    spectrogramLayout.SpectrogramBounds.Width);

                if (IsPlaybackMarkerVisible)
                {
                    playbackMarkerLine = null;
                    EnsurePlaybackMarkerLine();
                    UpdatePlaybackMarkerLine();
                }

                return;
            }

            int[] visibleChannels = GetVisibleChannelIndices(channelCount);

            if (visibleChannels.Length == 0)
            {
                DrawNoChannelsSelectedMessage(canvasWidth, canvasHeight);
                DrawTimeAxis(canvasWidth, canvasHeight, plotWidth);
                return;
            }

            double rowHeight = canvasHeight / visibleChannels.Length;

            // Row surfaces are drawn in a first pass so the shared time guides
            // can sit behind every trace and label. The same rowHeight continues
            // to drive capture hit-testing, overlays, and waveform containment.
            if (!AllowChannelOverlap)
            {
                for (int visibleRow = 0; visibleRow < visibleChannels.Length; visibleRow++)
                {
                    DrawChannelRowBackground(
                        visibleRow,
                        visibleRow * rowHeight,
                        rowHeight,
                        canvasWidth);
                }

                DrawMajorTimeGuides(canvasHeight, plotWidth);
            }

            for (int visibleRow = 0; visibleRow < visibleChannels.Length; visibleRow++)
            {
                int channelIndex = visibleChannels[visibleRow];
                double rowTop = visibleRow * rowHeight;
                double rowCenter = rowTop + rowHeight / 2.0;

                if (!AllowChannelOverlap)
                    DrawRowDivider(rowTop, canvasWidth);

                DrawChannelLabel(channelIndex, rowCenter, isSpectrogramRow: false);
                DrawChannelTrace(
                    data[channelIndex],
                    channelIndex,
                    rowCenter,
                    rowHeight,
                    plotWidth);
            }

            // In overlap mode no channel dividers or boxes are drawn. This keeps
            // overlapping traces visually continuous and avoids the vertical box edge
            // that previously appeared at the start of the waveform area.

            DrawTimeAxis(canvasWidth, canvasHeight, plotWidth);
            DrawSelectionOverlay(canvasWidth, canvasHeight, plotWidth);

            if (IsPlaybackMarkerVisible)
            {
                playbackMarkerLine = null;
                EnsurePlaybackMarkerLine();
                UpdatePlaybackMarkerLine();
            }
        }

        private bool IsChannelVisible(int channelIndex)
        {
            if (channelIndex < 0)
                return false;

            bool[] visibility = ChannelVisibility;

            if (visibility == null || channelIndex >= visibility.Length)
                return true;

            return visibility[channelIndex];
        }

        private int[] GetVisibleChannelIndices(int channelCount)
        {
            if (channelCount <= 0)
                return Array.Empty<int>();

            List<int> visible = new List<int>(channelCount);

            for (int channelIndex = 0; channelIndex < channelCount; channelIndex++)
            {
                if (IsChannelVisible(channelIndex))
                    visible.Add(channelIndex);
            }

            return visible.ToArray();
        }

        private bool TryGetSpectrogramChannelIndex(int channelCount, out int channelIndex)
        {
            channelIndex = SpectrogramChannelIndex ?? -1;
            return channelIndex >= 0 && channelIndex < channelCount;
        }

        private static bool TryCreateSpectrogramLayout(
            double canvasWidth,
            double canvasHeight,
            out SpectrogramLayout layout)
        {
            layout = default;
            double plotWidth = canvasWidth - SpectrogramPlotLeft - SpectrogramRightMargin;
            double availableHeight =
                canvasHeight -
                SpectrogramTopMargin -
                SpectrogramBottomMargin -
                SpectrogramPanelGap;

            if (plotWidth <= 1.0 || availableHeight <= 80.0)
                return false;

            double signalHeight = Math.Max(
                SpectrogramSignalMinimumHeight,
                Math.Min(
                    SpectrogramSignalMaximumHeight,
                    canvasHeight * SpectrogramSignalHeightFraction));

            // On unusually short windows, preserve a usable heat map rather than
            // allowing the minimum signal height to consume the upper panel.
            signalHeight = Math.Min(signalHeight, availableHeight * 0.35);
            double spectrogramHeight = availableHeight - signalHeight;

            if (spectrogramHeight <= 40.0 || signalHeight <= 20.0)
                return false;

            Rect spectrogramBounds = new Rect(
                SpectrogramPlotLeft,
                SpectrogramTopMargin,
                plotWidth,
                spectrogramHeight);
            Rect signalBounds = new Rect(
                SpectrogramPlotLeft,
                spectrogramBounds.Bottom + SpectrogramPanelGap,
                plotWidth,
                signalHeight);

            layout = new SpectrogramLayout(spectrogramBounds, signalBounds);
            return true;
        }

        private static int GetVisibleRowIndex(int channelIndex, IReadOnlyList<int> visibleChannels)
        {
            for (int row = 0; row < visibleChannels.Count; row++)
            {
                if (visibleChannels[row] == channelIndex)
                    return row;
            }

            return -1;
        }

        private void DrawNoChannelsSelectedMessage(double canvasWidth, double canvasHeight)
        {
            TextBlock message = new TextBlock
            {
                Text = "No EEG channels selected. Use EEG channel visibility on the video screen to show channels.",
                FontSize = 15,
                FontFamily = new FontFamily("Segoe UI"),
                Foreground = MutedTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Width = Math.Max(120.0, canvasWidth - 80.0),
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(message, 40.0);
            Canvas.SetTop(message, Math.Max(20.0, canvasHeight / 2.0 - 20.0));
            PlotCanvas.Children.Add(message);
        }

        /// <summary>
        /// Draws the channel label in the label column.
        /// Uses <see cref="EegLabel.Resolve"/> for the fallback "CH{n}" label
        /// so the logic is not duplicated across the codebase.
        /// </summary>
        private void DrawChannelLabel(int channelIndex, double rowCenter, bool isSpectrogramRow)
        {
            string label = EegLabel.Resolve(ChannelLabels, channelIndex);
            string displayText = isSpectrogramRow
                ? $"{label}\n0-{Math.Max(0, SampleRate / 2)} Hz"
                : label;

            TextBlock tb = new TextBlock
            {
                Text = displayText,
                FontSize = isSpectrogramRow ? 8 : 10,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.SemiBold,
                Foreground = BrightTextBrush,
                Background = ChannelLabelBackgroundBrush,
                Padding = new Thickness(2, 1, 2, 1),
                Width = LabelColumnWidth - 6,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(tb, 3);
            Canvas.SetTop(tb, rowCenter - (isSpectrogramRow ? 13 : 9));
            PlotCanvas.Children.Add(tb);
        }

        private void DrawDedicatedSpectrogramView(
            int[] samples,
            int channelIndex,
            SpectrogramLayout layout)
        {
            string channelLabel = EegLabel.Resolve(ChannelLabels, channelIndex);
            DrawSpectrogramPanel(samples, layout.SpectrogramBounds);
            DrawSpectrogramFrequencyAxis(layout.SpectrogramBounds);
            DrawPanelTimeAxis(layout.SpectrogramBounds);

            DrawSignalPanelBackground(layout.SignalBounds);
            DrawChannelTrace(
                samples,
                channelIndex,
                layout.SignalBounds.Top + layout.SignalBounds.Height / 2.0,
                layout.SignalBounds.Height,
                layout.SignalBounds.Width,
                layout.SignalBounds.Left,
                forceContained: true);
            DrawSignalAxis(layout.SignalBounds, channelLabel);
            DrawPanelTimeAxis(layout.SignalBounds);

            TextBlock title = new TextBlock
            {
                Text = $"{channelLabel} Spectrogram",
                FontSize = 13,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.Bold,
                Foreground = BrightTextBrush,
                Width = layout.SpectrogramBounds.Width,
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(title, layout.SpectrogramBounds.Left);
            Canvas.SetTop(title, 2.0);
            PlotCanvas.Children.Add(title);
        }

        private void DrawSpectrogramPanel(int[] samples, Rect bounds)
        {
            BitmapSource? bitmap = GetSpectrogramBitmap(samples);

            if (bitmap != null)
            {
                WpfImage spectrogramImage = new WpfImage
                {
                    Source = bitmap,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    Stretch = Stretch.Fill,
                    SnapsToDevicePixels = true,
                    IsHitTestVisible = false
                };

                RenderOptions.SetBitmapScalingMode(
                    spectrogramImage,
                    BitmapScalingMode.HighQuality);
                Canvas.SetLeft(spectrogramImage, bounds.Left);
                Canvas.SetTop(spectrogramImage, bounds.Top);
                PlotCanvas.Children.Add(spectrogramImage);
            }
            else
            {
                TextBlock unavailable = new TextBlock
                {
                    Text = "Spectrogram unavailable for this window.",
                    FontSize = 14,
                    FontFamily = new FontFamily("Segoe UI"),
                    Foreground = MutedTextBrush,
                    Width = bounds.Width,
                    TextAlignment = TextAlignment.Center,
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(unavailable, bounds.Left);
                Canvas.SetTop(unavailable, bounds.Top + bounds.Height / 2.0 - 10.0);
                PlotCanvas.Children.Add(unavailable);
            }

            Rectangle border = new Rectangle
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Stroke = PanelBorderBrush,
                StrokeThickness = 1.0,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(border, bounds.Left);
            Canvas.SetTop(border, bounds.Top);
            PlotCanvas.Children.Add(border);
        }

        private BitmapSource? GetSpectrogramBitmap(int[] samples)
        {
            if (samples == null || samples.Length == 0 || SampleRate <= 0)
                return null;

            if (!ReferenceEquals(cachedSpectrogramSamples, samples) ||
                cachedSpectrogramSampleRate != SampleRate ||
                cachedSpectrogramBitmap == null)
            {
                cachedSpectrogramSamples = samples;
                cachedSpectrogramSampleRate = SampleRate;
                cachedSpectrogramBitmap = SpectrogramRenderer.CreateBitmap(samples, SampleRate);
            }

            return cachedSpectrogramBitmap;
        }

        private void DrawSpectrogramFrequencyAxis(Rect bounds)
        {
            double maximumFrequencyHz = Math.Min(
                SpectrogramDisplayMaximumHz,
                Math.Max(0.0, SampleRate / 2.0));

            for (int tickIndex = 0; tickIndex <= 4; tickIndex++)
            {
                double fraction = tickIndex / 4.0;
                double frequencyHz = maximumFrequencyHz * fraction;
                double y = bounds.Bottom - fraction * bounds.Height;

                PlotCanvas.Children.Add(new Line
                {
                    X1 = bounds.Left - 5.0,
                    X2 = bounds.Right,
                    Y1 = y,
                    Y2 = y,
                    Stroke = tickIndex == 0 || tickIndex == 4
                        ? PanelBorderBrush
                        : TimeGuideBrush,
                    StrokeThickness = tickIndex == 0 || tickIndex == 4 ? 1.0 : 0.6,
                    Opacity = tickIndex == 0 || tickIndex == 4 ? 1.0 : 0.45,
                    IsHitTestVisible = false
                });

                TextBlock tickLabel = new TextBlock
                {
                    Text = $"{frequencyHz:0}",
                    FontSize = 10,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = MutedTextBrush,
                    Width = 34.0,
                    TextAlignment = TextAlignment.Right,
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(tickLabel, bounds.Left - 42.0);
                Canvas.SetTop(tickLabel, y - 7.0);
                PlotCanvas.Children.Add(tickLabel);
            }

            DrawVerticalAxisTitle(
                "Frequency (Hz)",
                3.0,
                bounds.Top + bounds.Height / 2.0);
        }

        private void DrawSignalPanelBackground(Rect bounds)
        {
            Rectangle background = new Rectangle
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Fill = EvenRowFill,
                Stroke = PanelBorderBrush,
                StrokeThickness = 1.0,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(background, bounds.Left);
            Canvas.SetTop(background, bounds.Top);
            PlotCanvas.Children.Add(background);

            PlotCanvas.Children.Add(new Line
            {
                X1 = bounds.Left,
                X2 = bounds.Right,
                Y1 = bounds.Top + bounds.Height / 2.0,
                Y2 = bounds.Top + bounds.Height / 2.0,
                Stroke = RowSeparatorBrush,
                StrokeThickness = 0.6,
                IsHitTestVisible = false
            });
        }

        private void DrawSignalAxis(Rect bounds, string channelLabel)
        {
            double centerY = bounds.Top + bounds.Height / 2.0;
            TextBlock zeroLabel = new TextBlock
            {
                Text = "0",
                FontSize = 10,
                FontFamily = new FontFamily("Consolas"),
                Foreground = MutedTextBrush,
                Width = 22.0,
                TextAlignment = TextAlignment.Right,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(zeroLabel, bounds.Left - 30.0);
            Canvas.SetTop(zeroLabel, centerY - 7.0);
            PlotCanvas.Children.Add(zeroLabel);

            DrawVerticalAxisTitle(
                "Amplitude (raw)",
                3.0,
                centerY);

            TextBlock signalTitle = new TextBlock
            {
                Text = $"{channelLabel} EEG signal",
                FontSize = 11,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                Foreground = BrightTextBrush,
                Background = ChannelLabelBackgroundBrush,
                Padding = new Thickness(4, 1, 4, 1),
                IsHitTestVisible = false
            };

            Canvas.SetLeft(signalTitle, bounds.Left + 6.0);
            Canvas.SetTop(signalTitle, bounds.Top + 3.0);
            PlotCanvas.Children.Add(signalTitle);
        }

        private void DrawPanelTimeAxis(Rect bounds)
        {
            if (WindowSeconds <= 0)
                return;

            foreach (int secondOffset in CreateMajorTimeOffsets(WindowSeconds))
            {
                double fraction = secondOffset / (double)WindowSeconds;
                double x = bounds.Left + fraction * bounds.Width;

                PlotCanvas.Children.Add(new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = bounds.Top,
                    Y2 = bounds.Bottom + 5.0,
                    Stroke = TimeGuideBrush,
                    StrokeThickness = 0.6,
                    Opacity = secondOffset == 0 || secondOffset == WindowSeconds
                        ? 0.9
                        : 0.25,
                    IsHitTestVisible = false
                });

                TextBlock tickLabel = new TextBlock
                {
                    Text = $"{StartSecond + secondOffset}s",
                    FontSize = 9,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = MutedTextBrush,
                    IsHitTestVisible = false
                };

                tickLabel.Measure(new global::System.Windows.Size(
                    double.PositiveInfinity,
                    double.PositiveInfinity));
                double labelLeft = Math.Max(
                    bounds.Left,
                    Math.Min(
                        x - tickLabel.DesiredSize.Width / 2.0,
                        bounds.Right - tickLabel.DesiredSize.Width));
                Canvas.SetLeft(tickLabel, labelLeft);
                Canvas.SetTop(tickLabel, bounds.Bottom + 4.0);
                PlotCanvas.Children.Add(tickLabel);
            }

            TextBlock axisTitle = new TextBlock
            {
                Text = "Time (s)",
                FontSize = 10,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.Bold,
                Foreground = BrightTextBrush,
                Width = bounds.Width,
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(axisTitle, bounds.Left);
            Canvas.SetTop(axisTitle, bounds.Bottom + 19.0);
            PlotCanvas.Children.Add(axisTitle);
        }

        private static IReadOnlyList<int> CreateMajorTimeOffsets(int windowSeconds)
        {
            List<int> offsets = new List<int>();
            int majorStep = windowSeconds <= 10
                ? 2
                : windowSeconds <= 30
                    ? 5
                    : 10;

            for (int second = 0; second <= windowSeconds; second += majorStep)
                offsets.Add(second);

            if (offsets.Count == 0 || offsets[offsets.Count - 1] != windowSeconds)
                offsets.Add(windowSeconds);

            return offsets;
        }

        private void DrawVerticalAxisTitle(string text, double left, double centerY)
        {
            TextBlock title = new TextBlock
            {
                Text = text,
                FontSize = 10,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.Bold,
                Foreground = BrightTextBrush,
                LayoutTransform = new RotateTransform(-90.0),
                IsHitTestVisible = false
            };

            title.Measure(new global::System.Windows.Size(
                double.PositiveInfinity,
                double.PositiveInfinity));
            Canvas.SetLeft(title, left);
            Canvas.SetTop(title, centerY - title.DesiredSize.Height / 2.0);
            PlotCanvas.Children.Add(title);
        }

        /// <summary>
        /// Builds and adds a frozen StreamGeometry path for one channel's samples.
        ///
        /// Raw mode is the default. It subtracts the current window mean from each
        /// Int32 sample, then applies the recording's centered RMS-limited reference
        /// amplitude. Later amplitude changes are preserved as playback advances,
        /// while DC offset does not define the scale. Automatic zoom checks the
        /// full visible peak before drawing so centering or filtering cannot crop it.
        ///
        /// Normalized mode retains the original behavior: each channel is scaled
        /// independently from its own minimum and maximum in the current window.
        /// This is display-only; ChannelData is never modified in either mode.
        ///
        /// StreamGeometry + Freeze is used for efficient dense EEG rendering.
        /// </summary>
        private void DrawChannelTrace(
            int[] samples,
            int channelIndex,
            double rowCenter,
            double rowHeight,
            double plotWidth,
            double plotLeft = LabelColumnWidth,
            bool forceContained = false)
        {
            if (samples == null || samples.Length == 0) return;

            double zoomFactor = GetChannelZoomFactor(channelIndex);
            double rowTop = rowCenter - rowHeight / 2.0;
            double rowBottom = rowTop + rowHeight;

            int min = samples[0];
            int max = samples[0];
            double windowMean = 0.0;

            // Read the baseline and full peak from the actual displayed samples,
            // including FIR-filtered data, without changing those samples.
            for (int i = 0; i < samples.Length; i++)
            {
                int value = samples[i];
                windowMean += (value - windowMean) / (i + 1.0);
                if (value < min) min = value;
                if (value > max) max = value;
            }

            long range = (long)max - min;
            bool flat = range == 0;
            double referenceAmplitude = GetRawReferenceAmplitude();

            if (IsAutoZoomEnabled && !UseSignalNormalization)
            {
                zoomFactor = EegTraceRenderer.LimitAutoZoom(zoomFactor, referenceAmplitude, windowMean, min, max);
            }

            double usableHalfHeight = Math.Max(1.0, rowHeight / 2.0 - 1.0);
            double containedTop = rowTop + 1.0;
            double containedBottom = rowBottom - 1.0;
            bool isContained = forceContained || !AllowChannelOverlap;

            double ToUnclampedY(int sample)
            {
                double displayValue;

                if (UseSignalNormalization)
                {
                    displayValue = flat
                        ? 0.0
                        : (sample - (double)min) / range - 0.5;

                    return rowCenter - displayValue * rowHeight * zoomFactor;
                }

                // Use the shared recording scale and the actual row height.
                // Automatic zoom leaves a margin around the complete peak.
                displayValue = (sample - windowMean) / referenceAmplitude;
                return rowCenter -
                    displayValue *
                    usableHalfHeight *
                    zoomFactor /
                    AutoZoomReferenceFactor;
            }

            double ToY(int sample)
            {
                double y = ToUnclampedY(sample);

                if (isContained)
                    return Math.Max(containedTop, Math.Min(containedBottom, y));

                return Math.Max(1.0, Math.Min(PlotCanvas.ActualHeight - 1.0, y));
            }

            StreamGeometry geom = EegTraceRenderer.CreateGeometry(samples, plotLeft, plotWidth, ToY);

            PlotCanvas.Children.Add(new Path
            {
                Data = geom,
                Stroke = SignalStrokeBrush,
                StrokeThickness = 1.1,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            });
        }

        /// <summary>
        /// Reads the recording-wide RMS-limited reference supplied by MainWindowViewModel.
        /// The payload uses the first ChannelData.Length elements for slider values
        /// and the next element for this non-channel reference. If an older main
        /// ViewModel supplies no reference, the same centered current-window
        /// peak-with-an-RMS-ceiling calculation is used as a compatibility fallback.
        /// </summary>
        private void EnsureRawReferenceAmplitudes(int[][] data)
        {
            double[] zoomPayload = ChannelZoomFactors;

            if (zoomPayload != null && zoomPayload.Length > data.Length)
            {
                double suppliedReference = zoomPayload[data.Length];

                if (!double.IsNaN(suppliedReference) &&
                    !double.IsInfinity(suppliedReference) &&
                    suppliedReference > 0.0)
                {
                    rawReferenceAmplitude = suppliedReference;
                    return;
                }
            }

            double sharedReference = 1.0;

            for (int channelIndex = 0; channelIndex < data.Length; channelIndex++)
            {
                string channelLabel = channelIndex < ChannelLabels.Length
                    ? ChannelLabels[channelIndex]
                    : string.Empty;

                // Match the auto-zoom calculation: a physical channel labeled
                // exactly "E" is empty and must not establish the shared scale.
                if (string.Equals(
                        channelLabel?.Trim(),
                        "E",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int[] samples = data[channelIndex];
                double reference = CalculateCenteredRawReferenceAmplitude(samples);

                if (reference > sharedReference)
                    sharedReference = reference;
            }

            rawReferenceAmplitude = Math.Max(1.0, sharedReference);
        }

        private static double CalculateCenteredRawReferenceAmplitude(int[] samples)
        {
            if (samples == null || samples.Length == 0)
                return 1.0;

            double mean = 0.0;
            double squaredDeviationSum = 0.0;
            int minimum = samples[0];
            int maximum = samples[0];

            for (int i = 0; i < samples.Length; i++)
            {
                int sample = samples[i];
                double delta = sample - mean;
                mean += delta / (i + 1.0);
                squaredDeviationSum += delta * (sample - mean);

                if (sample < minimum)
                    minimum = sample;

                if (sample > maximum)
                    maximum = sample;
            }

            double rms = Math.Sqrt(Math.Max(
                0.0,
                squaredDeviationSum / samples.Length));
            double rmsArtifactLimit = rms * RawRmsArtifactLimitMultiplier;
            double centeredAbsolutePeak = Math.Max(
                Math.Abs(minimum - mean),
                Math.Abs(maximum - mean));

            if (double.IsNaN(rmsArtifactLimit) ||
                double.IsInfinity(rmsArtifactLimit) ||
                rmsArtifactLimit <= 0.0)
            {
                return 1.0;
            }

            return Math.Max(1.0, Math.Min(centeredAbsolutePeak, rmsArtifactLimit));
        }

        private double GetRawReferenceAmplitude()
            => Math.Max(1.0, rawReferenceAmplitude);

        private void ResetRawReferenceAmplitudes()
        {
            rawReferenceAmplitude = 1.0;
        }

        private double GetChannelZoomFactor(int channelIndex)
        {
            double[] factors = ChannelZoomFactors;

            if (factors == null || channelIndex < 0 || channelIndex >= factors.Length)
                return AutoZoomReferenceFactor;

            double factor = factors[channelIndex];

            if (double.IsNaN(factor) || double.IsInfinity(factor))
                return AutoZoomReferenceFactor;

            return Math.Max(ChannelZoomSetting.MinimumZoomFactor, factor);
        }

        /// <summary>
        /// Draws one non-interactive channel lane. It is deliberately omitted in
        /// overlap mode so the existing continuous, overlapping presentation is
        /// still available without changing its behavior.
        /// </summary>
        private void DrawChannelRowBackground(
            int visibleRow,
            double rowTop,
            double rowHeight,
            double canvasWidth)
        {
            Rectangle background = new Rectangle
            {
                Width = canvasWidth,
                Height = Math.Max(0.0, rowHeight),
                Fill = visibleRow % 2 == 0 ? EvenRowFill : OddRowFill,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(background, 0.0);
            Canvas.SetTop(background, rowTop);
            PlotCanvas.Children.Add(background);
        }

        /// <summary>
        /// Adds subtle major guides behind the waveforms without changing the
        /// existing absolute-time ruler or its seconds-to-pixels calculation.
        /// </summary>
        private void DrawMajorTimeGuides(double canvasHeight, double plotWidth)
        {
            if (WindowSeconds <= 0 || plotWidth <= 0.0)
                return;

            foreach (int secondOffset in CreateMajorTimeOffsets(WindowSeconds))
            {
                double x = LabelColumnWidth +
                           secondOffset / (double)WindowSeconds * plotWidth;

                PlotCanvas.Children.Add(new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = 0.0,
                    Y2 = canvasHeight,
                    Stroke = TimeGuideBrush,
                    StrokeThickness = 0.6,
                    IsHitTestVisible = false
                });
            }
        }

        /// <summary>
        /// Draws a thin horizontal line between channel rows.
        /// Skipped for rowTop == 0 (the top of the first row has no row above it).
        /// </summary>
        private void DrawRowDivider(double rowTop, double canvasWidth)
        {
            // Defensive guard: overlap mode must never draw ordinary channel
            // separators, even if this method is called from another render path.
            if (AllowChannelOverlap || rowTop <= 0) return;

            PlotCanvas.Children.Add(new Line
            {
                X1 = 0,
                Y1 = rowTop,
                X2 = canvasWidth,
                Y2 = rowTop,
                Stroke = RowSeparatorBrush,
                StrokeThickness = 0.7,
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

                // The s == 0 tick sits exactly at LabelColumnWidth. Skip only
                // that tick in overlap mode so there is no vertical stroke beside
                // the channel names. Other time ticks remain unchanged.
                if (!(AllowChannelOverlap && s == 0))
                {
                    PlotCanvas.Children.Add(new Line
                    {
                        X1 = x,
                        Y1 = canvasHeight - 14,
                        X2 = x,
                        Y2 = canvasHeight,
                        Stroke = TimeGuideBrush,
                        StrokeThickness = 0.7,
                        IsHitTestVisible = false
                    });
                }

                if (s % 10 == 0)
                {
                    TextBlock label = new TextBlock
                    {
                        Text = $"{StartSecond + s}s",
                        FontSize = 9,
                        FontFamily = new FontFamily("Consolas"),
                        FontWeight = FontWeights.SemiBold,
                        Foreground = MutedTextBrush,
                        IsHitTestVisible = false
                    };

                    Canvas.SetLeft(label, x + 2);
                    Canvas.SetTop(label, canvasHeight - 13);
                    PlotCanvas.Children.Add(label);
                }
            }
        }

        private void DrawHighlightedChannelOverlay(
            IReadOnlyList<int> visibleChannels,
            double rowHeight,
            double plotWidth)
        {
            if (HighlightedChannelIndex is not int channelIndex)
                return;

            int visibleRow = GetVisibleRowIndex(channelIndex, visibleChannels);

            if (visibleRow < 0)
                return;

            var highlightRect = new Rectangle
            {
                Width = plotWidth,
                Height = rowHeight,
                Fill = HighlightedChannelFill,
                // In overlap mode keep only the translucent highlight fill.
                // An outline would recreate horizontal/vertical row boundaries.
                Stroke = AllowChannelOverlap ? null : HighlightedChannelStroke,
                StrokeThickness = AllowChannelOverlap ? 0.0 : 2.5,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(highlightRect, LabelColumnWidth);
            Canvas.SetTop(highlightRect, visibleRow * rowHeight);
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

            if (TryGetSpectrogramChannelIndex(channelCount, out int spectrogramChannelIndex) &&
                TryCreateSpectrogramLayout(canvasWidth, canvasHeight, out SpectrogramLayout spectrogramLayout))
            {
                DrawDedicatedSpectrogramOverlay(
                    spectrogramChannelIndex,
                    spectrogramLayout.SignalBounds);
                return;
            }

            int[] visibleChannels = GetVisibleChannelIndices(channelCount);

            if (visibleChannels.Length == 0)
                return;

            double rowHeight = canvasHeight / visibleChannels.Length;
            double pixelsPerSecond = plotWidth / WindowSeconds;
            int windowEnd = StartSecond + WindowSeconds;

            DrawHighlightedChannelOverlay(visibleChannels, rowHeight, plotWidth);

            if (SavedSelections != null)
            {
                foreach (SavedSeizureSelection saved in SavedSelections)
                {
                    // Skip if entirely outside the visible window.
                    if (saved.EndSecond <= StartSecond || saved.StartSecond >= windowEnd)
                        continue;

                    if (saved.ChannelIndex < 0 || saved.ChannelIndex >= channelCount)
                        continue;

                    int savedVisibleRow = GetVisibleRowIndex(saved.ChannelIndex, visibleChannels);
                    if (savedVisibleRow < 0)
                        continue;

                    double savedRowTop = savedVisibleRow * rowHeight;

                    // Clamp to visible window so partial overlaps don't draw off-canvas.
                    int clampedStart = Math.Max(saved.StartSecond, StartSecond);
                    int clampedEnd = Math.Min(saved.EndSecond, windowEnd);

                    double sx1 = LabelColumnWidth + (clampedStart - StartSecond) * pixelsPerSecond;
                    double sx2 = LabelColumnWidth + (clampedEnd - StartSecond) * pixelsPerSecond;
                    double sWidth = sx2 - sx1;
                    double savedVerticalInset = Math.Min(
                        4.0,
                        Math.Max(0.0, (rowHeight - 1.0) / 2.0));

                    if (sWidth < 1) continue;

                    var savedRect = new Rectangle
                    {
                        Width = sWidth,
                        Height = Math.Max(1.0, rowHeight - savedVerticalInset * 2.0),
                        Fill = SavedSelectionFill,
                        Stroke = SavedSelectionStroke,
                        StrokeThickness = 1.5,
                        RadiusX = 2.0,
                        RadiusY = 2.0,
                        IsHitTestVisible = true,
                        ToolTip = "Right-click to delete this saved seizure"
                    };
                    AttachSavedSelectionContextMenu(savedRect, saved);
                    Canvas.SetLeft(savedRect, sx1);
                    Canvas.SetTop(savedRect, savedRowTop + savedVerticalInset);
                    AddOverlayElement(savedRect);
                }
            }

            if (SelectionStartSecond == null || SelectionChannelIndex == null) return;

            int selectionVisibleRow = GetVisibleRowIndex(
                SelectionChannelIndex.Value,
                visibleChannels);

            if (selectionVisibleRow < 0)
                return;

            double rowTop = selectionVisibleRow * rowHeight;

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
            double activeVerticalInset = Math.Min(
                4.0,
                Math.Max(0.0, (rowHeight - 1.0) / 2.0));

            if (width < 2)
            {
                double lineVerticalInset = Math.Min(3.0, activeVerticalInset);

                AddOverlayElement(new Line
                {
                    X1 = left,
                    X2 = left,
                    Y1 = rowTop + lineVerticalInset,
                    Y2 = rowTop + rowHeight - lineVerticalInset,
                    Stroke = SelectionStrokeBrush,
                    StrokeThickness = 2,
                    IsHitTestVisible = false
                });
                return;
            }

            var rect = new Rectangle
            {
                Width = width,
                Height = Math.Max(1.0, rowHeight - activeVerticalInset * 2.0),
                Fill = ActiveSelectionFill,
                Stroke = SelectionStrokeBrush,
                StrokeThickness = 2.0,
                RadiusX = 2.0,
                RadiusY = 2.0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, rowTop + activeVerticalInset);
            AddOverlayElement(rect);
        }

        private void DrawDedicatedSpectrogramOverlay(
            int channelIndex,
            Rect signalBounds)
        {
            if (HighlightedChannelIndex == channelIndex)
            {
                Rectangle highlight = new Rectangle
                {
                    Width = signalBounds.Width,
                    Height = signalBounds.Height,
                    Fill = HighlightedChannelFill,
                    Stroke = HighlightedChannelStroke,
                    StrokeThickness = 2.0,
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(highlight, signalBounds.Left);
                Canvas.SetTop(highlight, signalBounds.Top);
                AddOverlayElement(highlight);
            }

            if (SavedSelections != null)
            {
                foreach (SavedSeizureSelection saved in SavedSelections)
                {
                    if (saved.ChannelIndex != channelIndex)
                        continue;

                    AddDedicatedTimeRangeOverlay(
                        signalBounds,
                        saved.StartSecond,
                        saved.EndSecond,
                        SavedSelectionFill,
                        SavedSelectionStroke,
                        1.5,
                        saved);
                }
            }

            if (SelectionStartSecond == null ||
                SelectionChannelIndex != channelIndex)
            {
                return;
            }

            AddDedicatedTimeRangeOverlay(
                signalBounds,
                SelectionStartSecond.Value,
                SelectionEndSecond ?? SelectionStartSecond.Value,
                ActiveSelectionFill,
                SelectionStrokeBrush,
                2.0);
        }

        private void AddDedicatedTimeRangeOverlay(
            Rect signalBounds,
            int startSecond,
            int endSecond,
            System.Windows.Media.Brush fill,
            System.Windows.Media.Brush stroke,
            double strokeThickness,
            SavedSeizureSelection? savedSelection = null)
        {
            int windowEnd = StartSecond + WindowSeconds;

            if (endSecond < StartSecond || startSecond > windowEnd)
                return;

            int clampedStart = Math.Max(StartSecond, Math.Min(startSecond, windowEnd));
            int clampedEnd = Math.Max(StartSecond, Math.Min(endSecond, windowEnd));
            double x1 = signalBounds.Left +
                        (clampedStart - StartSecond) /
                        (double)WindowSeconds * signalBounds.Width;
            double x2 = signalBounds.Left +
                        (clampedEnd - StartSecond) /
                        (double)WindowSeconds * signalBounds.Width;
            double left = Math.Min(x1, x2);
            double width = Math.Abs(x2 - x1);

            if (width < 2.0)
            {
                Line savedLine = new Line
                {
                    X1 = left,
                    X2 = left,
                    Y1 = signalBounds.Top,
                    Y2 = signalBounds.Bottom,
                    Stroke = stroke,
                    StrokeThickness = Math.Max(2.0, strokeThickness),
                    IsHitTestVisible = savedSelection != null,
                    ToolTip = savedSelection == null
                        ? null
                        : "Right-click to delete this saved seizure"
                };

                if (savedSelection != null)
                    AttachSavedSelectionContextMenu(savedLine, savedSelection);

                AddOverlayElement(savedLine);
                return;
            }

            Rectangle overlay = new Rectangle
            {
                Width = width,
                Height = signalBounds.Height,
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = strokeThickness,
                RadiusX = 2.0,
                RadiusY = 2.0,
                IsHitTestVisible = savedSelection != null,
                ToolTip = savedSelection == null
                    ? null
                    : "Right-click to delete this saved seizure"
            };

            if (savedSelection != null)
                AttachSavedSelectionContextMenu(overlay, savedSelection);

            Canvas.SetLeft(overlay, left);
            Canvas.SetTop(overlay, signalBounds.Top);
            AddOverlayElement(overlay);
        }

        private void AttachSavedSelectionContextMenu(
            FrameworkElement element,
            SavedSeizureSelection selection)
        {
            var deleteItem = new WpfMenuItem
            {
                Header = "Delete seizure"
            };

            deleteItem.Click += (_, __) =>
                SavedSeizureDeleteRequested?.Invoke(
                    this,
                    new SavedSeizureDeleteRequestedEventArgs(selection));

            var contextMenu = new WpfContextMenu();
            contextMenu.Items.Add(deleteItem);
            element.ContextMenu = contextMenu;
        }

        // ── Authoritative playback marker ────────────────────────────────────

        // ── Dependency properties ─────────────────────────────────────────────

        /// <summary>
        /// Supplies the exact fractional recording position, in seconds. Bind
        /// this to a delegate over PlaybackService.GetCurrentPositionSeconds.
        /// This is the only value that positions the marker.
        /// </summary>
        public static readonly DependencyProperty PlaybackPositionProviderProperty =
            DependencyProperty.Register(
                nameof(PlaybackPositionProvider),
                typeof(Func<double>),
                typeof(EEGPlot),
                new PropertyMetadata(null, OnPlaybackMarkerSourceChanged));

        /// <summary>
        /// Whole-second fallback used only when no position provider is bound.
        /// It never re-anchors anything; it just requests a repaint so a seek
        /// made while playback is stopped still moves the line.
        /// </summary>
        public static readonly DependencyProperty PlaybackSecondProperty =
            DependencyProperty.Register(
                nameof(PlaybackSecond),
                typeof(int),
                typeof(EEGPlot),
                new PropertyMetadata(0, OnPlaybackMarkerSourceChanged));

        /// <summary>
        /// True while the shared clock is running. This controls only whether the
        /// marker is repainted every frame; it does not control visibility and it
        /// never moves the marker.
        /// </summary>
        public static readonly DependencyProperty PlaybackMarkerRunningProperty =
            DependencyProperty.Register(
                nameof(PlaybackMarkerRunning),
                typeof(bool),
                typeof(EEGPlot),
                new PropertyMetadata(false, OnPlaybackMarkerRunningChanged));

        /// <summary>
        /// Whether the marker is drawn at all. Defaults to true so the playhead
        /// remains visible while paused.
        /// </summary>
        public static readonly DependencyProperty IsPlaybackMarkerVisibleProperty =
            DependencyProperty.Register(
                nameof(IsPlaybackMarkerVisible),
                typeof(bool),
                typeof(EEGPlot),
                new PropertyMetadata(true, OnPlaybackMarkerVisibilityChanged));

        public Func<double>? PlaybackPositionProvider
        {
            get => (Func<double>?)GetValue(PlaybackPositionProviderProperty);
            set => SetValue(PlaybackPositionProviderProperty, value);
        }

        public int PlaybackSecond
        {
            get => (int)GetValue(PlaybackSecondProperty);
            set => SetValue(PlaybackSecondProperty, value);
        }

        public bool PlaybackMarkerRunning
        {
            get => (bool)GetValue(PlaybackMarkerRunningProperty);
            set => SetValue(PlaybackMarkerRunningProperty, value);
        }

        public bool IsPlaybackMarkerVisible
        {
            get => (bool)GetValue(IsPlaybackMarkerVisibleProperty);
            set => SetValue(IsPlaybackMarkerVisibleProperty, value);
        }

        // ── State ─────────────────────────────────────────────────────────────

        /// <summary>
        /// The marker is repainted from WPF's render loop rather than from a
        /// DispatcherTimer, so queued timer callbacks cannot compete with EEG
        /// redraws on the UI dispatcher.
        /// </summary>
        private bool isPlaybackMarkerRenderingSubscribed;

        private Line? playbackMarkerLine;

        /// <summary>Last x written to the line, used to skip no-op invalidation.</summary>
        private double lastPlaybackMarkerX = double.NaN;

        // ── Property callbacks ────────────────────────────────────────────────

        private static void OnPlaybackMarkerSourceChanged(
            DependencyObject d, DependencyPropertyChangedEventArgs e)
            => ((EEGPlot)d).UpdatePlaybackMarkerLine();

        private static void OnPlaybackMarkerRunningChanged(
            DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            EEGPlot plot = (EEGPlot)d;

            if ((bool)e.NewValue)
                plot.AttachPlaybackMarkerRendering();
            else
                plot.DetachPlaybackMarkerRendering();

            // Repaint once either way. Starting playback must not move the line,
            // and stopping it must leave the line exactly where it stopped.
            plot.UpdatePlaybackMarkerLine();
        }

        private static void OnPlaybackMarkerVisibilityChanged(
            DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            EEGPlot plot = (EEGPlot)d;
            bool visible = (bool)e.NewValue;

            if (!visible)
            {
                plot.DetachPlaybackMarkerRendering();

                if (plot.playbackMarkerLine != null)
                    plot.playbackMarkerLine.Visibility = Visibility.Collapsed;

                return;
            }

            plot.EnsurePlaybackMarkerLine();

            if (plot.playbackMarkerLine != null)
                plot.playbackMarkerLine.Visibility = Visibility.Visible;

            if (plot.PlaybackMarkerRunning)
                plot.AttachPlaybackMarkerRendering();

            plot.UpdatePlaybackMarkerLine();
        }

        // ── Rendering ─────────────────────────────────────────────────────────

        /// <summary>
        /// Reads the authoritative playback position. Falls back to the whole
        /// second only when no provider has been bound, which happens in the
        /// designer and in unit tests.
        /// </summary>
        private double GetPlaybackPositionSeconds()
        {
            Func<double>? provider = PlaybackPositionProvider;

            if (provider != null)
            {
                double value = provider();

                if (!double.IsNaN(value) && !double.IsInfinity(value))
                    return value;
            }

            return PlaybackSecond;
        }

        private void AttachPlaybackMarkerRendering()
        {
            if (isPlaybackMarkerRenderingSubscribed || !IsPlaybackMarkerVisible)
                return;

            CompositionTarget.Rendering += OnPlaybackMarkerRendering;
            isPlaybackMarkerRenderingSubscribed = true;
        }

        private void DetachPlaybackMarkerRendering()
        {
            if (!isPlaybackMarkerRenderingSubscribed)
                return;

            CompositionTarget.Rendering -= OnPlaybackMarkerRendering;
            isPlaybackMarkerRenderingSubscribed = false;
        }

        /// <summary>
        /// Call this from the control's Unloaded handler. CompositionTarget is a
        /// static event and keeps the control alive until it is detached.
        /// </summary>
        private void ReleasePlaybackMarker()
        {
            DetachPlaybackMarkerRendering();
            playbackMarkerLine = null;
            lastPlaybackMarkerX = double.NaN;
        }

        private void OnPlaybackMarkerRendering(object? sender, EventArgs e)
            => UpdatePlaybackMarkerLine();

        private void EnsurePlaybackMarkerLine()
        {
            if (playbackMarkerLine != null)
                return;

            playbackMarkerLine = new Line
            {
                Y1 = 0,
                Y2 = PlotCanvas.ActualHeight,
                Stroke = PlaybackMarkerBrush,
                StrokeThickness = 3,
                Visibility = IsPlaybackMarkerVisible
                    ? Visibility.Visible
                    : Visibility.Collapsed,
                IsHitTestVisible = false
            };

            PlotCanvas.Children.Add(playbackMarkerLine);
            Panel.SetZIndex(playbackMarkerLine, 999);
            lastPlaybackMarkerX = double.NaN;
            UpdatePlaybackMarkerVerticalBounds();
        }

        private void UpdatePlaybackMarkerVerticalBounds()
        {
            if (playbackMarkerLine == null)
                return;

            int channelCount = ChannelData?.Length ?? 0;

            if (TryGetSpectrogramChannelIndex(channelCount, out _) &&
                TryCreateSpectrogramLayout(
                    PlotCanvas.ActualWidth,
                    PlotCanvas.ActualHeight,
                    out SpectrogramLayout layout))
            {
                playbackMarkerLine.Y1 = layout.SpectrogramBounds.Top;
                playbackMarkerLine.Y2 = layout.SignalBounds.Bottom;
                return;
            }

            playbackMarkerLine.Y1 = 0.0;
            playbackMarkerLine.Y2 = PlotCanvas.ActualHeight;
        }

        /// <summary>
        /// Positions the marker from the shared playback clock. Safe to call on
        /// every rendered frame, from a property callback, or from Redraw.
        /// </summary>
        private void UpdatePlaybackMarkerLine()
        {
            if (!IsPlaybackMarkerVisible)
                return;

            int windowSeconds = WindowSeconds;

            if (windowSeconds <= 0)
                return;

            double canvasWidth = PlotCanvas.ActualWidth;
            double canvasHeight = PlotCanvas.ActualHeight;
            double plotLeft = LabelColumnWidth;
            double plotWidth = canvasWidth - LabelColumnWidth;

            if (TryGetSpectrogramChannelIndex(ChannelData?.Length ?? 0, out _) &&
                TryCreateSpectrogramLayout(
                    canvasWidth,
                    canvasHeight,
                    out SpectrogramLayout layout))
            {
                plotLeft = layout.SpectrogramBounds.Left;
                plotWidth = layout.SpectrogramBounds.Width;
            }

            if (canvasHeight <= 0 || plotWidth <= 0)
                return;

            EnsurePlaybackMarkerLine();

            if (playbackMarkerLine == null)
                return;

            // One clock, one formula, both speeds. The clamp only engages while an
            // asynchronous window render has not yet published its new StartSecond.
            double secondsIntoWindow = GetPlaybackPositionSeconds() - StartSecond;
            secondsIntoWindow = Math.Max(0.0, Math.Min(windowSeconds, secondsIntoWindow));

            double x = plotLeft + (secondsIntoWindow / windowSeconds) * plotWidth;

            if (!double.IsNaN(lastPlaybackMarkerX) &&
                Math.Abs(lastPlaybackMarkerX - x) < 0.05)
            {
                return;
            }

            lastPlaybackMarkerX = x;

            // During animation only the horizontal position changes. Height,
            // visibility, and Z-order are configured when the line is created,
            // avoiding extra WPF invalidation every frame.
            playbackMarkerLine.X1 = x;
            playbackMarkerLine.X2 = x;
        }

    }
}
