using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Satellite.Infrastructure;
using Satellite.Services;

namespace Satellite.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    public MainViewModel(bool autoScan, bool demo = false, string? fakeUpdate = null, bool justUpdated = false, bool autoInstall = false)
    {
        AppUpdate = new AppUpdateViewModel(fakeUpdate, justUpdated, autoInstall);
        Settings = AppSettings.Load();
        Scan = new ScanViewModel(Settings) { DemoMode = demo };
        Hardware = new HardwareViewModel();
        Tools = new ToolsViewModel(Settings);
        SettingsPage = new SettingsViewModel(Settings);
        About = new AboutViewModel();
        _current = Scan;
        if (autoScan) _ = Scan.ScanAsync();
    }

    public AppSettings Settings { get; }
    public AppUpdateViewModel AppUpdate { get; }
    public ScanViewModel Scan { get; }
    public HardwareViewModel Hardware { get; }
    public ToolsViewModel Tools { get; }
    public SettingsViewModel SettingsPage { get; }
    public AboutViewModel About { get; }

    private object _current;
    public object CurrentPage { get => _current; set => SetProperty(ref _current, value); }

    public string AdminText => SystemSafety.IsAdmin ? "Running as administrator" : "Standard mode";
}

public sealed class HardwareViewModel : ObservableObject
{
    public ObservableCollection<HardwareItem> Items { get; } = new();

    private bool _loading;
    public bool Loading { get => _loading; private set => SetProperty(ref _loading, value); }

    public async Task EnsureLoadedAsync()
    {
        if (Items.Count > 0 || Loading) return;
        Loading = true;
        var items = await Task.Run(HardwareInfo.Read);
        foreach (var i in items) Items.Add(i);
        Loading = false;
    }
}

public sealed record ToolCard(string Icon, string Title, string Description, string Action, ICommand Command);

public sealed class ToolsViewModel : ObservableObject
{
    public ToolsViewModel(AppSettings settings)
    {
        Cards = new()
        {
            new("", "Create Restore Point",
                "Save a System Restore checkpoint you can roll back to at any time.",
                "Create", new AsyncRelayCommand(_ => CreateRestorePointAsync())),
            new("", "Driver Backups",
                "Satellite exports your current drivers before replacing them. Open the backup folder.",
                "Open folder", new RelayCommand(_ =>
                {
                    Directory.CreateDirectory(SystemSafety.BackupFolder);
                    SystemSafety.Open(SystemSafety.BackupFolder);
                })),
            new("", "Restore & Roll Back",
                "Undo a driver change with Windows System Restore.",
                "Open", new RelayCommand(_ => SystemSafety.Open("rstrui.exe"))),
            new("", "Device Manager",
                "Inspect, disable or uninstall individual devices.",
                "Open", new RelayCommand(_ => SystemSafety.Open("devmgmt.msc"))),
            new("", "Optional Updates",
                "See the driver updates Windows Update offers in Settings.",
                "Open", new RelayCommand(_ => SystemSafety.Open("ms-settings:windowsupdate-optionalupdates"))),
            new("", "System Information",
                "Full Windows hardware and software report.",
                "Open", new RelayCommand(_ => SystemSafety.Open("msinfo32.exe"))),
        };
    }

    public List<ToolCard> Cards { get; }

    private string _message = "";
    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    private async Task CreateRestorePointAsync()
    {
        if (!SystemSafety.IsAdmin)
        {
            Message = "Creating a restore point needs administrator rights. Restart Satellite as administrator.";
            return;
        }
        Message = "Creating restore point…";
        var err = await Task.Run(() => SystemSafety.CreateRestorePoint("Satellite: manual checkpoint"));
        Message = err ?? "Restore point created. (Windows allows one every 24 hours.)";
    }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _s;
    public SettingsViewModel(AppSettings s) => _s = s;

    public bool CreateRestorePoint
    {
        get => _s.CreateRestorePoint;
        set { _s.CreateRestorePoint = value; _s.Save(); OnPropertyChanged(); }
    }

    public bool BackupBeforeUpdate
    {
        get => _s.BackupBeforeUpdate;
        set { _s.BackupBeforeUpdate = value; _s.Save(); OnPropertyChanged(); }
    }

    public bool CheckCatalog
    {
        get => _s.CheckCatalog;
        set { _s.CheckCatalog = value; _s.Save(); OnPropertyChanged(); }
    }

    public bool CheckVendorDrivers
    {
        get => _s.CheckVendorDrivers;
        set { _s.CheckVendorDrivers = value; _s.Save(); OnPropertyChanged(); }
    }

    public bool ShowUpToDateDevices
    {
        get => _s.ShowUpToDateDevices;
        set { _s.ShowUpToDateDevices = value; _s.Save(); OnPropertyChanged(); }
    }

    public ICommand RestartAdminCommand { get; } = new RelayCommand(_ => SystemSafety.RestartAsAdmin(),
        _ => !SystemSafety.IsAdmin);

    public string AdminStatus => SystemSafety.IsAdmin
        ? "Satellite is running as administrator and can install drivers."
        : "Satellite is running in standard mode. Scanning works; installing asks for admin.";
}

public sealed class AboutViewModel
{
    public const string RepoUrl = "https://github.com/ItsBryFrost/Satellite";

    public string Version => "Version " + (typeof(AboutViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");
    public ICommand OpenRepoCommand { get; } = new RelayCommand(_ => SystemSafety.Open(RepoUrl));
    public ICommand OpenLicenseCommand { get; } = new RelayCommand(_ => SystemSafety.Open("https://www.gnu.org/licenses/gpl-3.0.html"));
}
