using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Satellite.Infrastructure;
using Satellite.Models;

namespace Satellite.Services;

/// <summary>
/// Finds newer WHQL drivers in the Microsoft Update Catalog (catalog.update.microsoft.com).
/// Windows Update only offers a driver when Microsoft targets it at your PC; the catalog holds every
/// driver vendors have published, e.g. AMD GPIO, PCI and PSP drivers that come out between chipset packages.
///
/// A catalog driver is only offered when:
///   - it is for Windows 10/11 and your Windows build is new enough for it,
///   - its version is newer than the installed one (or it replaces a generic Microsoft driver),
///   - its date is not older than the installed driver's date, and
///   - the catalog's own hardware-ID list for it contains one of the device's hardware or compatible IDs.
/// Installs use pnputil, so Windows itself still decides whether the driver is a better match.
/// </summary>
public static class CatalogDrivers
{
    private const string Base = "https://www.catalog.update.microsoft.com/";
    private const int Parallel = 6;

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        // The catalog serves its normal HTML to browsers; a plain agent gets the same page.
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) SatelliteDriverUpdater");
        return c;
    }

    private sealed record Row(string UpdateId, string Title, string Products, string Version, long SizeBytes);
    private sealed record Details(string Model, string Provider, string Class, DateTime? Date, HashSet<string> HardwareIds);

    // ------------------------------------------------------------------ check

    /// <summary>Looks up every device that has no offer yet. Returns warnings for lookups that failed.</summary>
    /// <param name="windowsBuild">The Windows build the drivers are for: this PC's, or another PC's in an offline scan.</param>
    public static async Task<List<Tx>> CheckAsync(List<DriverDevice> devices, IProgress<Tx>? progress = null, int? windowsBuild = null)
    {
        var warnings = new ConcurrentBag<Tx>();
        var build = windowsBuild ?? Environment.OSVersion.Version.Build;

        var targets = devices
            .Where(d => d.Update is null && d.HardwareIds.Count > 0)
            // Graphics: NVIDIA and AMD have their own sources. Intel's download site refuses automated clients,
            // but Intel publishes its graphics drivers (and chipset INFs) to the catalog, so Intel GPUs are looked up here.
            .Where(d => !d.Class.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase) || IsIntel(d))
            .Select(d => (Device: d, Terms: SearchTerms(d).ToList()))
            .Where(t => t.Terms.Count > 0)
            .ToList();

        // One search per distinct term, shared by every device that uses it.
        var terms = targets.SelectMany(t => t.Terms).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var results = new ConcurrentDictionary<string, List<Row>>(StringComparer.OrdinalIgnoreCase);
        var done = 0;
        var failures = 0;
        using var gate = new SemaphoreSlim(Parallel);

        await Task.WhenAll(terms.Select(async term =>
        {
            await gate.WaitAsync();
            try { results[term] = await SearchAsync(term); }
            catch (Exception ex)
            {
                // Offline, every search fails the same way: the first one says it.
                if (Interlocked.Increment(ref failures) == 1) ErrorLog.Write("Couldn't search the Microsoft Update Catalog", ex);
                results[term] = new();
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                progress?.Report(Tx.Of("Searching the Microsoft Update Catalog… {0} of {1}", n, terms.Count));
            }
        }));

        if (failures > 0 && failures == terms.Count)
        {
            warnings.Add(Tx.Of("Couldn't reach the Microsoft Update Catalog."));
            return warnings.ToList();
        }

        // Details pages are shared too: several devices often point at the same driver.
        var details = new ConcurrentDictionary<string, Task<Details?>>();

        await Task.WhenAll(targets.Select(async t =>
        {
            var d = t.Device;
            var candidates = t.Terms
                .SelectMany(term => results.TryGetValue(term, out var rows) ? rows : new())
                .Where(r => FitsThisWindows(r, build))
                .Where(r => IsNewer(d, r.Version))
                .GroupBy(r => r.Version)
                .OrderByDescending(g => g.Key, Comparer<string>.Create(VendorDrivers.Compare))
                .Take(3);

            foreach (var group in candidates)
            {
                // Several catalog entries can share a version (one per PC maker). Try a few, Windows 11 builds first,
                // and take the first one the catalog lists for this device.
                var (row, info) = await FirstMatchAsync(d, group, details, gate);
                if (row is null || info is null) continue;
                if (info.Date is { } newDate && d.DriverDate is { } oldDate && newDate.Date < oldDate.Date) continue;

                d.Update = new DriverUpdate
                {
                    Title = row.Title,
                    HardwareId = d.HardwareIds[0],
                    Date = info.Date,
                    Provider = info.Provider,
                    Model = info.Model,
                    SizeBytes = row.SizeBytes,
                    Source = "Microsoft Update Catalog",
                    Kind = UpdateKind.Catalog,
                    Version = row.Version,
                    InstalledVersion = string.IsNullOrEmpty(d.DriverVersion) ? null : d.DriverVersion,
                    CatalogId = row.UpdateId,
                    DetailsUrl = Base + "ScopedViewInline.aspx?updateid=" + row.UpdateId,
                };
                if (d.State != DeviceState.Missing) d.State = DeviceState.Outdated;
                break;
            }
        }));

        if (failures > 0)
            warnings.Add(Tx.Of("{0} of {1} catalog searches failed, so some updates may be missing.", failures, terms.Count));
        return warnings.ToList();
    }

    /// <summary>
    /// Every driver version the catalog has for this device (newer and older), newest first, for "Other versions".
    /// Same checks as updates: it must fit this Windows and the catalog must list one of the device's IDs.
    /// </summary>
    public static async Task<List<DriverUpdate>> ListVersionsAsync(DriverDevice d, int max = 30)
    {
        var build = Environment.OSVersion.Version.Build;
        var terms = SearchTerms(d).ToList();
        if (terms.Count == 0) return new();
        var groups = (await Task.WhenAll(terms.Select(async t => { try { return await SearchAsync(t); } catch { return new List<Row>(); } })))
            .SelectMany(r => r)
            .Where(r => FitsThisWindows(r, build))
            .GroupBy(r => r.Version)
            .OrderByDescending(g => g.Key, Comparer<string>.Create(VendorDrivers.Compare))
            .Take(max)
            .ToList();

        var details = new ConcurrentDictionary<string, Task<Details?>>();
        using var gate = new SemaphoreSlim(Parallel);
        var found = await Task.WhenAll(groups.Select(async group =>
        {
            try
            {
                var (row, info) = await FirstMatchAsync(d, group, details, gate);
                if (row is null || info is null) return null;
                return new DriverUpdate
                {
                    Title = row.Title,
                    HardwareId = d.HardwareIds.FirstOrDefault() ?? d.DeviceId,
                    Date = info.Date,
                    Provider = info.Provider,
                    Model = info.Model,
                    SizeBytes = row.SizeBytes,
                    Source = "Microsoft Update Catalog",
                    Kind = UpdateKind.Catalog,
                    Version = row.Version,
                    InstalledVersion = d.DriverVersion,
                    CatalogId = row.UpdateId,
                    DetailsUrl = Base + "ScopedViewInline.aspx?updateid=" + row.UpdateId,
                    Downgrade = true,
                };
            }
            catch { return null; }
        }));
        return found.OfType<DriverUpdate>().ToList();
    }

    /// <summary>
    /// The first catalog entry of one version that lists one of this device's IDs (exact match). Windows lists the
    /// short "PCI\VEN_x&amp;DEV_y" form under compatible IDs, and it uses those to pick drivers too. Windows 11 builds
    /// come first. For Intel graphics a few entries are tried, because PC makers publish their own builds under the
    /// same version; other devices check one entry per version, which keeps the scan quick.
    /// </summary>
    private static async Task<(Row? Row, Details? Info)> FirstMatchAsync(DriverDevice d, IEnumerable<Row> group,
        ConcurrentDictionary<string, Task<Details?>> cache, SemaphoreSlim gate)
    {
        var ids = d.HardwareIds.Concat(d.CompatibleIds).Select(h => h.ToLowerInvariant()).ToList();
        var rows = group
            .DistinctBy(r => r.UpdateId)
            .OrderByDescending(r => r.Products.Contains("Windows 11", StringComparison.OrdinalIgnoreCase))
            .Take(d.Class.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase) && IsIntel(d) ? 6 : 1);
        foreach (var row in rows)
        {
            Details? info;
            await gate.WaitAsync();
            try { info = await cache.GetOrAdd(row.UpdateId, id => DetailsAsync(id)); }
            catch { info = null; }
            finally { gate.Release(); }
            if (info is not null && ids.Any(info.HardwareIds.Contains)) return (row, info);
        }
        return (null, null);
    }

    /// <summary>Catalog search strings for a device, most specific first (e.g. "VEN_1022&amp;DEV_1649", "AMDI0030").</summary>
    public static IEnumerable<string> SearchTerms(DriverDevice d)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Intel graphics in the catalog are mostly PC makers' own builds (Dell, Lenovo, HP…), hundreds per chip.
        // Searching with the PC's subsystem ID finds the build made for this PC.
        if (d.Class.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase) && IsIntel(d))
            foreach (var raw in d.HardwareIds)
            {
                var s = Regex.Match(raw.ToUpperInvariant(), @"^PCI\\(VEN_8086&DEV_[0-9A-F]{4}&SUBSYS_[0-9A-F]{8})");
                if (s.Success && seen.Add(s.Groups[1].Value)) { yield return s.Groups[1].Value; break; }
            }

        foreach (var raw in d.HardwareIds)
        {
            var id = raw.ToUpperInvariant();
            string? term = null;
            Match m;

            if ((m = Regex.Match(id, @"^PCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})")).Success)
                term = $"VEN_{m.Groups[1].Value}&DEV_{m.Groups[2].Value}";
            else if ((m = Regex.Match(id, @"^(?:USB|HID)\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})")).Success)
                term = $"VID_{m.Groups[1].Value}&PID_{m.Groups[2].Value}";
            else if ((m = Regex.Match(id, @"^HDAUDIO\\FUNC_([0-9A-F]{2})&VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})")).Success)
                term = $@"HDAUDIO\FUNC_{m.Groups[1].Value}&VEN_{m.Groups[2].Value}&DEV_{m.Groups[3].Value}";
            else if ((m = Regex.Match(id, @"^ACPI\\(?:VEN_)?([A-Z]{3,4})(?:&DEV_)?([0-9A-F]{4})$")).Success
                     && m.Groups[1].Value is not ("PNP" or "ACPI"))
                term = m.Groups[1].Value + m.Groups[2].Value; // ACPI\VEN_AMDI&DEV_0030 -> AMDI0030
            else if ((m = Regex.Match(id, @"^MONITOR\\([A-Z]{3}[0-9A-F]{4})$")).Success)
                term = @"MONITOR\" + m.Groups[1].Value;

            if (term is not null && seen.Add(term)) yield return term;
        }
    }

    private static bool IsNewer(DriverDevice d, string version)
    {
        if (string.IsNullOrEmpty(d.DriverVersion)) return true; // no driver at all
        // A device on Microsoft's generic driver: any vendor driver that matches its hardware ID is an upgrade
        // (the versions aren't comparable: 10.0.26100.x vs the vendor's own numbering).
        if (IsMicrosoft(d.DriverProvider)) return !version.StartsWith("10.0.", StringComparison.Ordinal);
        return VendorDrivers.Compare(version, d.DriverVersion) > 0;
    }

    private static bool IsMicrosoft(string? provider) =>
        provider is not null && provider.Trim().Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

    /// <summary>An Intel device (PCI vendor 8086), such as Intel UHD, Iris Xe or Arc graphics.</summary>
    public static bool IsIntel(DriverDevice d) =>
        d.HardwareIds.Any(h => h.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase));

    // "Windows 11 Client, version 24H2 and later" -> needs build 26100.
    private static readonly Dictionary<string, int> Releases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["21H2"] = 22000, ["22H2"] = 22621, ["23H2"] = 22631, ["24H2"] = 26100, ["25H2"] = 26200,
        ["26H1"] = 28000, ["26H2"] = 28100,
    };

    private static bool FitsThisWindows(Row r, int build)
    {
        if (Regex.IsMatch(r.Title + " " + r.Products, @"\bARM64\b|\bx86\b(?!-64)", RegexOptions.IgnoreCase)) return false;
        var products = r.Products;
        var win11 = products.Contains("Windows 11", StringComparison.OrdinalIgnoreCase);
        var win10 = products.Contains("Windows 10", StringComparison.OrdinalIgnoreCase);
        if (!win11 && !win10) return false;
        if (build < 22000 && !win10) return false; // Windows 10 PC, Windows 11-only driver

        // Every release the driver targets must not be newer than this PC.
        var minimums = Regex.Matches(products, @"Windows 11[^,]*?version (\d\d H\d|\d\dH\d)", RegexOptions.IgnoreCase)
            .Select(m => Releases.TryGetValue(m.Groups[1].Value.Replace(" ", ""), out var b) ? b : 0)
            .ToList();
        if (win11 && !win10 && minimums.Count > 0 && minimums.Min() > build) return false;
        return true;
    }

    // ------------------------------------------------------------------ catalog pages

    private static async Task<List<Row>> SearchAsync(string term)
    {
        var html = await Http.GetStringAsync(Base + "Search.aspx?q=" + Uri.EscapeDataString(term));
        var rows = new List<Row>();
        foreach (Match m in Regex.Matches(html, @"<tr id=""([0-9a-f-]{36})_R\d+""(.*?)</tr>", RegexOptions.Singleline))
        {
            var cells = Regex.Matches(m.Groups[2].Value, @"<td[^>]*>(.*?)</td>", RegexOptions.Singleline)
                .Select(c => Text(c.Groups[1].Value)).ToList();
            if (cells.Count < 7) continue;
            var classification = cells[3];
            if (!classification.Contains("Driver", StringComparison.OrdinalIgnoreCase)) continue;
            var version = cells[5];
            if (!Regex.IsMatch(version, @"^\d+(\.\d+){1,3}$")) continue;
            var size = Regex.Match(cells[6], @"(\d+)\s*$");
            rows.Add(new Row(m.Groups[1].Value, cells[1], cells[2], version,
                size.Success ? long.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture) : 0));
        }
        return rows;
    }

    private static async Task<Details?> DetailsAsync(string updateId)
    {
        var html = await Http.GetStringAsync(Base + "ScopedViewInline.aspx?updateid=" + updateId);
        string Field(string id)
        {
            var m = Regex.Match(html, $@"id=""ScopedViewHandler_{id}""[^>]*>(.*?)</", RegexOptions.Singleline);
            return m.Success ? Text(m.Groups[1].Value) : "";
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var block = Regex.Match(html, @"id=""driverhwIDs""[^>]*>(.*?)ScopedViewHandler_labelSupportedUpdateIDs", RegexOptions.Singleline);
        if (block.Success)
        {
            foreach (Match t in Regex.Matches(block.Groups[1].Value, @">\s*([^<>]+?)\s*<"))
            {
                var v = WebUtility.HtmlDecode(t.Groups[1].Value).Trim();
                if (v.Contains('\\') && !v.Contains(' ')) ids.Add(v.ToLowerInvariant());
            }
        }
        if (ids.Count == 0) return null;

        DateTime? date = DateTime.TryParse(Field("versionDate"), CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var dt) ? dt : null;
        return new Details(Field("driverModel"), Field("driverProvider"), Field("driverClass"), date, ids);
    }

    private static string Text(string html) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ").Trim();

    // ------------------------------------------------------------------ install

    public static async Task<InstallResult> InstallAsync(DriverUpdate update, string deviceId, IProgress<Tx> progress)
    {
        var id = update.CatalogId ?? throw new InvalidOperationException("No catalog update ID.");
        var work = Path.Combine(VendorDrivers.DownloadFolder, "catalog-" + id);
        // From an offline driver folder the .cab is already here; otherwise download it.
        var local = update.LocalFile is not null;
        var cab = update.LocalFile ?? work + ".cab";
        try
        {
            if (!local)
            {
                var error = await DownloadAsync(update, cab, progress);
                if (error is not null) return new(false, false, error);
            }

            progress.Report(Tx.Of("Checking signature…"));
            if (!await Task.Run(() => IsSignedCab(cab)))
                return new(false, false, Tx.Of("Download isn't signed by Microsoft. Skipped."));

            progress.Report(Tx.Of("Installing…"));
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            var (expandCode, _) = await RunAsync("expand.exe", $"\"{cab}\" -F:* \"{work}\"");
            if (expandCode != 0 || !Directory.EnumerateFiles(work, "*.inf", SearchOption.AllDirectories).Any())
                return new(false, false, Tx.Of("Couldn't unpack the driver."));

            if (update.Downgrade)
            {
                // A version the user picked: put exactly this one on the device, even if Windows ranks the current one higher.
                var device = DriverRollback.DeviceIds(deviceId);
                RollbackResult? forced = null;
                foreach (var inf in Directory.EnumerateFiles(work, "*.inf", SearchOption.AllDirectories))
                {
                    forced = await Task.Run(() => DriverRollback.ForceInstall(inf, device, update.Model ?? update.Title));
                    if (forced.Success) break;
                }
                if (forced is not { Success: true })
                    return new(false, false, forced?.Message ?? Tx.Of("Couldn't unpack the driver."));
                progress.Report(Tx.Of("Verifying…"));
                var after = InstalledVersion(deviceId);
                if (after is not null && update.Version is not null && VendorDrivers.Compare(after, update.Version) == 0)
                    return new(true, forced.RebootRequired, Tx.Of("Now on {0} ✓", after));
                if (forced.RebootRequired) return new(true, true, Tx.Of("Installed — restart to finish"));
                return new(false, false, after is null ? Tx.Of("Windows kept the current driver.") : Tx.Of("Windows kept {0}.", after));
            }

            var (code, output) = await RunAsync("pnputil.exe", $"/add-driver \"{Path.Combine(work, "*.inf")}\" /subdirs /install");
            var reboot = code == 3010 || output.Contains("reboot", StringComparison.OrdinalIgnoreCase) && output.Contains("required", StringComparison.OrdinalIgnoreCase);
            if (code is not (0 or 3010 or 259))
                return new(false, false, Tx.Of("Windows didn't accept the driver (pnputil {0}).", code));

            progress.Report(Tx.Of("Verifying…"));
            var now = InstalledVersion(deviceId);
            if (now is not null && update.Version is not null && VendorDrivers.Compare(now, update.Version) >= 0)
                return new(true, reboot, Tx.Of("Updated to {0} ✓", now));
            if (reboot)
                return new(true, true, Tx.Of("Installed — restart to finish"));
            return new(false, false, now is null ? Tx.Of("Windows kept the current driver.") : Tx.Of("Windows kept {0}.", now));
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Update Catalog install: " + update.Title, ex);
            return new(false, false, Tx.Raw(ex.Message));
        }
        finally
        {
            try { if (!local) File.Delete(cab); } catch { }
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>The catalog's .cab files are signed by Microsoft's hardware publisher.</summary>
    public static bool IsSignedCab(string cab) =>
        VendorDrivers.SignedBy(cab, "Microsoft Windows Hardware Compatibility Publisher", "Microsoft Corporation", "Microsoft Windows");

    /// <summary>Downloads a catalog driver's .cab to <paramref name="path"/>. Returns an error, or null when it worked.</summary>
    public static async Task<Tx?> DownloadAsync(DriverUpdate update, string path, IProgress<Tx> progress)
    {
        var id = update.CatalogId ?? throw new InvalidOperationException("No catalog update ID.");
        progress.Report(Tx.Of("Finding download…"));
        var url = await DownloadUrlAsync(id);
        if (url is null) return Tx.Of("The catalog has no download for this driver.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = File.Create(path);
        var buf = new byte[1 << 16];
        long got = 0;
        int n, last = -1;
        while ((n = await src.ReadAsync(buf)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n));
            got += n;
            var pct = total > 0 ? (int)(got * 100 / total) : -1;
            if (pct != last && pct >= 0) { last = pct; progress.Report(Tx.Of("Downloading {0}%", pct)); }
        }
        return null;
    }

    private static async Task<string?> DownloadUrlAsync(string updateId)
    {
        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["updateIDs"] = $"[{{\"size\":0,\"languages\":\"\",\"uidInfo\":\"{updateId}\",\"updateID\":\"{updateId}\"}}]",
        });
        using var resp = await Http.PostAsync(Base + "DownloadDialog.aspx", body);
        var js = await resp.Content.ReadAsStringAsync();
        foreach (Match m in Regex.Matches(js, @"url\s*=\s*'([^']+)'"))
        {
            // Only Microsoft's own download servers, over HTTPS.
            if (Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
                (u.Host.EndsWith(".windowsupdate.com", StringComparison.OrdinalIgnoreCase) ||
                 u.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase)))
                return u.ToString();
        }
        return null;
    }

    public static string? InstalledVersion(string deviceId)
    {
        try
        {
            var id = deviceId.Replace("\\", "\\\\").Replace("'", "\\'");
            using var s = new ManagementObjectSearcher($"SELECT DriverVersion FROM Win32_PnPSignedDriver WHERE DeviceID = '{id}'");
            foreach (ManagementObject o in s.Get())
                using (o) return o["DriverVersion"] as string;
        }
        catch { }
        return null;
    }

    private static async Task<(int Code, string Output)> RunAsync(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await stdout + await stderr);
    }
}
