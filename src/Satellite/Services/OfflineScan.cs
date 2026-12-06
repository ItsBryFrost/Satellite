using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Satellite.Infrastructure;
using Satellite.Models;

namespace Satellite.Services;

/// <summary>
/// Offline scan, for a PC without internet:
///   1. On that PC, save a hardware file (every device, its hardware IDs and installed driver, the Windows build).
///   2. On a PC with internet, open the file: Satellite looks up drivers for that hardware (Microsoft Update Catalog
///      and NVIDIA) and downloads the ones picked into a folder, with a list of what each file is for.
///   3. Back on the first PC, open the folder: its drivers show up on the Scan page as updates and install the usual
///      way (restore point, backup, signature check). Nothing installs from the folder by itself.
/// Windows Update can't be asked on behalf of another PC, and AMD's checks read what's installed, so those two
/// sources aren't used for another PC.
/// </summary>
public static class OfflineScan
{
    public const string PackFile = "satellite-drivers.json";
    private const int Format = 1;

    // Kinds are written by name ("Catalog", "Nvidia"), so a later Satellite still reads them if the list grows.
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    // ------------------------------------------------------------------ 1. hardware file

    public sealed class HardwareFile
    {
        public int Format { get; set; } = OfflineScan.Format;
        public string Kind { get; set; } = "satellite-hardware";
        public string App { get; set; } = "";
        public string Pc { get; set; } = "";
        public DateTime Created { get; set; }
        public int WindowsBuild { get; set; }
        public bool Laptop { get; set; }
        public List<Device> Devices { get; set; } = new();
    }

    public sealed class Device
    {
        public string DeviceId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Class { get; set; } = "";
        public string Manufacturer { get; set; } = "";
        public string? DriverVersion { get; set; }
        public DateTime? DriverDate { get; set; }
        public string? DriverProvider { get; set; }
        public string? InfName { get; set; }
        public int ErrorCode { get; set; }
        public List<string> HardwareIds { get; set; } = new();
        public List<string> CompatibleIds { get; set; } = new();

        public static Device From(DriverDevice d) => new()
        {
            DeviceId = d.DeviceId, Name = d.Name, Class = d.Class, Manufacturer = d.Manufacturer,
            DriverVersion = d.DriverVersion, DriverDate = d.DriverDate, DriverProvider = d.DriverProvider,
            InfName = d.InfName, ErrorCode = d.ErrorCode,
            HardwareIds = d.HardwareIds.ToList(), CompatibleIds = d.CompatibleIds.ToList(),
        };

        public DriverDevice ToDevice() => new()
        {
            DeviceId = DeviceId, Name = Name, Class = Class, Manufacturer = Manufacturer,
            DriverVersion = DriverVersion, DriverDate = DriverDate, DriverProvider = DriverProvider,
            InfName = InfName, ErrorCode = ErrorCode, HardwareIds = HardwareIds, CompatibleIds = CompatibleIds,
            State = string.IsNullOrEmpty(DriverVersion) && ErrorCode == 28 ? DeviceState.Missing : DeviceState.UpToDate,
        };
    }

    /// <summary>A file name like "Satellite hardware - DESKTOP-1234.json".</summary>
    public static string HardwareFileName => $"Satellite hardware - {Safe(Environment.MachineName)}.json";

    public static HardwareFile ReadThisPc() => new()
    {
        App = AppUpdater.CurrentVersion,
        Pc = Environment.MachineName,
        Created = DateTime.Now,
        WindowsBuild = Environment.OSVersion.Version.Build,
        Laptop = VendorDrivers.IsLaptop(),
        Devices = DeviceScanner.Scan().Select(Device.From).ToList(),
    };

    public static void Save(HardwareFile file, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(file, Json), new UTF8Encoding(false));

    /// <summary>Reads a hardware file; throws <see cref="InvalidDataException"/> with a message for the user when it isn't one.</summary>
    public static HardwareFile LoadHardware(string path)
    {
        HardwareFile? file;
        try { file = JsonSerializer.Deserialize<HardwareFile>(File.ReadAllText(path), Json); }
        catch (JsonException) { file = null; }
        if (file is null || file.Kind != "satellite-hardware" || file.Devices.Count == 0)
            throw new InvalidDataException(Loc.T("This isn't a Satellite hardware file."));
        if (file.Format > Format)
            throw new InvalidDataException(Loc.T("This hardware file comes from a newer Satellite. Update Satellite on this PC first."));
        return file;
    }

    // ------------------------------------------------------------------ 2. find and download

    /// <summary>A driver found for the other PC. One entry covers every device it fits.</summary>
    public sealed class Found
    {
        public required DriverUpdate Update { get; init; }
        public required List<DriverDevice> Devices { get; init; }
        public string Name => Devices[0].Name;
    }

    /// <summary>Looks up drivers for the devices in a hardware file. Devices the user disabled there are left out.</summary>
    public static async Task<(List<Found> Found, List<Tx> Warnings)> FindAsync(HardwareFile file, IProgress<Tx> progress)
    {
        var devices = file.Devices.Where(d => d.ErrorCode != 22).Select(d => d.ToDevice()).ToList();
        var warnings = new List<Tx>();

        progress.Report(Tx.Of("Checking NVIDIA for the newest graphics driver…"));
        warnings.AddRange(await VendorDrivers.CheckNvidiaForAsync(devices, file.WindowsBuild, file.Laptop));

        progress.Report(Tx.Of("Searching the Microsoft Update Catalog…"));
        warnings.AddRange(await CatalogDrivers.CheckAsync(devices, progress, file.WindowsBuild));

        var found = devices
            .Where(d => d.Update is not null)
            .GroupBy(d => d.Update!.Kind + "|" + (d.Update!.CatalogId ?? d.Update.DownloadUrl) + "|" + d.Update.HardwareId)
            .Select(g => new Found { Update = g.First().Update!, Devices = g.ToList() })
            .OrderBy(f => f.Name, StringComparer.CurrentCulture)
            .ToList();
        return (found, warnings);
    }

    /// <summary>What's in a driver folder: one entry per file.</summary>
    public sealed class Pack
    {
        public int Format { get; set; } = OfflineScan.Format;
        public string Kind { get; set; } = "satellite-drivers";
        public string App { get; set; } = "";
        public string Pc { get; set; } = "";
        public DateTime Created { get; set; }
        public int WindowsBuild { get; set; }
        public List<PackDriver> Drivers { get; set; } = new();
    }

    public sealed class PackDriver
    {
        public string File { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public UpdateKind Kind { get; set; }
        public string Name { get; set; } = "";
        public List<string> DeviceIds { get; set; } = new();
        public string HardwareId { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Version { get; set; }
        public DateTime? Date { get; set; }
        public string? Provider { get; set; }
        public string? Model { get; set; }
        public decimal SizeBytes { get; set; }
        public string Source { get; set; } = "";
        public string? InstallArgs { get; set; }
        public string? CatalogId { get; set; }
        public string? DetailsUrl { get; set; }
    }

    /// <summary>
    /// Downloads the picked drivers into <paramref name="folder"/> and writes the list of what each file is for.
    /// Every file is signature-checked first; one that fails is deleted and left out. Returns how many made it,
    /// and the drivers that didn't with the reason.
    /// </summary>
    public static async Task<(int Saved, List<(string Name, Tx Reason)> Failed)> DownloadAsync(
        HardwareFile file, IReadOnlyList<Found> picks, string folder, IProgress<Tx> progress)
    {
        Directory.CreateDirectory(folder);
        var packPath = Path.Combine(folder, PackFile);
        // Add to a folder made earlier for the same PC; start over for another PC.
        var pack = TryLoadPack(packPath) is { } old && old.Pc == file.Pc ? old : new Pack();
        pack.App = AppUpdater.CurrentVersion;
        pack.Pc = file.Pc;
        pack.Created = DateTime.Now;
        pack.WindowsBuild = file.WindowsBuild;

        var failed = new List<(string, Tx)>();
        var saved = 0;
        for (var i = 0; i < picks.Count; i++)
        {
            var f = picks[i];
            var u = f.Update;
            var name = u.Kind == UpdateKind.Catalog
                ? $"{Safe(f.Name)} {u.Version}.cab"
                : VendorDrivers.FileName(u);
            var path = Path.Combine(folder, name);
            var step = new Progress<Tx>(t => progress.Report(Tx.Of("{0} of {1}: {2} · {3}", i + 1, picks.Count, Tx.Raw(f.Name), t)));
            try
            {
                if (u.Kind == UpdateKind.Catalog)
                {
                    var error = await CatalogDrivers.DownloadAsync(u, path, step);
                    if (error is not null) { failed.Add((f.Name, error)); continue; }
                }
                else await VendorDrivers.DownloadAsync(u, path, step);

                ((IProgress<Tx>)step).Report(Tx.Of("Checking signature…"));
                var signed = await Task.Run(() => u.Kind == UpdateKind.Catalog ? CatalogDrivers.IsSignedCab(path) : VendorDrivers.IsSignedInstaller(u, path));
                if (!signed)
                {
                    TryDelete(path);
                    failed.Add((f.Name, Tx.Of("Download isn't signed by the vendor. Not installed.")));
                    continue;
                }

                pack.Drivers.RemoveAll(d => d.File.Equals(name, StringComparison.OrdinalIgnoreCase));
                pack.Drivers.Add(new PackDriver
                {
                    File = name,
                    Sha256 = await Task.Run(() => Sha256(path)),
                    Kind = u.Kind,
                    Name = f.Name,
                    DeviceIds = f.Devices.Select(d => d.DeviceId).ToList(),
                    HardwareId = u.HardwareId,
                    Title = u.Title,
                    Version = u.Version,
                    Date = u.Date,
                    Provider = u.Provider,
                    Model = u.Model,
                    SizeBytes = new FileInfo(path).Length,
                    Source = u.Source,
                    InstallArgs = u.InstallArgs,
                    CatalogId = u.CatalogId,
                    DetailsUrl = u.DetailsUrl,
                });
                saved++;
                // Write the list after every file, so a cancelled or failed run still leaves a usable folder.
                File.WriteAllText(packPath, JsonSerializer.Serialize(pack, Json), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                TryDelete(path);
                ErrorLog.Write("Offline download: " + f.Name, ex);
                failed.Add((f.Name, Tx.Raw(ex.Message)));
            }
        }

        File.WriteAllText(Path.Combine(folder, "README.txt"),
            $"Drivers for {file.Pc}, downloaded by Satellite {AppUpdater.CurrentVersion} on {DateTime.Now:yyyy-MM-dd}.\r\n\r\n" +
            "Copy this folder to that PC (a USB stick works), open Satellite there and go to\r\n" +
            "Tools > Offline scan > Install from a folder. Pick this folder, then install from the Scan page.\r\n\r\n" +
            "satellite-drivers.json lists what each file is for. Don't rename the files.\r\n",
            new UTF8Encoding(false));
        return (saved, failed);
    }

    // ------------------------------------------------------------------ 3. install from the folder

    private static Pack? TryLoadPack(string path)
    {
        try
        {
            var p = JsonSerializer.Deserialize<Pack>(File.ReadAllText(path), Json);
            return p is { Kind: "satellite-drivers" } ? p : null;
        }
        catch { return null; }
    }

    /// <summary>Reads a driver folder's list and checks each file is there and unchanged. Throws <see cref="InvalidDataException"/> for the user.</summary>
    public static (Pack Pack, List<(PackDriver Driver, Tx Reason)> Bad) LoadPack(string folder)
    {
        var path = Path.Combine(folder, PackFile);
        if (!File.Exists(path))
            throw new InvalidDataException(Loc.T("This folder has no {0}. Pick the folder Satellite downloaded the drivers to.", PackFile));
        var pack = TryLoadPack(path) ?? throw new InvalidDataException(Loc.T("{0} in this folder can't be read.", PackFile));
        if (pack.Format > Format)
            throw new InvalidDataException(Loc.T("This driver folder comes from a newer Satellite. Update Satellite on this PC first."));

        var bad = new List<(PackDriver, Tx)>();
        foreach (var d in pack.Drivers)
        {
            var file = Path.Combine(folder, d.File);
            // Only plain file names: the list must not point outside the folder.
            if (d.File != Path.GetFileName(d.File) || !File.Exists(file)) bad.Add((d, Tx.Of("File missing")));
            else if (!Sha256(file).Equals(d.Sha256, StringComparison.OrdinalIgnoreCase)) bad.Add((d, Tx.Of("File changed since download")));
        }
        return (pack, bad);
    }

    /// <summary>
    /// Offers the folder's drivers to this PC's devices: the same device (by device ID) or, failing that, any device
    /// with the driver's hardware ID. A device that already has this version or newer isn't offered it.
    /// Returns how many drivers found a device.
    /// </summary>
    public static int Offer(Pack pack, string folder, IEnumerable<PackDriver> drivers, List<DriverDevice> devices)
    {
        var used = 0;
        foreach (var p in drivers)
        {
            var ids = p.DeviceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targets = devices.Where(d => ids.Contains(d.DeviceId)).ToList();
            if (targets.Count == 0)
                targets = devices.Where(d => d.HardwareIds.Contains(p.HardwareId, StringComparer.OrdinalIgnoreCase)).ToList();
            var any = false;
            foreach (var d in targets.Where(d => Needs(d, p)))
            {
                d.Update = new DriverUpdate
                {
                    Title = p.Title,
                    HardwareId = p.HardwareId,
                    Date = p.Date,
                    Provider = p.Provider,
                    Model = p.Model,
                    SizeBytes = p.SizeBytes,
                    Source = p.Source,
                    Kind = p.Kind,
                    Version = p.Version,
                    InstalledVersion = p.Kind == UpdateKind.Nvidia ? VendorDrivers.NvidiaVersion(d.DriverVersion) : d.DriverVersion,
                    InstallArgs = p.InstallArgs,
                    CatalogId = p.CatalogId,
                    DetailsUrl = p.DetailsUrl,
                    LocalFile = Path.Combine(folder, p.File),
                };
                if (d.State != DeviceState.Missing) d.State = DeviceState.Outdated;
                any = true;
            }
            if (any) used++;
        }
        return used;
    }

    /// <summary>The device doesn't have this version (or a newer one) yet.</summary>
    private static bool Needs(DriverDevice d, PackDriver p)
    {
        if (string.IsNullOrEmpty(d.DriverVersion) || p.Version is null) return true;
        // Microsoft's generic driver (10.0.x): a vendor driver for the device is an upgrade, as in a normal scan.
        if (p.Kind == UpdateKind.Catalog && string.Equals(d.DriverProvider?.Trim(), "Microsoft", StringComparison.OrdinalIgnoreCase))
            return !p.Version.StartsWith("10.0.", StringComparison.Ordinal);
        var installed = p.Kind == UpdateKind.Nvidia ? VendorDrivers.NvidiaVersion(d.DriverVersion) : d.DriverVersion;
        return installed is null || VendorDrivers.Compare(p.Version, installed) > 0;
    }

    // ------------------------------------------------------------------ helpers

    private static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    private static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) ? ' ' : c).ToArray()).Trim();
        if (s.Length > 60) s = s[..60].Trim();
        return s.Length == 0 ? "driver" : s;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
