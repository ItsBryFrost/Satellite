using System.Management;

namespace Satellite.Services;

public sealed record HardwareItem(string Icon, string Label, string Value);

/// <summary>Reads a short hardware summary (CPU, GPU, RAM…) from WMI.</summary>
public static class HardwareInfo
{
    public static List<HardwareItem> Read()
    {
        var items = new List<HardwareItem>();

        void Add(string icon, string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) items.Add(new(icon, label, value.Trim()));
        }

        Add("", "Computer", Join(Query("Win32_ComputerSystem", "Manufacturer", "Model")));
        Add("", "Operating system", Join(Query("Win32_OperatingSystem", "Caption", "Version")));
        Add("", "Processor", string.Join("\n", QueryAll("Win32_Processor", "Name")));
        Add("", "Graphics", string.Join("\n", QueryAll("Win32_VideoController", "Name")));

        var ram = QueryAll("Win32_PhysicalMemory", "Capacity").Sum(v => double.TryParse(v, out var b) ? b : 0);
        if (ram > 0) Add("", "Memory", $"{ram / 1024 / 1024 / 1024:0.#} GB");

        Add("", "Motherboard", Join(Query("Win32_BaseBoard", "Manufacturer", "Product")));
        Add("", "BIOS", Join(Query("Win32_BIOS", "Manufacturer", "SMBIOSBIOSVersion")));

        var disks = new List<string>();
        foreach (var d in QueryRows("Win32_DiskDrive", "Model", "Size"))
        {
            var size = double.TryParse(d[1], out var b) ? $" ({b / 1e9:0} GB)" : "";
            disks.Add(d[0] + size);
        }
        Add("", "Storage", string.Join("\n", disks));
        Add("", "Network", string.Join("\n",
            QueryAll("Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE", "Name")));

        return items;
    }

    private static string Join(string[] parts) => string.Join("  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    private static string[] Query(string cls, params string[] props) =>
        QueryRows(cls, props).FirstOrDefault() ?? Array.Empty<string>();

    private static IEnumerable<string> QueryAll(string cls, string prop) =>
        QueryRows(cls, prop).Select(r => r[0]).Where(v => !string.IsNullOrWhiteSpace(v));

    private static List<string[]> QueryRows(string clsAndWhere, params string[] props)
    {
        var rows = new List<string[]>();
        try
        {
            var parts = clsAndWhere.Split(' ', 2);
            var wql = $"SELECT {string.Join(",", props)} FROM {parts[0]}" + (parts.Length > 1 ? " " + parts[1] : "");
            using var s = new ManagementObjectSearcher(wql);
            foreach (ManagementObject o in s.Get())
                using (o) rows.Add(props.Select(p => o[p]?.ToString() ?? "").ToArray());
        }
        catch { /* skip unavailable classes */ }
        return rows;
    }
}
