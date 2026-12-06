using System.Diagnostics;
using System.IO;
using System.Management;
using System.Security.Principal;
using System.Windows;

using Satellite.Infrastructure;

namespace Satellite.Services;

/// <summary>Admin check, elevation, restore points and driver backups.</summary>
public static class SystemSafety
{
    public static string DataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Satellite");

    public static string BackupFolder => Path.Combine(DataFolder, "Backups");

    public static bool IsAdmin
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>Relaunches Satellite elevated (UAC prompt) and closes this instance.</summary>
    public static void RestartAsAdmin(string args = "")
    {
        var exe = Environment.ProcessPath!;
        try
        {
            Process.Start(new ProcessStartInfo(exe, (args + " --relaunch").Trim()) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User clicked "No" on the UAC prompt: stay open.
        }
    }

    // ----- restart

    /// <summary>Windows itself says a restart is pending (component servicing or Windows Update).</summary>
    public static bool RestartPending()
    {
        foreach (var path in new[]
                 {
                     @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
                     @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
                 })
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            if (key is not null) return true;
        }
        return false;
    }

    /// <summary>The device reports "restart needed" (Device Manager code 14) after its driver changed.</summary>
    public static bool DeviceNeedsRestart(string deviceId)
    {
        try
        {
            var id = deviceId.Replace("\\", "\\\\").Replace("'", "\\'");
            using var search = new ManagementObjectSearcher(
                $"SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID='{id}'");
            foreach (var o in search.Get())
                using (o)
                    if (o["ConfigManagerErrorCode"] is uint code && code == 14) return true;
        }
        catch { /* WMI unavailable: rely on the installer's answer */ }
        return false;
    }

    /// <summary>Asks Windows to restart in a few seconds. Returns false when Windows refused.</summary>
    public static bool RestartPc(int seconds)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("shutdown.exe",
                $"/r /t {seconds} /c \"Satellite is restarting your PC to finish driver updates.\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit(10000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>Cancels a restart started by <see cref="RestartPc"/>.</summary>
    public static bool CancelRestart()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("shutdown.exe", "/a")
            { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit(10000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>Creates a System Restore point. Returns null on success, else an error message.</summary>
    public static Tx? CreateRestorePoint(string description)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\default");
            using var cls = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
            using var inParams = cls.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = description;
            inParams["RestorePointType"] = 10;   // DEVICE_DRIVER_INSTALL
            inParams["EventType"] = 100;         // BEGIN_SYSTEM_CHANGE
            using var result = cls.InvokeMethod("CreateRestorePoint", inParams, null);
            var code = Convert.ToUInt32(result["ReturnValue"]);
            if (code is not (0 or 1058)) ErrorLog.Write("Couldn't create a restore point", "Windows answered with code " + code);
            return code == 0 ? null : code == 1058
                ? Tx.Of("System Restore is turned off on this PC.")
                : Tx.Of("Couldn't create a restore point (code {0}).", code);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Couldn't create a restore point", ex);
            return Tx.Of("Couldn't create a restore point: {0}", ex.Message);
        }
    }

    /// <summary>Exports the currently installed third-party driver package with pnputil before replacing it.</summary>
    public static string? BackupDriver(Models.DriverDevice device)
    {
        var infName = device.InfName;
        var deviceName = device.Name;
        if (string.IsNullOrWhiteSpace(infName) || !infName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
            return null; // inbox Windows drivers ship with Windows, nothing to back up

        var safe = string.Concat(deviceName.Split(Path.GetInvalidFileNameChars())).Trim();
        var dir = Path.Combine(BackupFolder, DateTime.Now.ToString("yyyy-MM-dd_HHmm"), safe);
        // Several devices can share a name (AMD GPIO Controller): give each its own folder.
        for (var n = 2; Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(); n++)
            dir = Path.Combine(BackupFolder, DateTime.Now.ToString("yyyy-MM-dd_HHmm"), $"{safe} ({n})");
        Directory.CreateDirectory(dir);

        var psi = new ProcessStartInfo("pnputil.exe", $"/export-driver {infName} \"{dir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(60_000);
        if (p.ExitCode != 0)
        {
            ErrorLog.Write($"Couldn't back up the driver of {device.Name} ({infName})", $"pnputil code {p.ExitCode}: {output}");
            return null;
        }
        // Remember which device and version this is, so Tools can roll back to it.
        DriverRollback.WriteInfo(dir, new BackupInfo
        {
            DeviceId = device.DeviceId,
            Name = device.Name,
            Class = device.Class,
            Version = device.DriverVersion,
            Date = device.DriverDate,
            Provider = device.DriverProvider,
            InfName = infName,
            HardwareIds = device.HardwareIds.ToList(),
            BackedUp = DateTime.Now,
        });
        return dir;
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { /* ignore */ }
    }
}
