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
  - **Intel** (Arc, Iris Xe and UHD graphics, plus chipset and Management Engine drivers, from the Microsoft Update Catalog. On laptops and prebuilt PCs Satellite finds the build your PC maker published for your exact model)
- **Signature check.** NVIDIA and AMD installers must be signed by that company before they run, and the new version is verified after install.
- **Update or Update All.** Install a single driver or all of them at once.
- **Ignore list.** The menu next to Update hides a driver you don't want: **Skip this version** (a newer one still shows up) or **Always ignore this device**. To block a device before any update shows up (your graphics card, say), click the lock on its row in Up to date or in Tools > Install another version. Undo it in Settings > Ignored updates. This only stops Satellite; Windows Update keeps its own settings.
- **Automatic checks.** In Settings, pick **Every day** or **Every week**. Satellite then starts with Windows in the notification area, scans on schedule and shows a notification when it finds updates. It never installs anything by itself. **Keep Satellite in the notification area** keeps it running when you close the window, without automatic checks.
- **Offline scan.** For a PC without internet, in Tools > Offline scan: **1.** on that PC, save a hardware file. **2.** On a PC with internet, open the file; Satellite finds drivers for that hardware (Microsoft Update Catalog and NVIDIA) and downloads the ones you pick to a folder, such as a USB stick. **3.** Back on the first PC, pick that folder. Its drivers show up on the Scan page and install the usual way, with a restore point, backup and signature check. A file that changed since it was downloaded is left out.
- **Safety first:**
  - creates a **System Restore point** before updating
  - **backs up** the current driver (`pnputil /export-driver`) before replacing it
- **Roll back a driver.** Tools > Roll back a driver lists every driver Satellite backed up, with the version you have now. One click puts the old one back (it asks first, needs admin, and offers Restart now or later when needed).
- **Install any version.** Know an older (or newer) driver that works better? **Other versions** on a device (or Tools > Install another version) lists every version Satellite can find, from your backups, the drivers already on your PC, the Microsoft Update Catalog and NVIDIA's archive. Search for the exact number, pick it, and Satellite installs exactly that one. It can then keep the device on that version and hide newer updates until you undo it. Lists are fetched only when you open them, nothing is stored, and only the version you pick is downloaded.
- **Hardware Info.** CPU, GPU, RAM, motherboard, BIOS, storage and network at a glance.
- **Tools.** Restore point, driver backups, System Restore, Device Manager and more.
- **Updates itself.** When a new Satellite version is out, a card pops up in the sidebar; one click downloads it (checked against GitHub's SHA-256) and restarts. **What's new** on the card lists the changes in every version since yours, in your language.
- **Report a problem.** The Report tab turns a description into a GitHub issue with the Satellite version, Windows version, hardware and last scan attached, shown in full before anything is sent.
- **Light or dark.** Settings > Appearance: **Match Windows** (the default, follows your Windows app mode and switches with it), **Light** or **Dark**. Dark mode keeps Satellite's blue and lime on deep navy.
- **Three languages.** English, Português and Español, picked from the flag button in the sidebar (follows your Windows language the first time). Translations live in `src/Satellite/Assets/Lang/*.json`, keyed by the English text.
- **Driver report.** Settings > Troubleshooting saves or copies a text report of every driver, why each update was offered (missing, disabled, replaces a generic Microsoft driver, or a newer version), and how Windows is set up. Handy when a PC shows "way too many" updates.
- **Error log.** When something fails, the details go to `%APPDATA%\Satellite\errors.txt`. Open or clear it in Settings > Troubleshooting. It stays on your PC; nothing is sent.
- **Remembers its window.** Satellite opens where you left it, at the same size, also across monitors with different scaling.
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
| `--theme light\|dark` | Start in that look for this run (the saved choice is unchanged) |
| `--lang en\|pt\|es` | Start in a language for this run (the saved choice is unchanged) |
| `--screenshot file.png` | Render the window to a PNG once idle, then exit |
| `--report file.txt` | Write the driver report (and the Report tab preview) once idle, then exit |
| `--custom-windows [name]` | Behave as on a customized Windows (careful mode) to preview it |
| `--tall` | Make the window very tall before `--screenshot`, to capture long lists |
| `--fake-update 9.9.9` | Show the new-version card for a pretend release (nothing installs) |
| `--versions "device name" file.txt` | Write every version each source finds for that device, then exit |
| `--offline-folder "path"` | Open an offline driver folder on the Scan page |
| `--offline-find file.json` | Look up drivers for a hardware file in Tools (nothing downloads) |

## How it works

| Step | How |
|---|---|
| Scan | WMI `Win32_PnPSignedDriver` + `Win32_PnPEntity` (hardware & compatible IDs) |
| Find updates | Windows Update Agent COM API: `IsInstalled=0 and Type='Driver'`, matched by hardware ID |
| Restore point | WMI `SystemRestore.CreateRestorePoint` |
| Backup | `pnputil /export-driver`, plus a small `satellite-backup.json` naming the device and version |
| Roll back | `UpdateDriverForPlugAndPlayDevices` with the force flag, so Windows installs the backed-up (older) driver on that device |
| Other versions | Driver store (`pnputil /enum-devices /drivers`), Satellite backups, Microsoft Update Catalog search by hardware ID, NVIDIA's driver archive by GPU model. Forced installs only use IDs that name that exact hardware, never generic class IDs |
| Update Catalog | Searches catalog.update.microsoft.com by hardware ID, then only offers a driver whose catalog hardware-ID list contains the device's ID, whose version and date are newer, and that fits your Windows build |
| NVIDIA | NVIDIA's driver lookup service, by GPU device ID, OS and notebook/desktop |
| AMD | AMD's installer manifest (`drivers.amd.com/.../version.json`) for Radeon; the AMD support page for Chipset Software |
| Intel | Microsoft Update Catalog. Intel's download site refuses automated clients, so Satellite doesn't scrape it. Intel GPUs are searched by device and subsystem ID, so PC-maker builds (Dell, Lenovo…) only go to that maker's PCs |
| Identical devices | Devices with the same name and driver share one row (×N). A row with an update only groups the same hardware ID, so one install covers every device in it; the driver report still lists each device |
| Automatic checks | A per-user start-up entry (`HKCU\...\Run`, no admin, no scheduled task) starts Satellite with `--tray`. Every 15 minutes it checks whether a scan is due, runs it only while the window is closed or minimized, and announces each new set of updates once. Turning checks off removes the entry |
| Offline scan | The hardware file lists each device's hardware IDs, driver and the Windows build. Drivers for it come from the Update Catalog (with that build) and NVIDIA (Windows Update and AMD only check the PC they run on). The driver folder holds `satellite-drivers.json` with each file's SHA-256 and the devices it's for; files are signature-checked when downloaded and again before install |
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
- [x] Ignore list, driver rollback and install any driver version (0.3.3)
- [x] Intel graphics and chipset, through the Microsoft Update Catalog (0.3.4)
- [x] Group identical devices into one row (32 "AMD Processor" rows become one)
- [x] Block a device ahead of time (0.3.6)
- [x] Automatic checks and notification-area icon (0.3.7)
- [x] Offline scan

Respecting customized Windows (XOS, AtlasOS, ReviOS, "Lite" ISOs), done in 0.3.2:

- [x] Skip devices the user disabled, and hide device types whose service is off (printers when printing is disabled)
- [x] Show "Missing drivers" apart from updates, and leave them out of Update All
- [x] Keep the active power plan when a vendor installer changes it
- [x] Keep MSI mode and interrupt priority when a GPU or network driver is updated
- [x] Choose NVIDIA components (driver only, HD Audio, PhysX, NVIDIA App) instead of the full package
- [x] Detect customized Windows and switch to careful mode, with a notice
- [x] Never turn Windows services or policies back on
- [x] Ask "Restart now or later" when a driver needs a restart

## License

[GPL-3.0](LICENSE). You can use, study, change and share Satellite freely. Any version you distribute must stay open source under the same license.

*Satellite is an independent project and is not affiliated with any other driver-update software or hardware brand.*
