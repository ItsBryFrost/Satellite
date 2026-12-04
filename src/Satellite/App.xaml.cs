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
        var vm = new MainViewModel(autoScan || demo, demo, fakeUpdate, justUpdated, autoInstall);
        var window = new MainWindow(vm, page);
        window.Activated += (_, _) => vm.AppUpdate.OnActivated();
        window.Show();
        vm.AppUpdate.Start();

        // --screenshot <file.png> : render the window to an image once it's idle, then exit (used for docs).
        // --report <file.txt>     : write the scan results as text once it's idle, then exit (for testing).
        var shot = e.Args.SkipWhile(a => a != "--screenshot").Skip(1).FirstOrDefault();
        var report = e.Args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault();
        if (shot is not null || report is not null) _ = CaptureAsync(window, vm, shot, report);
    }

    private static async Task CaptureAsync(Window window, MainViewModel vm, string? path, string? report)
    {
        await Task.Delay(1500);
        while (vm.Scan.State == ScanState.Scanning || vm.Hardware.Loading) await Task.Delay(500);
        if (Environment.GetCommandLineArgs().Contains("--fake-update")) await Task.Delay(5500);
        await Task.Delay(1200);

        if (report is not null)
        {
            var lines = new List<string> { vm.Scan.Headline, vm.Scan.Summary, vm.Scan.Banner, "" };
            lines.AddRange(vm.Scan.Outdated.Select(d =>
                $"{d.Name} | {d.CurrentText} -> {d.NewDateText} | {d.Update?.SourceText} | {d.DeviceId}"));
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
