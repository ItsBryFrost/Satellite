using System.Windows;
using Satellite.Infrastructure;
using Satellite.Services;
using Satellite.ViewModels;

namespace Satellite;

public partial class App : Application
{
    private const string InstanceName = @"Local\Satellite.ItsBryFrost";
    private static Mutex? _instance;
    private static EventWaitHandle? _showSignal;
    private TrayHost? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += (_, args) => ErrorLog.Write("Satellite crashed", args.ExceptionObject?.ToString() ?? "");
        TaskScheduler.UnobservedTaskException += (_, args) => ErrorLog.Write("Background error", args.Exception);

        // One Satellite at a time: opening it again brings up the one already running (often in the notification area).
        // Test runs don't take part; a restart (update, run as admin) waits for the old copy to exit.
        var testRun = e.Args.Any(a => a is "--screenshot" or "--report" or "--versions");
        var relaunch = e.Args.Any(a => a is "--updated" or "--install-update" or "--relaunch");
        if (!testRun && !ClaimInstance(relaunch))
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            ErrorLog.Write("Unexpected error", args.Exception);
            MessageBox.Show(args.Exception.Message + "\n\n" + Loc.T("The details are in the error log: Settings > Troubleshooting."), "Satellite", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var autoScan = e.Args.Contains("--scan", StringComparer.OrdinalIgnoreCase);
        var page = e.Args.SkipWhile(a => a != "--page").Skip(1).FirstOrDefault();
        var demo = e.Args.Contains("--demo", StringComparer.OrdinalIgnoreCase);
        // --fake-update 9.9.9 : show the new-version card for that version (nothing installs).
        var fakeUpdate = e.Args.SkipWhile(a => a != "--fake-update").Skip(1).FirstOrDefault();
        var justUpdated = e.Args.Contains("--updated", StringComparer.OrdinalIgnoreCase);
        Satellite.Services.AppUpdater.CleanUpOldVersion();

        var autoInstall = e.Args.Contains("--install-update", StringComparer.OrdinalIgnoreCase);
        // --lang pt : start in that language for this run (doesn't change the saved choice).
        var lang = e.Args.SkipWhile(a => a != "--lang").Skip(1).FirstOrDefault();
        // --custom-windows [name] : behave as on a customized Windows (careful mode), to preview it.
        var customIdx = Array.IndexOf(e.Args, "--custom-windows");
        if (customIdx >= 0)
        {
            var next = e.Args.ElementAtOrDefault(customIdx + 1);
            Satellite.Services.WindowsSetup.Forced = next is not null && !next.StartsWith("--") ? next : "";
        }
        // --offline-folder "path" : open an offline driver folder on the Scan page (after restarting as administrator).
        var offlineFolder = e.Args.SkipWhile(a => a != ScanViewModel.OfflineArg).Skip(1).FirstOrDefault();
        if (offlineFolder is not null) autoScan = false;
        // --theme light|dark : start in that look for this run (doesn't change the saved choice).
        var theme = e.Args.SkipWhile(a => a != "--theme").Skip(1).FirstOrDefault();
        var vm = new MainViewModel(autoScan || demo, demo, fakeUpdate, justUpdated, autoInstall, lang, theme);
        var window = new MainWindow(vm, page);
        if (!testRun) WindowPlace.Remember(window);
        window.Activated += (_, _) => vm.AppUpdate.OnActivated();
        // Started with Windows for automatic checks: stay in the notification area until the user opens it.
        var hidden = e.Args.Contains(Background.TrayArg) && vm.Settings.RunsInBackground && !testRun;
        if (!hidden) window.Show();
        if (offlineFolder is not null) _ = vm.OpenOfflineFolderAsync(offlineFolder);
        // --offline-find file.json : look up drivers for a hardware file in Tools (for testing; nothing downloads).
        var offlineFind = e.Args.SkipWhile(a => a != "--offline-find").Skip(1).FirstOrDefault();
        if (offlineFind is not null) _ = vm.Tools.FindDriversAsync(offlineFind);
        vm.AppUpdate.Start();
        if (!testRun)
        {
            _tray = new TrayHost(window, vm);
            vm.SettingsPage.BackgroundChanged += _tray.Refresh;
        }

        // --screenshot <file.png> : render the window to an image once it's idle, then exit (used for docs).
        // --report <file.txt>     : write the scan results as text once it's idle, then exit (for testing).
        var shot = e.Args.SkipWhile(a => a != "--screenshot").Skip(1).FirstOrDefault();
        var report = e.Args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault();
        // --tall : make the window very tall before the screenshot, to capture long lists.
        if (e.Args.Contains("--tall")) { window.MaxHeight = double.PositiveInfinity; window.Height = 2400; }
        if (shot is not null || report is not null) _ = CaptureAsync(window, vm, shot, report);

        // --versions "<device name>" <file.txt> : write every version each source finds for that device, then exit (for testing).
        var vi = Array.IndexOf(e.Args, "--versions");
        if (vi >= 0 && e.Args.Length > vi + 2) _ = VersionsDumpAsync(e.Args[vi + 1], e.Args[vi + 2]);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        base.OnExit(e);
    }

    /// <summary>True when this is the only Satellite running (or the running one can't be reached); false after asking it to show.</summary>
    private bool ClaimInstance(bool relaunch)
    {
        try
        {
            _instance = new Mutex(true, InstanceName, out var first);
            if (!first && relaunch)
            {
                try { first = _instance.WaitOne(TimeSpan.FromSeconds(20)); }
                catch (AbandonedMutexException) { first = true; }
            }
            if (!first)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(InstanceName + ".Show");
                    ev.Set();
                    return false;
                }
                catch { return true; } // e.g. the other one runs as administrator: open this one anyway
            }
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
            new Thread(() =>
            {
                while (_showSignal.WaitOne()) Dispatcher.BeginInvoke(() => _tray?.ShowWindow());
            }) { IsBackground = true, Name = "Satellite show signal" }.Start();
            return true;
        }
        catch { return true; }
    }

    private static async Task VersionsDumpAsync(string name, string file)
    {
        var lines = new List<string>();
        try
        {
            var d = (await Task.Run(Satellite.Services.DeviceScanner.Scan))
                .FirstOrDefault(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(x.DriverVersion));
            if (d is null) lines.Add("no device matches " + name);
            else
            {
                lines.Add($"{d.Name}  {d.DeviceId}  installed {d.DriverVersion}  shown {Satellite.Services.DriverVersions.Shown(d)}");
                lines.Add("hardware ids: " + string.Join(" ", d.HardwareIds));
                async Task Run(string label, Func<Task<List<Satellite.Services.VersionOption>>> f)
                {
                    var t = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        var list = await f();
                        lines.Add($"== {label}: {list.Count} in {t.ElapsedMilliseconds} ms");
                        foreach (var o in list)
                            lines.Add($"   {o.Version,-18} {o.Date:yyyy-MM-dd}  installed={o.Installed}  size={o.SizeBytes:0}  {o.InfPath ?? o.Download?.DownloadUrl ?? o.Download?.CatalogId}  match={o.MatchingId}");
                    }
                    catch (Exception ex) { lines.Add($"== {label}: FAILED {ex.Message}"); }
                }
                await Run("backups", () => Task.FromResult(Satellite.Services.DriverVersions.Backups(d)));
                await Run("this pc", () => Satellite.Services.DriverVersions.ThisPcAsync(d));
                await Run("catalog", () => Satellite.Services.DriverVersions.CatalogAsync(d));
                if (Satellite.Services.VendorDrivers.IsNvidia(d)) await Run("nvidia", () => Satellite.Services.DriverVersions.NvidiaAsync(d));
            }
        }
        catch (Exception ex) { lines.Add("FAILED " + ex); }
        System.IO.File.WriteAllLines(file, lines);
        Current.Shutdown();
    }

    private static async Task CaptureAsync(Window window, MainViewModel vm, string? path, string? report)
    {
        await Task.Delay(1500);
        while (vm.Scan.State == ScanState.Scanning || vm.Hardware.Loading || vm.Tools.OfflineBusy) await Task.Delay(500);
        for (var i = 0; i < 40 && !vm.AppUpdate.HasChecked; i++) await Task.Delay(500); // first update check (~5 s)
        await Task.Delay(1200);

        if (report is not null)
        {
            var lines = new List<string> { vm.Scan.DriverReportText() };
            await vm.Report.EnsureLoadedAsync();
            lines.Add("");
            lines.Add("---- report preview ----");
            lines.Add(vm.Report.Preview);
            lines.Add($"---- issue link: {vm.Report.IssueLink.Length} chars ----");
            System.IO.File.WriteAllLines(report, lines);
        }
        if (path is null) { Current.Shutdown(); return; }

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)(window.ActualWidth * dpi.DpiScaleX), (int)(window.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(window);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var fs = System.IO.File.Create(path)) enc.Save(fs);
        Current.Shutdown();
    }
}
