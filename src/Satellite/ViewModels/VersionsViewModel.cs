using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Satellite.Infrastructure;
using Satellite.Models;
using Satellite.Services;

namespace Satellite.ViewModels;

/// <summary>
/// "Other versions" for one device: every driver version Satellite can find for it, newest first, from the
/// user's backups, this PC's driver store, the Microsoft Update Catalog and NVIDIA. Lookups run only while
/// the window is open; only the version the user picks is downloaded.
/// </summary>
public sealed class VersionsViewModel : ObservableObject
{
    private readonly ScanViewModel _scan;
    private readonly AppSettings _settings;
    private readonly bool _demo;
    private readonly List<VersionRow> _all = new();

    public VersionsViewModel(DriverDevice device, ScanViewModel scan, AppSettings settings, bool demo)
    {
        Device = device;
        _scan = scan;
        _settings = settings;
        _demo = demo;
        InstallCommand = new AsyncRelayCommand(p => p is VersionRow r ? InstallAsync(r) : Task.CompletedTask,
            p => !_busy && p is VersionRow { Installed: false });
        DetailsCommand = new RelayCommand(p => { if (p is VersionRow { Option.DetailsUrl: { } u }) SystemSafety.Open(u); });
        GetUpdatesCommand = new RelayCommand(_ =>
        {
            _scan.StopKeeping(Device);
            OnPropertyChanged(nameof(KeptText));
            OnPropertyChanged(nameof(IsKept));
        });
        Loc.Changed += Relocalize;
        _ = LoadAsync();
    }

    public void Detach() => Loc.Changed -= Relocalize;

    private void Relocalize()
    {
        foreach (var r in _all) r.Refresh();
        OnPropertyChanged(string.Empty);
    }

    public DriverDevice Device { get; }
    public ScanViewModel Scan => _scan;
    public string Name => Device.Name;
    public string Icon => Device.Icon;

    public string CurrentText
    {
        get
        {
            var v = DriverVersions.Shown(Device);
            if (v is null) return Loc.T("No driver installed");
            return Device.DriverDate is { } d
                ? Loc.T("You have {0} (dated {1})", v, d.ToString("yyyy-MM-dd"))
                : Loc.T("You have {0}", v);
        }
    }

    // ----- kept version (ignore list)
    public bool IsKept => _scan.KeptEntry(Device) is not null;
    public string KeptText => _scan.KeptEntry(Device) is { } k
        ? Loc.T("Satellite keeps this device on {0} and hides newer updates.", k.KeptVersion!) : "";
    public ICommand GetUpdatesCommand { get; }

    private bool _keep = true;
    /// <summary>After installing an older version, hide newer updates for this device.</summary>
    public bool KeepChosen { get => _keep; set => SetProperty(ref _keep, value); }

    // ----- list
    public ObservableCollection<VersionRow> Rows { get; } = new();
    public int RowCount => Rows.Count;

    private string _filter = "";
    public string Filter
    {
        get => _filter;
        set { if (SetProperty(ref _filter, value)) ApplyFilter(); }
    }

    private int _pending;
    public bool Loading => _pending > 0;
    private readonly List<Tx> _sourceNotes = new();
    public string SourceText => Loading
        ? Loc.T("Looking for versions… {0}", string.Join(", ", _searching.Select(s => s.ToString())))
        : _sourceNotes.Count > 0 ? string.Join("  ", _sourceNotes.Select(n => n.ToString()))
        : Loc.T("{0} version(s) found. Only the one you pick is downloaded.", _all.Count);
    private readonly List<Tx> _searching = new();

    public string EmptyText => Loading ? "" : _all.Count == 0
        ? Loc.T("No other versions found for this device. It may use a driver built into Windows.")
        : Loc.T("No version matches \"{0}\".", _filter);

    public ICommand InstallCommand { get; }
    public ICommand DetailsCommand { get; }

    private bool _busy;
    private Tx? _message;
    public string Message => _message?.ToString() ?? "";
    private void Say(Tx? t) { _message = t; OnPropertyChanged(nameof(Message)); }

    private async Task LoadAsync()
    {
        if (_demo) { DemoLoad(); return; }

        var nvidia = VendorDrivers.IsNvidia(Device);
        var jobs = new List<(Tx Name, Func<Task<List<VersionOption>>> Run)>
        {
            (Tx.Of("your backups"), () => Task.Run(() => DriverVersions.Backups(Device))),
            (Tx.Of("this PC"), () => DriverVersions.ThisPcAsync(Device)),
        };
        if (nvidia) jobs.Add((Tx.Of("NVIDIA"), async () =>
        {
            // NVIDIA's server answers about 0.4 s per driver: show the latest dozen first, then fill in the rest.
            Add(await DriverVersions.NvidiaAsync(Device, 12));
            return await DriverVersions.NvidiaAsync(Device, 60);
        }));
        else if (Device.HardwareIds.Count > 0) jobs.Add((Tx.Of("Microsoft Update Catalog"), () => DriverVersions.CatalogAsync(Device)));

        _pending = jobs.Count;
        _searching.AddRange(jobs.Select(j => j.Name));
        Changed();
        await Task.WhenAll(jobs.Select(async j =>
        {
            try { Add(await j.Run()); }
            catch (Exception ex)
            {
                ErrorLog.Write($"Other versions of {Device.Name}: couldn't reach {j.Name.English}", ex);
                _sourceNotes.Add(Tx.Of("Couldn't reach {0}.", j.Name));
            }
            finally
            {
                _pending--;
                _searching.Remove(j.Name);
                Changed();
            }
        }));
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Loading));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(EmptyText));
    }

    private static int Rank(VersionOption o) => o.Source switch
    {
        VersionSource.ThisPc => 0, // already on disk: nothing to download
        VersionSource.Backup => 1,
        VersionSource.Catalog => 2,
        _ => 3,
    };

    /// <summary>Adds options, one row per version: the copy that's quickest to install wins.</summary>
    private void Add(IEnumerable<VersionOption> options)
    {
        foreach (var o in options)
        {
            var same = _all.FirstOrDefault(r => SameVersion(r.Option.Version, o.Version));
            if (same is null) { _all.Add(new VersionRow(o, this)); continue; }
            var installed = same.Installed || o.Installed;
            var date = same.Option.Date ?? o.Date;
            var best = Rank(o) < Rank(same.Option) ? o : same.Option;
            same.Replace(new VersionOption
            {
                Version = best.Version, Date = date, Source = best.Source, Provider = best.Provider ?? o.Provider,
                SizeBytes = best.SizeBytes, Installed = installed, DetailsUrl = same.Option.DetailsUrl ?? o.DetailsUrl,
                InfPath = best.InfPath, MatchingId = best.MatchingId, Download = best.Download,
            });
        }
        // Newest first. Dates compare across numbering schemes (a vendor's 3.0.5 vs Microsoft's generic 10.0.26100).
        _all.Sort((a, b) =>
        {
            var d = Nullable.Compare(b.Option.Date, a.Option.Date);
            return d != 0 ? d : VendorDrivers.Compare(b.Option.Version, a.Option.Version);
        });
        foreach (var r in _all) r.Refresh(); // NEWER / OLDER depend on which one is installed
        ApplyFilter();
    }

    private static bool SameVersion(string a, string b) =>
        DriverRollback.SameVersion(a, b) || VendorDrivers.Compare(a, b) == 0;

    private void ApplyFilter()
    {
        var f = _filter.Trim();
        var show = _all.Where(r => f.Length == 0 || r.Option.Version.Contains(f, StringComparison.OrdinalIgnoreCase)
                                   || r.DateText.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        // Update in place so the list keeps its scroll position and screen readers keep their place.
        for (var k = Rows.Count - 1; k >= 0; k--)
            if (!show.Contains(Rows[k])) Rows.RemoveAt(k);
        for (var k = 0; k < show.Count; k++)
        {
            if (k < Rows.Count && Rows[k] == show[k]) continue;
            var at = Rows.IndexOf(show[k]);
            if (at >= 0) Rows.Move(at, k); else Rows.Insert(k, show[k]);
        }
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(SourceText));
    }

    /// <summary>Is <paramref name="r"/> newer than the installed driver? Null when it can't tell.</summary>
    internal bool? IsNewer(VersionRow r)
    {
        var installed = _all.FirstOrDefault(x => x.Installed);
        if (installed is not null && installed.Option.Date is { } a && r.Option.Date is { } b && a != b) return b > a;
        var current = DriverVersions.Shown(Device);
        if (current is null) return null;
        var c = VendorDrivers.Compare(r.Option.Version, current);
        return c == 0 ? null : c > 0;
    }

    private async Task InstallAsync(VersionRow row)
    {
        var o = row.Option;
        var size = o.SizeBytes > 0 ? "\n\n" + Loc.T("Download: {0}", row.SizeText) : "";
        var answer = MessageBox.Show(
            Loc.T("Install driver {0} on {1}?\n\nWindows replaces the driver you have now. Satellite backs it up first, so you can go back from Tools.", o.Version, Device.Name) + size,
            "Satellite", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        if (!_demo && !SystemSafety.IsAdmin)
        {
            var admin = MessageBox.Show(
                Loc.T("Installing a different driver version needs administrator rights.\n\nRestart Satellite as administrator?"),
                "Satellite", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (admin == MessageBoxResult.Yes) SystemSafety.RestartAsAdmin("--page tools");
            return;
        }

        _busy = true;
        CommandManager.InvalidateRequerySuggested();
        var older = IsNewer(row) == false;
        try
        {
            InstallResult result;
            var progress = new Progress<Tx>(Say);
            if (_demo)
            {
                foreach (var step in new[] { Tx.Of("Downloading {0}%", 40), Tx.Of("Downloading {0}%", 100), Tx.Of("Installing…") })
                {
                    Say(step);
                    await Task.Delay(500);
                }
                result = new(true, Device.Class == "DISPLAY", Tx.Of("Demo mode: {0} would now be on {1}. Nothing changed.", Device.Name, o.Version));
            }
            else
            {
                if (_settings.CreateRestorePoint)
                {
                    Say(Tx.Of("Creating a System Restore point before launch…"));
                    await Task.Run(() => SystemSafety.CreateRestorePoint("Satellite: before installing another driver version"));
                }
                if (_settings.BackupBeforeUpdate)
                {
                    Say(Tx.Of("Backing up…"));
                    await Task.Run(() => SystemSafety.BackupDriver(Device));
                }
                result = await DriverVersions.InstallAsync(Device, o, progress, _scan.NvidiaMode());
            }

            if (result.Success)
            {
                foreach (var r in _all) r.SetInstalled(r == row);
                if (older && KeepChosen)
                {
                    _scan.KeepVersion(Device, o.Version);
                    OnPropertyChanged(nameof(IsKept));
                    OnPropertyChanged(nameof(KeptText));
                }
                if (result.RebootRequired) _scan.AskRestart();
            }
            else ErrorLog.Write($"Version not installed: {Device.Name}, {o.Version}", result.Message);
            Say(result.Success && result.RebootRequired
                ? Tx.Of("{0} A restart finishes it.", result.Message)
                : result.Message);
        }
        finally
        {
            _busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void DemoLoad()
    {
        var now = DateTime.Today;
        var nvidia = Device.Class == "DISPLAY";
        var current = DriverVersions.Shown(Device) ?? "1.0.0.0";
        var list = new List<VersionOption>
        {
            new() { Version = current, Date = Device.DriverDate ?? now.AddDays(-20), Source = VersionSource.ThisPc, Installed = true },
        };
        if (nvidia)
        {
            string[] v = { "621.47", "621.40", "621.14", "617.42", "610.88", "596.49", "591.86", "581.80", "576.88", "566.36" };
            for (var i = 0; i < v.Length; i++)
                list.Add(new() { Version = v[i], Date = now.AddDays(-14 * i - 3), Source = VersionSource.Nvidia, SizeBytes = 1_000_000_000m - i * 20_000_000m,
                    DetailsUrl = "https://www.nvidia.com/en-us/drivers/" });
            list.Add(new() { Version = "610.62", Date = now.AddDays(-160), Source = VersionSource.Backup });
        }
        else
        {
            list.Add(new() { Version = "0.21.37.0", Date = now.AddDays(-10), Source = VersionSource.Catalog, SizeBytes = 2_400_000 });
            list.Add(new() { Version = "0.20.83.0", Date = now.AddDays(-90), Source = VersionSource.Catalog, SizeBytes = 2_300_000 });
            list.Add(new() { Version = "0.20.61.0", Date = now.AddDays(-150), Source = VersionSource.Backup });
            list.Add(new() { Version = "0.19.12.0", Date = now.AddDays(-300), Source = VersionSource.Catalog, SizeBytes = 2_100_000 });
            list.Add(new() { Version = "10.0.26100.1", Date = new DateTime(2006, 6, 21), Source = VersionSource.ThisPc, Provider = "Microsoft" });
        }
        Add(list);
        Changed();
    }
}

/// <summary>One version in the Other versions list.</summary>
public sealed class VersionRow : ObservableObject
{
    private readonly VersionsViewModel _owner;

    public VersionRow(VersionOption option, VersionsViewModel owner)
    {
        Option = option;
        _owner = owner;
        Installed = option.Installed;
    }

    public VersionOption Option { get; private set; }
    public bool Installed { get; private set; }

    public void Replace(VersionOption o)
    {
        Option = o;
        Installed = o.Installed;
        Refresh();
    }

    public void SetInstalled(bool on)
    {
        Installed = on;
        Refresh();
    }

    public string Version => Option.Version;
    public string DateText => Option.Date?.ToString("yyyy-MM-dd") ?? "";

    public string SourceText => Loc.T(Option.Source switch
    {
        VersionSource.Backup => "Your backup",
        VersionSource.ThisPc => Option.Provider is { } p && p.Trim().Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
            ? "Built into Windows" : "Already on this PC",
        VersionSource.Catalog => "Microsoft Update Catalog",
        _ => "NVIDIA",
    });

    public string SizeText => Option.SizeBytes switch
    {
        <= 0 => "",
        >= 1_000_000_000 => $"{Option.SizeBytes / 1_073_741_824m:0.0} GB",
        >= 1_048_576 => $"{Option.SizeBytes / 1_048_576m:0} MB",
        _ => $"{Math.Max(1, Option.SizeBytes / 1024m):0} KB",
    };

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (DateText.Length > 0) parts.Add(DateText);
            parts.Add(SourceText);
            if (SizeText.Length > 0) parts.Add(SizeText);
            else if (Option.Source is VersionSource.ThisPc or VersionSource.Backup) parts.Add(Loc.T("no download"));
            return string.Join("  ·  ", parts);
        }
    }

    public string Tag => Installed ? Loc.T("INSTALLED") : _owner.IsNewer(this) switch
    {
        true => Loc.T("NEWER"),
        false => Loc.T("OLDER"),
        _ => "",
    };

    public bool HasDetails => Option.DetailsUrl is not null;
    /// <summary>NVIDIA links to release notes; the catalog to the driver's details page.</summary>
    public string DetailsLabel => Loc.T(Option.Source == VersionSource.Nvidia || Option.DetailsUrl?.Contains("nvidia", StringComparison.OrdinalIgnoreCase) == true
        ? "Release notes" : "Details");

    public void Refresh() => OnPropertyChanged(string.Empty);
}
