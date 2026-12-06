using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Satellite.Infrastructure;
using Satellite.Models;

namespace Satellite.Services;

/// <summary>
/// Checks NVIDIA and AMD's own servers for newer graphics and chipset drivers (Intel comes from the catalog, see CatalogDrivers)
/// (usually newer than what Windows Update offers), and installs them with the
/// vendor's official installer.
/// </summary>
public static class VendorDrivers
{
    private const string UserAgent = "SatelliteDriverUpdater/0.2 (+open source)";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return c;
    }

    /// <summary>Runs every vendor check that applies to this PC. Returns warnings for checks that failed.</summary>
    public static async Task<List<Tx>> CheckAsync(List<DriverDevice> devices)
    {
        var warnings = new List<Tx>();

        foreach (var gpu in devices.Where(d => d.Class.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (HasVendor(gpu, "10DE")) await CheckNvidiaAsync(gpu);
                else if (HasVendor(gpu, "1002")) await CheckRadeonAsync(gpu);
            }
            catch (Exception ex)
            {
                ErrorLog.Write("Couldn't check " + gpu.Name, ex);
                warnings.Add(Tx.Of("Couldn't check {0}: {1}", gpu.Name, ex.Message));
            }
        }

        try
        {
            var chipset = await CheckAmdChipsetAsync(devices);
            if (chipset is not null) devices.Add(chipset);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Couldn't check AMD chipset drivers", ex);
            warnings.Add(Tx.Of("Couldn't check AMD chipset drivers: {0}", ex.Message));
        }

        return warnings;
    }

    private static bool HasVendor(DriverDevice d, string ven) =>
        d.HardwareIds.Any(h => h.Contains("VEN_" + ven, StringComparison.OrdinalIgnoreCase));

    private static void Offer(DriverDevice d, DriverUpdate u)
    {
        // A vendor driver replaces a Windows Update offer for the same device: it's the newer, official build.
        d.Update = u;
        if (d.State != DeviceState.Missing) d.State = DeviceState.Outdated;
    }

    // ================================================================== NVIDIA

    /// <summary>
    /// NVIDIA's latest driver for GPUs in another PC's hardware file (offline scan): its Windows build and laptop or desktop.
    /// AMD isn't looked up here: its checks read what's installed on this PC.
    /// </summary>
    public static async Task<List<Tx>> CheckNvidiaForAsync(List<DriverDevice> devices, int windowsBuild, bool laptop)
    {
        var warnings = new List<Tx>();
        foreach (var gpu in devices.Where(IsNvidia))
        {
            try { await CheckNvidiaAsync(gpu, windowsBuild, laptop); }
            catch (Exception ex)
            {
                ErrorLog.Write("Couldn't check " + gpu.Name, ex);
                warnings.Add(Tx.Of("Couldn't check {0}: {1}", gpu.Name, ex.Message));
            }
        }
        return warnings;
    }

    private static async Task CheckNvidiaAsync(DriverDevice gpu, int? windowsBuild = null, bool? laptop = null)
    {
        var devId = Regex.Match(string.Join(" ", gpu.HardwareIds), @"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase).Groups[1].Value;
        if (devId.Length == 0) return;

        var query = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["dIDa"] = new[] { devId.ToUpperInvariant() + "_10DE" },
            ["osC"] = "10.0",
            ["osB"] = (windowsBuild ?? Environment.OSVersion.Version.Build).ToString(),
            ["is6"] = "1",
            ["lg"] = "1033",
            ["iLp"] = (laptop ?? IsLaptop()) ? "1" : "0",
            ["prvMd"] = "0",
            ["gcV"] = "",
            ["gIsB"] = "0",
            ["dch"] = "1",
            ["upCRD"] = "0",
            ["isCRD"] = "0",
        });
        var url = "https://gfwsl.geforce.com/nvidia_web_services/controller.gfeclientcontent.NG.php/" +
                  "com.nvidia.services.GFEClientContent_NG.getDispDrvrByDevid/" + Uri.EscapeDataString(query);

        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var root = doc.RootElement;
        if (!root.TryGetProperty("DriverAttributes", out var a) || a.ValueKind != JsonValueKind.Object) return;

        var latest = Str(a, "Version");
        if (latest is null) return;
        var installed = NvidiaVersion(gpu.DriverVersion);
        if (installed is not null && Compare(installed, latest) >= 0) return;

        var download = Str(a, "DownloadURLAdmin") ?? Str(a, "DownloadURL");
        if (download is null) return;

        DateTime? date = DateTime.TryParse(Str(a, "ReleaseDateTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal, out var dt) ? dt.Date : null;

        Offer(gpu, new DriverUpdate
        {
            Title = $"{Str(a, "Name") ?? "NVIDIA driver"} {latest}",
            HardwareId = gpu.HardwareIds.FirstOrDefault() ?? gpu.DeviceId,
            Kind = UpdateKind.Nvidia,
            Source = "NVIDIA",
            Version = latest,
            InstalledVersion = installed,
            Date = date,
            DownloadUrl = download,
            SizeBytes = await ContentLengthAsync(download, null),
            InstallArgs = "-s -noreboot",   // NVIDIA's silent install switches
            DetailsUrl = Str(a, "DetailsURL"),
        });
    }

    /// <summary>
    /// Every Game Ready driver NVIDIA still lists for this GPU, newest first (their manual driver search).
    /// The card's name is looked up in NVIDIA's product list to get the product IDs that search needs.
    /// </summary>
    public static async Task<List<DriverUpdate>> NvidiaVersionsAsync(DriverDevice gpu, int max = 80)
    {
        var list = new List<DriverUpdate>();
        var product = await NvidiaProductAsync(gpu);
        if (product is null) return list;

        var url = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
                  $"?func=DriverManualLookup&psid={product.Value.Psid}&pfid={product.Value.Pfid}&osID=57&languageCode=1033" +
                  $"&isWHQL=1&dch=1&sort1=0&numberOfResults={max}";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        if (!doc.RootElement.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in ids.EnumerateArray())
        {
            if (!item.TryGetProperty("downloadInfo", out var i)) continue;
            var version = Str(i, "Version");
            var download = Str(i, "DownloadURL");
            if (version is null || download is null) continue;
            // Only NVIDIA's own download server, over HTTPS.
            if (!Uri.TryCreate(download, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps ||
                !u.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase)) continue;
            DateTime? date = DateTime.TryParseExact(Str(i, "ReleaseDateTime"), "ddd MMM dd, yyyy", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var d) ? d : null;
            list.Add(new DriverUpdate
            {
                Title = $"{Uri.UnescapeDataString(Str(i, "Name") ?? "NVIDIA driver")} {version}",
                HardwareId = gpu.HardwareIds.FirstOrDefault() ?? gpu.DeviceId,
                Kind = UpdateKind.Nvidia,
                Source = "NVIDIA",
                Version = version,
                InstalledVersion = NvidiaVersion(gpu.DriverVersion),
                Date = date,
                DownloadUrl = download,
                SizeBytes = ParseSize(Str(i, "DownloadURLFileSize")),
                InstallArgs = "-s -noreboot",
                DetailsUrl = Str(i, "DetailsURL"),
                Downgrade = true,
            });
        }
        return list;
    }

    private static readonly Dictionary<string, (string Psid, string Pfid)?> NvidiaProducts = new();

    /// <summary>NVIDIA's product IDs for this card, from its product list (looked up once per run).</summary>
    private static async Task<(string Psid, string Pfid)?> NvidiaProductAsync(DriverDevice gpu)
    {
        lock (NvidiaProducts)
            if (NvidiaProducts.TryGetValue(gpu.Name, out var known)) return known;
        var xml = await Http.GetStringAsync("https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3");
        static string Plain(string n) => Regex.Replace(n, @"^NVIDIA\s+", "", RegexOptions.IgnoreCase).Trim();
        var want = Plain(gpu.Name);
        var laptop = IsLaptop();
        (string Psid, string Pfid)? product = null;
        foreach (var v in System.Xml.Linq.XDocument.Parse(xml).Descendants("LookupValue"))
        {
            var name = Plain((string?)v.Element("Name") ?? "");
            var psid = (string?)v.Attribute("ParentID");
            var pfid = (string?)v.Element("Value");
            if (psid is null || pfid is null) continue;
            var exact = name.Equals(want, StringComparison.OrdinalIgnoreCase);
            var asLaptop = laptop && name.Equals(want + " Laptop GPU", StringComparison.OrdinalIgnoreCase);
            if (asLaptop || (exact && product is null)) product = (psid, pfid);
            if (asLaptop) break;
        }
        lock (NvidiaProducts) NvidiaProducts[gpu.Name] = product;
        return product;
    }

    /// <summary>"1.04 GB" / "990.85 MB" → bytes.</summary>
    private static decimal ParseSize(string? text)
    {
        var m = Regex.Match(text ?? "", @"([\d.]+)\s*(GB|MB|KB)", RegexOptions.IgnoreCase);
        if (!m.Success || !decimal.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        return n * m.Groups[2].Value.ToUpperInvariant() switch { "GB" => 1_073_741_824m, "MB" => 1_048_576m, _ => 1024m };
    }

    public static bool IsNvidia(DriverDevice d) => d.Class.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase) && HasVendor(d, "10DE");

    /// <summary>Windows driver version 32.0.16.1088 → NVIDIA version 610.88.</summary>
    public static string? NvidiaVersion(string? windowsVersion)
    {
        if (string.IsNullOrEmpty(windowsVersion)) return null;
        var parts = windowsVersion.Split('.');
        if (parts.Length < 4) return null;
        var digits = (parts[2] + parts[3]).PadLeft(5, '0');
        digits = digits[^5..];
        return $"{int.Parse(digits[..3])}.{digits[3..]}";
    }

    public static bool IsLaptop()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ChassisTypes FROM Win32_SystemEnclosure");
            foreach (ManagementObject o in s.Get())
                using (o)
                    if (o["ChassisTypes"] is ushort[] types && types.Any(t => t is 8 or 9 or 10 or 14 or 30 or 31 or 32))
                        return true;
        }
        catch { }
        return false;
    }

    // ================================================================== AMD Radeon

    private const string AmdReferer = "https://www.amd.com/";

    private static async Task CheckRadeonAsync(DriverDevice gpu)
    {
        var m = Regex.Match(string.Join(" ", gpu.HardwareIds), @"DEV_([0-9A-F]{4}).*?REV_([0-9A-F]{2})", RegexOptions.IgnoreCase);
        if (!m.Success) return;
        var sku = $"{m.Groups[1].Value}-{m.Groups[2].Value}".ToUpperInvariant();

        // The same manifest AMD Software: Adrenalin Edition uses to check for updates.
        using var manifest = JsonDocument.Parse(await Http.GetStringAsync("https://drivers.amd.com/drivers/installer/json/version.json"));
        string[] channels = { "Consumer_Whql_Win10", "Consumer_Maintenance_Win10", "Consumer_Legacy_Win10" };

        foreach (var channel in channels)
        {
            if (!manifest.RootElement.TryGetProperty(channel, out var ch)) continue;
            var detailsUrl = Str(ch, "url");
            if (detailsUrl is null) continue;

            using var details = JsonDocument.Parse(await Http.GetStringAsync(detailsUrl));
            var builds = details.RootElement.ValueKind == JsonValueKind.Array
                ? details.RootElement.EnumerateArray().ToList()
                : new List<JsonElement> { details.RootElement };

            foreach (var b in builds)
            {
                if (!b.TryGetProperty("skus", out var skus) ||
                    !skus.EnumerateArray().Any(s => string.Equals(s.GetString(), sku, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var latestExternal = Str(b, "externalbuildversion");        // e.g. 26.11.2
                var latestInternal = Str(b, "internalbuildversion")?.Split('-')[0]; // e.g. 26.20.29.02
                var (installedInternal, installedExternal) = RadeonInstalled(gpu.DeviceId);

                var upToDate =
                    (installedInternal is not null && latestInternal is not null && Compare(installedInternal, latestInternal) >= 0) ||
                    (installedInternal is null && installedExternal is not null && latestExternal is not null && Compare(installedExternal, latestExternal) >= 0);
                if (upToDate) return;

                var download = Str(b, "fullbuild");
                if (download is null) return;
                DateTime? date = DateTime.TryParse(Str(b, "releasedate"), CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var rd) ? rd : null;
                decimal sizeMb = decimal.TryParse(Str(b, "fullbuildfilesize"), NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) ? mb : 0;

                Offer(gpu, new DriverUpdate
                {
                    Title = $"AMD Software: Adrenalin Edition {latestExternal}",
                    HardwareId = gpu.HardwareIds.FirstOrDefault() ?? gpu.DeviceId,
                    Kind = UpdateKind.AmdRadeon,
                    Source = "AMD",
                    Version = latestExternal,
                    InstalledVersion = installedExternal ?? installedInternal,
                    Date = date,
                    DownloadUrl = download,
                    Referer = AmdReferer,
                    SizeBytes = sizeMb * 1_048_576m,
                    Interactive = true,
                    DetailsUrl = Str(b, "releasenotes"),
                });
                return;
            }
        }
    }

    /// <summary>Reads AMD's version values from the display adapter's driver registry key.</summary>
    private static (string? Internal, string? External) RadeonInstalled(string deviceId)
    {
        try
        {
            using var enumKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + deviceId);
            if (enumKey?.GetValue("Driver") is not string driverKey) return (null, null);
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverKey);
            var release = (cls?.GetValue("ReleaseVersion") as string)?.Split('-')[0];
            var software = cls?.GetValue("RadeonSoftwareVersion") as string;
            return (release, software);
        }
        catch { return (null, null); }
    }

    // ================================================================== AMD chipset

    private const string ChipsetPage = "https://www.amd.com/en/support/downloads/drivers.html/chipsets/am5/x670e.html";

    private static async Task<DriverDevice?> CheckAmdChipsetAsync(List<DriverDevice> devices)
    {
        // Only on AMD Ryzen desktops/laptops: AMD (VEN_1022) system devices present.
        var amdSystem = devices.Any(d => d.Class.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase) &&
                                         d.HardwareIds.Any(h => h.Contains("VEN_1022", StringComparison.OrdinalIgnoreCase)));
        if (!amdSystem) return null;

        var html = await Http.GetStringAsync(ChipsetPage);
        var file = Regex.Match(html, @"https://drivers\.amd\.com/drivers/amd_chipset_software_([0-9.]+)\.exe", RegexOptions.IgnoreCase);
        if (!file.Success) return null;
        var latest = file.Groups[1].Value;

        var text = Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ");
        DateTime? date = null;
        var dm = Regex.Match(text, @"Revision Number\s*" + Regex.Escape(latest) + @".{0,80}?Release Date\s*(\d{4}-\d{2}-\d{2})");
        if (dm.Success) date = DateTime.ParseExact(dm.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        var installed = InstalledProgramVersion("AMD Chipset Software");
        if (installed is not null && Compare(installed, latest) >= 0) return null;

        var device = new DriverDevice
        {
            DeviceId = "SATELLITE\\AMD_CHIPSET",
            Name = "AMD Chipset Software",
            Class = "SYSTEM",
            Manufacturer = "Advanced Micro Devices",
            DriverVersion = installed,
            State = installed is null ? DeviceState.Missing : DeviceState.UpToDate,
        };
        Offer(device, new DriverUpdate
        {
            Title = $"AMD Chipset Software {latest}",
            HardwareId = "AMD_CHIPSET",
            Kind = UpdateKind.AmdChipset,
            Source = "AMD",
            Version = latest,
            InstalledVersion = installed,
            Date = date,
            DownloadUrl = file.Value,
            Referer = AmdReferer,
            SizeBytes = Regex.Match(text, @"File Size\s*([\d.]+)\s*MB") is { Success: true } sz &&
                        decimal.TryParse(sz.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mbs)
                ? mbs * 1_048_576m
                : await ContentLengthAsync(file.Value, AmdReferer),
            Interactive = true,
            DetailsUrl = ChipsetPage,
        });
        return device;
    }

    private static string? InstalledProgramVersion(string displayName)
    {
        string[] roots =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };
        foreach (var root in roots)
        {
            using var key = Registry.LocalMachine.OpenSubKey(root);
            if (key is null) continue;
            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                if (string.Equals(sub?.GetValue("DisplayName") as string, displayName, StringComparison.OrdinalIgnoreCase))
                    return sub!.GetValue("DisplayVersion") as string;
            }
        }
        return null;
    }

    // ================================================================== install

    public static string DownloadFolder => Path.Combine(SystemSafety.DataFolder, "Downloads");

    /// <summary>Downloads the vendor installer and runs it. Reports progress text.</summary>
    /// <param name="nvidiaMode">"full" (NVIDIA's default package), "driver" (display driver + HD Audio only)
    /// or "choose" (open NVIDIA's installer so the user picks the components).</param>
    public static async Task<InstallResult> InstallAsync(DriverUpdate update, string deviceId, IProgress<Tx> progress,
        string nvidiaMode = "full")
    {
        var nvidia = update.Kind == UpdateKind.Nvidia;
        var interactive = update.Interactive || (nvidia && nvidiaMode == "choose");
        // NVIDIA's package passes these to its setup: -s silent, then the components to install.
        var args = interactive ? ""
            : nvidia && nvidiaMode == "driver" ? "-s -noreboot Display.Driver HDAudio.Driver"
            : update.InstallArgs ?? "";
        // From an offline driver folder the installer is already here; otherwise download it.
        var local = update.LocalFile is not null;
        if (!local && update.DownloadUrl is null) return new(false, false, Tx.Of("No download link."));
        var path = update.LocalFile ?? Path.Combine(DownloadFolder, FileName(update));

        try
        {
            if (!local) await DownloadAsync(update, path, progress);

            if (!await Task.Run(() => IsSignedInstaller(update, path)))
                return new(false, false, Tx.Of("Download isn't signed by the vendor. Not installed."));

            progress.Report(interactive ? Tx.Of("Follow the installer…") : Tx.Of("Installing…"));
            using var p = Process.Start(new ProcessStartInfo(path, args)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path)!,
            })!;
            await p.WaitForExitAsync();
            var reboot = p.ExitCode == 3010;
            if (p.ExitCode is not (0 or 3010) && !interactive)
                return new(false, false, Tx.Of("Installer exited with code {0}.", p.ExitCode));

            // Trust what's actually installed now, not the installer's exit code.
            progress.Report(Tx.Of("Verifying…"));
            var now = await Task.Run(() => InstalledVersionNow(update, deviceId));
            if (now is not null && update.Version is not null && (update.Downgrade ? Compare(now, update.Version) == 0 : Compare(now, update.Version) >= 0))
                return new(true, reboot, update.Downgrade ? Tx.Of("Now on {0} ✓", now)
                    : reboot ? Tx.Of("Updated to {0} — restart needed", now) : Tx.Of("Updated to {0} ✓", now));
            if (now is null)
                return new(true, true, Tx.Of("Installed — restart to finish"));
            return new(false, false, Tx.Of("Still on {0}. Installer cancelled?", now));
        }
        catch (Exception ex)
        {
            ErrorLog.Write("NVIDIA/AMD install: " + update.Title, ex);
            return new(false, false, Tx.Raw(ex.Message));
        }
        finally
        {
            try { if (!local && File.Exists(path)) File.Delete(path); } catch { /* installer may still hold it */ }
        }
    }

    /// <summary>The installer's own file name, from its download link.</summary>
    public static string FileName(DriverUpdate update) => Path.GetFileName(new Uri(update.DownloadUrl!).LocalPath);

    /// <summary>NVIDIA's and AMD's installers must be signed by that company.</summary>
    public static bool IsSignedInstaller(DriverUpdate update, string path) =>
        SignedBy(path, update.Kind == UpdateKind.Nvidia ? "NVIDIA Corporation" : "Advanced Micro Devices");

    /// <summary>Downloads the vendor installer to <paramref name="path"/>, reporting progress.</summary>
    public static async Task DownloadAsync(DriverUpdate update, string path, IProgress<Tx> progress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var req = new HttpRequestMessage(HttpMethod.Get, update.DownloadUrl);
        if (update.Referer is not null) req.Headers.Referrer = new Uri(update.Referer);
        using var dl = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        dl.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        using var resp = await dl.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;

        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = File.Create(path);
        var buffer = new byte[1 << 20];
        long done = 0;
        int read, lastPct = -1;
        while ((read = await src.ReadAsync(buffer)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read));
            done += read;
            var pct = total > 0 ? (int)(done * 100 / total) : -1;
            if (pct != lastPct) { lastPct = pct; progress.Report(pct >= 0 ? Tx.Of("Downloading {0}%", pct) : Tx.Of("Downloading…")); }
        }
    }

    /// <summary>Re-reads the installed vendor version after an install.</summary>
    private static string? InstalledVersionNow(DriverUpdate update, string deviceId)
    {
        switch (update.Kind)
        {
            case UpdateKind.AmdChipset:
                return InstalledProgramVersion("AMD Chipset Software");
            case UpdateKind.AmdRadeon:
                var (i, e) = RadeonInstalled(deviceId);
                return e ?? i;
            case UpdateKind.Nvidia:
                try
                {
                    var id = deviceId.Replace("\\", "\\\\").Replace("'", "\\'");
                    using var s = new ManagementObjectSearcher($"SELECT DriverVersion FROM Win32_PnPSignedDriver WHERE DeviceID = '{id}'");
                    foreach (ManagementObject o in s.Get())
                        using (o) return NvidiaVersion(o["DriverVersion"] as string);
                }
                catch { }
                return null;
            default:
                return null;
        }
    }

    /// <summary>True when the file has a valid Authenticode signature whose signer (CN) is one of the expected names.</summary>
    public static bool SignedBy(string path, params string[] signers)
    {
        try
        {
            var lit = path.Replace("'", "''");
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -Command \"$s = Get-AuthenticodeSignature -LiteralPath '{lit}'; " +
                "if ($s.Status -eq 'Valid') { $s.SignerCertificate.Subject } else { 'INVALID' }\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var subject = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(60_000);
            return signers.Any(v => subject.Contains("CN=" + v + ",", StringComparison.OrdinalIgnoreCase) ||
                                    subject.EndsWith("CN=" + v, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    // ================================================================== helpers

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    /// <summary>Compares dotted versions numerically ("7.12.04.858" &lt; "8.11.26.148").</summary>
    public static int Compare(string a, string b)
    {
        var pa = a.Split('.', '-');
        var pb = b.Split('.', '-');
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            long x = i < pa.Length && long.TryParse(pa[i], out var vx) ? vx : 0;
            long y = i < pb.Length && long.TryParse(pb[i], out var vy) ? vy : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private static async Task<decimal> ContentLengthAsync(string url, string? referer)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            if (referer is not null) req.Headers.Referrer = new Uri(referer);
            using var resp = await Http.SendAsync(req);
            return resp.Content.Headers.ContentLength ?? 0;
        }
        catch { return 0; }
    }
}
