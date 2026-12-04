using System.Windows;
using System.Windows.Controls;
using Satellite.ViewModels;

namespace Satellite;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm, string? startPage = null)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();

        StateChanged += (_, _) =>
        {
            // A maximized borderless window overhangs the screen by the resize border; pad it back in.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        };

        switch (startPage?.ToLowerInvariant())
        {
            case "hardware": NavHardware.IsChecked = true; break;
            case "tools": NavTools.IsChecked = true; break;
            case "settings": NavSettings.IsChecked = true; break;
            case "about": NavAbout.IsChecked = true; break;
        }
    }

    private async void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return; // fires during InitializeComponent
        var name = (sender as RadioButton)?.Name;
        _vm.CurrentPage = name switch
        {
            nameof(NavHardware) => _vm.Hardware,
            nameof(NavTools) => _vm.Tools,
            nameof(NavSettings) => _vm.SettingsPage,
            nameof(NavAbout) => _vm.About,
            _ => _vm.Scan,
        };
        if (name == nameof(NavHardware)) await _vm.Hardware.EnsureLoadedAsync();
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
