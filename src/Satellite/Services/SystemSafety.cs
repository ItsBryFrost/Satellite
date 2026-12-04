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
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User clicked "No" on the UAC prompt: stay open.
        }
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
            return code == 0 ? null : code == 1058
                ? Tx.Of("System Restore is turned off on this PC.")
                : Tx.Of("Couldn't create a restore point (code {0}).", code);
        }
        catch (Exception ex)
        {
            return Tx.Of("Couldn't create a restore point: {0}", ex.Message);
        }
    }

    /// <summary>Exports the currently installed third-party driver package with pnputil before replacing it.</summary>
    public static string? BackupDriver(string? infName, string deviceName)
    {
        if (string.IsNullOrWhiteSpace(infName) || !infName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
            return null; // inbox Windows drivers ship with Windows, nothing to back up

        var safe = string.Concat(deviceName.Split(Path.GetInvalidFileNameChars())).Trim();
        var dir = Path.Combine(BackupFolder, DateTime.Now.ToString("yyyy-MM-dd_HHmm"), safe);
        Directory.CreateDirectory(dir);

        var psi = new ProcessStartInfo("pnputil.exe", $"/export-driver {infName} \"{dir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit(60_000);
        return p.ExitCode == 0 ? dir : null;
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { /* ignore */ }
    }
}
