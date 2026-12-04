using System.Management;
using Satellite.Models;

namespace Satellite.Services;

/// <summary>Lists the PC's hardware devices and their installed drivers using WMI.</summary>
public static class DeviceScanner
{
    // Software / virtual entries that aren't real hardware drivers to update.
    private static readonly HashSet<string> SkippedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "VOLUME", "VOLUMESNAPSHOT", "AUDIOENDPOINT", "PRINTQUEUE", "LEGACYDRIVER",
        "SOFTWAREDEVICE", "SOFTWARECOMPONENT", "COMPUTER", "WPD",
    };

    private static readonly string[] SkippedPrefixes = { @"SWD\", @"ROOT\", @"HTREE\", @"STORAGE\VOLUME" };

    public static List<DriverDevice> Scan()
    {
        // 1) All hardware IDs per device (needed to match Windows Update offers)
        var entities = new Dictionary<string, (string[] Hw, string[] Compat, int Error)>(StringComparer.OrdinalIgnoreCase);
        using (var s = new ManagementObjectSearcher(
                   "SELECT DeviceID, HardwareID, CompatibleID, ConfigManagerErrorCode FROM Win32_PnPEntity"))
        {
            foreach (ManagementObject o in s.Get())
            {
                using (o)
                {
                    if (o["DeviceID"] is not string id) continue;
                    entities[id] = (
                        o["HardwareID"] as string[] ?? Array.Empty<string>(),
                        o["CompatibleID"] as string[] ?? Array.Empty<string>(),
                        o["ConfigManagerErrorCode"] is uint e ? (int)e : 0);
                }
            }
        }

        // 2) Installed driver per device
        var list = new List<DriverDevice>();
        using (var s = new ManagementObjectSearcher(
                   "SELECT DeviceID, DeviceName, DeviceClass, Manufacturer, DriverVersion, DriverDate, " +
                   "DriverProviderName, InfName FROM Win32_PnPSignedDriver"))
        {
            foreach (ManagementObject o in s.Get())
            {
                using (o)
                {
                    var id = o["DeviceID"] as string;
                    var name = o["DeviceName"] as string;
                    var cls = o["DeviceClass"] as string ?? "";
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                    if (SkippedClasses.Contains(cls)) continue;
                    if (SkippedPrefixes.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;

                    entities.TryGetValue(id, out var ent);
                    var version = o["DriverVersion"] as string;

                    list.Add(new DriverDevice
                    {
                        DeviceId = id,
                        Name = name.Trim(),
                        Class = cls,
                        Manufacturer = (o["Manufacturer"] as string ?? "").Trim(),
                        DriverVersion = version,
                        DriverDate = ParseCimDate(o["DriverDate"] as string),
                        DriverProvider = o["DriverProviderName"] as string,
                        InfName = o["InfName"] as string,
                        ErrorCode = ent.Error,
                        HardwareIds = ent.Hw ?? Array.Empty<string>(),
                        CompatibleIds = ent.Compat ?? Array.Empty<string>(),
                        State = string.IsNullOrEmpty(version) && ent.Error == 28 ? DeviceState.Missing : DeviceState.UpToDate,
                    });
                }
            }
        }

        return list;
    }

    private static DateTime? ParseCimDate(string? cim)
    {
        if (string.IsNullOrWhiteSpace(cim)) return null;
        try { return ManagementDateTimeConverter.ToDateTime(cim).Date; }
        catch { return null; }
    }
}
