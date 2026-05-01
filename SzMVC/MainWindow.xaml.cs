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

            string acqPath = @"C:\Users\Sam\Desktop\Test\123\20200220\20211124-000008-000.acq";
            vm.Initialize(acqPath);
        }
    }
}