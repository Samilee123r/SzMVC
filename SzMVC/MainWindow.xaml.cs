using System.Windows;
using SzMVC.Models;
using SzMVC.ViewModels;
using System.Linq;
using Application = System.Windows.Application;
using WinFormsScreen = System.Windows.Forms.Screen;     

namespace SzMVC
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();

            AcqReader acqReader = new AcqReader();
            PlaybackService playback = new PlaybackService();

            MainWindowViewModel vm = new MainWindowViewModel(acqReader, playback);
            DataContext = vm;

            string videoPath = @"D:\MOUSEEEG-UNIT5\20241209-124332\20241209-124332_000.mp4";
            var videoVm = new VideoWindowViewModel(playback, videoPath);
            var videoWindow = new Views.VideoWindow
            {
                DataContext = videoVm
            };

            var screens = WinFormsScreen.AllScreens;

            if(screens.Length > 1)
            {
                var second = screens[1];

                videoWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                videoWindow.Left = second.Bounds.Left;
                videoWindow.Top = second.Bounds.Top;
                videoWindow.Width = second.Bounds.Width;
                videoWindow.Height = second.Bounds.Height;
            }
            
            videoWindow.Show();

            string acqPath = @"D:\MOUSEEEG-UNIT5\20241209-124332\20241209-124332-000.acq";
            vm.Initialize(acqPath);
        }
    }
}