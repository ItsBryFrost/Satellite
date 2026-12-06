using Satellite.Infrastructure;

namespace Satellite.Models;

public enum DeviceState { UpToDate, Outdated, Missing, Queued, Updating, Updated, Failed }

public enum UpdateKind { WindowsUpdate, Nvidia, AmdRadeon, AmdChipset, Catalog }

/// <summary>A newer driver offered for a device.</summary>
public sealed class DriverUpdate
{
    public required string Title { get; init; }
    public required string HardwareId { get; init; }
    public DateTime? Date { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    public decimal SizeBytes { get; init; }
    public string Source { get; init; } = "Windows Update";
    public UpdateKind Kind { get; init; } = UpdateKind.WindowsUpdate;

    /// <summary>Vendor version shown to the user (e.g. "621.47"); null for Windows Update.</summary>
    public string? Version { get; init; }
    /// <summary>Installed vendor version (e.g. "610.88"), when known.</summary>
    public string? InstalledVersion { get; init; }

    // Vendor installer download
    public string? DownloadUrl { get; init; }
    public string? Referer { get; init; }
    public string? InstallArgs { get; init; }
    /// <summary>True when the vendor installer is shown to the user instead of running silently.</summary>
    public bool Interactive { get; init; }
    public string? DetailsUrl { get; init; }

    /// <summary>Microsoft Update Catalog update ID, for catalog drivers.</summary>
    public string? CatalogId { get; init; }

    /// <summary>An older (or other) version the user picked: install it even though Windows ranks the current one higher,
    /// and only call it done when exactly this version is installed.</summary>
    public bool Downgrade { get; init; }

    /// <summary>The driver file is already on this PC (an offline driver folder): install it instead of downloading.</summary>
    public string? LocalFile { get; init; }

    /// <summary>The live Windows Update COM object (IUpdate) used to install.</summary>
    public object? ComUpdate { get; init; }

    public string DateText => Date?.ToString("yyyy-MM-dd") ?? "—";
    /// <summary>Identifies this offer across scans, for the ignore list.</summary>
    public string Identity => $"{Kind}|{Version ?? Title}|{DateText}";
    public string NewText => Version ?? DateText;
    public string SizeText => SizeBytes switch
    {
        <= 0 => "",
        >= 1_000_000_000 => $"{SizeBytes / 1_073_741_824m:0.0} GB",
        >= 1_048_576 => $"{SizeBytes / 1_048_576m:0} MB",
        _ => $"{Math.Max(1, SizeBytes / 1024m):0} KB",
    };
    private string ShortSource => Kind == UpdateKind.Catalog ? "Microsoft" : Source;
    public string SourceText => string.IsNullOrEmpty(SizeText) ? Loc.T("via {0}", ShortSource) : Loc.T("via {0}", ShortSource) + "  ·  " + SizeText;
}

/// <summary>A hardware device and its installed driver.</summary>
public sealed class DriverDevice : ObservableObject
{
    public required string DeviceId { get; init; }
    public required string Name { get; init; }
    public string Class { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public string? DriverVersion { get; init; }
    public DateTime? DriverDate { get; init; }
    public string? DriverProvider { get; init; }
    public string? InfName { get; init; }
    public int ErrorCode { get; set; }
    public IReadOnlyList<string> HardwareIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CompatibleIds { get; init; } = Array.Empty<string>();

    private DriverUpdate? _update;
    public DriverUpdate? Update
    {
        get => _update;
        set
        {
            if (!SetProperty(ref _update, value)) return;
            OnPropertyChanged(nameof(NewDateText));
            OnPropertyChanged(nameof(CurrentText));
        }
    }

    /// <summary>What "Current" shows: vendor version when the update is versioned, else the driver date.</summary>
    public string CurrentText => Update?.Version is not null
        ? Update.InstalledVersion ?? Loc.T("Not installed")
        : CurrentDateText;

    private DeviceState _state = DeviceState.UpToDate;
    public DeviceState State
    {
        get => _state;
        set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(CanUpdate));
            OnPropertyChanged(nameof(ShowStatus));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private Tx? _message;
    public Tx? Message
    {
        get => _message;
        set { if (SetProperty(ref _message, value)) OnPropertyChanged(nameof(StatusText)); }
    }

    public bool CanUpdate => State is DeviceState.Outdated or DeviceState.Missing or DeviceState.Failed;

    private Tx? _skipReason;
    /// <summary>Why Satellite leaves this device alone (e.g. the user disabled it), shown instead of the green check.</summary>
    public Tx? SkipReason
    {
        get => _skipReason;
        set
        {
            if (!SetProperty(ref _skipReason, value)) return;
            OnPropertyChanged(nameof(IsSkipped));
            OnPropertyChanged(nameof(SkipText));
        }
    }
    public bool IsSkipped => SkipReason is not null;
    /// <summary>The user put this update on the ignore list.</summary>
    public bool IsIgnored
    {
        get => _isIgnored;
        set
        {
            if (!SetProperty(ref _isIgnored, value)) return;
            OnPropertyChanged(nameof(BlockGlyph));
            OnPropertyChanged(nameof(BlockTip));
        }
    }
    private bool _isIgnored;
    /// <summary>Lock to block every update for the device; unlock to take it off the ignore list.</summary>
    public string BlockGlyph => IsIgnored ? "" : "";
    public string BlockTip => IsIgnored ? Loc.T("Get updates again") : Loc.T("Never update this device");
    /// <summary>Outdated or Missing: the state to go back to when the user stops ignoring it.</summary>
    public DeviceState OfferState { get; set; } = DeviceState.Outdated;
    public string SkipText => SkipReason?.ToString() ?? "";
    public bool ShowStatus => !CanUpdate;

    public string StatusText => State switch
    {
        DeviceState.Queued => Loc.T("Waiting…"),
        DeviceState.Updating => Message?.ToString() ?? Loc.T("Updating…"),
        DeviceState.Updated => Message?.ToString() ?? Loc.T("Updated ✓"),
        DeviceState.Failed => Loc.T("Failed"),
        _ => "",
    };

    public string CurrentDateText => DriverDate?.ToString("yyyy-MM-dd") ?? Loc.T("No driver");
    public string NewDateText => Update?.NewText ?? "—";
    public string VersionText => string.IsNullOrEmpty(DriverVersion) ? "" : "v" + DriverVersion;
    public string ClassDisplay => Loc.T(DeviceClasses.Display(Class));
    public string Icon => DeviceClasses.Icon(Class);
    public string Subtitle => string.IsNullOrWhiteSpace(Manufacturer) ? ClassDisplay : $"{ClassDisplay}  ·  {Manufacturer}";

    // ----- identical devices (32 "AMD Processor" rows, 16 PCIe ports…) are shown as one row.

    /// <summary>Other devices folded into this row: same name, hardware ID, driver and offer. Empty for a single device.</summary>
    public List<DriverDevice> Twins { get; } = new();
    public bool IsGroup => Twins.Count > 0;
    /// <summary>How many devices this row stands for.</summary>
    public int Count => 1 + Twins.Count;
    /// <summary>This device and its twins.</summary>
    public IEnumerable<DriverDevice> Members => Twins.Prepend(this);
    public string CountText => IsGroup ? "  ×" + Count : "";
    public string NameTip => IsGroup ? Name + "\n" + Loc.T("{0} identical devices", Count) : Name;
    public string IdTip => IsGroup ? Loc.T("{0} identical devices", Count) : DeviceId;

    /// <summary>
    /// Devices that may share a row: everything the row shows is the same. A row with an update also needs the same
    /// hardware ID, so one install fits every device in it. Up-to-date rows may hold different hardware with the same
    /// name and driver (nine "HID-compliant vendor-defined device", several "Disk drive").
    /// </summary>
    public string TwinKey => string.Join("\u001f", Name, Class, Update is null ? "" : HardwareIds.FirstOrDefault() ?? DeviceId,
        DriverVersion, DriverProvider, InfName, DriverDate?.ToString("yyyy-MM-dd"), Update?.Identity, State, IsIgnored,
        SkipReason?.English, ErrorCode);

    private string FirstId => HardwareIds.FirstOrDefault() ?? DeviceId;
    /// <summary>The row holds different hardware: Other versions would only fit one of them, so it's offered per device in Tools.</summary>
    public bool IsMixed => Twins.Any(t => !string.Equals(t.FirstId, FirstId, StringComparison.OrdinalIgnoreCase));
    public bool CanPickVersion => !IsMixed;

    /// <summary>Re-reads every text after a language switch.</summary>
    public void RefreshText() => OnPropertyChanged(string.Empty);
}

/// <summary>Friendly names and Segoe Fluent icon glyphs for Windows device classes.</summary>
public static class DeviceClasses
{
    private static readonly Dictionary<string, (string Name, string Glyph)> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DISPLAY"] = ("Graphics card", ""),
        ["MONITOR"] = ("Monitor", ""),
        ["NET"] = ("Network adapter", ""),
        ["MEDIA"] = ("Sound, video & game", ""),
        ["USB"] = ("USB controller", ""),
        ["USBDEVICE"] = ("USB device", ""),
        ["BLUETOOTH"] = ("Bluetooth", ""),
        ["KEYBOARD"] = ("Keyboard", ""),
        ["MOUSE"] = ("Mouse & pointing", ""),
        ["HIDCLASS"] = ("Human interface device", ""),
        ["DISKDRIVE"] = ("Disk drive", ""),
        ["HDC"] = ("Storage controller", ""),
        ["SCSIADAPTER"] = ("Storage controller", ""),
        ["PROCESSOR"] = ("Processor", ""),
        ["SYSTEM"] = ("System device", ""),
        ["CAMERA"] = ("Camera", ""),
        ["IMAGE"] = ("Imaging device", ""),
        ["PRINTER"] = ("Printer", ""),
        ["BATTERY"] = ("Battery", ""),
        ["BIOMETRIC"] = ("Biometric", ""),
        ["SECURITYDEVICES"] = ("Security device", ""),
        ["SENSOR"] = ("Sensor", ""),
        ["FIRMWARE"] = ("Firmware", ""),
        ["SMARTCARDREADER"] = ("Smart card reader", ""),
        ["PORTS"] = ("Ports", ""),
        ["MTD"] = ("Memory device", ""),
    };

    public static string Display(string cls) =>
        Map.TryGetValue(cls, out var v) ? v.Name :
        string.IsNullOrWhiteSpace(cls) ? "Other device" :
        char.ToUpper(cls[0]) + cls[1..].ToLowerInvariant();

    public static string Icon(string cls) => Map.TryGetValue(cls, out var v) ? v.Glyph : "";
}
