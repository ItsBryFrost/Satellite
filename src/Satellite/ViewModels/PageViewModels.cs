using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Satellite.Infrastructure;
using Satellite.Services;

namespace Satellite.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    public MainViewModel(bool autoScan, bool demo = false, string? fakeUpdate = null, bool justUpdated = false,
        bool autoInstall = false, string? language = null)
    {
        Settings = AppSettings.Load();
        // Language first, so every page starts in it.
        Loc.Set(language ?? Settings.Language ?? Loc.SystemDefault());
        Languages = Loc.Languages.Select(l => new LanguageOption(l, SetLanguage)).ToList();
        AppUpdate = new AppUpdateViewModel(fakeUpdate, justUpdated, autoInstall);
        Scan = new ScanViewModel(Settings) { DemoMode = demo };
        Hardware = new HardwareViewModel();
        Tools = new ToolsViewModel(Settings);
        SettingsPage = new SettingsViewModel(Settings, AppUpdate);
        About = new AboutViewModel();
        Report = new ReportViewModel(Scan);
        _current = Scan;
        Loc.Changed += () =>
        {
            OnPropertyChanged(nameof(AdminText));
            OnPropertyChanged(nameof(LanguageCode));
            OnPropertyChanged(nameof(LanguageShort));
            foreach (var l in Languages) l.Refresh();
        };
        if (autoScan) _ = Scan.ScanAsync();
    }

    public AppSettings Settings { get; }
    public AppUpdateViewModel AppUpdate { get; }
    public ScanViewModel Scan { get; }
    public HardwareViewModel Hardware { get; }
    public ToolsViewModel Tools { get; }
    public SettingsViewModel SettingsPage { get; }
    public AboutViewModel About { get; }
    public ReportViewModel Report { get; }

    private object _current;
    public object CurrentPage { get => _current; set => SetProperty(ref _current, value); }

    // ----- language picker
    public List<LanguageOption> Languages { get; }
    public string LanguageCode => Loc.Current;
    public string LanguageShort => Loc.Languages.First(l => l.Code == Loc.Current).Short;

    private void SetLanguage(string code)
    {
        if (code == Loc.Current) return;
        Settings.Language = code;
        Settings.Save();
        Loc.Set(code);
    }

    public string AdminText => Loc.T(SystemSafety.IsAdmin ? "Running as administrator" : "Standard mode");
}

/// <summary>One row of the language menu.</summary>
public sealed class LanguageOption : ObservableObject
{
    public LanguageOption(Loc.Language lang, Action<string> select)
    {
        Code = lang.Code;
        Name = lang.Name;
        SelectCommand = new RelayCommand(_ => select(Code));
    }

    public string Code { get; }
    /// <summary>Each language is named in itself, like the website.</summary>
    public string Name { get; }
    public bool IsCurrent => Loc.Current == Code;
    public ICommand SelectCommand { get; }
    public void Refresh() => OnPropertyChanged(nameof(IsCurrent));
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
        Loc.Changed += () => OnPropertyChanged(nameof(Message));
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

    private Tx? _message;
    public string Message => _message?.ToString() ?? "";
    private void Say(Tx? text) { _message = text; OnPropertyChanged(nameof(Message)); }

    private async Task CreateRestorePointAsync()
    {
        if (!SystemSafety.IsAdmin)
        {
            Say(Tx.Of("Creating a restore point needs administrator rights. Restart Satellite as administrator."));
            return;
        }
        Say(Tx.Of("Creating restore point…"));
        var err = await Task.Run(() => SystemSafety.CreateRestorePoint("Satellite: manual checkpoint"));
        Say(err ?? Tx.Of("Restore point created. (Windows allows one every 24 hours.)"));
    }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _s;
    public SettingsViewModel(AppSettings s, AppUpdateViewModel appUpdate)
    {
        _s = s;
        AppUpdate = appUpdate;
        Loc.Changed += () => OnPropertyChanged(string.Empty);
    }

    public AppUpdateViewModel AppUpdate { get; }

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

    public string AdminStatus => Loc.T(SystemSafety.IsAdmin
        ? "Satellite is running as administrator and can install drivers."
        : "Satellite is running in standard mode. Scanning works; installing asks for admin.");
}

public sealed class AboutViewModel : ObservableObject
{
    public AboutViewModel() => Loc.Changed += () => OnPropertyChanged(nameof(Version));

    public const string RepoUrl = "https://github.com/ItsBryFrost/Satellite";

    public string Version => Loc.T("Version {0}", AppUpdater.CurrentVersion);
    public ICommand OpenRepoCommand { get; } = new RelayCommand(_ => SystemSafety.Open(RepoUrl));
    public ICommand OpenLicenseCommand { get; } = new RelayCommand(_ => SystemSafety.Open("https://www.gnu.org/licenses/gpl-3.0.html"));
}
