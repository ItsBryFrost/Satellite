using Microsoft.Win32;

namespace Satellite.Services;

/// <summary>
/// Per-device interrupt tuning that a driver update can reset: MSI mode (message-signaled interrupts)
/// and interrupt priority/affinity, as set by tools like MSI Utility or optimization playbooks.
/// Satellite saves these before an update and puts back any value the installer changed or removed.
/// It never adds tuning the user didn't have.
/// </summary>
public static class DeviceTuning
{
    private const string Msi = @"Interrupt Management\MessageSignaledInterruptProperties";
    private const string Affinity = @"Interrupt Management\Affinity Policy";

    private static readonly (string SubKey, string Value)[] Tracked =
    {
        (Msi, "MSISupported"),
        (Msi, "MessageNumberLimit"),
        (Affinity, "DevicePriority"),
        (Affinity, "DevicePolicy"),
        (Affinity, "AssignmentSetOverride"),
    };

    public sealed record Snapshot(string DeviceId, List<(string SubKey, string Value, object Data, RegistryValueKind Kind)> Values)
    {
        public bool IsEmpty => Values.Count == 0;
    }

    private static string ParamsPath(string deviceId) =>
        @"SYSTEM\CurrentControlSet\Enum\" + deviceId + @"\Device Parameters";

    /// <summary>Reads the device's current tuning. Empty when it has none (the normal case).</summary>
    public static Snapshot Capture(string deviceId)
    {
        var values = new List<(string, string, object, RegistryValueKind)>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(ParamsPath(deviceId));
            if (root is not null)
            {
                foreach (var (sub, name) in Tracked)
                {
                    using var key = root.OpenSubKey(sub);
                    if (key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is { } data)
                        values.Add((sub, name, data, key.GetValueKind(name)));
                }
            }
        }
        catch { /* unreadable: nothing to keep */ }
        return new Snapshot(deviceId, values);
    }

    /// <summary>Puts back any saved value the update changed or removed. Returns how many it restored.</summary>
    public static int Restore(Snapshot saved)
    {
        if (saved.IsEmpty) return 0;
        var restored = 0;
        foreach (var (sub, name, data, kind) in saved.Values)
        {
            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(ParamsPath(saved.DeviceId) + "\\" + sub, writable: true);
                var now = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (Same(now, data)) continue;
                key.SetValue(name, data, kind);
                restored++;
            }
            catch { /* no access: leave it */ }
        }
        return restored;
    }

    private static bool Same(object? a, object b) => a switch
    {
        null => false,
        byte[] x when b is byte[] y => x.AsSpan().SequenceEqual(y),
        _ => a.Equals(b),
    };
}
