using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace BrokenApp;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool trace = e.Args.Contains("trace");
        if (trace)
        {
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(new ConsoleTraceListener());
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
            DispatcherUnhandledException += (_, x) =>
            {
                Console.WriteLine("THROWN: " + x.Exception.GetBaseException().Message);
                x.Handled = true;
            };
        }
        var window = new MainWindow(new MainViewModel());
        if (trace)
        {
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.ContentRendered += (_, _) => Dispatcher.BeginInvoke(Shutdown, DispatcherPriority.ApplicationIdle);
        }
        window.Show();
    }
}
