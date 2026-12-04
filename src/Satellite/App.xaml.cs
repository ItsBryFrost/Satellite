using System.Windows;
using Satellite.ViewModels;

namespace Satellite;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "Satellite", MessageBoxButton.OK, MessageBoxImage.Error);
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
        var vm = new MainViewModel(autoScan || demo, demo, fakeUpdate, justUpdated, autoInstall, lang);
        var window = new MainWindow(vm, page);
        window.Activated += (_, _) => vm.AppUpdate.OnActivated();
        window.Show();
        vm.AppUpdate.Start();

        // --screenshot <file.png> : render the window to an image once it's idle, then exit (used for docs).
        // --report <file.txt>     : write the scan results as text once it's idle, then exit (for testing).
        var shot = e.Args.SkipWhile(a => a != "--screenshot").Skip(1).FirstOrDefault();
        var report = e.Args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault();
        // --tall : make the window very tall before the screenshot, to capture long lists.
        if (e.Args.Contains("--tall")) { window.MaxHeight = double.PositiveInfinity; window.Height = 2400; }
        if (shot is not null || report is not null) _ = CaptureAsync(window, vm, shot, report);
    }

    private static async Task CaptureAsync(Window window, MainViewModel vm, string? path, string? report)
    {
        await Task.Delay(1500);
        while (vm.Scan.State == ScanState.Scanning || vm.Hardware.Loading) await Task.Delay(500);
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
