# WinPods

A lightweight Windows companion app for **AirPods Max** (and other AirPods). It gives you what macOS and iOS
have built in:

- 🔋 Battery and charging status (Bluetooth LE broadcast, no pairing tricks)
- 🎧 Wear detection: pauses media when you take the headset off and resumes when you put it back on
- 🎙️ Microphone awareness: shows which app uses the mic and why audio quality just dropped (Hands-Free profile),
  with an optional **Keep high-quality audio** mode
- 🔀 Switches audio output to the AirPods automatically when they connect
- 🔇 Noise control (Off / Noise Cancellation / Transparency) via Apple's AAP protocol *(milestone M2, needs the
  WinPods Bluetooth driver)*
- Apple-style UI: tray flyout in the look of Control Center, settings in the style of System Settings, light and dark

## Download

Every push to `main` builds `WinPods-win-x64` (Actions → latest run → Artifacts). Tagged versions show up under
**Releases**. Requires the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and
Windows 10 2004+ / Windows 11.

## Build

```powershell
dotnet build WinPods.slnx -c Release
dotnet test tests/WinPods.Core.Tests
dotnet run --project src/WinPods.App
```

## How it's developed

The repo is built by Claude Code agents: a **dispatcher** splits the work into GitHub issues and hands them to role-based
**developer agents** (core, windows, ui, driver, ui-reviewer). See [`CLAUDE.md`](CLAUDE.md) and
[`docs/DISPATCH.md`](docs/DISPATCH.md).

*Not affiliated with Apple. AirPods is a trademark of Apple Inc.*
