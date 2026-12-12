using System.Windows;
using System.Windows.Controls;

namespace ShellyWatchdog.Gui;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        if (Elevation.IsElevated) Title += " (Administrator)";

        _vm.PasswordsReset += () =>
        {
            ShellyPassword.Clear();
            MailPassword.Clear();
        };
        Loaded += async (_, _) => await _vm.StartAsync();
    }

    // A PasswordBox cannot be bound, so its content is handed over by hand
    private void ShellyPassword_Changed(object sender, RoutedEventArgs e) => _vm.NewShellyPassword = ShellyPassword.Password;

    private void MailPassword_Changed(object sender, RoutedEventArgs e) => _vm.NewMailPassword = MailPassword.Password;

    private void Log_TextChanged(object sender, TextChangedEventArgs e) => LogBox.ScrollToEnd();
}
