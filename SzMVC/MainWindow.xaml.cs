using System.Windows;
using SzMVC.Models;
using SzMVC.ViewModels;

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

            string acqPath = @"C:\YourFolder\your_file.acq";
            vm.Initialize(acqPath);
        }
    }
}