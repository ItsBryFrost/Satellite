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
        ShowNotesCommand = new RelayCommand(_ => NotesOpen = true, _ => HasNotes);
        CloseNotesCommand = new RelayCommand(_ => NotesOpen = false);
        CheckNowCommand = new AsyncRelayCommand(_ => CheckAsync(manual: true), _ => !Checking && !Busy);

        Loc.Changed += () => OnPropertyChanged(string.Empty);
        _timer.Interval = FirstCheck;
        _timer.Tick += async (_, _) => { _timer.Interval = CheckEvery; await CheckAsync(); };

        if (justUpdated)
        {
            // Started by an update: say so for a few seconds.
            TitleTx = Tx.Of("Mission updated!");
            DetailTx = Tx.Of("You're now on Satellite {0}.", AppUpdater.CurrentVersion);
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
    public ICommand CheckNowCommand { get; }

    // ----- What's new
    public sealed record NoteItem(string Title, string Text);
    public sealed record NoteRow(string Version, string Date, List<NoteItem> Items);

    private List<ReleaseNote> _notes = new();
    public ICommand ShowNotesCommand { get; }
    public ICommand CloseNotesCommand { get; }
    public bool HasNotes => _notes.Count > 0;

    /// <summary>The notes in the current language, newest version first.</summary>
    public List<NoteRow> Notes => _notes.Select(n => new NoteRow(
        Loc.T("Version {0}", n.Version),
        n.Date?.ToString("d", Loc.Culture) ?? "",
        n.Changes.Select(c => new NoteItem(InLanguage(c.Title), InLanguage(c.Text))).ToList())).ToList();

    private static string InLanguage(Dictionary<string, string> t) =>
        t.TryGetValue(Loc.Current, out var s) || t.TryGetValue("en", out s) ? s : "";

    private bool _notesOpen;
    public bool NotesOpen { get => _notesOpen; set => SetProperty(ref _notesOpen, value); }

    /// <summary>True once the first check has finished (used by --screenshot).</summary>
    public bool HasChecked => _lastCheck != DateTime.MinValue && !Checking;

    public string VersionText => Loc.T("Version {0}", AppUpdater.CurrentVersion);

    private Tx _checkStatus = Tx.Of("Satellite checks for new versions on its own every few hours.");
    /// <summary>Result of the last check, shown in Settings.</summary>
    public string CheckStatus => _checkStatus.ToString();
    private Tx CheckStatusTx { set { _checkStatus = value; OnPropertyChanged(nameof(CheckStatus)); } }

    private bool _checking;
    public bool Checking
    {
        get => _checking;
        private set { if (SetProperty(ref _checking, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _visible;
    public bool IsVisible { get => _visible; private set => SetProperty(ref _visible, value); }

    private Tx _title = Tx.Of("New version ready");
    public string Title => _title.ToString();
    private Tx TitleTx { set { _title = value; OnPropertyChanged(nameof(Title)); } }

    private Tx _detail = Tx.Raw("");
    public string Detail => _detail.ToString();
    private Tx DetailTx { set { _detail = value; OnPropertyChanged(nameof(Detail)); } }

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

    private async Task CheckAsync(bool manual = false)
    {
        if (Checking) return;
        _lastCheck = DateTime.Now;
        AppRelease? found;
        Checking = true;
        if (manual) CheckStatusTx = Tx.Of("Checking for updates…");
        try
        {
            found = _fakeVersion is not null
                ? new AppRelease(_fakeVersion, "https://github.com/" + AppUpdater.Repo + "/releases/latest", 0, null,
                    "https://github.com/" + AppUpdater.Repo + "/releases/latest", null)
                : await AppUpdater.CheckAsync();
            // Fetched before the card shows, so it appears complete. --fake-update previews the real notes since 0.3.7.
            if (found is not null && (found.Version != _release?.Version || !HasNotes))
            {
                _notes = await AppUpdater.NotesAsync(found, _fakeVersion is null ? null : "0.3.7");
                OnPropertyChanged(nameof(Notes));
                OnPropertyChanged(nameof(HasNotes));
            }
        }
        catch (Exception ex)
        {
            // Background checks stay quiet when offline; a click says what happened.
            if (!manual) return;
            ErrorLog.Write("Couldn't check for a new Satellite version", ex);
            CheckStatusTx = Tx.Of("Couldn't reach GitHub. Check your internet connection and try again.");
            return;
        }
        finally
        {
            Checking = false;
        }

        if (found is null)
        {
            CheckStatusTx = Tx.Of("You're up to date. Last checked {0:t}.", DateTime.Now);
            return;
        }
        CheckStatusTx = Tx.Of("Satellite {0} is available. Use the card on the left to update.", found.Version);
        if (found.Version == _dismissed && !manual) return; // "Later" hides it until you ask again
        _release = found;
        TitleTx = Tx.Of("New version ready");
        DetailTx = Tx.Of("Satellite {0} is ready for launch. You have {1}.", found.Version, AppUpdater.CurrentVersion);
        ShowButtons = true;
        IsVisible = true;
        CommandManager.InvalidateRequerySuggested();
        if (_autoInstall) await InstallAsync();
    }

    private async Task InstallAsync()
    {
        if (_release is null) return;
        NotesOpen = false; // the card shows the progress
        Busy = true;
        Progress = 0;
        DetailTx = Tx.Of("Downloading…");
        var progress = new Progress<int>(p => { Progress = p; DetailTx = Tx.Of("Downloading {0}%", p); });

        if (_fakeVersion is not null)
        {
            for (var p = 0; p <= 100; p += 10) { ((IProgress<int>)progress).Report(p); await Task.Delay(150); }
            DetailTx = Tx.Of("Demo: nothing was installed.");
            Busy = false;
            return;
        }

        var error = await AppUpdater.InstallAsync(_release, progress);
        if (error is null)
        {
            DetailTx = Tx.Of("Restarting…");
            Application.Current.Shutdown();
            return;
        }
        DetailTx = error;
        Busy = false;
    }
}
