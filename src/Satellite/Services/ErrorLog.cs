using System.IO;
using System.Text;
using Satellite.Infrastructure;

namespace Satellite.Services;

/// <summary>
/// A plain text file on this PC with what went wrong and when (Settings > Troubleshooting). It's never sent anywhere.
/// Entries are in English, like bug reports, and the user's own folder is written as %USERPROFILE%.
/// Past <see cref="MaxBytes"/> the file becomes errors.old.txt and a new one starts, so it can't grow forever.
/// </summary>
public static class ErrorLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private static string? _last;
    private static DateTime _lastAt;

    /// <summary>Changed only by tests.</summary>
    public static string Folder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Satellite");

    public static string FilePath => Path.Combine(Folder, "errors.txt");
    private static string OldPath => Path.Combine(Folder, "errors.old.txt");

    /// <summary>Raised after an entry is added or the log is cleared, on whichever thread did it.</summary>
    public static event Action? Changed;

    /// <summary>When the newest entry was written; null when there are none.</summary>
    public static DateTime? LastEntry
    {
        get
        {
            try { return File.Exists(FilePath) ? File.GetLastWriteTime(FilePath) : null; }
            catch { return null; }
        }
    }

    public static void Write(string what, Exception ex) => Write(what, ex.ToString());
    public static void Write(string what, Tx detail) => Write(what, detail.English);

    /// <summary>Adds an entry. Never throws: logging a problem must not cause another one.</summary>
    public static void Write(string what, string detail)
    {
        try
        {
            lock (Gate)
            {
                var text = Scrub(what + Environment.NewLine + detail.Trim());
                // The same error over and over (say, while drawing the window) is written once every 10 seconds.
                if (text == _last && DateTime.UtcNow - _lastAt < TimeSpan.FromSeconds(10)) return;
                _last = text;
                _lastAt = DateTime.UtcNow;

                Directory.CreateDirectory(Folder);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                    File.Move(FilePath, OldPath, overwrite: true);

                var entry = new StringBuilder()
                    .Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("] Satellite ").Append(AppUpdater.CurrentVersion)
                    .Append(", Windows build ").Append(Environment.OSVersion.Version.Build)
                    .Append(SystemSafety.IsAdmin ? ", administrator" : "")
                    .AppendLine().AppendLine(text).AppendLine().ToString();
                using var file = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.Write(Encoding.UTF8.GetBytes(entry));
            }
        }
        catch { return; }
        Notify();
    }

    /// <summary>Deletes the log. Returns false when the file is in use.</summary>
    public static bool Clear()
    {
        try
        {
            lock (Gate)
            {
                File.Delete(FilePath);
                File.Delete(OldPath);
                _last = null;
            }
        }
        catch (DirectoryNotFoundException) { }
        catch { return false; }
        Notify();
        return true;
    }

    private static void Notify()
    {
        try { Changed?.Invoke(); } catch { }
    }

    private static string Scrub(string text)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 3 ? text.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase) : text;
    }
}
