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
        bool autoInstall = false, string? language = null, string? theme = null)
    {
        Settings = AppSettings.Load();
        // --theme light|dark for this run (screenshots); otherwise the saved choice.
        ThemeManager.Apply(theme ?? Settings.Theme);
        // Language first, so every page starts in it.
        Loc.Set(language ?? Settings.Language ?? Loc.SystemDefault());
        Languages = Loc.Languages.Select(l => new LanguageOption(l, SetLanguage)).ToList();
        AppUpdate = new AppUpdateViewModel(fakeUpdate, justUpdated, autoInstall);
        Scan = new ScanViewModel(Settings) { DemoMode = demo };
        Hardware = new HardwareViewModel();
        Tools = new ToolsViewModel(Settings, Scan, demo) { OpenFolder = f => OpenOfflineFolderAsync(f) };
        SettingsPage = new SettingsViewModel(Settings, AppUpdate, Scan);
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

    /// <summary>Asks the window to switch to the Scan page (after an offline driver folder is opened).</summary>
    public event Action? ShowScanRequested;
    public void ShowScan() => ShowScanRequested?.Invoke();

    /// <summary>Opens an offline driver folder on the Scan page.</summary>
    public async Task OpenOfflineFolderAsync(string folder)
    {
        ShowScan();
        await Scan.LoadOfflineAsync(folder);
    }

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
    private readonly AppSettings _settings;
    private readonly ScanViewModel _scan;
    private readonly bool _demo;

    public ToolsViewModel(AppSettings settings, ScanViewModel scan, bool demo = false)
    {
        _settings = settings;
        _scan = scan;
        _demo = demo;
        Loc.Changed += () =>
        {
            OnPropertyChanged(nameof(Message));
            OnPropertyChanged(nameof(DeviceHint));
            OnPropertyChanged(nameof(OfflineStatus));
            RefreshFound();
            foreach (var f in Found) f.Refresh();
            foreach (var b in Backups) b.Refresh();
            foreach (var d in DeviceMatches) d.RefreshText();
        };
        RollbackCommand = new AsyncRelayCommand(p => p is BackupRow r ? RollbackAsync(r) : Task.CompletedTask,
            p => !_busy && p is BackupRow { CanRollBack: true });
        OpenBackupCommand = new RelayCommand(p => { if (p is BackupRow r) SystemSafety.Open(r.Backup.Folder); });
        SaveHardwareCommand = new AsyncRelayCommand(_ => SaveHardwareAsync(), _ => !OfflineBusy);
        FindDriversCommand = new AsyncRelayCommand(_ => FindDriversAsync(), _ => !OfflineBusy);
        InstallFolderCommand = new AsyncRelayCommand(_ => InstallFolderAsync(), _ => !OfflineBusy && !_scan.IsBusy);
        DownloadCommand = new AsyncRelayCommand(_ => DownloadAsync(), _ => !OfflineBusy && Found.Any(f => f.IsPicked));
        CloseFoundCommand = new RelayCommand(_ => { Found.Clear(); _hardware = null; OfflineSay(null); RefreshFound(); }, _ => !OfflineBusy);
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
    public ScanViewModel Scan => _scan;

    private Tx? _message;
    public string Message => _message?.ToString() ?? "";
    private void Say(Tx? text) { _message = text; OnPropertyChanged(nameof(Message)); }

    // ----- install another version: find a device, open Other versions
    private List<Models.DriverDevice>? _devices;
    public ObservableCollection<Models.DriverDevice> DeviceMatches { get; } = new();
    public ICommand OtherVersionsCommand => _scan.OtherVersionsCommand;

    private string _deviceSearch = "";
    public string DeviceSearch
    {
        get => _deviceSearch;
        set { if (SetProperty(ref _deviceSearch, value)) FilterDevices(); }
    }

    public string DeviceHint => _devices is null ? Loc.T("Loading your devices…")
        : _deviceSearch.Trim().Length == 0 ? Loc.T("Type part of a device name, like Bluetooth, Realtek or the name of your graphics card.")
        : DeviceMatches.Count == 0 ? Loc.T("No device matches \"{0}\".", _deviceSearch.Trim()) : "";

    private async Task LoadDevicesAsync()
    {
        if (_devices is not null) return;
        // Reuse the last scan; otherwise read the device list (no update checks, a second or two).
        var fromScan = _scan.AllDevices.Where(d => !d.DeviceId.StartsWith("DEMO", StringComparison.Ordinal)).ToList();
        if (fromScan.Count == 0)
        {
            fromScan = await Task.Run(DeviceScanner.Scan);
            foreach (var d in fromScan) d.IsIgnored = _scan.IsBlocked(d); // the lock shows what's blocked already
        }
        _devices = fromScan;
        _devices = _devices.Where(d => !string.IsNullOrEmpty(d.DriverVersion)).OrderBy(d => d.Name).ToList();
        FilterDevices();
    }

    private void FilterDevices()
    {
        var q = _deviceSearch.Trim();
        DeviceMatches.Clear();
        if (_devices is not null && q.Length > 0)
            foreach (var d in _devices.Where(d => d.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                || d.Manufacturer.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                || d.ClassDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(12))
                DeviceMatches.Add(d);
        OnPropertyChanged(nameof(DeviceHint));
    }


    // ----- offline scan: hardware file -> drivers downloaded on a PC with internet -> install from the folder

    /// <summary>Opens an offline driver folder on the Scan page (set by the main view model).</summary>
    public Func<string, Task>? OpenFolder { get; init; }

    public ICommand SaveHardwareCommand { get; }
    public ICommand FindDriversCommand { get; }
    public ICommand InstallFolderCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand CloseFoundCommand { get; }

    private bool _offlineBusy;
    public bool OfflineBusy
    {
        get => _offlineBusy;
        private set { if (SetProperty(ref _offlineBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private Tx? _offlineStatus;
    public string OfflineStatus => _offlineStatus?.ToString() ?? "";
    private void OfflineSay(Tx? text) { _offlineStatus = text; OnPropertyChanged(nameof(OfflineStatus)); }

    private OfflineScan.HardwareFile? _hardware;
    public ObservableCollection<FoundRow> Found { get; } = new();
    public bool HasFound => Found.Count > 0;
    public string FoundTitle => _hardware is null ? "" : Loc.T("Drivers for {0}", _hardware.Pc);
    public string DownloadText
    {
        get
        {
            var picked = Found.Where(f => f.IsPicked).ToList();
            var size = picked.Sum(f => f.Found.Update.SizeBytes);
            var text = new Models.DriverUpdate { Title = "", HardwareId = "", SizeBytes = size }.SizeText;
            return text.Length == 0 ? Loc.T("Download {0} to a folder", picked.Count) : Loc.T("Download {0} to a folder ({1})", picked.Count, text);
        }
    }

    private void RefreshFound()
    {
        OnPropertyChanged(nameof(HasFound));
        OnPropertyChanged(nameof(FoundTitle));
        OnPropertyChanged(nameof(DownloadText));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task SaveHardwareAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Save hardware file"),
            FileName = OfflineScan.HardwareFileName,
            DefaultExt = ".json",
            Filter = Loc.T("Satellite hardware file") + " (*.json)|*.json",
        };
        if (dialog.ShowDialog() != true) return;
        OfflineBusy = true;
        try
        {
            OfflineSay(Tx.Of("Mapping your hardware…"));
            var file = await Task.Run(OfflineScan.ReadThisPc);
            await Task.Run(() => OfflineScan.Save(file, dialog.FileName));
            OfflineSay(Tx.Of("Saved {0} devices to {1}. Take it to a PC with internet and open it there with Find drivers for a file.",
                file.Devices.Count, Tx.Raw(Path.GetFileName(dialog.FileName))));
        }
        catch (Exception ex) { ErrorLog.Write("Couldn't save the hardware file", ex); OfflineSay(Tx.Of("Couldn't save the hardware file: {0}", ex.Message)); }
        finally { OfflineBusy = false; }
    }

    private async Task FindDriversAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("Find drivers for a file"),
            Filter = Loc.T("Satellite hardware file") + " (*.json)|*.json",
        };
        if (dialog.ShowDialog() != true) return;
        await FindDriversAsync(dialog.FileName);
    }

    /// <summary>Looks up drivers for a hardware file (also --offline-find, for testing).</summary>
    public async Task FindDriversAsync(string path)
    {
        OfflineBusy = true;
        Found.Clear();
        _hardware = null;
        RefreshFound();
        try
        {
            var file = await Task.Run(() => OfflineScan.LoadHardware(path));
            var (found, warnings) = _demo
                ? (new List<OfflineScan.Found>(), new List<Tx>())
                : await OfflineScan.FindAsync(file, new Progress<Tx>(OfflineSay));
            _hardware = file;
            foreach (var f in found)
            {
                var row = new FoundRow(f);
                row.PickedChanged += RefreshFound;
                Found.Add(row);
            }
            var head = found.Count == 0
                ? Tx.Of("No newer drivers found for {0} in the Microsoft Update Catalog or at NVIDIA.", file.Pc)
                : Tx.Of("Found {0} driver(s) for {1}. Pick the ones you want and download them to a folder (a USB stick works).", found.Count, file.Pc);
            var parts = new List<Tx> { head };
            parts.AddRange(warnings);
            OfflineSay(Tx.Raw(string.Join(" ", parts.Select(p => p.ToString()))));
        }
        catch (InvalidDataException ex) { OfflineSay(Tx.Raw(ex.Message)); }
        catch (Exception ex) { ErrorLog.Write("Couldn't read the hardware file", ex); OfflineSay(Tx.Of("Couldn't read the hardware file: {0}", ex.Message)); }
        finally
        {
            OfflineBusy = false;
            RefreshFound();
        }
    }

    private async Task DownloadAsync()
    {
        if (_hardware is null) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("Pick a folder for the drivers (a USB stick works)") };
        if (dialog.ShowDialog() != true) return;
        var picks = Found.Where(f => f.IsPicked).Select(f => f.Found).ToList();
        OfflineBusy = true;
        try
        {
            var (saved, failed) = await OfflineScan.DownloadAsync(_hardware, picks, dialog.FolderName, new Progress<Tx>(OfflineSay));
            var text = Tx.Of("Downloaded {0} of {1} driver(s) to {2}. Copy the folder to {3}, then use Install from a folder there.",
                saved, picks.Count, Tx.Raw(dialog.FolderName), Tx.Raw(_hardware.Pc));
            OfflineSay(failed.Count == 0 ? text : Tx.Raw(text + " " + Loc.T("Not downloaded: {0}.",
                string.Join("; ", failed.Select(f => f.Name + " (" + f.Reason + ")")))));
        }
        catch (Exception ex) { ErrorLog.Write("Couldn't download the drivers", ex); OfflineSay(Tx.Of("Couldn't download the drivers: {0}", ex.Message)); }
        finally { OfflineBusy = false; }
    }

    private async Task InstallFolderAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("Pick the folder with the drivers") };
        if (dialog.ShowDialog() != true || OpenFolder is null) return;
        OfflineBusy = true;
        try
        {
            OfflineSay(null);
            await OpenFolder(dialog.FolderName);
            if (_scan.LastError is { } err) OfflineSay(err);
        }
        finally { OfflineBusy = false; }
    }

    // ----- roll back to a Satellite backup
    public ObservableCollection<BackupRow> Backups { get; } = new();
    public int BackupCount => Backups.Count;
    public ICommand RollbackCommand { get; }
    public ICommand OpenBackupCommand { get; }
    private bool _busy;
    private bool _loading;
    public bool Loading { get => _loading; private set => SetProperty(ref _loading, value); }

    public async Task LoadBackupsAsync()
    {
        _ = LoadDevicesAsync();
        if (Loading) return;
        Loading = true;
        try
        {
            var (list, installed) = _demo
                ? (DemoBackups(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DEMO\\GPU"] = "32.0.15.6094", ["DEMO\\NET"] = "2.1.4.2" })
                : await Task.Run(() => (DriverRollback.List(), DriverRollback.InstalledVersions()));
            Backups.Clear();
            foreach (var b in list) Backups.Add(new BackupRow(b, DriverRollback.InstalledVersion(b.Info, installed)));
            OnPropertyChanged(nameof(BackupCount));
        }
        finally { Loading = false; }
    }

    private async Task RollbackAsync(BackupRow row)
    {
        var info = row.Backup.Info;
        var answer = MessageBox.Show(
            Loc.T("Roll back {0} to driver {1}?\n\nWindows installs the backed-up driver in place of the one you have now. Windows Update may offer the newer driver again: use Skip this version on the Scan page to hide it.",
                info.Name, row.VersionLabel),
            "Satellite", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        if (!_demo && !SystemSafety.IsAdmin)
        {
            var admin = MessageBox.Show(
                Loc.T("Rolling back a driver needs administrator rights.\n\nRestart Satellite as administrator?"),
                "Satellite", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (admin == MessageBoxResult.Yes) SystemSafety.RestartAsAdmin("--page tools");
            return;
        }

        _busy = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            if (!_demo && _settings.CreateRestorePoint)
            {
                Say(Tx.Of("Creating a System Restore point before launch…"));
                await Task.Run(() => SystemSafety.CreateRestorePoint("Satellite: before driver rollback"));
            }
            Say(Tx.Of("Rolling back {0}…", info.Name));
            RollbackResult result;
            if (_demo)
            {
                await Task.Delay(1200);
                result = new(true, info.Class == "DISPLAY", Tx.Of("Demo mode: {0} would be back on driver {1}. Nothing changed.", info.Name, row.VersionLabel));
            }
            else
            {
                result = await Task.Run(() => DriverRollback.Restore(row.Backup));
                if (result.Success && !result.RebootRequired && info.DeviceId.Length > 0
                    && await Task.Run(() => SystemSafety.DeviceNeedsRestart(info.DeviceId)))
                    result = result with { RebootRequired = true };
            }
            Say(result.Success && result.RebootRequired
                ? Tx.Of("{0} A restart finishes it.", result.Message)
                : result.Message);
            if (!result.Success) ErrorLog.Write($"Not rolled back: {info.Name} to {row.VersionLabel}", result.Message);
            if (result.Success && result.RebootRequired) _scan.AskRestart();
            if (result.Success && !_demo) await LoadBackupsAsync();
            else if (result.Success) row.MarkInstalled();
        }
        finally
        {
            _busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static List<DriverBackup> DemoBackups()
    {
        var now = DateTime.Now;
        DriverBackup Make(string id, string name, string cls, string version, DateTime date, DateTime when) =>
            new(SystemSafety.BackupFolder, "demo.inf", new BackupInfo
            {
                DeviceId = id, Name = name, Class = cls, Version = version, Date = date, BackedUp = when,
            });
        return new()
        {
            Make("DEMO\\GPU", "NVIDIA GeForce RTX 4070", "DISPLAY", "32.0.15.5612", new DateTime(2024, 6, 11), now.AddDays(-2)),
            Make("DEMO\\NET", "Realtek Gaming 2.5GbE Family Controller", "NET", "2.1.4.2", new DateTime(2024, 9, 3), now.AddDays(-9)),
            Make("DEMO\\AUDIO", "Realtek High Definition Audio", "MEDIA", "6.0.9600.1", new DateTime(2023, 12, 5), now.AddDays(-30)),
        };
    }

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

/// <summary>A driver found for another PC in an offline scan, with a check box.</summary>
public sealed class FoundRow : ObservableObject
{
    public FoundRow(OfflineScan.Found found) => Found = found;

    public OfflineScan.Found Found { get; }
    public event Action? PickedChanged;

    private bool _picked = true;
    public bool IsPicked
    {
        get => _picked;
        set { if (SetProperty(ref _picked, value)) PickedChanged?.Invoke(); }
    }

    public string Name => Found.Devices.Count > 1 ? Found.Name + "  ×" + Found.Devices.Count : Found.Name;
    public string Icon => Models.DeviceClasses.Icon(Found.Devices[0].Class);
    public string Detail
    {
        get
        {
            var u = Found.Update;
            var now = u.InstalledVersion ?? Found.Devices[0].DriverVersion;
            var line = now is null ? Loc.T("No driver now") + "  →  " + u.NewText : now + "  →  " + u.NewText;
            return line + "  ·  " + u.SourceText;
        }
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>One driver backup in the Tools list.</summary>
public sealed class BackupRow : ObservableObject
{
    private string? _installed;

    public BackupRow(DriverBackup backup, string? installedVersion)
    {
        Backup = backup;
        _installed = installedVersion;
    }

    public DriverBackup Backup { get; }
    public string Name => Backup.Info.Name;
    public string Icon => Models.DeviceClasses.Icon(Backup.Info.Class);
    public string VersionLabel => Backup.Info.Version ?? Backup.Info.Date?.ToString("yyyy-MM-dd") ?? "?";

    /// <summary>The backup is the driver the device has right now: nothing to roll back to.</summary>
    public bool IsCurrent => DriverRollback.SameVersion(_installed, Backup.Info.Version);
    public bool CanRollBack => !IsCurrent;

    public string Detail
    {
        get
        {
            var parts = new List<string> { Loc.T("Driver {0}", Backup.Info.Version ?? "?") };
            if (Backup.Info.Date is { } d) parts.Add(Loc.T("dated {0}", d.ToString("yyyy-MM-dd")));
            parts.Add(Loc.T("backed up {0}", Backup.Info.BackedUp.ToString("g", Loc.Culture)));
            return string.Join("  ·  ", parts);
        }
    }

    public string Status => IsCurrent ? Loc.T("Installed now")
        : _installed is not null ? Loc.T("You have {0} now", _installed) : "";

    public void MarkInstalled()
    {
        _installed = Backup.Info.Version;
        Refresh();
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _s;
    private readonly ScanViewModel _scan;

    public SettingsViewModel(AppSettings s, AppUpdateViewModel appUpdate, ScanViewModel scan)
    {
        _s = s;
        _scan = scan;
        AppUpdate = appUpdate;
        SaveReportCommand = new RelayCommand(_ => SaveReport(), _ => _scan.HasResults);
        CopyReportCommand = new RelayCommand(_ => CopyReport(), _ => _scan.HasResults);
        OpenLogCommand = new RelayCommand(_ => SystemSafety.Open(ErrorLog.FilePath), _ => HasErrors);
        ClearLogCommand = new RelayCommand(_ => { _logInUse = !ErrorLog.Clear(); LogChanged(); }, _ => HasErrors);
        // Errors can be logged from any thread.
        ErrorLog.Changed += () => Application.Current?.Dispatcher.BeginInvoke(() => { _logInUse = false; LogChanged(); });
        StopIgnoringCommand = new RelayCommand(p => { if (p is IgnoredRow r) _scan.StopIgnoring(r.Entry); });
        Loc.Changed += () => { LoadIgnored(); OnPropertyChanged(string.Empty); };
        _scan.IgnoredChanged += LoadIgnored;
        LoadIgnored();
        _scan.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ScanViewModel.State)) return;
            OnPropertyChanged(nameof(ReportHint));
            CommandManager.InvalidateRequerySuggested();
        };
    }

    // ----- ignore list
    public sealed record IgnoredRow(IgnoredUpdate Entry, string Name, string Detail);

    public ObservableCollection<IgnoredRow> Ignored { get; } = new();
    public int IgnoredCount => Ignored.Count;
    public ICommand StopIgnoringCommand { get; }

    private void LoadIgnored()
    {
        // Update in place (no Clear) so the list doesn't flicker and screen readers keep their place.
        var rows = new List<IgnoredRow>();
        foreach (var i in _s.Ignored.OrderBy(i => i.Name))
        {
            var what = i.KeptVersion is not null
                ? Loc.T("Kept on version {0}, newer updates hidden", i.KeptVersion)
                : i.Offer is null
                ? Loc.T("All updates ignored")
                : DateTime.TryParseExact(i.OfferText, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out _)
                    ? Loc.T("Driver dated {0} skipped", i.OfferText!)
                    : Loc.T("Version {0} skipped", i.OfferText ?? "?");
            var name = i.Twins is { Count: > 0 } t ? i.Name + "  ×" + (t.Count + 1) : i.Name;
            rows.Add(new IgnoredRow(i, name, what + "  ·  " + Loc.T("since {0}", i.Since.ToString("d", Loc.Culture))));
        }
        for (var k = Ignored.Count - 1; k >= 0; k--)
            if (!rows.Contains(Ignored[k])) Ignored.RemoveAt(k);
        for (var k = 0; k < rows.Count; k++)
        {
            if (k < Ignored.Count && Ignored[k] == rows[k]) continue;
            var at = Ignored.IndexOf(rows[k]);
            if (at >= 0) Ignored.Move(at, k); else Ignored.Insert(k, rows[k]);
        }
        OnPropertyChanged(nameof(IgnoredCount));
    }

    // ----- error log (troubleshooting)
    public ICommand OpenLogCommand { get; }
    public ICommand ClearLogCommand { get; }
    private bool _logInUse;

    public bool HasErrors => ErrorLog.LastEntry is not null;
    public string LogHint => _logInUse ? Loc.T("Couldn't clear the log. Close it in other programs and try again.")
        : ErrorLog.LastEntry is { } t
        ? Loc.T("Last entry: {0}. The log stays on this PC; attach it when you report a problem.", t.ToString("g", Loc.Culture))
        : Loc.T("No errors so far. If something goes wrong, the details are saved here, on this PC only.");

    private void LogChanged()
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(LogHint));
        CommandManager.InvalidateRequerySuggested();
    }

    // ----- driver report (troubleshooting)
    public ICommand SaveReportCommand { get; }
    public ICommand CopyReportCommand { get; }

    private Tx? _reportStatus;
    public string ReportStatus => _reportStatus?.ToString() ?? "";
    private void ReportSay(Tx? t) { _reportStatus = t; OnPropertyChanged(nameof(ReportStatus)); }

    public string ReportHint => Loc.T(_scan.HasResults
        ? "Every driver Satellite found, why each update was offered, and how Windows is set up. Share it when the results look wrong."
        : "Run a scan first. The report lists every driver Satellite found and why each update was offered.");

    private void SaveReport()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"Satellite driver report {DateTime.Now:yyyy-MM-dd}.txt",
            DefaultExt = ".txt",
            Filter = "Text file (*.txt)|*.txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, _scan.DriverReportText());
            ReportSay(Tx.Of("Saved {0}.", Path.GetFileName(dialog.FileName)));
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{dialog.FileName}\"");
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Couldn't save the driver report", ex);
            ReportSay(Tx.Of("Couldn't save the report: {0}", ex.Message));
        }
    }

    private void CopyReport()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                Clipboard.SetText(_scan.DriverReportText());
                ReportSay(Tx.Of("Report copied. Paste it in a message, an email or a GitHub issue."));
                return;
            }
            catch { Thread.Sleep(80); }
        }
        ReportSay(Tx.Of("Couldn't use the clipboard. Try again."));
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

    // ----- NVIDIA install mode
    private void SetNvidia(string mode)
    {
        if (_s.NvidiaInstall == mode) return;
        _s.NvidiaInstall = mode;
        _s.Save();
        OnPropertyChanged(nameof(NvidiaAuto));
        OnPropertyChanged(nameof(NvidiaFull));
        OnPropertyChanged(nameof(NvidiaDriver));
        OnPropertyChanged(nameof(NvidiaChoose));
        OnPropertyChanged(nameof(NvidiaHint));
    }
    public bool NvidiaAuto { get => _s.NvidiaInstall is not ("full" or "driver" or "choose"); set { if (value) SetNvidia("auto"); } }
    public bool NvidiaFull { get => _s.NvidiaInstall == "full"; set { if (value) SetNvidia("full"); } }
    public bool NvidiaDriver { get => _s.NvidiaInstall == "driver"; set { if (value) SetNvidia("driver"); } }
    public bool NvidiaChoose { get => _s.NvidiaInstall == "choose"; set { if (value) SetNvidia("choose"); } }

    public string NvidiaHint => Loc.T(_s.NvidiaInstall switch
    {
        "full" => "Installs NVIDIA's full package silently: driver, HD Audio, PhysX and the NVIDIA App.",
        "driver" => "Installs only the display driver and HD Audio, silently. Leaves out the NVIDIA App and extras.",
        "choose" => "Opens NVIDIA's installer so you pick the components (choose Custom).",
        _ => WindowsSetup.IsCustomized
            ? "This PC runs a customized Windows, so NVIDIA's installer opens and you pick the components."
            : "Installs NVIDIA's full package. On customized Windows, NVIDIA's installer opens instead.",
    });

    // ----- automatic checks and the notification area
    /// <summary>Raised when automatic checks or Keep in the notification area change (the tray icon and startup entry follow).</summary>
    public event Action? BackgroundChanged;

    // ----- appearance: follow Windows, or always light / dark
    private void SetTheme(string mode)
    {
        if (_s.Theme == mode) return;
        _s.Theme = mode;
        _s.Save();
        ThemeManager.Apply(mode);
        OnPropertyChanged(nameof(ThemeSystem));
        OnPropertyChanged(nameof(ThemeLight));
        OnPropertyChanged(nameof(ThemeDark));
    }

    public bool ThemeSystem { get => _s.Theme is not (ThemeManager.Light or ThemeManager.Dark); set { if (value) SetTheme(ThemeManager.System); } }
    public bool ThemeLight { get => _s.Theme == ThemeManager.Light; set { if (value) SetTheme(ThemeManager.Light); } }
    public bool ThemeDark { get => _s.Theme == ThemeManager.Dark; set { if (value) SetTheme(ThemeManager.Dark); } }

    private void SetAutoScan(string mode)
    {
        if (_s.AutoScan == mode) return;
        _s.AutoScan = mode;
        _s.Save();
        OnPropertyChanged(nameof(AutoScanOff));
        OnPropertyChanged(nameof(AutoScanDaily));
        OnPropertyChanged(nameof(AutoScanWeekly));
        OnPropertyChanged(nameof(AutoScanHint));
        OnPropertyChanged(nameof(KeepInTray));
        OnPropertyChanged(nameof(CanChangeKeepInTray));
        BackgroundChanged?.Invoke();
    }
    public bool AutoScanOff { get => Background.Interval(_s.AutoScan) is null; set { if (value) SetAutoScan("off"); } }
    public bool AutoScanDaily { get => _s.AutoScan == "daily"; set { if (value) SetAutoScan("daily"); } }
    public bool AutoScanWeekly { get => _s.AutoScan == "weekly"; set { if (value) SetAutoScan("weekly"); } }

    public string AutoScanHint => Loc.T(Background.Interval(_s.AutoScan) is null
        ? "Satellite only checks when you click Scan."
        : "Satellite starts with Windows in the notification area, checks on schedule and tells you what it finds. It never installs anything by itself.");

    /// <summary>Always on while automatic checks are on: they need Satellite running.</summary>
    public bool KeepInTray
    {
        get => _s.RunsInBackground;
        set { _s.KeepInTray = value; _s.Save(); OnPropertyChanged(); BackgroundChanged?.Invoke(); }
    }
    public bool CanChangeKeepInTray => Background.Interval(_s.AutoScan) is null;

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

    public const string RepoUrl = "https://github.com/ogabrielkrl/Satellite";

    public string Version => Loc.T("Version {0}", AppUpdater.CurrentVersion);
    public ICommand OpenRepoCommand { get; } = new RelayCommand(_ => SystemSafety.Open(RepoUrl));
    public ICommand OpenLicenseCommand { get; } = new RelayCommand(_ => SystemSafety.Open("https://www.gnu.org/licenses/gpl-3.0.html"));
}
