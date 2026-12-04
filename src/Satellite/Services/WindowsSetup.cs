using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Satellite.Services;

/// <summary>
/// Reads how this Windows is set up, so Satellite can respect what the user changed on purpose:
/// customized builds (XOS, AtlasOS, ReviOS, "Lite" ISOs), services turned off, the chosen power plan.
/// Satellite only reads these; it never turns a service or policy back on.
/// </summary>
public static class WindowsSetup
{
    // ----- customized Windows

    private static List<string>? _hints;
    private static string? _buildName;

    /// <summary>Signs of an optimized or debloated Windows. Each alone proves little; any one turns on careful mode.</summary>
    public static IReadOnlyList<string> CustomHints => _hints ??= DetectHints();

    public static bool IsCustomized => CustomHints.Count > 0;

    /// <summary>The project's name when it's clear (e.g. "XOS"), else null.</summary>
    public static string? CustomName { get { _ = CustomHints; return _buildName; } }

    /// <summary>--custom-windows NAME: preview careful mode on any PC (dev flag).</summary>
    public static string? Forced { get; set; }

    private static List<string> DetectHints()
    {
        var hints = new List<string>();
        if (Forced is not null)
        {
            hints.Add("forced by --custom-windows");
            _buildName = Forced.Length > 0 ? Forced : null;
        }
        var oem = Reg(@"SOFTWARE\Microsoft\Windows\CurrentVersion\OEMInformation", "Manufacturer");
        if (!string.IsNullOrWhiteSpace(oem))
        {
            foreach (var known in new[] { "XOS", "AtlasOS", "Atlas", "ReviOS", "Revision", "Ghost Spectre", "Tiny11", "Tiny10", "Lite" })
            {
                if (!oem.Contains(known, StringComparison.OrdinalIgnoreCase)) continue;
                hints.Add("OEM says " + oem);
                _buildName ??= oem.Trim();
                break;
            }
        }
        foreach (var (path, label) in new[]
                 {
                     (@"SOFTWARE\XOSToolkit", "XOS"),
                     (@"SOFTWARE\AtlasOS", "AtlasOS"),
                     (@"SOFTWARE\Revision", "ReviOS"),
                     (@"SOFTWARE\AME", "AME Wizard playbook"),
                 })
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            if (key is null) continue;
            hints.Add(label);
            if (label != "AME Wizard playbook") _buildName ??= label;
        }
        if (ServiceState("WinDefend") == "not installed") hints.Add("Defender removed");
        if (ServiceState("wuauserv") == "not installed") hints.Add("Windows Update removed");
        var plan = ActivePowerPlan().Name;
        foreach (var known in new[] { "Xerife", "XOS", "Atlas" })
        {
            if (!plan.Contains(known, StringComparison.OrdinalIgnoreCase)) continue;
            hints.Add("power plan " + plan);
            _buildName ??= known == "Xerife" ? "Xerife" : known;
            break;
        }
        return hints;
    }

    // ----- services (read only)

    /// <summary>"automatic", "manual", "disabled", "boot/system", "not installed" or "unknown".</summary>
    public static string ServiceState(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
        if (key is null) return "not installed";
        return key.GetValue("Start") switch
        {
            2 => "automatic",
            3 => "manual",
            4 => "disabled",
            0 or 1 => "boot/system",
            _ => "unknown",
        };
    }

    private static bool Off(string service) => ServiceState(service) is "disabled" or "not installed";

    /// <summary>The Windows Update service is disabled or removed. Satellite won't start it.</summary>
    public static bool WindowsUpdateOff => Off("wuauserv");

    /// <summary>Printing is turned off (Print Spooler disabled or removed), so printer drivers are of no use.</summary>
    public static bool PrintingOff => Off("Spooler");

    public static bool DriverUpdatesBlockedByPolicy =>
        Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate")
            ?.GetValue("ExcludeWUDriversInQualityUpdate") is int v && v != 0;

    // ----- power plan

    public sealed record PowerPlan(string Guid, string Name);

    /// <summary>The active power plan. Name is in the Windows language.</summary>
    public static PowerPlan ActivePowerPlan()
    {
        try
        {
            var text = Run("powercfg", "/getactivescheme");
            // "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)"
            var m = Regex.Match(text, @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*\((.*)\)");
            if (m.Success) return new PowerPlan(m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.Trim());
        }
        catch { /* powercfg missing or blocked */ }
        return new PowerPlan("", "unknown");
    }

    /// <summary>Switches back to a power plan. Returns true when it worked.</summary>
    public static bool SetActivePowerPlan(string guid)
    {
        if (!Regex.IsMatch(guid, "^[0-9a-f-]{36}$")) return false;
        try
        {
            Run("powercfg", "/setactive " + guid);
            return ActivePowerPlan().Guid == guid;
        }
        catch { return false; }
    }

    // ----- helpers

    public static string? Reg(string path, string value)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(value)?.ToString();
    }

    private static string Run(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        return text;
    }
}
