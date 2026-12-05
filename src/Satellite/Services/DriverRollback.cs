using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using Satellite.Infrastructure;

namespace Satellite.Services;

/// <summary>What Satellite writes next to each driver backup, so it can put that driver back later.</summary>
public sealed class BackupInfo
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Class { get; set; } = "";
    public string? Version { get; set; }
    public DateTime? Date { get; set; }
    public string? Provider { get; set; }
    public string? InfName { get; set; }
    public List<string> HardwareIds { get; set; } = new();
    public DateTime BackedUp { get; set; }
}

/// <summary>One driver backup on disk.</summary>
public sealed record DriverBackup(string Folder, string InfPath, BackupInfo Info);

public sealed record RollbackResult(bool Success, bool RebootRequired, Tx Message);

/// <summary>Lists Satellite's driver backups and puts a backed-up driver back on its device.</summary>
public static class DriverRollback
{
    public const string InfoFile = "satellite-backup.json";

    /// <summary>Every backup, newest first. Older backups have no info file: read what the INF says.</summary>
    public static List<DriverBackup> List()
    {
        var list = new List<DriverBackup>();
        if (!Directory.Exists(SystemSafety.BackupFolder)) return list;
        foreach (var stamp in Directory.EnumerateDirectories(SystemSafety.BackupFolder))
        foreach (var dir in Directory.EnumerateDirectories(stamp))
        {
            try
            {
                // The driver's own INF sits at the top of the export; vendor packages carry more INFs in subfolders.
                var infs = Directory.GetFiles(dir, "*.inf");
                if (infs.Length == 0)
                    infs = Directory.GetFiles(dir, "*.inf", SearchOption.AllDirectories).Take(1).ToArray();
                if (infs.Length == 0) continue; // the export failed or the folder was emptied
                var info = infs.Length == 1 ? ReadInfo(dir) : null;
                // Older backups have no info file, and two devices with the same name could share a folder: one row per INF.
                foreach (var inf in infs)
                    list.Add(new DriverBackup(dir, inf, info ?? FromInf(dir, inf, stamp)));
            }
            catch { /* unreadable folder: skip it */ }
        }
        return list.OrderByDescending(b => b.Info.BackedUp).ThenBy(b => b.Info.Name).ToList();
    }

    public static void WriteInfo(string dir, BackupInfo info)
    {
        try { File.WriteAllText(Path.Combine(dir, InfoFile), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true })); }
        catch { /* the backup still works without it */ }
    }

    private static BackupInfo? ReadInfo(string dir)
    {
        var path = Path.Combine(dir, InfoFile);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(path)); }
        catch { return null; }
    }

    private static BackupInfo FromInf(string dir, string inf, string stampDir)
    {
        var info = new BackupInfo { Name = Path.GetFileName(dir) };
        if (DateTime.TryParseExact(Path.GetFileName(stampDir), "yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            info.BackedUp = t;
        else
            info.BackedUp = Directory.GetCreationTime(dir);
        try
        {
            // Class = System   ...   DriverVer = 07/18/2024,31.0.15.5222
            foreach (var line in File.ReadLines(inf))
            {
                var c = Regex.Match(line, @"^\s*Class\s*=\s*([A-Za-z]+)\s*(;.*)?$", RegexOptions.IgnoreCase);
                if (c.Success && info.Class.Length == 0) { info.Class = c.Groups[1].Value; continue; }
                var m = Regex.Match(line, @"^\s*DriverVer\s*=\s*([0-9/]+)\s*,\s*([0-9.]+)", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                if (DateTime.TryParseExact(m.Groups[1].Value, new[] { "MM/dd/yyyy", "M/d/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    info.Date = d;
                info.Version = m.Groups[2].Value;
                break;
            }
        }
        catch { /* leave version unknown */ }
        return info;
    }

    /// <summary>The driver version each device has now, by device ID and by name.</summary>
    public static Dictionary<string, string> InstalledVersions()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var search = new ManagementObjectSearcher("SELECT DeviceID, DeviceName, DriverVersion FROM Win32_PnPSignedDriver");
            foreach (var o in search.Get())
                using (o)
                {
                    if (o["DriverVersion"] is not string v) continue;
                    if (o["DeviceID"] is string id) map[id] = v;
                    if (o["DeviceName"] is string n) map.TryAdd(n, v);
                }
        }
        catch { /* WMI unavailable */ }
        return map;
    }

    /// <summary>"3.0.3.0000" in an INF and "3.0.3.0" from Windows are the same version.</summary>
    public static bool SameVersion(string? a, string? b) =>
        a is not null && b is not null &&
        (Version.TryParse(a, out var va) && Version.TryParse(b, out var vb) ? va == vb : string.Equals(a, b, StringComparison.OrdinalIgnoreCase));

    public static string? InstalledVersion(BackupInfo info, Dictionary<string, string> installed) =>
        info.DeviceId.Length > 0 && installed.TryGetValue(info.DeviceId, out var v) ? v :
        installed.TryGetValue(info.Name, out var n) ? n : null;

    /// <summary>Installs the backed-up driver on its device, even though Windows ranks the newer one higher. Needs admin.</summary>
    public static RollbackResult Restore(DriverBackup backup)
    {
        var ids = backup.Info.DeviceId.Length > 0 ? DeviceIds(backup.Info.DeviceId) : new List<string>();
        if (ids.Count == 0) ids = backup.Info.HardwareIds.Count > 0 ? backup.Info.HardwareIds : HardwareIdsByName(backup.Info.Name);
        if (ids.Count == 0)
            return new(false, false, Tx.Of("Couldn't find {0} on this PC. Is it plugged in?", backup.Info.Name));
        var r = ForceInstall(backup.InfPath, ids, backup.Info.Name);
        return r.Success ? r with { Message = Tx.Of("Rolled back {0} to driver {1}.", backup.Info.Name, backup.Info.Version ?? "?") } : r;
    }

    /// <summary>The device's hardware IDs, then its compatible IDs, as Windows reports them now.</summary>
    public static List<string> DeviceIds(string deviceId)
    {
        var ids = new List<string>();
        try
        {
            var id = deviceId.Replace("\\", "\\\\").Replace("'", "\\'");
            using var search = new ManagementObjectSearcher($"SELECT HardwareID, CompatibleID FROM Win32_PnPEntity WHERE DeviceID='{id}'");
            foreach (var o in search.Get())
                using (o)
                {
                    if (o["HardwareID"] is string[] h) ids.AddRange(h);
                    if (o["CompatibleID"] is string[] c) ids.AddRange(c);
                }
        }
        catch { /* WMI unavailable */ }
        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Windows installs a forced driver on every device with the ID we pass. A generic compatible ID
    /// ("USB\Class_03", "PCI\CC_0C03") is shared by many unrelated devices, so only IDs that name this
    /// hardware (vendor and device numbers, or an ACPI ID) are used.
    /// </summary>
    public static bool IsSpecific(string id) =>
        Regex.IsMatch(id, @"(VEN|VID)_[0-9A-F]{4}.*(DEV|PID)_[0-9A-F]{4}", RegexOptions.IgnoreCase) ||
        Regex.IsMatch(id, @"^ACPI\\(?!PNP)[A-Z]{3,4}[0-9A-F]{4}$", RegexOptions.IgnoreCase) ||
        Regex.IsMatch(id, @"^(BTH|BTHENUM|HDAUDIO|MONITOR|DISPLAY)\\.*[0-9A-F]{4}", RegexOptions.IgnoreCase);

    /// <summary>
    /// Puts the driver in <paramref name="inf"/> on the device, even when Windows would rank another one higher.
    /// Tries the most specific ID first; only hardware IDs and IDs that name this hardware are used. Needs admin.
    /// </summary>
    public static RollbackResult ForceInstall(string inf, IReadOnlyList<string> ids, string deviceName)
    {
        // Hardware IDs (the first ones Windows lists) are always specific to the device; compatible IDs only when they name it.
        var hardware = ids.TakeWhile(i => !i.Contains("CC_", StringComparison.OrdinalIgnoreCase) && !i.Contains("Class_", StringComparison.OrdinalIgnoreCase)).ToList();
        var usable = ids.Where(i => IsSpecific(i) || hardware.Take(3).Contains(i)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (usable.Count == 0)
            return new(false, false, Tx.Of("Satellite can't put this driver on {0} alone, so it left it as is.", deviceName));

        var lastError = 0;
        foreach (var id in usable)
        {
            if (UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, id, inf, InstallFlagForce, out var reboot))
                return new(true, reboot, Tx.Of("Installed."));
            lastError = Marshal.GetLastWin32Error();
            // This ID isn't in the INF, or no device has it: try the next, less specific one.
            if (lastError is ErrorNoSuchDevinst or ErrorNoDriverSelected or ErrorNoCompatDrivers) continue;
            break;
        }
        return lastError switch
        {
            ErrorNoSuchDevinst or ErrorNoDriverSelected or ErrorNoCompatDrivers =>
                new(false, false, Tx.Of("This driver doesn't fit {0} as it's connected now.", deviceName)),
            ErrorAuthenticode or ErrorUnsigned =>
                new(false, false, Tx.Of("Windows refused the driver: its signature isn't trusted.")),
            _ => new(false, false, Tx.Of("Windows couldn't install the driver (error 0x{0}).", lastError.ToString("X8"))),
        };
    }

    private static List<string> HardwareIdsByName(string name)
    {
        var ids = new List<string>();
        try
        {
            var n = name.Replace("\\", "\\\\").Replace("'", "\\'");
            using var search = new ManagementObjectSearcher($"SELECT HardwareID FROM Win32_PnPEntity WHERE Name='{n}'");
            foreach (var o in search.Get())
                using (o)
                    if (o["HardwareID"] is string[] h)
                        foreach (var id in h) if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
        }
        catch { /* WMI unavailable */ }
        return ids;
    }

    private const uint InstallFlagForce = 0x00000001;
    private const int ErrorNoSuchDevinst = unchecked((int)0xE000020B);
    private const int ErrorNoDriverSelected = unchecked((int)0xE0000203);
    private const int ErrorNoCompatDrivers = unchecked((int)0xE0000228);
    private const int ErrorAuthenticode = unchecked((int)0xE0000244);
    private const int ErrorUnsigned = unchecked((int)0x800B0100);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwndParent, string hardwareId, string fullInfPath,
        uint installFlags, out bool rebootRequired);
}
