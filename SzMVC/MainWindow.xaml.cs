using System.Windows;
using SzMVC.ViewModels;

namespace SzMVC
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// This file is kept for backward compatibility
    /// Use Views.MainWindow instead
    /// </summary>
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            DataContext = new MainWindowViewModel();
        }
    }
}