using System.Windows;
using System.Windows.Threading;
using Satellite.Services;
using Satellite.ViewModels;
using Forms = System.Windows.Forms;

namespace Satellite.Infrastructure;

/// <summary>
/// The notification-area icon and automatic checks. While Satellite runs in the background, closing the window hides
/// it; the icon reopens it. A timer runs a scan when one is due and shows a notification when it finds updates.
/// Nothing ever installs from here.
/// </summary>
public sealed class TrayHost : IDisposable
{
    private readonly MainWindow _window;
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _timer;
    private Forms.NotifyIcon? _icon;
    private bool _quitting;
    private bool _checking;

    public TrayHost(MainWindow window, MainViewModel vm)
    {
        _window = window;
        _vm = vm;
        window.Closing += OnClosing;
        Loc.Changed += () => { if (_icon is not null) _icon.ContextMenuStrip = Menu(); };

        // Check every 15 minutes whether a scan is due; the first look waits a little, since sign-in is busy enough.
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _timer.Tick += async (_, _) => { _timer.Interval = TimeSpan.FromMinutes(15); await CheckAsync(); };
        _timer.Start();
        Refresh();
    }

    /// <summary>Applies the settings: start-with-Windows entry and icon.</summary>
    public void Refresh()
    {
        Background.SyncStartup(_vm.Settings);
        if (_vm.Settings.RunsInBackground) ShowIcon();
        else if (_window.IsVisible) HideIcon();
    }

    public void ShowWindow()
    {
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        // Windows may refuse to bring a background process forward; a brief Topmost makes it come up.
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    private void ShowIcon()
    {
        if (_icon is not null) return;
        _icon = new Forms.NotifyIcon { Icon = LoadIcon(), Text = "Satellite", ContextMenuStrip = Menu(), Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
        _icon.BalloonTipClicked += (_, _) => ShowWindow();
    }

    private void HideIcon()
    {
        if (_icon is null) return;
        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Satellite.ico"));
            if (res is not null)
                using (var s = res.Stream) return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
        }
        catch { /* fall back to the exe's icon */ }
        return System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application;
    }

    private Forms.ContextMenuStrip Menu()
    {
        var m = new Forms.ContextMenuStrip();
        m.Items.Add(Loc.T("Open Satellite"), null, (_, _) => ShowWindow()).Font = new System.Drawing.Font(m.Font, System.Drawing.FontStyle.Bold);
        m.Items.Add(Loc.T("Scan now"), null, (_, _) =>
        {
            ShowWindow();
            if (_vm.Scan.ScanCommand.CanExecute(null)) _vm.Scan.ScanCommand.Execute(null);
        });
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add(Loc.T("Quit Satellite"), null, (_, _) => Quit());
        return m;
    }

    private void Quit()
    {
        _quitting = true;
        HideIcon();
        Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_quitting || !_vm.Settings.RunsInBackground) return;
        e.Cancel = true;
        _window.Hide();
        ShowIcon();
        if (_vm.Settings.TrayHintShown) return;
        _vm.Settings.TrayHintShown = true;
        _vm.Settings.Save();
        Notify(Loc.T("Satellite is still running"),
            Loc.T("It waits in the notification area to check for driver updates. Right-click the icon to quit."));
    }

    private void Notify(string title, string text)
    {
        ShowIcon();
        _icon!.ShowBalloonTip(10_000, title, text, Forms.ToolTipIcon.None);
    }

    /// <summary>Runs an automatic scan when one is due, and tells the user about updates they haven't heard of yet.</summary>
    private async Task CheckAsync()
    {
        var s = _vm.Settings;
        if (_checking || _vm.Scan.IsBusy || !Background.IsDue(s.AutoScan, s.LastScan, DateTime.Now)) return;
        // Don't replace results the user is looking at; check once the window is closed or minimized.
        if (_window.IsVisible && _window.WindowState != WindowState.Minimized) return;

        _checking = true;
        try { await _vm.Scan.ScanAsync(); }
        catch (Exception ex) { ErrorLog.Write("Automatic check failed", ex); return; }
        finally { _checking = false; }

        var offered = _vm.Scan.Outdated.Where(d => d.CanUpdate && d.Update is not null).ToList();
        if (offered.Count == 0) return;
        var key = Background.NotifyKey(offered.SelectMany(d => d.Members).Select(d => d.DeviceId + "#" + d.Update!.Identity));
        if (key == s.LastNotified) return;
        s.LastNotified = key;
        s.Save();
        if (offered.Count == 1)
            Notify(Loc.T("1 driver update available"), Loc.T("{0}. Click to see it in Satellite. Nothing installs until you say so.", offered[0].Name));
        else
            Notify(Loc.T("{0} driver updates available", offered.Count), Loc.T("Click to see them in Satellite. Nothing installs until you say so."));
    }

    public void Dispose()
    {
        _timer.Stop();
        HideIcon();
    }
}
