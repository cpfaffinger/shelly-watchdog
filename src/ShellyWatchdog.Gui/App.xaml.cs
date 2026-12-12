using System.Windows;

namespace ShellyWatchdog.Gui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // An unexpected error should be shown, not silently close the window
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "ShellyWatchdog", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        base.OnStartup(e);
    }
}
