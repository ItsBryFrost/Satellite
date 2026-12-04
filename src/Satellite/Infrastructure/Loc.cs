using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Markup;

namespace Satellite.Infrastructure;

/// <summary>
/// Translations. The English text is the key: Loc.T("Rescan") looks it up in Assets/Lang/{lang}.json
/// and falls back to English, so a missing translation never breaks anything.
/// To add a language: copy pt.json to xx.json, translate the values, and add it to <see cref="Languages"/>.
/// </summary>
public static class Loc
{
    public sealed record Language(string Code, string Name, string Short, string Culture);

    public static readonly IReadOnlyList<Language> Languages = new[]
    {
        new Language("en", "English", "EN", "en-US"),
        new Language("pt", "Português", "PT", "pt-BR"),
        new Language("es", "Español", "ES", "es-ES"),
    };

    private static readonly Dictionary<string, Dictionary<string, string>> Tables = new();
    private static Dictionary<string, string> _table = new();

    public static string Current { get; private set; } = "en";
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Raised after the language changes; everything showing text refreshes.</summary>
    public static event Action? Changed;

    /// <summary>The Windows display language, if Satellite speaks it; else English.</summary>
    public static string SystemDefault()
    {
        var two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return Languages.Any(l => l.Code == two) ? two : "en";
    }

    public static void Set(string? code)
    {
        var lang = Languages.FirstOrDefault(l => l.Code == code) ?? Languages[0];
        Current = lang.Code;
        Culture = CultureInfo.GetCultureInfo(lang.Culture);
        _table = lang.Code == "en" ? new() : Load(lang.Code);
        Binder.Instance.Bump();
        Changed?.Invoke();
    }

    private static Dictionary<string, string> Load(string code)
    {
        if (Tables.TryGetValue(code, out var t)) return t;
        t = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var s = typeof(Loc).Assembly.GetManifestResourceStream($"Satellite.Assets.Lang.{code}.json");
            if (s is not null)
                t = JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? t;
        }
        catch { /* a broken file means English, not a crash */ }
        return Tables[code] = t;
    }

    /// <summary>Translates <paramref name="english"/> and fills in {0}, {1}… with the culture's number/date formats.</summary>
    public static string T(string english, params object?[] args)
    {
        var text = _table.TryGetValue(english, out var tr) && !string.IsNullOrEmpty(tr) ? tr : english;
        if (args.Length == 0) return text;
        var shown = args.Select(a => a is Tx tx ? tx.ToString() : a).ToArray();
        try { return string.Format(Culture, text, shown); }
        catch (FormatException) { return string.Format(CultureInfo.InvariantCulture, english, shown); }
    }

    /// <summary>Something WPF bindings can watch: its Version changes on every language switch.</summary>
    public sealed class Binder : INotifyPropertyChanged
    {
        public static readonly Binder Instance = new();
        public int Version { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Bump()
        {
            Version++;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Version)));
        }
    }
}

/// <summary>
/// A piece of text kept as "English template + values", so it can be shown again in another language later.
/// Raw text (an error message from Windows, a device name) is shown as-is.
/// </summary>
public sealed class Tx
{
    private readonly string _text;
    private readonly object?[] _args;
    private readonly bool _raw;

    private Tx(string text, object?[] args, bool raw) { _text = text; _args = args; _raw = raw; }

    public static Tx Of(string english, params object?[] args) => new(english, args, false);
    public static Tx Raw(string text) => new(text, Array.Empty<object?>(), true);

    public override string ToString() => _raw ? _text : Loc.T(_text, _args);

    /// <summary>The English text (for bug reports, which stay in English).</summary>
    public string English => _raw || _args.Length == 0 ? _text : string.Format(CultureInfo.InvariantCulture, _text,
        _args.Select(a => a is Tx t ? t.English : a).ToArray());
}

/// <summary>An error whose message can be shown in any language.</summary>
public sealed class TxException(Tx text, Exception? inner = null) : Exception(text.English, inner)
{
    public Tx Text { get; } = text;
    public static Tx Of(Exception ex) => ex is TxException t ? t.Text : Tx.Raw(ex.Message);
}

/// <summary>XAML: Text="{l:T 'Rescan'}" — translated, and updates when the language changes.</summary>
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) => Key = key;
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider sp) =>
        new Binding(nameof(Loc.Binder.Version))
        {
            Source = Loc.Binder.Instance,
            Mode = BindingMode.OneWay,
            Converter = KeyConverter.Instance,
            ConverterParameter = Key,
        }.ProvideValue(sp);

    private sealed class KeyConverter : IValueConverter
    {
        public static readonly KeyConverter Instance = new();
        public object Convert(object value, Type t, object parameter, CultureInfo c) => Loc.T((string)parameter);
        public object ConvertBack(object value, Type t, object parameter, CultureInfo c) => throw new NotSupportedException();
    }
}

/// <summary>XAML: Text="{l:TB Title}" — binds to an English property and translates it (for list items).</summary>
public sealed class TBExtension : MarkupExtension
{
    public TBExtension() { }
    public TBExtension(string path) => Path = path;
    public string Path { get; set; } = "";

    public override object ProvideValue(IServiceProvider sp)
    {
        var mb = new MultiBinding { Converter = PathConverter.Instance, Mode = BindingMode.OneWay };
        mb.Bindings.Add(new Binding(Path) { Mode = BindingMode.OneWay });
        mb.Bindings.Add(new Binding(nameof(Loc.Binder.Version)) { Source = Loc.Binder.Instance, Mode = BindingMode.OneWay });
        return mb.ProvideValue(sp);
    }

    private sealed class PathConverter : IMultiValueConverter
    {
        public static readonly PathConverter Instance = new();
        public object Convert(object[] values, Type t, object parameter, CultureInfo c) =>
            values[0] is string s ? Loc.T(s) : values[0]?.ToString() ?? "";
        public object[] ConvertBack(object value, Type[] t, object parameter, CultureInfo c) => throw new NotSupportedException();
    }
}
