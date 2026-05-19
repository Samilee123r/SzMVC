using System.Windows;
using WpfControls = System.Windows.Controls;
using SzMVC.Models;
using SzMVC.ViewModels;
using WinFormsScreen = System.Windows.Forms.Screen;

namespace SzMVC
{
    public partial class MainWindow : System.Windows.Window
    {
        public MainWindow()
        {
            InitializeComponent();

            string acqPath = @"D:\539\539001\T58-1\MOUSEEEG-UNIT4\20250127-000008\20250127-000008-000.acq";

            AcqReader acqReader = new AcqReader();
            PlaybackService playback = new PlaybackService();

            MainWindowViewModel vm = new MainWindowViewModel(acqReader, playback);
            DataContext = vm;

            var videoVm = new VideoWindowViewModel(playback);
            videoVm.Initialize(acqPath);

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

            var videoWindow = new Views.VideoWindow
            {
                DataContext = videoVm
            };

            var screens = WinFormsScreen.AllScreens;

            if (screens.Length > 1)
            {
                var second = screens[1];

                videoWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                videoWindow.Left = second.Bounds.Left;
                videoWindow.Top = second.Bounds.Top;
                videoWindow.Width = second.Bounds.Width;
                videoWindow.Height = second.Bounds.Height;
            }

            videoWindow.Show();

            vm.Initialize(acqPath);
        }

        private MainWindowViewModel.SeizureDetails? ShowSeizureDetailsDialog()
        {
            string? selectedSeizureType = null;
            MainWindowViewModel.SeizureDetails? result = null;

            System.Windows.Window dialog = new System.Windows.Window
            {
                Title = "Seizure Details",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize
            };

            WpfControls.StackPanel root = new WpfControls.StackPanel
            {
                Margin = new Thickness(16),
                Orientation = WpfControls.Orientation.Vertical
            };

            root.Children.Add(new WpfControls.TextBlock
            {
                Text = "Add details for this captured seizure box before it is saved.",
                TextWrapping = System.Windows.TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
                Width = 430
            });

            root.Children.Add(new WpfControls.TextBlock
            {
                Text = "Classification",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            });

            WpfControls.Button okButton = new WpfControls.Button
            {
                Content = "Save",
                Width = 88,
                Margin = new Thickness(6, 0, 0, 0),
                IsDefault = true,
                IsEnabled = false
            };

            WpfControls.WrapPanel bubblePanel = new WpfControls.WrapPanel
            {
                Margin = new Thickness(0, 0, 0, 14)
            };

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
                    Margin = new Thickness(0, 0, 16, 6),
                    MinWidth = 72
                };

                radioButton.Checked += (_, __) =>
                {
                    selectedSeizureType = seizureType;
                    okButton.IsEnabled = true;
                };

                bubblePanel.Children.Add(radioButton);
            }

            root.Children.Add(bubblePanel);

            root.Children.Add(new WpfControls.TextBlock
            {
                Text = "General notes",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            });

            WpfControls.TextBox notesTextBox = new WpfControls.TextBox
            {
                Width = 430,
                Height = 120,
                AcceptsReturn = true,
                TextWrapping = System.Windows.TextWrapping.Wrap,
                VerticalScrollBarVisibility = WpfControls.ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 0, 14)
            };

            root.Children.Add(notesTextBox);

            WpfControls.StackPanel buttonPanel = new WpfControls.StackPanel
            {
                Orientation = WpfControls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };

            WpfControls.Button cancelButton = new WpfControls.Button
            {
                Content = "Cancel",
                Width = 88,
                IsCancel = true
            };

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
            root.Children.Add(buttonPanel);

            dialog.Content = root;

            return dialog.ShowDialog() == true ? result : null;
        }
    }
}
