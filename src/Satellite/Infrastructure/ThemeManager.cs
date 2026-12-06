using System.Windows;
using Microsoft.Win32;

namespace Satellite.Infrastructure;

/// <summary>
/// Light or dark look. "system" follows the Windows setting (Settings > Personalization > Colors > app mode) and
/// switches when it changes; "light" and "dark" stay put. The colors live in Themes/Light.xaml and Themes/Dark.xaml,
/// and every brush is a DynamicResource, so swapping the dictionary restyles the open windows at once.
/// </summary>
public static class ThemeManager
{
    public const string System = "system", Light = "light", Dark = "dark";

    private static string _mode = System;
    private static bool _listening, _applied;

    /// <summary>The look on screen now: true when dark.</summary>
    public static bool IsDark { get; private set; }

    public static event Action? Changed;

    public static void Apply(string? mode)
    {
        _mode = mode is Light or Dark ? mode : System;
        if (_mode == System && !_listening)
        {
            // Follow Windows when the user switches app mode while Satellite is open.
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && _mode == System)
                    Application.Current?.Dispatcher.BeginInvoke(() => Set(WindowsIsDark()));
            };
            _listening = true;
        }
        Set(_mode == Dark || (_mode == System && WindowsIsDark()));
    }

    private static void Set(bool dark)
    {
        var dicts = Application.Current.Resources.MergedDictionaries;
        var palette = dicts.FirstOrDefault(d => d.Source?.OriginalString is { } s && (s.EndsWith("Light.xaml") || s.EndsWith("Dark.xaml")));
        if (_applied && IsDark == dark) return;
        _applied = true;
        var next = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/" + (dark ? "Dark.xaml" : "Light.xaml")) };
        if (palette is null) dicts.Insert(0, next);
        else dicts[dicts.IndexOf(palette)] = next;
        IsDark = dark;
        Changed?.Invoke();
    }

    /// <summary>Gives a window with a standard Windows title bar the dark (or light) title bar to match, now and on every switch.</summary>
    public static void FollowTitleBar(Window window)
    {
        void Apply()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var on = IsDark ? 1 : 0;
            try { DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); } catch { /* older Windows: keeps its title bar */ }
        }
        window.SourceInitialized += (_, _) => Apply();
        Changed += Apply;
        window.Closed += (_, _) => Changed -= Apply;
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Windows' app mode: AppsUseLightTheme = 0 means dark.</summary>
    public static bool WindowsIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }
}
