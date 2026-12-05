using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Satellite.Infrastructure;
using Satellite.Models;

namespace Satellite.Services;

public enum VersionSource { Backup, ThisPc, Catalog, Nvidia }

/// <summary>One driver version the user can switch a device to.</summary>
public sealed class VersionOption
{
    public required string Version { get; init; }
    public DateTime? Date { get; init; }
    public required VersionSource Source { get; init; }
    public string? Provider { get; init; }
    public decimal SizeBytes { get; init; }
    public bool Installed { get; init; }
    /// <summary>Release notes or catalog page.</summary>
    public string? DetailsUrl { get; init; }

    // How to install it
    public string? InfPath { get; init; }        // backup or driver store
    public string? MatchingId { get; init; }     // the ID Windows matched it on (driver store)
    public DriverUpdate? Download { get; init; } // catalog or NVIDIA
}

/// <summary>
/// Finds the other driver versions a device can use, only when the user asks: nothing is stored or cached.
/// Sources: Satellite's backups, Windows' own driver store (versions already on this PC), the Microsoft
/// Update Catalog and, for NVIDIA graphics, NVIDIA's driver archive. Only the version the user picks is downloaded.
/// </summary>
public static class DriverVersions
{
    /// <summary>The version as the user knows it: NVIDIA's "621.47" rather than Windows' "32.0.16.2147".</summary>
    public static string? Shown(DriverDevice d) =>
        VendorDrivers.IsNvidia(d) ? VendorDrivers.NvidiaVersion(d.DriverVersion) ?? d.DriverVersion : d.DriverVersion;

    public static List<VersionOption> Backups(DriverDevice d)
    {
        var nvidia = VendorDrivers.IsNvidia(d);
        return DriverRollback.List()
            .Where(b => b.Info.DeviceId.Length > 0
                ? string.Equals(b.Info.DeviceId, d.DeviceId, StringComparison.OrdinalIgnoreCase)
                : string.Equals(b.Info.Name, d.Name, StringComparison.OrdinalIgnoreCase))
            .Where(b => b.Info.Version is not null)
            .Select(b => new VersionOption
            {
                Version = nvidia ? VendorDrivers.NvidiaVersion(b.Info.Version) ?? b.Info.Version! : b.Info.Version!,
                Date = b.Info.Date,
                Source = VersionSource.Backup,
                Provider = b.Info.Provider,
                Installed = DriverRollback.SameVersion(b.Info.Version, d.DriverVersion),
                InfPath = b.InfPath,
            })
            .ToList();
    }

    /// <summary>Every driver in Windows' driver store that fits the device (pnputil /enum-devices /drivers, Windows 10 2004+).</summary>
    public static async Task<List<VersionOption>> ThisPcAsync(DriverDevice d)
    {
        var list = new List<VersionOption>();
        var psi = new ProcessStartInfo("pnputil.exe", $"/enum-devices /instanceid \"{d.DeviceId}\" /drivers /format xml")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        using var p = Process.Start(psi)!;
        var xml = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (!xml.TrimStart().StartsWith("<")) return list; // older Windows: no /drivers option

        var nvidia = VendorDrivers.IsNvidia(d);
        var inf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        foreach (var drv in XDocument.Parse(xml).Descendants("MatchingDrivers").Elements("DriverName"))
        {
            var file = (string?)drv.Attribute("DriverName");
            // "09/09/2025 3.0.5.0"
            var parts = ((string?)drv.Element("DriverVersion") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (file is null || parts.Length < 2) continue;
            DateTime? date = DateTime.TryParseExact(parts[0], "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null;
            var status = (string?)drv.Element("Status") ?? "";
            var installed = status.Contains("Installed", StringComparison.OrdinalIgnoreCase);
            var match = (string?)drv.Element("MatchingDeviceId");
            // A generic driver matched on a class ID (Microsoft Basic Display, generic Bluetooth) can't be put on this
            // device alone, and it would replace the vendor driver with a basic one: only list the one in use.
            if (!installed && (match is null || !DriverRollback.IsSpecific(match) && !d.HardwareIds.Contains(match, StringComparer.OrdinalIgnoreCase)))
                continue;
            if (list.Any(o => o.InfPath!.EndsWith(file, StringComparison.OrdinalIgnoreCase))) continue; // listed once per matching ID
            list.Add(new VersionOption
            {
                Version = nvidia ? VendorDrivers.NvidiaVersion(parts[1]) ?? parts[1] : parts[1],
                Date = date,
                Source = VersionSource.ThisPc,
                Provider = (string?)drv.Element("ProviderName"),
                Installed = installed,
                InfPath = Path.Combine(inf, file),
                MatchingId = match,
            });
        }
        return list;
    }

    public static async Task<List<VersionOption>> CatalogAsync(DriverDevice d) =>
        (await CatalogDrivers.ListVersionsAsync(d)).Select(u => new VersionOption
        {
            Version = u.Version!,
            Date = u.Date,
            Source = VersionSource.Catalog,
            Provider = u.Provider,
            SizeBytes = u.SizeBytes,
            Installed = DriverRollback.SameVersion(u.Version, d.DriverVersion),
            DetailsUrl = u.DetailsUrl,
            Download = u,
        }).ToList();

    public static async Task<List<VersionOption>> NvidiaAsync(DriverDevice d, int max = 60)
    {
        var current = VendorDrivers.NvidiaVersion(d.DriverVersion);
        return (await VendorDrivers.NvidiaVersionsAsync(d, max)).Select(u => new VersionOption
        {
            Version = u.Version!,
            Date = u.Date,
            Source = VersionSource.Nvidia,
            Provider = "NVIDIA",
            SizeBytes = u.SizeBytes,
            Installed = current is not null && VendorDrivers.Compare(current, u.Version!) == 0,
            DetailsUrl = u.DetailsUrl,
            Download = u,
        }).ToList();
    }

    /// <summary>Puts the chosen version on the device. Needs admin.</summary>
    public static async Task<InstallResult> InstallAsync(DriverDevice d, VersionOption o, IProgress<Tx> progress, string nvidiaMode)
    {
        if (o.Download is { } u)
            return u.Kind == UpdateKind.Catalog
                ? await CatalogDrivers.InstallAsync(u, d.DeviceId, progress)
                : await VendorDrivers.InstallAsync(u, d.DeviceId, progress, nvidiaMode);

        if (o.InfPath is null) return new(false, false, Tx.Of("No download link."));
        progress.Report(Tx.Of("Installing…"));
        var ids = DriverRollback.DeviceIds(d.DeviceId);
        if (o.MatchingId is not null && ids.Contains(o.MatchingId, StringComparer.OrdinalIgnoreCase))
            ids = ids.Where(i => !i.Equals(o.MatchingId, StringComparison.OrdinalIgnoreCase)).Prepend(o.MatchingId).ToList();
        var r = await Task.Run(() => DriverRollback.ForceInstall(o.InfPath, ids, d.Name));
        if (!r.Success) return new(false, false, r.Message);

        progress.Report(Tx.Of("Verifying…"));
        var now = await Task.Run(() => CatalogDrivers.InstalledVersion(d.DeviceId));
        var shown = VendorDrivers.IsNvidia(d) ? VendorDrivers.NvidiaVersion(now) ?? now : now;
        if (shown is not null && VendorDrivers.Compare(shown, o.Version) == 0)
            return new(true, r.RebootRequired, Tx.Of("Now on {0} ✓", shown));
        if (r.RebootRequired || await Task.Run(() => SystemSafety.DeviceNeedsRestart(d.DeviceId)))
            return new(true, true, Tx.Of("Installed — restart to finish"));
        return new(false, false, shown is null ? Tx.Of("Windows kept the current driver.") : Tx.Of("Windows kept {0}.", shown));
    }
}
