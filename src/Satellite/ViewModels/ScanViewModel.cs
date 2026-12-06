using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Satellite.Infrastructure;
using Satellite.Models;
using Satellite.Services;

namespace Satellite.ViewModels;

public enum ScanState { Idle, Scanning, Results }

public sealed class ScanViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private bool _busyUpdating;

    public ScanViewModel(AppSettings settings)
    {
        _settings = settings;
        ScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !_busyUpdating);
        UpdateCommand = new AsyncRelayCommand(p => p is DriverDevice d ? UpdateAsync(new[] { d }) : Task.CompletedTask,
            p => !_busyUpdating && p is DriverDevice { CanUpdate: true });
        UpdateAllCommand = new AsyncRelayCommand(_ => UpdateAsync(Outdated.Where(d => d.CanUpdate).ToList()),
            _ => !_busyUpdating && Outdated.Any(d => d.CanUpdate));
        IgnoreVersionCommand = new RelayCommand(p => { if (p is DriverDevice d) Ignore(d, allUpdates: false); },
            p => !_busyUpdating && p is DriverDevice { CanUpdate: true, Update: not null });
        IgnoreDeviceCommand = new RelayCommand(p => { if (p is DriverDevice d) Ignore(d, allUpdates: true); },
            p => !_busyUpdating && p is DriverDevice { CanUpdate: true, Update: not null });
        OtherVersionsCommand = new RelayCommand(p => { if (p is DriverDevice d) Views.VersionsWindow.Open(d); },
            p => !_busyUpdating && p is DriverDevice { CanPickVersion: true });
        BlockCommand = new RelayCommand(p => { if (p is DriverDevice d) ToggleBlock(d); },
            p => !_busyUpdating && p is DriverDevice { State: not (DeviceState.Queued or DeviceState.Updating) });
        RestartNowCommand = new RelayCommand(_ => RestartNow(), _ => _restart is RestartStage.Ask or RestartStage.Later);
        RestartLaterCommand = new RelayCommand(_ => { _restartError = null; Restart = RestartStage.Later; }, _ => _restart == RestartStage.Ask);
        CancelRestartCommand = new RelayCommand(_ => CancelRestart(), _ => _restart == RestartStage.Counting);

        // Re-show every text in the new language, including each device row.
        Loc.Changed += () =>
        {
            if (State == ScanState.Results) RefreshSummary(_lastTotal, keepHeadline: true);
            foreach (var d in Outdated.Concat(Missing).Concat(UpToDate)) d.RefreshText();
            OnPropertyChanged(string.Empty);
        };
    }

    public ICommand ScanCommand { get; }
    public ICommand UpdateCommand { get; }
    public ICommand UpdateAllCommand { get; }

    // ----- ignore list: the user hides one version of a driver, or every update for a device.

    public ICommand IgnoreVersionCommand { get; }
    public ICommand IgnoreDeviceCommand { get; }

    /// <summary>Opens the Other versions window: pick an older (or newer) driver for a device.</summary>
    public ICommand OtherVersionsCommand { get; }

    /// <summary>Every device from the last scan, one by one (rows of identical devices are opened up).</summary>
    public IEnumerable<DriverDevice> AllDevices => Outdated.Concat(Missing).Concat(UpToDate).SelectMany(d => d.Members);

    /// <summary>Raised when the ignore list changes, so Settings can show it again.</summary>
    public event Action? IgnoredChanged;

    private static readonly Tx IgnoredTx = Tx.Of("Ignored");

    private void Ignore(DriverDevice d, bool allUpdates)
    {
        var update = d.Update!;
        _settings.Ignored.RemoveAll(i => d.Members.Any(m => i.IsFor(m.DeviceId)));
        _settings.Ignored.Add(new IgnoredUpdate
        {
            DeviceId = d.DeviceId,
            Twins = TwinIds(d),
            Name = d.Name,
            Offer = allUpdates ? null : update.Identity,
            OfferText = update.NewText,
        });
        _settings.Save();

        foreach (var m in d.Members) MarkIgnored(m, null);
        Outdated.Remove(d);
        Missing.Remove(d);
        InsertSorted(UpToDate, d);
        RefreshSummary(_lastTotal);
        SetBanner(allUpdates
            ? Tx.Of("Satellite won't offer updates for {0} again. Undo it in Settings > Ignored updates.", d.Name)
            : Tx.Of("Hid this update for {0} ({1}). A newer one still shows up. Undo it in Settings > Ignored updates.", d.Name, update.NewText));
        IgnoredChanged?.Invoke();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Takes an entry off the ignore list; if its device is in the current results, offers the update again.</summary>
    public void StopIgnoring(IgnoredUpdate entry)
    {
        _settings.Ignored.Remove(entry);
        _settings.Save();
        var d = UpToDate.FirstOrDefault(x => x.IsIgnored && x.Members.Any(m => entry.IsFor(m.DeviceId)));
        if (d is not null)
        {
            foreach (var m in d.Members)
            {
                m.IsIgnored = false;
                m.SkipReason = null;
                if (m.Update is not null) m.State = m.OfferState;
            }
            if (d.Update is not null)
            {
                UpToDate.Remove(d);
                InsertSorted(d.State == DeviceState.Missing ? Missing : Outdated, d, byClass: false);
                RefreshSummary(_lastTotal);
            }
        }
        IgnoredChanged?.Invoke();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// The user put the device on a version of their choice (Other versions) and wants to stay there:
    /// hide every update for it until they undo it in Settings.
    /// </summary>
    public void KeepVersion(DriverDevice d, string version)
    {
        _settings.Ignored.RemoveAll(i => d.Members.Any(m => i.IsFor(m.DeviceId)));
        var entry = new IgnoredUpdate { DeviceId = d.DeviceId, Twins = TwinIds(d), Name = d.Name, Offer = null, OfferText = version, KeptVersion = version };
        _settings.Ignored.Add(entry);
        _settings.Save();
        var wasOffered = d.CanUpdate && d.Update is not null;
        foreach (var m in d.Members) MarkIgnored(m, entry);
        if (wasOffered || Outdated.Contains(d) || Missing.Contains(d))
        {
            Outdated.Remove(d);
            Missing.Remove(d);
            if (!UpToDate.Contains(d)) InsertSorted(UpToDate, d);
            RefreshSummary(_lastTotal);
        }
        IgnoredChanged?.Invoke();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Takes the device off the ignore list (after the user picked "get updates again").</summary>
    public void StopKeeping(DriverDevice d)
    {
        var entry = _settings.Ignored.FirstOrDefault(i => i.IsFor(d.DeviceId));
        if (entry is not null) StopIgnoring(entry);
    }

    /// <summary>
    /// Lock / unlock on a device: block every update for it ahead of time (even while it's up to date), or take it
    /// off the ignore list. A device from Tools stands for its whole row when it's one of identical devices.
    /// </summary>
    public ICommand BlockCommand { get; }

    public void ToggleBlock(DriverDevice device)
    {
        var row = Outdated.Concat(Missing).Concat(UpToDate).FirstOrDefault(r => r.Members.Contains(device)) ?? device;
        var entry = _settings.Ignored.FirstOrDefault(i => row.Members.Any(m => i.IsFor(m.DeviceId)));
        if (entry is not null)
        {
            StopIgnoring(entry);
            foreach (var m in row.Members.Append(device)) m.IsIgnored = false; // a device that isn't in the results (Tools)
            return;
        }
        if (row.CanUpdate && row.Update is not null)
        {
            Ignore(row, allUpdates: true);
            return;
        }

        _settings.Ignored.Add(new IgnoredUpdate { DeviceId = row.DeviceId, Twins = TwinIds(row), Name = row.Name });
        _settings.Save();
        var shown = UpToDate.Contains(row);
        foreach (var m in row.Members.Append(device))
            if (shown) MarkIgnored(m, null); else m.IsIgnored = true;
        if (shown) SetBanner(Tx.Of("Satellite won't update {0}. Undo it in Settings > Ignored updates.", row.Name));
        IgnoredChanged?.Invoke();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Every update for the device is on the ignore list (blocked, or kept on a version).</summary>
    public bool IsBlocked(DriverDevice d) => _settings.Ignored.Any(i => i.Offer is null && i.IsFor(d.DeviceId));

    public IgnoredUpdate? KeptEntry(DriverDevice d) =>
        _settings.Ignored.FirstOrDefault(i => i.KeptVersion is not null && i.IsFor(d.DeviceId));

    private static List<string>? TwinIds(DriverDevice d) => d.IsGroup ? d.Twins.Select(t => t.DeviceId).ToList() : null;

    /// <summary>Folds identical devices into one row each (the first one stands for the rest).</summary>
    private static IEnumerable<DriverDevice> Fold(IEnumerable<DriverDevice> devices)
    {
        foreach (var g in devices.GroupBy(d => d.TwinKey))
        {
            var lead = g.First();
            lead.Twins.Clear();
            lead.Twins.AddRange(g.Skip(1));
            yield return lead;
        }
    }

    private static void MarkIgnored(DriverDevice d, IgnoredUpdate? entry)
    {
        if (d.State is DeviceState.Missing or DeviceState.Outdated) d.OfferState = d.State;
        d.IsIgnored = true;
        d.SkipReason = entry?.KeptVersion is { } kept ? Tx.Of("Kept on {0}", kept) : IgnoredTx;
        d.State = DeviceState.UpToDate; // the offer stays in d.Update for the driver report
    }

    private static void InsertSorted(ObservableCollection<DriverDevice> list, DriverDevice d, bool byClass = true)
    {
        var key = byClass ? d.ClassDisplay + "\t" + d.Name : d.Name;
        var i = 0;
        while (i < list.Count && string.Compare(byClass ? list[i].ClassDisplay + "\t" + list[i].Name : list[i].Name, key, StringComparison.CurrentCulture) < 0) i++;
        list.Insert(i, d);
    }

    // ----- restart: after an update that needs one, the user picks Restart now or Restart later.

    public enum RestartStage { None, Ask, Later, Counting }
    private const int RestartDelay = 15;
    private RestartStage _restart = RestartStage.None;
    private int _restartLeft;
    private System.Windows.Threading.DispatcherTimer? _restartTimer;
    private Tx? _restartError;

    public RestartStage Restart
    {
        get => _restart;
        private set
        {
            _restart = value;
            OnPropertyChanged(nameof(Restart));
            OnPropertyChanged(nameof(ShowRestart));
            OnPropertyChanged(nameof(RestartAsking));
            OnPropertyChanged(nameof(RestartLater));
            OnPropertyChanged(nameof(RestartCounting));
            OnPropertyChanged(nameof(RestartTitle));
            OnPropertyChanged(nameof(RestartText));
        }
    }

    public bool ShowRestart => _restart != RestartStage.None;
    public bool RestartAsking => _restart == RestartStage.Ask;
    public bool RestartLater => _restart == RestartStage.Later;
    public bool RestartCounting => _restart == RestartStage.Counting;

    public string RestartTitle => _restart switch
    {
        RestartStage.Counting => Loc.T("Restarting in {0} s…", _restartLeft),
        RestartStage.Later => Loc.T("Restart later"),
        _ => Loc.T("Restart needed"),
    };

    public string RestartText => _restart switch
    {
        RestartStage.Counting => Loc.T("Save your work now. Click Cancel restart if you're not ready."),
        RestartStage.Later when _restartError is not null => _restartError.ToString(),
        RestartStage.Later => Loc.T("Okay. Your new drivers start working the next time you restart your PC."),
        _ => Loc.T("Your new drivers start working after a restart. Save your work first, then pick when."),
    };

    public ICommand RestartNowCommand { get; }
    public ICommand RestartLaterCommand { get; }
    public ICommand CancelRestartCommand { get; }

    private void RestartNow()
    {
        _restartError = null;
        if (!DemoMode && !SystemSafety.RestartPc(RestartDelay))
        {
            _restartError = Tx.Of("Windows didn't start the restart. Restart from the Start menu when you're ready.");
            Restart = RestartStage.Later;
            return;
        }
        _restartLeft = RestartDelay;
        Restart = RestartStage.Counting;
        _restartTimer?.Stop();
        _restartTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _restartTimer.Tick += (_, _) =>
        {
            _restartLeft = Math.Max(0, _restartLeft - 1);
            OnPropertyChanged(nameof(RestartTitle));
            if (_restartLeft > 0) return;
            _restartTimer!.Stop();
            if (DemoMode)
            {
                _restartError = Tx.Of("Demo mode: your PC would restart now. Nothing happened.");
                Restart = RestartStage.Later;
            }
        };
        _restartTimer.Start();
    }

    /// <summary>Another page changed a driver that needs a restart (a rollback): show the restart choice.</summary>
    public void AskRestart()
    {
        if (_restart != RestartStage.Counting) Restart = RestartStage.Ask;
    }

    private void CancelRestart()
    {
        _restartTimer?.Stop();
        _restartError = DemoMode || SystemSafety.CancelRestart()
            ? null
            : Tx.Of("Couldn't cancel the restart. Save your work now.");
        Restart = RestartStage.Later;
    }

    public ObservableCollection<DriverDevice> Outdated { get; } = new();
    /// <summary>Devices with no driver at all. Shown apart and left out of Update All: Windows or the user may have left them out on purpose.</summary>
    public ObservableCollection<DriverDevice> Missing { get; } = new();
    public ObservableCollection<DriverDevice> UpToDate { get; } = new();

    private ScanState _state = ScanState.Idle;
    public ScanState State { get => _state; private set => SetProperty(ref _state, value); }

    // Texts are kept as English templates (Tx) so a language switch can show them again translated.
    private Tx _status = Tx.Raw("");
    public string StatusText => _status.ToString();
    private void Status(Tx t) { _status = t; OnPropertyChanged(nameof(StatusText)); }

    private readonly List<Tx> _banner = new();
    public string Banner => string.Join(" ", _banner.Select(b => b.ToString()));
    /// <summary>The banner in English, for bug reports.</summary>
    public string BannerEnglish => string.Join(" ", _banner.Select(b => b.English));
    private void SetBanner(params Tx[] parts) { _banner.Clear(); _banner.AddRange(parts); OnPropertyChanged(nameof(Banner)); }
    private void AddBanner(IEnumerable<Tx> parts) { _banner.AddRange(parts); OnPropertyChanged(nameof(Banner)); }

    private Tx _headline = Tx.Raw("");
    public string Headline => _headline.ToString();
    public string HeadlineEnglish => _headline.English;

    private Tx _summary = Tx.Raw("");
    public string Summary => _summary.ToString();
    public string SummaryEnglish => _summary.English;

    private int _lastTotal;

    public int OutdatedCount => Outdated.Count;
    /// <summary>A scan or an install is running (automatic checks wait).</summary>
    public bool IsBusy => State == ScanState.Scanning || _busyUpdating;
    // Devices, not rows: a row of 32 identical processors counts 32.
    public int UpToDateCount => UpToDate.Sum(d => d.Count);
    public int MissingCount => Missing.Sum(d => d.Count);
    public bool ShowUpToDate => _settings.ShowUpToDateDevices;

    public string LastScanText => _settings.LastScan is { } t
        ? Loc.T("Last scan: {0}", t.ToString("g", Loc.Culture))
        : Loc.T("Last scan: never");

    public async Task ScanAsync()
    {
        State = ScanState.Scanning;
        SetBanner();
        Status(Tx.Of("Mapping your hardware…"));

        // Customized Windows (XOS, AtlasOS, "Lite" ISOs): say so, and be careful with what the user changed.
        var careful = await Task.Run(() => WindowsSetup.IsCustomized);
        if (careful)
        {
            SetBanner(WindowsSetup.CustomName is { } name
                ? Tx.Of("This looks like a customized Windows ({0}). Satellite skips devices you turned off, keeps your power plan and device tuning, and lets you choose what installs.", name)
                : Tx.Of("This looks like a customized Windows. Satellite skips devices you turned off, keeps your power plan and device tuning, and lets you choose what installs."));
        }

        List<DriverDevice> devices;
        try
        {
            devices = await Task.Run(DeviceScanner.Scan);
        }
        catch (Exception ex)
        {
            State = ScanState.Idle;
            ErrorLog.Write("Scan failed", ex);
            Status(Tx.Of("Scan failed: {0}", ex.Message));
            return;
        }

        if (WindowsSetup.WindowsUpdateOff)
        {
            // Turned off on purpose: don't start it. The catalog and NVIDIA/AMD still work.
            AddBanner(new[] { Tx.Of("Windows Update is turned off on this PC, so Satellite checked the Update Catalog and NVIDIA/AMD instead.") });
        }
        else
        {
            Status(Tx.Of("Found {0} devices. Asking Windows Update for newer drivers…", devices.Count));
            try
            {
                var updates = await Task.Run(WindowsUpdateDrivers.Search);
                WindowsUpdateDrivers.Match(devices, updates);
            }
            catch (Exception ex)
            {
                ErrorLog.Write("Couldn't search Windows Update", ex);
                AddBanner(new[] { TxException.Of(ex), Tx.Of("Showing your installed drivers only.") });
            }
        }

        if (_settings.CheckVendorDrivers)
        {
            Status(Tx.Of("Checking NVIDIA and AMD for the newest graphics and chipset drivers…"));
            AddBanner(await VendorDrivers.CheckAsync(devices));
        }

        if (_settings.CheckCatalog)
        {
            Status(Tx.Of("Searching the Microsoft Update Catalog…"));
            try
            {
                AddBanner(await CatalogDrivers.CheckAsync(devices, new Progress<Tx>(Status)));
            }
            catch (Exception ex)
            {
                ErrorLog.Write("Couldn't search the Microsoft Update Catalog", ex);
                AddBanner(new[] { Tx.Of("Couldn't search the Microsoft Update Catalog: {0}", ex.Message) });
            }
        }

        if (DemoMode) InjectDemoUpdates(devices);

        _offlineFolder = null;
        _offlineSources = null;
        ShowResults(devices);
    }

    // ----- offline scan: drivers from a folder downloaded on another PC (Tools > Offline scan).

    private string? _offlineFolder;
    private Tx? _offlineSources;

    /// <summary>
    /// Shows the drivers in an offline driver folder as updates for this PC's devices. Nothing installs until the user
    /// clicks Update; then the usual restore point, backup and signature check apply. Returns false when the folder
    /// can't be used (the reason is in the banner).
    /// </summary>
    public async Task<bool> LoadOfflineAsync(string folder)
    {
        var before = State;
        State = ScanState.Scanning;
        Status(Tx.Of("Checking the drivers in the folder…"));
        OfflineScan.Pack pack;
        List<(OfflineScan.PackDriver Driver, Tx Reason)> bad;
        List<DriverDevice> devices;
        try
        {
            (pack, bad) = await Task.Run(() => OfflineScan.LoadPack(folder));
            Status(Tx.Of("Mapping your hardware…"));
            devices = await Task.Run(DeviceScanner.Scan);
        }
        catch (Exception ex)
        {
            State = before == ScanState.Results ? ScanState.Results : ScanState.Idle;
            Status(Tx.Raw(""));
            if (ex is not InvalidDataException) ErrorLog.Write("Couldn't read the driver folder", ex);
            LastError = ex is InvalidDataException ? Tx.Raw(ex.Message) : Tx.Of("Couldn't read the driver folder: {0}", ex.Message);
            return false;
        }

        LastError = null;
        SetBanner();
        var good = pack.Drivers.Where(d => bad.All(b => b.Driver != d)).ToList();
        var used = OfflineScan.Offer(pack, folder, good, devices);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (string.IsNullOrEmpty(name)) name = folder;

        _offlineFolder = folder;
        _offlineSources = Tx.Of("driver folder {0}", Tx.Raw(name));
        ShowResults(devices);
        // The scan's own banner (ignored, disabled) stays; say what came from the folder first.
        _banner.Insert(0, used == pack.Drivers.Count
            ? Tx.Of("Loaded {0} driver(s) from the folder. Nothing installs until you click Update.", used)
            : Tx.Of("Loaded {0} of {1} driver(s) from the folder. The rest are for devices this PC doesn't have, or it already has them. Nothing installs until you click Update.", used, pack.Drivers.Count));
        if (bad.Count > 0)
            _banner.Insert(1, Tx.Of("Left out {0} file(s) that are missing or changed since they were downloaded: {1}.", bad.Count,
                Tx.Raw(string.Join(", ", bad.Select(b => b.Driver.Name)))));
        OnPropertyChanged(nameof(Banner));
        return true;
    }

    /// <summary>Why the last offline folder couldn't be opened, for Tools to show.</summary>
    public Tx? LastError { get; private set; }

    /// <summary>Applies the ignore list and what the user turned off, then shows the devices as the results.</summary>
    private void ShowResults(List<DriverDevice> devices)
    {
        // Hide what the user put on the ignore list.
        var ignored = 0;
        if (_settings.Ignored.Count > 0)
        {
            foreach (var d in devices)
            {
                var entry = d.Update is null ? null : _settings.Ignored.FirstOrDefault(i => i.Matches(d.DeviceId, d.Update.Identity));
                if (d.CanUpdate && entry is not null)
                {
                    MarkIgnored(d, entry);
                    ignored++;
                }
                else if (_settings.Ignored.FirstOrDefault(i => i.Offer is null && i.IsFor(d.DeviceId)) is { } all)
                    MarkIgnored(d, all); // nothing to hide yet, but show "Ignored" / "Kept on …" (blocked ahead of time)
            }
        }
        if (ignored > 0)
            AddBanner(new[] { Tx.Of("Hid {0} ignored update(s). Manage them in Settings > Ignored updates.", ignored) });

        // Leave alone what the user turned off on purpose.
        var printingOff = WindowsSetup.PrintingOff;
        var skipped = 0;
        foreach (var d in devices)
        {
            Tx? reason = d.ErrorCode == 22 ? Tx.Of("Disabled")
                : printingOff && d.Class is "PRINTER" or "PRINTQUEUE" ? Tx.Of("Printing is off")
                : null;
            if (reason is null) continue;
            d.SkipReason = reason;
            if (!d.CanUpdate) continue;
            skipped++;
            d.State = DeviceState.UpToDate; // the offer stays in d.Update for the driver report
        }
        if (skipped > 0)
            AddBanner(new[] { Tx.Of("Skipped {0} update(s) for devices you turned off.", skipped) });

        Outdated.Clear();
        Missing.Clear();
        UpToDate.Clear();
        // Identical devices (same name, hardware ID, driver and offer) share one row.
        foreach (var d in Fold(devices.Where(d => d.CanUpdate && d.State != DeviceState.Missing)).OrderBy(d => d.Name))
            Outdated.Add(d);
        foreach (var d in Fold(devices.Where(d => d.State == DeviceState.Missing)).OrderBy(d => d.Name))
            Missing.Add(d);
        foreach (var d in Fold(devices.Where(d => !d.CanUpdate)).OrderBy(d => d.ClassDisplay).ThenBy(d => d.Name))
            UpToDate.Add(d);

        // A driver folder isn't a check for updates: automatic checks still run on time.
        if (_offlineFolder is null)
        {
            _settings.LastScan = DateTime.Now;
            _settings.Save();
        }

        RefreshSummary(devices.Count);
        OnPropertyChanged(nameof(LastScanText));
        OnPropertyChanged(nameof(ShowUpToDate));
        State = ScanState.Results;
        CommandManager.InvalidateRequerySuggested();
    }

    public bool HasResults => State == ScanState.Results;

    /// <summary>--offline-folder "path": open an offline driver folder on start (after restarting as administrator).</summary>
    public const string OfflineArg = "--offline-folder";

    /// <summary>A path as one command-line argument. "D:\" would end in \" and swallow the quote, so it becomes "D:\.".</summary>
    private static string QuoteArg(string path) => "\"" + (path.EndsWith('\\') ? path + "." : path) + "\"";

    /// <summary>The full driver report for the last scan (English, for troubleshooting).</summary>
    public string DriverReportText() =>
        DriverReport.Build(Expand(Outdated), Expand(Missing), Expand(UpToDate), HeadlineEnglish, SummaryEnglish, BannerEnglish);

    /// <summary>Every device behind the rows (the report lists each one).</summary>
    private static List<DriverDevice> Expand(IEnumerable<DriverDevice> rows) => rows.SelectMany(r => r.Members).ToList();

    /// <summary>--demo: pretend a few real devices have updates, to preview the UI. Nothing installs.</summary>
    public bool DemoMode { get; init; }

    private static void InjectDemoUpdates(List<DriverDevice> devices)
    {
        var picks = devices
            .Where(d => d.Class is "DISPLAY" or "NET" or "MEDIA" or "BLUETOOTH" or "USB")
            .GroupBy(d => d.Class).Select(g => g.First()).Take(4).ToList();
        foreach (var d in picks)
        {
            d.Update = new DriverUpdate
            {
                Title = "Demo update for " + d.Name,
                HardwareId = d.HardwareIds.FirstOrDefault() ?? d.DeviceId,
                Date = DateTime.Today.AddDays(-12),
                Source = "Demo",
            };
            d.State = DeviceState.Outdated;
        }

        // Preview the careful paths: one device the user disabled (gets skipped) and one without a driver.
        var used = picks.ToHashSet();
        if (devices.FirstOrDefault(d => !used.Contains(d) && d.Class is "HIDCLASS" or "MOUSE" or "KEYBOARD") is { } off)
        {
            used.Add(off);
            off.ErrorCode = 22;
            off.Update = new DriverUpdate { Title = "Demo update for " + off.Name, HardwareId = off.DeviceId, Date = DateTime.Today, Source = "Demo" };
            off.State = DeviceState.Outdated;
        }
        if (devices.FirstOrDefault(d => !used.Contains(d) && d.Class is "SYSTEM") is { } none)
        {
            none.Update = new DriverUpdate { Title = "Demo driver for " + none.Name, HardwareId = none.DeviceId, Date = DateTime.Today, Source = "Demo" };
            none.State = DeviceState.Missing;
        }
    }

    private void RefreshSummary(int total, bool keepHeadline = false)
    {
        _lastTotal = total;
        var n = Outdated.Count(d => d.CanUpdate);
        if (!keepHeadline)
        {
            _headline = n switch
            {
                0 => Tx.Of("All systems go!"),
                1 => Tx.Of("1 driver needs an update"),
                _ => Tx.Of("{0} drivers need an update", n),
            };
        }
        var list = new List<Tx> { Tx.Raw("Windows Update") };
        if (_settings.CheckCatalog) list.Add(Tx.Of("Update Catalog"));
        if (_settings.CheckVendorDrivers) { list.Add(Tx.Raw("NVIDIA")); list.Add(Tx.Raw("AMD")); }
        if (_offlineSources is not null) list = new() { _offlineSources };
        var sources = Tx.Raw(string.Join(", ", list.Select(x => x.ToString())));
        _summary = Missing.Count > 0
            ? Tx.Of("Scanned {0} devices  ·  {1} up to date  ·  {2} without a driver  ·  Sources: {3}", total, UpToDateCount, MissingCount, sources)
            : n == 0
            ? Tx.Of("Scanned {0} devices. Every driver is up to date.  ·  Sources: {1}", total, sources)
            : Tx.Of("Scanned {0} devices  ·  {1} up to date  ·  Sources: {2}", total, UpToDateCount, sources);
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(OutdatedCount));
        OnPropertyChanged(nameof(UpToDateCount));
        OnPropertyChanged(nameof(MissingCount));
    }

    /// <summary>The NVIDIA install mode to use now: the setting, or on "auto" NVIDIA's installer on customized Windows.</summary>
    public string NvidiaMode() => _settings.NvidiaInstall switch
    {
        "full" or "driver" or "choose" => _settings.NvidiaInstall,
        _ => WindowsSetup.IsCustomized ? "choose" : "full",
    };

    /// <summary>The devices folded into a row got the same driver: give them the row's result too (for the report).</summary>
    private static void Mirror(DriverDevice d)
    {
        foreach (var t in d.Twins) { t.Message = d.Message; t.State = d.State; }
    }

    private async Task UpdateAsync(IReadOnlyList<DriverDevice> targets)
    {
        if (targets.Count == 0) return;

        if (DemoMode)
        {
            // Preview the restart choice: the display driver (or else the first one) "needs" a restart.
            var needsRestart = targets.FirstOrDefault(t => t.Class == "DISPLAY") ?? targets[0];
            foreach (var d in targets)
            {
                d.State = DeviceState.Updating;
                d.Message = Tx.Of("Installing…");
                await Task.Delay(900);
                d.Message = d == needsRestart ? Tx.Of("Installed — restart to finish") : Tx.Of("Updated ✓ (demo)");
                d.State = DeviceState.Updated;
                Mirror(d);
            }
            SetBanner(Tx.Of("Demo mode: nothing was actually installed."));
            if (_restart != RestartStage.Counting) Restart = RestartStage.Ask;
            return;
        }

        if (!SystemSafety.IsAdmin)
        {
            var answer = MessageBox.Show(_offlineFolder is not null
                ? Loc.T("Installing drivers needs administrator rights.\n\nRestart Satellite as administrator and open the driver folder again?")
                : Loc.T("Installing drivers needs administrator rights.\n\nRestart Satellite as administrator and scan again?"),
                "Satellite", MessageBoxButton.YesNo, MessageBoxImage.Information);
            // From an offline driver folder: open the same folder again as administrator.
            if (answer == MessageBoxResult.Yes)
                SystemSafety.RestartAsAdmin(_offlineFolder is null ? "--scan" : OfflineArg + " " + QuoteArg(_offlineFolder));
            return;
        }

        _busyUpdating = true;
        CommandManager.InvalidateRequerySuggested();
        var reboot = false;
        var pendingBefore = await Task.Run(SystemSafety.RestartPending);
        string? keptPlan = null;
        var keptTuning = new List<string>();
        try
        {
            foreach (var d in targets) d.State = DeviceState.Queued;

            if (_settings.CreateRestorePoint)
            {
                SetBanner(Tx.Of("Creating a System Restore point before launch…"));
                var err = await Task.Run(() => SystemSafety.CreateRestorePoint("Satellite: before driver update"));
                if (err is null) SetBanner(Tx.Of("Restore point created."));
                else SetBanner(err, Tx.Of("Continuing without it."));
            }

            foreach (var d in targets)
            {
                d.State = DeviceState.Updating;

                if (_settings.BackupBeforeUpdate)
                {
                    d.Message = Tx.Of("Backing up…");
                    await Task.Run(() => SystemSafety.BackupDriver(d));
                }

                d.Message = Tx.Of("Installing…");
                var update = d.Update!;
                var progress = new Progress<Tx>(m => d.Message = m);

                // Installers can switch the power plan or reset MSI mode: remember them to put back after.
                var plan = await Task.Run(WindowsSetup.ActivePowerPlan);
                var tuning = await Task.Run(() => d.Members.Select(m => DeviceTuning.Capture(m.DeviceId)).ToList());

                // One install covers the whole row: identical devices share the hardware ID, and Windows puts the
                // new driver on every device that matches it.
                var result = update.Kind switch
                {
                    UpdateKind.WindowsUpdate => await Task.Run(() => WindowsUpdateDrivers.Install(update)),
                    UpdateKind.Catalog => await CatalogDrivers.InstallAsync(update, d.DeviceId, progress),
                    _ => await VendorDrivers.InstallAsync(update, d.DeviceId, progress, NvidiaMode()),
                };

                if (plan.Guid.Length > 0 && (await Task.Run(WindowsSetup.ActivePowerPlan)).Guid != plan.Guid
                    && await Task.Run(() => WindowsSetup.SetActivePowerPlan(plan.Guid)))
                    keptPlan = plan.Name;
                if (await Task.Run(() => tuning.Sum(DeviceTuning.Restore)) > 0)
                    keptTuning.Add(d.Name);
                d.Message = result.Message;
                d.State = result.Success ? DeviceState.Updated : DeviceState.Failed;
                if (!result.Success) ErrorLog.Write($"Driver not updated: {d.Name}, {update.Title} ({update.Source})", result.Message);
                reboot |= result.RebootRequired;
                // Some installers exit with 0 but the device still waits for a restart (Device Manager code 14).
                if (result.Success && !result.RebootRequired && await Task.Run(() => SystemSafety.DeviceNeedsRestart(d.DeviceId)))
                {
                    reboot = true;
                    d.Message = Tx.Of("Installed — restart to finish");
                }
                Mirror(d);
            }

            // Or Windows itself now waits for a restart that wasn't pending before.
            if (!reboot && !pendingBefore && targets.Any(t => t.State == DeviceState.Updated))
                reboot = await Task.Run(SystemSafety.RestartPending);
            if (reboot && _restart != RestartStage.Counting) Restart = RestartStage.Ask;

            var ok = targets.Count(t => t.State == DeviceState.Updated);
            SetBanner(reboot
                ? Tx.Of("{0} of {1} driver(s) updated. A restart finishes the install.", ok, targets.Count)
                : Tx.Of("{0} of {1} driver(s) updated.", ok, targets.Count));
            if (keptPlan is not null)
                AddBanner(new[] { Tx.Of("An installer changed your power plan, so Satellite switched it back to {0}.", keptPlan) });
            if (keptTuning.Count > 0)
                AddBanner(new[] { Tx.Of("Kept your MSI mode and interrupt settings for {0}.", string.Join(", ", keptTuning)) });
            if (ok == targets.Count && Outdated.All(o => !o.CanUpdate))
            {
                _headline = Tx.Of("Mission complete!");
                OnPropertyChanged(nameof(Headline));
            }
        }
        finally
        {
            _busyUpdating = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
