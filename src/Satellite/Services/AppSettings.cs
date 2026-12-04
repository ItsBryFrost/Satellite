using System.IO;
using System.Text.Json;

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
