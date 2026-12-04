# 🛰️ Satellite Driver Updater

**Keep your PC in perfect orbit.** Satellite scans your Windows PC, finds outdated or missing drivers, and updates them in one click.

**100% free and open source.** No paywalls, no "Pro" tier, no ads, no speed limits, no data collection.

![Satellite home screen](docs/home.png)

## Features

- **One-click scan.** Lists every hardware device and its installed driver version and date.
- **Official drivers only.** Newer drivers come from three official sources:
  - **Windows Update** (Microsoft-signed drivers for almost every device)
  - **Microsoft Update Catalog** (WHQL drivers Windows Update doesn't push to your PC, like AMD GPIO, PCI and PSP drivers)
  - **NVIDIA** (latest GeForce Game Ready driver for your card)
  - **AMD** (AMD Software: Adrenalin Edition for Radeon, and AMD Chipset Software for Ryzen)
- **Signature check.** NVIDIA and AMD installers must be signed by that company before they run, and the new version is verified after install.
- **Update or Update All.** Install a single driver or all of them at once.
- **Safety first:**
  - creates a **System Restore point** before updating
  - **backs up** the current driver (`pnputil /export-driver`) before replacing it
- **Hardware Info.** CPU, GPU, RAM, motherboard, BIOS, storage and network at a glance.
- **Tools.** Restore point, driver backups, System Restore, Device Manager and more.
- **Updates itself.** When a new Satellite version is out, a card pops up in the sidebar; one click downloads it (checked against GitHub's SHA-256) and restarts.
- **Report a problem.** The Report tab turns a description into a GitHub issue with the Satellite version, Windows version, hardware and last scan attached, shown in full before anything is sent.
- **Three languages.** English, Português and Español, picked from the flag button in the sidebar (follows your Windows language the first time). Translations live in `src/Satellite/Assets/Lang/*.json`, keyed by the English text.
- **Driver report.** Settings > Troubleshooting saves or copies a text report of every driver, why each update was offered (missing, disabled, replaces a generic Microsoft driver, or a newer version), and how Windows is set up. Handy when a PC shows "way too many" updates.
- **Respects customized Windows.** On builds like XOS, AtlasOS, ReviOS or "Lite" ISOs, Satellite says so, skips devices you disabled, never turns services back on, puts back your power plan and MSI/interrupt settings after an install, and opens NVIDIA's installer so you pick the components. Devices with no driver are listed apart and left out of Update All.
- **Restart now or later.** When a driver needs a restart to start working, Satellite asks: **Restart now** (15-second countdown you can cancel) or **Restart later**. It never restarts on its own, and vendor installers run with their no-reboot switch.
- **Runs without admin.** Scanning works in standard mode; Satellite only asks for administrator rights when you install.

| Updates available | Hardware Info |
|---|---|
| ![Updates](docs/updates.png) | ![Hardware](docs/hardware.png) |

## Download

Get the latest `Satellite.exe` from the [website](https://itsbryfrost.github.io/Satellite/) or the [Releases](../../releases) page. It needs Windows 10 or 11 (64-bit).

## Build from source

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download) on Windows.

```powershell
git clone https://github.com/ItsBryFrost/Satellite.git
cd Satellite/src/Satellite
dotnet run
```

To make a single self-contained `.exe`:

```powershell
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

### Developer flags

| Flag | What it does |
|---|---|
| `--scan` | Start a scan on launch |
| `--demo` | Fake a few outdated drivers to preview the UI (nothing installs) |
| `--page hardware\|tools\|settings\|report\|about` | Open on a page |
| `--lang en\|pt\|es` | Start in a language for this run (the saved choice is unchanged) |
| `--screenshot file.png` | Render the window to a PNG once idle, then exit |
| `--report file.txt` | Write the driver report (and the Report tab preview) once idle, then exit |
| `--custom-windows [name]` | Behave as on a customized Windows (careful mode) to preview it |
| `--tall` | Make the window very tall before `--screenshot`, to capture long lists |
| `--fake-update 9.9.9` | Show the new-version card for a pretend release (nothing installs) |

## How it works

| Step | How |
|---|---|
| Scan | WMI `Win32_PnPSignedDriver` + `Win32_PnPEntity` (hardware & compatible IDs) |
| Find updates | Windows Update Agent COM API: `IsInstalled=0 and Type='Driver'`, matched by hardware ID |
| Restore point | WMI `SystemRestore.CreateRestorePoint` |
| Backup | `pnputil /export-driver` |
| Update Catalog | Searches catalog.update.microsoft.com by hardware ID, then only offers a driver whose catalog hardware-ID list contains the device's ID, whose version and date are newer, and that fits your Windows build |
| NVIDIA | NVIDIA's driver lookup service, by GPU device ID, OS and notebook/desktop |
| AMD | AMD's installer manifest (`drivers.amd.com/.../version.json`) for Radeon; the AMD support page for Chipset Software |
| Install | Windows Update Agent download + install; catalog `.cab` files are signature-checked and installed with `pnputil /add-driver /install`; vendor installers are downloaded, signature-checked, then run |

## Roadmap

Done:

- [x] Vendor sources: NVIDIA and AMD
- [x] Microsoft Update Catalog
- [x] Updates itself
- [x] Report tab
- [x] English, Português, Español
- [x] Driver report for troubleshooting
- [x] Customized Windows support and restart choice (0.3.2)

Respecting customized Windows (XOS, AtlasOS, ReviOS, "Lite" ISOs), done in 0.3.2:

- [x] Skip devices the user disabled, and hide device types whose service is off (printers when printing is disabled)
- [x] Show "Missing drivers" apart from updates, and leave them out of Update All
- [x] Keep the active power plan when a vendor installer changes it
- [x] Keep MSI mode and interrupt priority when a GPU or network driver is updated
- [x] Choose NVIDIA components (driver only, HD Audio, PhysX, NVIDIA App) instead of the full package
- [x] Detect customized Windows and switch to careful mode, with a notice
- [x] Never turn Windows services or policies back on
- [x] Ask "Restart now or later" when a driver needs a restart

Later:

- [ ] Ignore list (never offer a driver again)
- [ ] Driver rollback from Satellite backups
- [ ] Intel graphics and chipset
- [ ] Group identical devices (several "AMD GPIO Controller" rows)
- [ ] Scheduled scans and tray icon
- [ ] Offline scan

## License

[GPL-3.0](LICENSE). You can use, study, change and share Satellite freely. Any version you distribute must stay open source under the same license.

*Satellite is an independent project and is not affiliated with any other driver-update software or hardware brand.*
