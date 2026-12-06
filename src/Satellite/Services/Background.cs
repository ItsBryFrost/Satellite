using Microsoft.Win32;

namespace Satellite.Services;

/// <summary>
/// Automatic checks: when they're on, Satellite starts with Windows (a per-user Run entry, no admin, no scheduled task)
/// and waits in the notification area. It only scans and tells the user; it never installs anything by itself.
/// </summary>
public static class Background
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Satellite";
    public const string TrayArg = "--tray";

    public static TimeSpan? Interval(string mode) => mode switch
    {
        "daily" => TimeSpan.FromDays(1),
        "weekly" => TimeSpan.FromDays(7),
        _ => null,
    };

    /// <summary>An automatic check is due: checks are on and the last scan (by hand or automatic) is older than the interval.</summary>
    public static bool IsDue(string mode, DateTime? lastScan, DateTime now) =>
        Interval(mode) is { } every && (lastScan is not { } last || last > now || now - last >= every);

    /// <summary>Identifies a set of offered updates, so the same ones are only announced once.</summary>
    public static string NotifyKey(IEnumerable<string> offers) => string.Join("|", offers.OrderBy(o => o, StringComparer.Ordinal));

    private static string? Command => Environment.ProcessPath is { } exe ? $"\"{exe}\" {TrayArg}" : null;

    /// <summary>Adds or removes the start-with-Windows entry to match the setting (and follows the exe if it moved).</summary>
    public static void SyncStartup(AppSettings s)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            var want = Interval(s.AutoScan) is not null ? Command : null;
            var have = key.GetValue(RunValue) as string;
            if (want is null) { if (have is not null) key.DeleteValue(RunValue, false); }
            else if (!string.Equals(have, want, StringComparison.OrdinalIgnoreCase)) key.SetValue(RunValue, want);
        }
        catch { /* non-fatal: the setting still works while Satellite is open */ }
    }
}
