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
    }

    public ICommand ScanCommand { get; }
    public ICommand UpdateCommand { get; }
    public ICommand UpdateAllCommand { get; }

    public ObservableCollection<DriverDevice> Outdated { get; } = new();
    public ObservableCollection<DriverDevice> UpToDate { get; } = new();

    private ScanState _state = ScanState.Idle;
    public ScanState State { get => _state; private set => SetProperty(ref _state, value); }

    private string _status = "";
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }

    private string _banner = "";
    public string Banner { get => _banner; private set => SetProperty(ref _banner, value); }

    private string _headline = "";
    public string Headline { get => _headline; private set => SetProperty(ref _headline, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public int OutdatedCount => Outdated.Count;
    public int UpToDateCount => UpToDate.Count;
    public bool ShowUpToDate => _settings.ShowUpToDateDevices;

    public string LastScanText => _settings.LastScan is { } t
        ? $"Last scan: {t:MMM d, yyyy  h:mm tt}"
        : "Last scan: never";

    public async Task ScanAsync()
    {
        State = ScanState.Scanning;
        Banner = "";
        StatusText = "Mapping your hardware…";

        List<DriverDevice> devices;
        try
        {
            devices = await Task.Run(DeviceScanner.Scan);
        }
        catch (Exception ex)
        {
            State = ScanState.Idle;
            StatusText = "Scan failed: " + ex.Message;
            return;
        }

        StatusText = $"Found {devices.Count} devices. Asking Windows Update for newer drivers…";
        try
        {
            var updates = await Task.Run(WindowsUpdateDrivers.Search);
            WindowsUpdateDrivers.Match(devices, updates);
        }
        catch (Exception ex)
        {
            Banner = ex.Message + " Showing your installed drivers only.";
        }

        if (_settings.CheckVendorDrivers)
        {
            StatusText = "Checking NVIDIA and AMD for the newest graphics and chipset drivers…";
            var warnings = await VendorDrivers.CheckAsync(devices);
            if (warnings.Count > 0)
                Banner = (Banner + " " + string.Join(" ", warnings)).Trim();
        }

        if (_settings.CheckCatalog)
        {
            StatusText = "Searching the Microsoft Update Catalog…";
            try
            {
                var warnings = await CatalogDrivers.CheckAsync(devices, new Progress<string>(m => StatusText = m));
                if (warnings.Count > 0)
                    Banner = (Banner + " " + string.Join(" ", warnings)).Trim();
            }
            catch (Exception ex)
            {
                Banner = (Banner + " Couldn't search the Microsoft Update Catalog: " + ex.Message).Trim();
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

    private void RefreshSummary(int total)
    {
        var n = Outdated.Count(d => d.CanUpdate);
        Headline = n switch
        {
            0 => "All systems go!",
            1 => "1 driver needs an update",
            _ => $"{n} drivers need an update",
        };
        var list = new List<string> { "Windows Update" };
        if (_settings.CheckCatalog) list.Add("Update Catalog");
        if (_settings.CheckVendorDrivers) { list.Add("NVIDIA"); list.Add("AMD"); }
        var sources = string.Join(", ", list);
        Summary = n == 0
            ? $"Scanned {total} devices. Every driver is up to date.  ·  Sources: {sources}"
            : $"Scanned {total} devices  ·  {UpToDate.Count} up to date  ·  Sources: {sources}";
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
                d.Message = "Installing…";
                await Task.Delay(900);
                d.Message = "Updated ✓ (demo)";
                d.State = DeviceState.Updated;
            }
            Banner = "Demo mode: nothing was actually installed.";
            return;
        }

        if (!SystemSafety.IsAdmin)
        {
            var answer = MessageBox.Show(
                "Installing drivers needs administrator rights.\n\nRestart Satellite as administrator and scan again?",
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
                Banner = "Creating a System Restore point before launch…";
                var err = await Task.Run(() => SystemSafety.CreateRestorePoint("Satellite: before driver update"));
                Banner = err is null ? "Restore point created." : err + " Continuing without it.";
            }

            foreach (var d in targets)
            {
                d.State = DeviceState.Updating;

                if (_settings.BackupBeforeUpdate)
                {
                    d.Message = "Backing up…";
                    await Task.Run(() => SystemSafety.BackupDriver(d.InfName, d.Name));
                }

                d.Message = "Installing…";
                var update = d.Update!;
                var progress = new Progress<string>(m => d.Message = m);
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
            Banner = $"{ok} of {targets.Count} driver(s) updated." + (reboot ? " Restart your PC to finish." : "");
            Headline = ok == targets.Count && Outdated.All(o => !o.CanUpdate) ? "Mission complete!" : Headline;
        }
        finally
        {
            _busyUpdating = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
