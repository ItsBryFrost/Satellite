using System.Text;
using Microsoft.Win32;
using Satellite.Models;

namespace Satellite.Services;

/// <summary>
/// A plain-text report of the last scan for troubleshooting: every update Satellite offered and why,
/// the installed drivers, and a few hints about how Windows is set up (customized builds, Windows Update,
/// disabled services). Always in English so it can be read by whoever fixes the problem.
/// No user name, PC name, serial numbers or file paths are included.
/// </summary>
public static class DriverReport
{
    public static string Build(IReadOnlyCollection<DriverDevice> updates, IReadOnlyCollection<DriverDevice> missing,
        IReadOnlyCollection<DriverDevice> upToDate, string headline, string summary, string banner)
    {
        // Everything Satellite would offer (updates + missing drivers), and what it left alone on purpose.
        var outdated = updates.Concat(missing).ToList();
        var skipped = upToDate.Where(d => d.IsSkipped && d.Update is not null).ToList();
        var b = new StringBuilder();
        b.AppendLine("SATELLITE DRIVER REPORT");
        b.AppendLine("=======================");
        b.AppendLine($"Created:   {DateTime.Now:yyyy-MM-dd HH:mm}");
        b.AppendLine($"Satellite: {AppUpdater.CurrentVersion} ({(SystemSafety.IsAdmin ? "administrator" : "standard mode")})");
        b.AppendLine($"Windows:   {WindowsVersion()}");
        b.AppendLine();

        // ----- how Windows is set up: explains "too many updates" on customized builds
        b.AppendLine("WINDOWS SETUP");
        b.AppendLine("-------------");
        var oem = WindowsSetup.Reg(@"SOFTWARE\Microsoft\Windows\CurrentVersion\OEMInformation", "Manufacturer");
        b.AppendLine($"OEM manufacturer:      {(string.IsNullOrWhiteSpace(oem) ? "(none)" : oem)}");
        var custom = WindowsSetup.CustomHints;
        b.AppendLine($"Customized Windows:    {(custom.Count == 0 ? "no signs found" : string.Join("; ", custom))}");
        b.AppendLine($"Windows Update:        {WindowsSetup.ServiceState("wuauserv")}");
        b.AppendLine($"WU driver updates:     {(WindowsSetup.DriverUpdatesBlockedByPolicy ? "blocked by policy" : "allowed")}");
        b.AppendLine($"Defender:              {WindowsSetup.ServiceState("WinDefend")}");
        b.AppendLine($"Print spooler:         {WindowsSetup.ServiceState("Spooler")}");
        b.AppendLine($"Windows Search:        {WindowsSetup.ServiceState("WSearch")}");
        b.AppendLine($"Power plan:            {WindowsSetup.ActivePowerPlan().Name}");
        b.AppendLine();

        // ----- the result
        b.AppendLine("SCAN RESULT");
        b.AppendLine("-----------");
        b.AppendLine(headline);
        b.AppendLine(summary);
        if (!string.IsNullOrWhiteSpace(banner)) b.AppendLine("Message: " + banner);
        b.AppendLine();

        var all = outdated.Concat(upToDate).ToList();
        b.AppendLine("Why updates were offered:");
        Count(b, "  no driver installed (missing)", outdated.Count(d => Reason(d) == "missing driver"));
        Count(b, "  device is disabled in Windows", outdated.Count(d => Reason(d) == "disabled device"));
        Count(b, "  replaces a generic Microsoft driver", outdated.Count(d => Reason(d) == "replaces generic Microsoft driver"));
        Count(b, "  newer version of the same driver", outdated.Count(d => Reason(d) == "newer version"));
        Count(b, "  device has a problem (other error)", outdated.Count(d => Reason(d).StartsWith("device error")));
        Count(b, "  left alone: device turned off by the user", skipped.Count(d => !d.IsIgnored));
        Count(b, "  left alone: on the user's ignore list", skipped.Count(d => d.IsIgnored));
        b.AppendLine("By source:");
        foreach (var g in outdated.GroupBy(d => d.Update?.Kind == UpdateKind.Catalog ? "Microsoft Update Catalog" : d.Update?.Source ?? "?")
                     .OrderByDescending(g => g.Count()))
            Count(b, "  " + g.Key, g.Count());
        b.AppendLine("Installed driver age (all devices):");
        Count(b, "  built into Windows (fixed 2006/2009 date)", all.Count(IsInbox));
        foreach (var (label, from, to) in new[] { ("this year", 0, 1), ("1-3 years", 1, 3), ("3-6 years", 3, 6), ("6+ years", 6, 999) })
            Count(b, "  " + label, all.Count(d => !IsInbox(d) && d.DriverDate is { } dt && Age(dt) >= from && Age(dt) < to));
        Count(b, "  unknown date", all.Count(d => d.DriverDate is null));
        b.AppendLine();

        // ----- every offered update
        b.AppendLine($"UPDATES OFFERED ({outdated.Count})");
        b.AppendLine(new string('-', 18 + outdated.Count.ToString().Length));
        var n = 0;
        foreach (var d in outdated.OrderBy(d => d.Class).ThenBy(d => d.Name))
        {
            var u = d.Update;
            b.AppendLine($"{++n}. {d.Name}{Cls(d)}");
            b.AppendLine($"   Why:       {Reason(d)}{(d.State is DeviceState.Updated or DeviceState.Failed ? $"  (now {d.State}: {d.Message?.English})" : "")}");
            b.AppendLine($"   Installed: {Installed(d)}");
            b.AppendLine($"   Offered:   {u?.Version ?? u?.DateText ?? "?"}{(u?.Date is { } nd && u.Version is not null ? $" ({nd:yyyy-MM-dd})" : "")}" +
                         $" from {(u?.Kind == UpdateKind.Catalog ? "Microsoft Update Catalog" : u?.Source ?? "?")}" +
                         $"{(string.IsNullOrEmpty(u?.SizeText) ? "" : ", " + u!.SizeText)}");
            if (!string.IsNullOrWhiteSpace(u?.Title)) b.AppendLine($"   Package:   {u!.Title}");
            b.AppendLine($"   ID:        {HardwareId(d)}");
        }
        if (outdated.Count == 0) b.AppendLine("(none)");
        b.AppendLine();

        // ----- offers Satellite didn't show because the user turned the device off
        if (skipped.Count > 0)
        {
            b.AppendLine($"LEFT ALONE ({skipped.Count})");
            b.AppendLine(new string('-', 13 + skipped.Count.ToString().Length));
            foreach (var d in skipped.OrderBy(d => d.Class).ThenBy(d => d.Name))
                b.AppendLine($"{d.Name}{Cls(d)}  {d.SkipReason?.English}  offered {d.Update?.Version ?? d.Update?.DateText}" +
                             $" from {(d.Update?.Kind == UpdateKind.Catalog ? "Microsoft Update Catalog" : d.Update?.Source)}  {HardwareId(d)}");
            b.AppendLine();
        }

        // ----- everything else, short
        b.AppendLine($"UP-TO-DATE DEVICES ({upToDate.Count})");
        b.AppendLine(new string('-', 21 + upToDate.Count.ToString().Length));
        foreach (var d in upToDate.OrderBy(d => d.Class).ThenBy(d => d.Name))
            b.AppendLine($"{d.Name}{Cls(d)}  {Installed(d)}{(d.ErrorCode != 0 ? $"  {ErrorText(d.ErrorCode)}" : "")}" +
                         $"{(d.IsSkipped ? $"  [{d.SkipReason?.English}]" : "")}  {HardwareId(d)}");
        b.AppendLine();
        b.Append("Made with Satellite's \"Save driver report\" (Settings).");
        return b.ToString();
    }

    // ---------- per device

    /// <summary>Why this device was offered an update, in plain words.</summary>
    public static string Reason(DriverDevice d) => d.ErrorCode switch
    {
        _ when d.State == DeviceState.Missing => "missing driver",
        28 => "missing driver",
        22 => "disabled device",
        0 when IsGenericMicrosoft(d) && d.Update?.Provider is { } p && !p.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
            => "replaces generic Microsoft driver",
        0 when IsGenericMicrosoft(d) && d.Update is { Kind: not UpdateKind.WindowsUpdate } => "replaces generic Microsoft driver",
        0 => "newer version",
        var e => "device error: " + ErrorText(e),
    };

    private static string Cls(DriverDevice d) => string.IsNullOrEmpty(d.Class) ? "" : $"  [{d.Class}]";

    /// <summary>Drivers that ship inside Windows carry a fixed date (21 June 2006 or 21 April 2009), whatever their real age.</summary>
    private static bool IsInbox(DriverDevice d) => d.DriverDate?.Year < 2010 && IsGenericMicrosoft(d);

    private static bool IsGenericMicrosoft(DriverDevice d) =>
        d.DriverProvider?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true;

    private static string Installed(DriverDevice d) =>
        string.IsNullOrEmpty(d.DriverVersion) && d.DriverDate is null
            ? "no driver"
            : $"{d.DriverVersion ?? "?"} ({d.DriverDate?.ToString("yyyy-MM-dd") ?? "no date"}, {d.DriverProvider ?? "unknown provider"}" +
              $"{(string.IsNullOrEmpty(d.InfName) ? "" : ", " + d.InfName)})" +
              (d.Update?.InstalledVersion is { } iv && iv != d.DriverVersion ? $", package {iv}" : "");

    /// <summary>The hardware ID without the instance part (no serial numbers).</summary>
    private static string HardwareId(DriverDevice d) =>
        d.HardwareIds.FirstOrDefault() ?? string.Join('\\', d.DeviceId.Split('\\').Take(2));

    private static string ErrorText(int code) => code switch
    {
        0 => "working",
        1 => "code 1: not configured",
        3 => "code 3: driver corrupted or low memory",
        10 => "code 10: can't start",
        12 => "code 12: not enough resources",
        14 => "code 14: needs restart",
        18 => "code 18: reinstall the driver",
        21 => "code 21: being removed",
        22 => "code 22: disabled",
        24 => "code 24: not present",
        28 => "code 28: no driver installed",
        31 => "code 31: driver can't load",
        37 => "code 37: driver failed to initialize",
        39 => "code 39: driver corrupted or missing",
        43 => "code 43: device reported a problem",
        45 => "code 45: not connected",
        52 => "code 52: unsigned driver blocked",
        _ => $"code {code}",
    };

    private static int Age(DateTime date) => Math.Max(0, (int)((DateTime.Now - date).TotalDays / 365.25));

    private static void Count(StringBuilder b, string label, int count)
    {
        if (count > 0) b.AppendLine($"{label.PadRight(46)} {count}");
    }

    // ---------- Windows setup

    private static string WindowsVersion()
    {
        const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        var build = WindowsSetup.Reg(key, "CurrentBuild") ?? Environment.OSVersion.Version.Build.ToString();
        var name = WindowsSetup.Reg(key, "ProductName") ?? "Windows";
        // Windows 11 still says "Windows 10" in ProductName.
        if (int.TryParse(build, out var bn) && bn >= 22000) name = name.Replace("Windows 10", "Windows 11");
        var ubr = Registry.LocalMachine.OpenSubKey(key)?.GetValue("UBR") is int u ? "." + u : "";
        var display = WindowsSetup.Reg(key, "DisplayVersion") ?? WindowsSetup.Reg(key, "ReleaseId");
        return $"{name} {display} (build {build}{ubr}, {(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})";
    }
}
