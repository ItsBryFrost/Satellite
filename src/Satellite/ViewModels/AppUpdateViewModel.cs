using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Satellite.Infrastructure;
using Satellite.Services;

namespace Satellite.ViewModels;

/// <summary>
/// Drives the "new version" card in the sidebar: checks GitHub shortly after launch, every few hours,
/// and when the window comes back after a while; one click downloads, swaps and restarts Satellite.
/// </summary>
public sealed class AppUpdateViewModel : ObservableObject
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan RecheckOnFocus = TimeSpan.FromMinutes(15);

    private readonly DispatcherTimer _timer = new();
    private readonly string? _fakeVersion;
    private DateTime _lastCheck = DateTime.MinValue;
    private AppRelease? _release;
    private string? _dismissed;
    private readonly bool _autoInstall;

    public AppUpdateViewModel(string? fakeVersion = null, bool justUpdated = false, bool autoInstall = false)
    {
        _fakeVersion = fakeVersion;
        _autoInstall = autoInstall;
        UpdateCommand = new AsyncRelayCommand(_ => InstallAsync(), _ => _release is not null && !Busy);
        LaterCommand = new RelayCommand(_ => { _dismissed = _release?.Version; IsVisible = false; });

        _timer.Interval = FirstCheck;
        _timer.Tick += async (_, _) => { _timer.Interval = CheckEvery; await CheckAsync(); };

        if (justUpdated)
        {
            // Started by an update: say so for a few seconds.
            Title = "Mission updated!";
            Detail = $"You're now on Satellite {AppUpdater.CurrentVersion}.";
            ShowButtons = false;
            IsVisible = true;
            var hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            hide.Tick += (_, _) => { hide.Stop(); if (_release is null) IsVisible = false; };
            hide.Start();
        }
    }

    public void Start() => _timer.Start();

    /// <summary>Call when the window is activated: re-checks if the last check is old.</summary>
    public void OnActivated()
    {
        if (_lastCheck != DateTime.MinValue && DateTime.Now - _lastCheck > RecheckOnFocus && !Busy) _ = CheckAsync();
    }

    public ICommand UpdateCommand { get; }
    public ICommand LaterCommand { get; }

    private bool _visible;
    public bool IsVisible { get => _visible; private set => SetProperty(ref _visible, value); }

    private string _title = "New version ready";
    public string Title { get => _title; private set => SetProperty(ref _title, value); }

    private string _detail = "";
    public string Detail { get => _detail; private set => SetProperty(ref _detail, value); }

    private bool _showButtons = true;
    public bool ShowButtons { get => _showButtons; private set => SetProperty(ref _showButtons, value); }

    private bool _busy;
    public bool Busy
    {
        get => _busy;
        private set { if (SetProperty(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private int _progress;
    public int Progress { get => _progress; private set => SetProperty(ref _progress, value); }

    private async Task CheckAsync()
    {
        _lastCheck = DateTime.Now;
        AppRelease? found;
        try
        {
            found = _fakeVersion is not null
                ? new AppRelease(_fakeVersion, "https://github.com/" + AppUpdater.Repo + "/releases/latest", 0, null,
                    "https://github.com/" + AppUpdater.Repo + "/releases/latest", null)
                : await AppUpdater.CheckAsync();
        }
        catch
        {
            return; // offline or GitHub unreachable: try again later, quietly
        }

        if (found is null || found.Version == _dismissed) return;
        _release = found;
        Title = "New version ready";
        Detail = $"Satellite {found.Version} is ready for launch. You have {AppUpdater.CurrentVersion}.";
        ShowButtons = true;
        IsVisible = true;
        CommandManager.InvalidateRequerySuggested();
        if (_autoInstall) await InstallAsync();
    }

    private async Task InstallAsync()
    {
        if (_release is null) return;
        Busy = true;
        Progress = 0;
        Detail = "Downloading…";
        var progress = new Progress<int>(p => { Progress = p; Detail = $"Downloading {p}%"; });

        if (_fakeVersion is not null)
        {
            for (var p = 0; p <= 100; p += 10) { ((IProgress<int>)progress).Report(p); await Task.Delay(150); }
            Detail = "Demo: nothing was installed.";
            Busy = false;
            return;
        }

        var error = await AppUpdater.InstallAsync(_release, progress);
        if (error is null)
        {
            Detail = "Restarting…";
            Application.Current.Shutdown();
            return;
        }
        Detail = error;
        Busy = false;
    }
}
