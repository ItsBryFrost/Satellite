using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Satellite.Services;

namespace Satellite.Infrastructure;

/// <summary>
/// Opens the window where it was last closed, at the same size, maximized or not. The position is in real screen
/// pixels and the size in WPF units, so monitors with different scaling work. If that monitor is gone, the window
/// opens centered as usual. Kept in its own file, so closing one Satellite never overwrites another one's settings.
/// </summary>
public sealed class WindowPlace
{
    public sealed record Saved(int Left, int Top, double Width, double Height, double Scale, bool Maximized);

    [StructLayout(LayoutKind.Sequential)]
    public record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Satellite", "window.json");

    private readonly Window _window;
    private readonly Saved? _saved;
    private IntPtr _hwnd;
    private Rect? _normal;      // last bounds while neither maximized nor minimized
    private double _scale = 1;  // and the scaling they were at
    private bool _maximized;

    private WindowPlace(Window window)
    {
        _window = window;
        _saved = SafeJson.Load<Saved>(FilePath);
        if (_saved is { } s && !(s.Width is > 0 and < 20000 && s.Height is > 0 and < 20000 && s.Scale is > 0 and <= 10)) _saved = null;
        window.SourceInitialized += (_, _) => Restore();
        window.LocationChanged += (_, _) => Track();
        window.SizeChanged += (_, _) => Track();
        window.StateChanged += (_, _) => Track();
        // Also raised when the window only hides to the notification area, and when Satellite or Windows shuts down.
        window.Closing += (_, _) => Save();
    }

    /// <summary>Call before the window is shown.</summary>
    public static void Remember(Window window) => _ = new WindowPlace(window);

    private void Restore()
    {
        _hwnd = new WindowInteropHelper(_window).Handle;
        if (_saved is { } s)
        {
            // Which monitor was it on? Its scaling turns the saved size back into pixels.
            var probe = new Rect(s.Left, s.Top, s.Left + (int)(s.Width * s.Scale), s.Top + (int)(s.Height * s.Scale));
            var monitor = MonitorFromRect(ref probe, 0);
            if (monitor != IntPtr.Zero && WorkArea(monitor) is { } work)
            {
                // Moving to a monitor with other scaling makes WPF resize the window, so go there first, then set the size.
                SetWindowPos(_hwnd, IntPtr.Zero, work.Left + 20, work.Top + 20, 0, 0, NoSize | NoZOrder | NoActivate);
                var scale = GetDpiForWindow(_hwnd) / 96.0;
                var r = Fit(s, scale, work);
                SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, NoZOrder | NoActivate);
                _normal = r;
                _scale = scale;
                if (s.Maximized) _window.WindowState = WindowState.Maximized;
                Track();
                return;
            }
        }
        Center();
        Track();
    }

    /// <summary>WPF centers with the main monitor's scaling, which is off (even partly outside) on a monitor with another one.</summary>
    private void Center()
    {
        if (WorkArea(MonitorFromWindow(_hwnd, 2)) is not { } work) return;
        var scale = GetDpiForWindow(_hwnd) / 96.0;
        int w = (int)Math.Min(_window.Width * scale, work.Width), h = (int)Math.Min(_window.Height * scale, work.Height);
        SetWindowPos(_hwnd, IntPtr.Zero, work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h, NoZOrder | NoActivate);
    }

    /// <summary>The window's pixels on a monitor: no bigger than its work area, with enough title bar on it to grab.</summary>
    public static Rect Fit(Saved s, double scale, Rect work)
    {
        var w = (int)Math.Min(Math.Round(s.Width * scale), work.Width);
        var h = (int)Math.Min(Math.Round(s.Height * scale), work.Height);
        var grab = (int)(200 * scale);
        var left = Math.Clamp(s.Left, work.Left - Math.Max(0, w - grab), work.Right - Math.Min(w, grab));
        var top = Math.Clamp(s.Top, work.Top, Math.Max(work.Top, work.Bottom - (int)(60 * scale)));
        return new Rect(left, top, left + w, top + h);
    }

    private void Track()
    {
        // Ask Windows, not WindowState: while maximizing, the move arrives before WPF updates WindowState.
        if (_hwnd == IntPtr.Zero || IsIconic(_hwnd)) return;
        _maximized = IsZoomed(_hwnd);
        if (_maximized || !GetWindowRect(_hwnd, out var r) || r.Width <= 0 || r.Height <= 0) return;
        _normal = r;
        _scale = GetDpiForWindow(_hwnd) / 96.0;
    }

    private void Save()
    {
        if (_hwnd == IntPtr.Zero || _normal is not { } r) return; // never shown
        Track();
        r = _normal.Value;
        var monitor = MonitorFromWindow(_hwnd, 2);
        if (_maximized && monitor != MonitorFromRect(ref r, 2) && WorkArea(monitor) is { } now)
        {
            // Maximized on another monitor than the one it was sized on: reopen on the one it's on now.
            r = new Rect(now.Left + 40, now.Top + 40, now.Left + 40 + r.Width, now.Top + 40 + r.Height);
        }
        var place = new Saved(r.Left, r.Top, Math.Round(r.Width / _scale, 1), Math.Round(r.Height / _scale, 1), _scale, _maximized);
        if (place == _saved) return;
        try { SafeJson.Save(FilePath, place); }
        catch (Exception ex) { ErrorLog.Write("Couldn't save the window position", ex); }
    }

    private static Rect? WorkArea(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(monitor, ref info) ? info.Work : null;
    }

    private const uint NoSize = 1, NoZOrder = 4, NoActivate = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
}
