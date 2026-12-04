using System.Text;
using System.Windows;
using System.Windows.Input;
using Satellite.Infrastructure;
using Satellite.Models;
using Satellite.Services;

namespace Satellite.ViewModels;

/// <summary>
/// The Report page: someone describes a problem or idea, Satellite adds the details a fix needs
/// (version, Windows build, hardware, last scan) and opens a pre-filled GitHub issue to submit.
/// Nothing is sent by Satellite itself; the person sees everything and presses Submit on GitHub.
/// </summary>
public sealed class ReportViewModel : ObservableObject
{
    // GitHub refuses very long new-issue URLs; past this the full text goes to the clipboard instead.
    private const int MaxUrlLength = 7500;

    private readonly ScanViewModel _scan;
    private List<HardwareItem>? _hardware;

    public ReportViewModel(ScanViewModel scan)
    {
        _scan = scan;
        SendCommand = new RelayCommand(_ => Send(), _ => CanSend);
        CopyCommand = new RelayCommand(_ => Copy(), _ => CanSend);
        // Keep the scan part fresh: a scan can finish (or a driver can update) while this page is open.
        Loc.Changed += () =>
        {
            OnPropertyChanged(nameof(DetailsHint));
            OnPropertyChanged(nameof(ScanNote));
            OnPropertyChanged(nameof(Status));
        };
        _scan.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ScanViewModel.State) or nameof(ScanViewModel.Headline) or nameof(ScanViewModel.Banner))
            {
                OnPropertyChanged(nameof(HasScan));
                OnPropertyChanged(nameof(ScanNote));
                OnPropertyChanged(nameof(Preview));
            }
        };
    }

    public ICommand SendCommand { get; }
    public ICommand CopyCommand { get; }

    // ----- what kind of report
    private string _kind = "Bug";
    public bool IsBug { get => _kind == "Bug"; set { if (value) SetKind("Bug"); } }
    public bool IsDriver { get => _kind == "Driver"; set { if (value) SetKind("Driver"); } }
    public bool IsIdea { get => _kind == "Idea"; set { if (value) SetKind("Idea"); } }

    private void SetKind(string kind)
    {
        _kind = kind;
        OnPropertyChanged(nameof(IsBug));
        OnPropertyChanged(nameof(IsDriver));
        OnPropertyChanged(nameof(IsIdea));
        OnPropertyChanged(nameof(DetailsHint));
        Changed();
    }

    public string DetailsHint => Loc.T(_kind switch
    {
        "Driver" => "Which device? What did Satellite show, and what did you expect (a missing update, a wrong version, an install that failed)?",
        "Idea" => "What would you like Satellite to do?",
        _ => "What happened? What were you doing, and what did you expect instead?",
    });

    // ----- the person's words
    private string _title = "";
    public string Title { get => _title; set { if (SetProperty(ref _title, value)) Changed(); } }

    private string _details = "";
    public string Details { get => _details; set { if (SetProperty(ref _details, value)) Changed(); } }

    // ----- what Satellite adds
    private bool _includeSystem = true;
    public bool IncludeSystem { get => _includeSystem; set { if (SetProperty(ref _includeSystem, value)) Changed(); } }

    private bool _includeScan = true;
    public bool IncludeScan { get => _includeScan; set { if (SetProperty(ref _includeScan, value)) Changed(); } }

    public bool HasScan => _scan.State == ScanState.Results;
    public string ScanNote => HasScan
        ? Loc.T("Your last scan: {0}, and the driver versions involved.", _scan.Headline.TrimEnd('!'))
        : Loc.T("No scan yet. Run one first if the problem is about a driver.");

    public bool CanSend => Title.Trim().Length >= 4 && Details.Trim().Length >= 10;

    private Tx? _status;
    public string Status => _status?.ToString() ?? "";
    private void Say(Tx? text) { _status = text; OnPropertyChanged(nameof(Status)); }

    public string Preview => BuildBody();

    private void Changed()
    {
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(CanSend));
        Say(null);
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Loads the hardware summary the first time the page opens.</summary>
    public async Task EnsureLoadedAsync()
    {
        OnPropertyChanged(nameof(HasScan));
        OnPropertyChanged(nameof(ScanNote));
        if (_hardware is null)
        {
            try { _hardware = await Task.Run(HardwareInfo.Read); }
            catch { _hardware = new(); }
        }
        OnPropertyChanged(nameof(Preview));
    }

    // ----- building the issue

    private string KindLabel => _kind switch { "Driver" => "Driver", "Idea" => "Idea", _ => "Bug" };
    private string GitHubLabel => _kind switch { "Driver" => "driver", "Idea" => "enhancement", _ => "bug" };

    private string IssueTitle => $"[{KindLabel}] {Title.Trim()}";

    private string BuildBody(bool trimScan = false)
    {
        var b = new StringBuilder();
        b.AppendLine(_kind == "Idea" ? "### Idea" : "### What happened");
        b.AppendLine(string.IsNullOrWhiteSpace(Details) ? "_(describe it here)_" : Details.Trim());
        b.AppendLine();

        if (IncludeSystem)
        {
            b.AppendLine("### System");
            b.AppendLine($"- Satellite {AppUpdater.CurrentVersion} ({(SystemSafety.IsAdmin ? "administrator" : "standard mode")})");
            foreach (var label in new[] { "Operating system", "Computer", "Processor", "Graphics", "Motherboard", "Memory" })
            {
                var item = _hardware?.FirstOrDefault(h => h.Label == label);
                if (item is not null) b.AppendLine($"- {label}: {item.Value.Replace("\n", ", ")}");
            }
            if (_hardware is null) b.AppendLine($"- Windows build {Environment.OSVersion.Version.Build}");
            b.AppendLine();
        }

        if (IncludeScan && HasScan)
        {
            b.AppendLine("### Last scan");
            b.AppendLine($"- {_scan.HeadlineEnglish} · {_scan.SummaryEnglish}");
            if (!string.IsNullOrWhiteSpace(_scan.BannerEnglish)) b.AppendLine($"- Message: {_scan.BannerEnglish}");
            var rows = _scan.Outdated.Concat(_scan.Missing).ToList();
            // Failed and updated rows first: they're the ones a bug report is usually about.
            rows = rows.OrderBy(d => d.State switch { DeviceState.Failed => 0, DeviceState.Updated => 1, _ => 2 }).ToList();
            var shown = trimScan ? rows.Take(6).ToList() : rows;
            foreach (var d in shown)
            {
                var line = $"- {d.Name}: {CurrentEnglish(d)} → {d.NewDateText} ({d.Update?.Source ?? "?"})";
                if (d.State is DeviceState.Failed or DeviceState.Updated) line += $" — **{d.State}**: {d.Message?.English}";
                line += $"  \n  `{FirstId(d)}`";
                b.AppendLine(line);
            }
            if (shown.Count < rows.Count) b.AppendLine($"- …and {rows.Count - shown.Count} more (trimmed)");
            b.AppendLine();
        }

        b.Append("_Sent from Satellite's Report page._");
        return b.ToString();
    }

    private static string CurrentEnglish(DriverDevice d) => d.Update?.Version is not null
        ? d.Update.InstalledVersion ?? "not installed"
        : d.DriverDate?.ToString("yyyy-MM-dd") ?? "no driver";

    /// <summary>The device's hardware ID without the instance suffix (no serial numbers).</summary>
    private static string FirstId(DriverDevice d) => d.HardwareIds.FirstOrDefault() ?? d.DeviceId.Split('\\').Take(2).Aggregate((a, c) => a + "\\" + c);

    private string IssueUrl(string body) =>
        $"https://github.com/{AppUpdater.Repo}/issues/new" +
        $"?title={Uri.EscapeDataString(IssueTitle)}&labels={GitHubLabel}&body={Uri.EscapeDataString(body)}";

    /// <summary>The GitHub link Send would open (used by the --report test flag).</summary>
    public string IssueLink => IssueUrl(BuildBody());

    private void Send()
    {
        var body = BuildBody();
        var url = IssueUrl(body);
        if (url.Length > MaxUrlLength)
        {
            url = IssueUrl(BuildBody(trimScan: true));
            if (url.Length > MaxUrlLength)
            {
                // Still too long (a very long description): open a short issue and put everything on the clipboard.
                TryCopy(IssueTitle + "\n\n" + body);
                url = IssueUrl("_(Paste the report Satellite copied for you here: Ctrl+V)_");
                SystemSafety.Open(url);
                Say(Tx.Of("Your report is long, so it's on your clipboard. On GitHub, paste it with Ctrl+V, then press Submit new issue."));
                return;
            }
        }
        SystemSafety.Open(url);
        Say(Tx.Of("GitHub opened in your browser. Sign in if asked, check the text, then press Submit new issue. Thank you!"));
    }

    private void Copy()
    {
        Say(TryCopy(IssueTitle + "\n\n" + BuildBody())
            ? Tx.Of("Report copied. You can paste it anywhere, like a GitHub issue or a message.")
            : Tx.Of("Couldn't use the clipboard. Try again."));
    }

    private static bool TryCopy(string text)
    {
        for (var i = 0; i < 5; i++)
        {
            try { Clipboard.SetText(text); return true; }
            catch { Thread.Sleep(80); } // the clipboard can be briefly locked by another app
        }
        return false;
    }
}
