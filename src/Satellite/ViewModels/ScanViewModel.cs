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

        // Re-show every text in the new language, including each device row.
        Loc.Changed += () =>
        {
            if (State == ScanState.Results) RefreshSummary(_lastTotal, keepHeadline: true);
            foreach (var d in Outdated.Concat(UpToDate)) d.RefreshText();
            OnPropertyChanged(string.Empty);
        };
    }

    public ICommand ScanCommand { get; }
    public ICommand UpdateCommand { get; }
    public ICommand UpdateAllCommand { get; }

    public ObservableCollection<DriverDevice> Outdated { get; } = new();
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
    public int UpToDateCount => UpToDate.Count;
    public bool ShowUpToDate => _settings.ShowUpToDateDevices;

    public string LastScanText => _settings.LastScan is { } t
        ? Loc.T("Last scan: {0}", t.ToString("g", Loc.Culture))
        : Loc.T("Last scan: never");

    public async Task ScanAsync()
    {
        State = ScanState.Scanning;
        SetBanner();
        Status(Tx.Of("Mapping your hardware…"));

        List<DriverDevice> devices;
        try
        {
            devices = await Task.Run(DeviceScanner.Scan);
        }
        catch (Exception ex)
        {
            State = ScanState.Idle;
            Status(Tx.Of("Scan failed: {0}", ex.Message));
            return;
        }

        Status(Tx.Of("Found {0} devices. Asking Windows Update for newer drivers…", devices.Count));
        try
        {
            var updates = await Task.Run(WindowsUpdateDrivers.Search);
            WindowsUpdateDrivers.Match(devices, updates);
        }
        catch (Exception ex)
        {
            SetBanner(TxException.Of(ex), Tx.Of("Showing your installed drivers only."));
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
                AddBanner(new[] { Tx.Of("Couldn't search the Microsoft Update Catalog: {0}", ex.Message) });
            }
        }

        if (DemoMode) InjectDemoUpdates(devices);

        Outdated.Clear();
        UpToDate.Clear();
        foreach (var d in devices.Where(d => d.CanUpdate).OrderBy(d => d.Name))
            Outdated.Add(d);
        foreach (var d in devices.Where(d => !d.CanUpdate).OrderBy(d => d.ClassDisplay).ThenBy(d => d.Name))
            UpToDate.Add(d);

        _settings.LastScan = DateTime.Now;
        _settings.Save();

        RefreshSummary(devices.Count);
        OnPropertyChanged(nameof(LastScanText));
        OnPropertyChanged(nameof(ShowUpToDate));
        State = ScanState.Results;
        CommandManager.InvalidateRequerySuggested();
    }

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
        var sources = Tx.Raw(string.Join(", ", list.Select(x => x.ToString())));
        _summary = n == 0
            ? Tx.Of("Scanned {0} devices. Every driver is up to date.  ·  Sources: {1}", total, sources)
            : Tx.Of("Scanned {0} devices  ·  {1} up to date  ·  Sources: {2}", total, UpToDate.Count, sources);
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(OutdatedCount));
        OnPropertyChanged(nameof(UpToDateCount));
    }

    private async Task UpdateAsync(IReadOnlyList<DriverDevice> targets)
    {
        if (targets.Count == 0) return;

        if (DemoMode)
        {
            foreach (var d in targets)
            {
                d.State = DeviceState.Updating;
                d.Message = Tx.Of("Installing…");
                await Task.Delay(900);
                d.Message = Tx.Of("Updated ✓ (demo)");
                d.State = DeviceState.Updated;
            }
            SetBanner(Tx.Of("Demo mode: nothing was actually installed."));
            return;
        }

        if (!SystemSafety.IsAdmin)
        {
            var answer = MessageBox.Show(
                Loc.T("Installing drivers needs administrator rights.\n\nRestart Satellite as administrator and scan again?"),
                "Satellite", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes) SystemSafety.RestartAsAdmin("--scan");
            return;
        }

        _busyUpdating = true;
        CommandManager.InvalidateRequerySuggested();
        var reboot = false;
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
                    await Task.Run(() => SystemSafety.BackupDriver(d.InfName, d.Name));
                }

                d.Message = Tx.Of("Installing…");
                var update = d.Update!;
                var progress = new Progress<Tx>(m => d.Message = m);
                var result = update.Kind switch
                {
                    UpdateKind.WindowsUpdate => await Task.Run(() => WindowsUpdateDrivers.Install(update)),
                    UpdateKind.Catalog => await CatalogDrivers.InstallAsync(update, d.DeviceId, progress),
                    _ => await VendorDrivers.InstallAsync(update, d.DeviceId, progress),
                };
                d.Message = result.Message;
                d.State = result.Success ? DeviceState.Updated : DeviceState.Failed;
                reboot |= result.RebootRequired;
            }

            var ok = targets.Count(t => t.State == DeviceState.Updated);
            SetBanner(reboot
                ? Tx.Of("{0} of {1} driver(s) updated. Restart your PC to finish.", ok, targets.Count)
                : Tx.Of("{0} of {1} driver(s) updated.", ok, targets.Count));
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
