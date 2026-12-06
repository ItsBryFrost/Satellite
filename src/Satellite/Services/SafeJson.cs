using System.IO;
using System.Text.Json;

namespace Satellite.Services;

/// <summary>
/// Saves a small JSON file so that a crash or power cut can't wipe it. The new text goes to "file.tmp" and is flushed
/// to disk, then swapped in; the version it replaces stays as "file.bak". Loading falls back to that copy when the
/// file is missing or damaged.
/// </summary>
public static class SafeJson
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly object Gate = new();

    /// <summary>The saved value, else the one saved before it, else null.</summary>
    public static T? Load<T>(string path) where T : class => Read<T>(path) ?? Read<T>(path + ".bak");

    /// <summary>Throws when the file can't be written; what was saved before is then still there.</summary>
    public static void Save<T>(string path, T value) where T : class
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Indented);
            var temp = path + ".tmp";
            Retry(() =>
            {
                using var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            });

            // A damaged file must not replace the good backup, so only a readable one becomes the new backup.
            var keepOld = Read<T>(path) is not null;
            Retry(() =>
            {
                if (keepOld && File.Exists(path)) File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
                else File.Move(temp, path, overwrite: true);
            });
        }
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            byte[] bytes = [];
            Retry(() => bytes = File.ReadAllBytes(path));
            // Older versions and text editors may leave a byte order mark, which the JSON reader refuses.
            ReadOnlySpan<byte> json = bytes;
            if (json.StartsWith("﻿"u8)) json = json[3..];
            return JsonSerializer.Deserialize<T>(json);
        }
        catch { return null; } // damaged or unreadable
    }

    /// <summary>Antivirus, backup tools or a second Satellite can hold the file for a moment.</summary>
    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (attempt < 5 && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(40);
            }
        }
    }
}
