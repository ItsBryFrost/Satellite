using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Satellite.Infrastructure;

namespace Satellite.Services;

/// <summary>A newer Satellite release on GitHub.</summary>
public sealed record AppRelease(string Version, string DownloadUrl, long Size, string? Sha256, string PageUrl, string? Notes);

/// <summary>
/// Keeps Satellite itself up to date from its GitHub releases. The new Satellite.exe is downloaded
/// next to the running one, checked against the size and SHA-256 GitHub publishes for it, swapped in,
/// and started. The old file is renamed to Satellite.exe.old and removed on the next launch.
/// </summary>
public static class AppUpdater
{
    public const string Repo = "ogabrielkrl/Satellite";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"Satellite/{CurrentVersion}");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    /// <summary>The newest release when it's newer than this copy, else null. Throws when GitHub can't be reached.</summary>
    public static async Task<AppRelease?> CheckAsync()
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        var root = doc.RootElement;
        var version = (root.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
        if (version.Length == 0 || VendorDrivers.Compare(version, CurrentVersion) <= 0) return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.Equals("Satellite.exe", StringComparison.OrdinalIgnoreCase)) continue;
            var url = asset.GetProperty("browser_download_url").GetString()!;
            string? sha = null;
            if (asset.TryGetProperty("digest", out var dg) && dg.GetString() is { } d && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha = d[7..].ToLowerInvariant();
            return new AppRelease(version, url, asset.GetProperty("size").GetInt64(), sha,
                root.GetProperty("html_url").GetString() ?? $"https://github.com/{Repo}/releases/latest",
                root.TryGetProperty("body", out var b) ? b.GetString() : null);
        }
        return null; // a release without the exe yet
    }

    /// <summary>True when this copy can replace itself (a published single-file exe in a writable folder).</summary>
    public static bool CanSelfUpdate(out string? exePath)
    {
        exePath = Environment.ProcessPath;
        if (exePath is null || !exePath.EndsWith("Satellite.exe", StringComparison.OrdinalIgnoreCase)) return false;
        // A development build runs next to Satellite.dll; only the single-file release swaps itself.
        if (File.Exists(Path.ChangeExtension(exePath, ".dll"))) return false;
        try
        {
            var probe = Path.Combine(Path.GetDirectoryName(exePath)!, ".satellite-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Downloads and swaps in the new exe, then starts it. Returns an error message, or null when the new copy is starting.</summary>
    public static async Task<Tx?> InstallAsync(AppRelease release, IProgress<int> progress)
    {
        if (!CanSelfUpdate(out var exe))
        {
            SystemSafety.Open(release.PageUrl);
            return Tx.Of("Opened the download page: replace Satellite.exe with the new one.");
        }

        var url = new Uri(release.DownloadUrl);
        if (url.Scheme != Uri.UriSchemeHttps || !url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return Tx.Of("Unexpected download address. Update skipped.");

        var temp = exe! + ".download";
        try
        {
            using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(temp);
                var buf = new byte[1 << 16];
                long got = 0;
                int n, last = -1;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    got += n;
                    var pct = release.Size > 0 ? (int)(got * 100 / release.Size) : 0;
                    if (pct != last) { last = pct; progress.Report(Math.Min(pct, 100)); }
                }
            }

            if (new FileInfo(temp).Length != release.Size)
                return Fail(Tx.Of("The download was incomplete. Try again."));
            if (release.Sha256 is not null)
            {
                await using var f = File.OpenRead(temp);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
                if (hash != release.Sha256) return Fail(Tx.Of("The download didn't match GitHub's checksum. Update skipped."));
            }

            // Windows lets a running exe be renamed, so swap the files, then start the new copy.
            var old = exe + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe!, old);
            try { File.Move(temp, exe); }
            catch { File.Move(old, exe); throw; }

            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Arguments = "--updated" });
            return null;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Satellite's own update failed", ex);
            return Tx.Of("Update failed: {0}", ex.Message);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static Tx Fail(Tx why)
    {
        ErrorLog.Write("Satellite's own update failed", why);
        return why;
    }

    /// <summary>What's new in <paramref name="release"/>, and in every version skipped since this one.</summary>
    public static Task<List<ReleaseNote>> NotesAsync(AppRelease release, string? since = null) =>
        ReleaseNotes.ForUpdateAsync(Http, since ?? CurrentVersion, release.Version, release.Notes);

    /// <summary>Removes the previous version left behind by an update (it may still be closing).</summary>
    public static void CleanUpOldVersion()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var old = exe + ".old";
        if (!File.Exists(old)) return;
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                try { File.Delete(old); return; }
                catch { await Task.Delay(500); }
            }
        });
    }
}
