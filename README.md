<div align="center">

# WinPods

**AirPods on Windows, the way they work on a Mac**

Battery, wear detection, microphone awareness and noise control for AirPods Max (and other AirPods),
in a small tray app styled like Control Center.

[![Release](https://img.shields.io/github/v/release/Simpsi/winpods?include_prereleases&style=for-the-badge&label=Release&color=0A84FF&labelColor=1C1C1E)](https://github.com/Simpsi/winpods/releases)
[![Build](https://img.shields.io/github/actions/workflow/status/Simpsi/winpods/ci.yml?branch=main&style=for-the-badge&label=Build&labelColor=1C1C1E)](https://github.com/Simpsi/winpods/actions/workflows/ci.yml)
![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-F2F2F7?style=for-the-badge&labelColor=1C1C1E)
![.NET](https://img.shields.io/badge/.NET%2010-WPF-F2F2F7?style=for-the-badge&labelColor=1C1C1E&logo=dotnet&logoColor=F2F2F7)
![AirPods Max](https://img.shields.io/badge/Focus-AirPods%20Max-F2F2F7?style=for-the-badge&labelColor=1C1C1E)
![Languages](https://img.shields.io/badge/UI-English%20%7C%20Deutsch-F2F2F7?style=for-the-badge&labelColor=1C1C1E)
[![License](https://img.shields.io/badge/License-MIT-F2F2F7?style=for-the-badge&labelColor=1C1C1E)](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshot-dark.png">
  <img src="docs/screenshot.png" alt="WinPods flyout: AirPods Max at 76 %, Noise Cancellation on, Microsoft Teams using the microphone">
</picture>

<sub>The flyout in demo mode (<code>--demo</code>)</sub>

**[⬇ Download for Windows](https://github.com/Simpsi/winpods/releases)** · [Features](#features) · [Installation](#installation) · [Noise control](#noise-control-experimental) · [Build from source](#build-from-source)

</div>

---

## What is WinPods?

On Windows, AirPods are a plain Bluetooth headset: no battery level, no automatic pause when you take them off, no way
to switch noise cancellation. WinPods adds what macOS and iOS have built in. It sits in the notification area, reads
the status the AirPods broadcast over Bluetooth LE, and shows it in a flyout that looks like Control Center, with
settings that look like System Settings.

Everything runs on your PC: no account, no cloud, no telemetry. The only third-party library is
CommunityToolkit.Mvvm.

## Features

|  | Feature | What it does |
|---|---|---|
| 🔋 | **Battery** | Battery and charging status in the flyout and as a live bar in the tray icon · low-battery alert at a level you choose |
| 🎧 | **Wear detection** | Pauses media when you take the AirPods off and resumes when you put them back on (only what WinPods paused) |
| 🎙️ | **Microphone awareness** | Shows which app uses the mic (orange dot, like iOS) and why the sound just turned mono · **Keep high-quality audio** gives calls another mic, so music stays in stereo |
| 🔀 | **Auto-switch output** | Makes the AirPods the default speaker as soon as they connect |
| 🔇 | **Noise control** · *experimental* | Off, Noise Cancellation, Transparency (and Adaptive on models that have it) from the flyout or a global shortcut (<kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>N</kbd>) with an on-screen HUD · default mode when the AirPods connect · needs the [WinPods driver](#noise-control-experimental) |
| 🎨 | **Apple-style UI** | Control Center flyout and System Settings window, light, dark and High Contrast, Mica on Windows 11 |

Also included:

- **English and German**, following the Windows language
- **Launch at startup** in the notification area
- **Diagnostics export** for bug reports, with Bluetooth addresses and device names hidden by default
- Everything except noise control works **without a driver**

### Supported AirPods

WinPods is built for the **AirPods Max** (Lightning and USB-C). It also recognizes the other models from their
Bluetooth broadcast: AirPods (1st to 4th generation, AirPods 4 with ANC) and AirPods Pro (1st to 3rd generation),
with left, right and case battery for the earbuds.

## Installation

> [!NOTE]
> Requires Windows 10 version 2004 or later, or Windows 11 (x64).

1. Open the **[latest release](https://github.com/Simpsi/winpods/releases)** and download one of the two builds:

   | File | Size | Use it when |
   |---|---|---|
   | `WinPods-win-x64.zip` | ~7 MB | the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) is installed |
   | `WinPods-win-x64-standalone.zip` | ~75 MB | you don't want to install a runtime |

2. Extract the ZIP and start **`WinPods.exe`**. WinPods isn't code-signed, so SmartScreen may warn about an unknown
   publisher: *More info* → *Run anyway*.
3. The WinPods icon appears in the notification area (it may be hidden behind the **^** arrow). Click it to open the
   flyout.
4. Optional: *Settings* → *General* → **Launch at startup**.

Every push to `main` also builds both variants: *Actions* → latest *CI* run → *Artifacts*.

## Usage

- **Left-click** the tray icon to open the flyout, **right-click** for the menu (Open, Settings, Quit).
- <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>N</kbd> switches noise control from any app. Change it under *Settings* →
  *Noise Control* → *Keyboard shortcut*.

<details>
<summary><b>Command-line options</b></summary>
<br>

| Option | What it does |
|---|---|
| `--diagnose` | Saves a diagnostics report (addresses and device names hidden) and exits. Works while WinPods is running. |
| `--diagnose --no-redact` | Same, but the full report with Bluetooth addresses and device names |
| `--demo[=scenario]` | Fake AirPods Max without any hardware access, for screenshots and UI work. Scenarios: `connected` (default), `nodriver`, `secureboot`, `nopackage`, `disconnected`, `lowbattery` |

</details>

## Noise control (experimental)

Windows gives apps only RFCOMM to talk to Bluetooth devices. AirPods switch noise control over Apple's AAP protocol on
L2CAP (PSM `0x1001`), and that needs a kernel driver. WinPods comes with one, **WinPodsAap**, but it is test-signed
only.

> [!WARNING]
> The driver only loads in Windows **test mode**, and test mode requires **Secure Boot off**. In test mode Windows
> loads any test-signed driver, shows a "Test Mode" watermark, and some games' anti-cheat won't start. Use it on
> your own PC only. The driver has not been tested on real AirPods yet.

*Settings* → *Noise Control* → **Set Up…** walks you through it, and every step can be undone there:

1. Download `WinPodsAap-x64-Release-testsigned.zip` (or `ARM64`) from the [releases](https://github.com/Simpsi/winpods/releases) and choose the extracted folder
2. Suspend BitLocker
3. Turn off Secure Boot in your PC's firmware settings
4. Turn on test mode
5. Restart Windows
6. Install the driver

Manual install and undo steps: [`docs/DRIVER.md`](docs/DRIVER.md#5-install-test-signing-development-machines-only).

## How it works

```mermaid
flowchart LR
    BLE(["BLE broadcast<br/>battery · wear · model"]) --> DM
    BT(["Bluetooth connection<br/>name · address"]) --> DM
    MIC(["Microphone consent store<br/>apps using the mic"]) --> DM
    AAP(["AAP via WinPodsAap driver<br/>noise control · exact battery"]) -.-> DM
    DM{{DeviceManager}} --> UI["Tray icon · flyout · settings"]
    DM --> WEAR["Wear detection<br/>pause / resume media"]
    DM --> AUDIO["Audio<br/>default device · hands-free profile"]
    DM --> LOW["Low-battery alert"]
```

`DeviceManager` merges every source into one immutable device state. The dashed line is the optional driver: without
it, battery comes in the 10 % steps of the BLE broadcast and noise control stays unavailable.

<details>
<summary><b>Where the data comes from</b></summary>
<br>

| Source | Windows API | Gives | Driver? |
|---|---|---|---|
| BLE proximity broadcast | `BluetoothLEAdvertisementWatcher` | battery (10 % steps), charging, wear state, model, color | no |
| Classic connection | `DeviceInformation` watcher | connected / disconnected, name, address | no |
| Windows battery property | PnP device property (hands-free battery) | battery % fallback | no |
| Core Audio | MMDevice API, `IAudioSessionManager2`, `IPolicyConfig` | default device switching, hands-free endpoint, mic sessions | no |
| Microphone consent store | `CapabilityAccessManager` registry | which apps use the mic | no |
| AAP (L2CAP PSM `0x1001`) | kernel driver ↔ `DeviceIoControl` | noise control, exact battery %, ear detection, name | **yes** |

More in [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) (data flow, threading, battery rules),
[`docs/PROTOCOL.md`](docs/PROTOCOL.md) (BLE and AAP packets) and [`docs/DESIGN.md`](docs/DESIGN.md) (design tokens).

</details>

## Build from source

Requires Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). `WinPods.Core` and its
tests also build on Linux and macOS. The driver needs Visual Studio and the WDK, see
[`docs/DRIVER.md`](docs/DRIVER.md#4-build).

```powershell
dotnet build WinPods.slnx -c Release
dotnet test tests/WinPods.Core.Tests
dotnet run --project src/WinPods.App               # with your AirPods
dotnet run --project src/WinPods.App -- --demo     # fake AirPods Max, no hardware needed
```

GitHub Actions builds and tests every push and pull request on `windows-latest`
([`ci.yml`](.github/workflows/ci.yml)) and builds the driver for x64 and ARM64
([`driver.yml`](.github/workflows/driver.yml)). A `v*` tag publishes a release.

<details>
<summary><b>Project layout</b></summary>

```
src/
├── WinPods.Core/               models, BLE parser, AAP protocol, DeviceManager, automations (no Windows APIs)
├── WinPods.Platform.Windows/   WinRT BLE, Bluetooth watcher, Core Audio COM, mic usage, media session,
│                               autostart, driver bridge
└── WinPods.App/                WPF app: theme, tray icon, flyout, settings window, noise-control HUD
tests/WinPods.Core.Tests/       xUnit tests for Core
driver/WinPodsAap/              KMDF L2CAP profile driver and install.ps1
docs/                           architecture, protocol, design system, driver, roadmap
```

</details>

## How it's developed

WinPods is built by Claude Code agents. A **dispatcher** splits the work into GitHub issues and hands them to
role-based **developer agents** (core, windows, ui, driver, ui-reviewer), each working on its own branch and pull
request. See [`CLAUDE.md`](CLAUDE.md) and [`docs/DISPATCH.md`](docs/DISPATCH.md).

## Status

WinPods is an **alpha** (`v0.1.0-alpha`). It builds and passes its tests in CI, but has barely been tested on real
hardware:

- On some setups the AirPods Max battery isn't shown yet ([#73](https://github.com/Simpsi/winpods/issues/73)).
- The noise-control driver has not run on real AirPods yet.
- Neither the app nor the driver is code-signed.

Next up: hardware testing, then an installer (winget / MSIX). See [`docs/ROADMAP.md`](docs/ROADMAP.md).

**Found a bug?** [Open an issue](https://github.com/Simpsi/winpods/issues/new) and attach a diagnostics report
(*Settings* → *About* → **Export Diagnostics**, or `WinPods.exe --diagnose`) and the log from
`%LOCALAPPDATA%\WinPods\winpods.log`.

## Credits

- BLE and AAP knowledge comes from public reverse-engineering work:
  [OpenPods](https://github.com/adolfintel/OpenPods), [AirPodsDesktop](https://github.com/SpriteOvO/AirPodsDesktop)
  and [LibrePods](https://github.com/librepods-org/librepods).
- The driver design builds on findings from [ntpods](https://github.com/arctumn/ntpods),
  [mousepods](https://github.com/starman-tech/mousepods),
  [librepods-windows](https://github.com/ivLis-Studio/librepods-windows) and Microsoft's `bthecho` sample
  (findings only, no code copied). Full list in [`docs/DRIVER.md`](docs/DRIVER.md#sources).
- Built with .NET, WPF and [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet), tested with
  [xUnit](https://xunit.net).

## License

[MIT](LICENSE) © 2026 Simpsi

<sub>WinPods is not affiliated with or endorsed by Apple Inc. AirPods is a trademark of Apple Inc., registered in the
U.S. and other countries.</sub>
