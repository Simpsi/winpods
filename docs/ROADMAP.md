# Roadmap

GitHub issues are the source of truth; this file is the high-level view.

## M1 — MVP without driver
- BLE proximity parser, model detection, battery/wear state
- Classic connection monitor, DeviceManager state merge
- Core Audio: auto-switch output on connect, HFP detection, "keep high-quality audio"
- Mic usage indicator (which app is using the mic)
- Wear detection → auto pause/resume media
- Low battery notification, autostart
- Apple-HIG WPF design system, tray flyout, settings window
- CI build + downloadable artifact, tagged releases

## M2 — Noise control (AAP)

> **Decision (2026-11-19, project owner):** the driver ships **test-signed only** (opt-in, Secure Boot off +
> test mode). No EV certificate / attestation signing for now. Releases attach `WinPodsAap-<arch>-testsigned.zip`
> with `install.ps1`.

- KMDF L2CAP profile driver (BthEnum, PSM 0x1001) + device interface + IOCTLs
- `DriverAapTransport` user-mode bridge
- Noise control from flyout + global hotkey, default mode on connect
- Exact battery % via AAP, device name/firmware
- Driver install script (test signing) + docs

## M3 — Polish
- ui-ux-designer review passes, accessibility, motion
- German localization
- Tray icon with live battery
- Installer (winget / MSIX)
