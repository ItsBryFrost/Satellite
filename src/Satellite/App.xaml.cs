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
        var vm = new MainViewModel(autoScan || demo, demo);
        var window = new MainWindow(vm, page);
        window.Show();

        // --screenshot <file.png> : render the window to an image once it's idle, then exit (used for docs).
        var shot = e.Args.SkipWhile(a => a != "--screenshot").Skip(1).FirstOrDefault();
        if (shot is not null) _ = CaptureAsync(window, vm, shot);
    }

    private static async Task CaptureAsync(Window window, MainViewModel vm, string path)
    {
        await Task.Delay(1500);
        while (vm.Scan.State == ScanState.Scanning || vm.Hardware.Loading) await Task.Delay(500);
        await Task.Delay(1200);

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
