using System.Windows;
using Satellite.ViewModels;

namespace Satellite.Views;

public partial class VersionsWindow : Window
{
    public VersionsWindow(VersionsViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
        Infrastructure.ThemeManager.FollowTitleBar(this);
        Closed += (_, _) => vm.Detach();
    }

    /// <summary>Opens Other versions for a device, on top of the main window.</summary>
    public static void Open(Models.DriverDevice device)
    {
        if (Application.Current.MainWindow?.DataContext is not MainViewModel main) return;
        var vm = new VersionsViewModel(device, main.Scan, main.Settings, main.Scan.DemoMode);
        new VersionsWindow(vm) { Owner = Application.Current.MainWindow }.Show();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
