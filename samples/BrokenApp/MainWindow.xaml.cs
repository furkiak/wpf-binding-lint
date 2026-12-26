using System.Windows;

namespace BrokenApp;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Loaded += (_, _) => Late.Content = new TotalView { DataContext = viewModel };
    }
}
