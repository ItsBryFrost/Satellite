using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Satellite.Services;

public sealed class AppSettings
{
    public bool CreateRestorePoint { get; set; } = true;
    public bool BackupBeforeUpdate { get; set; } = true;
    public bool ShowUpToDateDevices { get; set; } = true;
    public bool CheckVendorDrivers { get; set; } = true;
    public bool CheckCatalog { get; set; } = true;
    public DateTime? LastScan { get; set; }
    /// <summary>"en", "pt" or "es"; null follows the Windows display language.</summary>
    public string? Language { get; set; }
    /// <summary>How NVIDIA drivers install: "auto", "full", "driver" (driver + HD Audio) or "choose" (NVIDIA's installer).</summary>
    public string NvidiaInstall { get; set; } = "auto";
    /// <summary>Updates the user chose to hide: one version of a driver, or every update for a device.</summary>
    public List<IgnoredUpdate> Ignored { get; set; } = new();

    /// <summary>Automatic checks: "off", "daily" or "weekly". When on, Satellite starts with Windows in the notification area.</summary>
    public string AutoScan { get; set; } = "off";

    /// <summary>Look: "system" (follow Windows), "light" or "dark".</summary>
    public string Theme { get; set; } = "system";
    /// <summary>Closing the window keeps Satellite in the notification area (always true while automatic checks are on).</summary>
    public bool KeepInTray { get; set; }
    /// <summary>The updates the last notification was about, so the same ones aren't announced again.</summary>
    public string? LastNotified { get; set; }
    /// <summary>The "still running in the notification area" tip was shown once.</summary>
    public bool TrayHintShown { get; set; }

    [JsonIgnore]
    public bool RunsInBackground => AutoScan is "daily" or "weekly" || KeepInTray;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Satellite", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* fall back to defaults */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* non-fatal */ }
    }
}

/// <summary>An ignore-list entry. Offer is null when every update for the device is ignored.</summary>
public sealed class IgnoredUpdate
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>DriverUpdate.Identity of the hidden offer, or null for "all updates".</summary>
    public string? Offer { get; set; }
    /// <summary>What the user saw, e.g. "621.47" or "2025-03-14".</summary>
    public string? OfferText { get; set; }
    public DateTime Since { get; set; } = DateTime.Now;
    /// <summary>Set when the user switched the device to a version of their choice and keeps it there: every update is hidden.</summary>
    public string? KeptVersion { get; set; }

    /// <summary>The other identical devices that were shown in the same row (one entry covers them all).</summary>
    public List<string>? Twins { get; set; }

    public bool IsFor(string deviceId) =>
        string.Equals(DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
        || (Twins?.Any(t => string.Equals(t, deviceId, StringComparison.OrdinalIgnoreCase)) ?? false);

    public bool Matches(string deviceId, string offer) => IsFor(deviceId) && (Offer is null || Offer == offer);
}
