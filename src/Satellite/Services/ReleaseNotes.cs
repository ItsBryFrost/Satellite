using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Satellite.Services;

/// <summary>What changed in one Satellite version. Texts are keyed by language code ("en", "pt", "es").</summary>
public sealed record ReleaseNote(string Version, DateTime? Date, List<ReleaseChange> Changes);
public sealed record ReleaseChange(Dictionary<string, string> Title, Dictionary<string, string> Text);

/// <summary>
/// The "What's new" list for an update: every version after the one installed, from the website's patch notes
/// (translated), or from the GitHub release text (English) when the website can't be reached or isn't updated yet.
/// </summary>
public static class ReleaseNotes
{
    private const string Url = "https://ogabrielkrl.github.io/Satellite/changelog.json";

    public static async Task<List<ReleaseNote>> ForUpdateAsync(HttpClient http, string current, string target, string? githubText)
    {
        var all = new List<ReleaseNote>();
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            all = Parse(await http.GetStringAsync(Url, stop.Token));
        }
        catch { /* the GitHub text below still works */ }
        return Pick(all, current, target, githubText);
    }

    public static List<ReleaseNote> Pick(List<ReleaseNote> all, string current, string target, string? githubText)
    {
        var list = all.Where(n => VendorDrivers.Compare(n.Version, current) > 0 && VendorDrivers.Compare(n.Version, target) <= 0).ToList();
        if (list.All(n => VendorDrivers.Compare(n.Version, target) != 0) && FromMarkdown(githubText) is { Length: > 0 } text)
            list.Add(new(target, null, new() { new(new(), new() { ["en"] = text }) }));
        list.Sort((a, b) => VendorDrivers.Compare(b.Version, a.Version));
        return list;
    }

    public static List<ReleaseNote> Parse(string json)
    {
        var list = new List<ReleaseNote>();
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (!e.TryGetProperty("version", out var v) || v.GetString() is not { Length: > 0 } version) continue;
            DateTime? date = e.TryGetProperty("date", out var d) && DateTime.TryParseExact(d.GetString(), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null;
            var changes = new List<ReleaseChange>();
            if (e.TryGetProperty("changes", out var cs))
                foreach (var c in cs.EnumerateArray()) changes.Add(new(Texts(c, "title"), Texts(c, "text")));
            if (changes.Count > 0) list.Add(new(version, date, changes));
        }
        return list;
    }

    private static Dictionary<string, string> Texts(JsonElement change, string name)
    {
        var texts = new Dictionary<string, string>();
        if (!change.TryGetProperty(name, out var t)) return texts;
        if (t.ValueKind == JsonValueKind.String) texts["en"] = t.GetString()!;
        else if (t.ValueKind == JsonValueKind.Object)
            foreach (var p in t.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) texts[p.Name] = p.Value.GetString()!;
        return texts;
    }

    /// <summary>The "What's new" part of a GitHub release as plain text.</summary>
    public static string FromMarkdown(string? body)
    {
        var text = new StringBuilder();
        foreach (var raw in (body ?? "").Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("## "))
            {
                if (line.Contains("Download", StringComparison.OrdinalIgnoreCase)) break;
                continue;
            }
            line = Regex.Replace(line, @"^#+\s*", "");
            line = Regex.Replace(line, @"^(\s*)[-*] ", "$1• ");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            text.AppendLine(line.Replace("**", "").Replace("`", ""));
        }
        return Regex.Replace(text.ToString().Replace("\r", ""), @"\n{3,}", "\n\n").Trim();
    }
}
