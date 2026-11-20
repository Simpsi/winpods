# WinPods — agent guide

Lightweight Windows companion app for AirPods (focus: **AirPods Max**). Battery, wear detection, microphone/HFP
awareness, audio auto-switching, and noise control (ANC / Transparency) via Apple's AAP protocol.

## Layout

| Project | TFM | Owner role | Purpose |
|---|---|---|---|
| `src/WinPods.Core` | `net10.0` | core-developer | Models, BLE proximity parser, AAP protocol, DeviceManager, automations. **No Windows APIs.** |
| `src/WinPods.Platform.Windows` | `net10.0-windows10.0.19041.0` | windows-developer | WinRT BLE, Bluetooth connection watcher, Core Audio COM, mic usage, media session, autostart, AAP driver bridge |
| `src/WinPods.App` | `net10.0-windows10.0.19041.0` (WPF) | ui-developer | Apple-HIG theme, tray icon, flyout, settings window, composition root (`App.xaml.cs`) |
| `tests/WinPods.Core.Tests` | `net10.0` | core-developer | xUnit tests for Core (run on Linux + CI) |
| `driver/` (planned) | KMDF | driver-developer | L2CAP profile driver exposing AAP (PSM 0x1001) to user mode |

The **contract** is `src/WinPods.Core/Abstractions/Abstractions.cs` + `Models/Models.cs` + the public constructors of
the Core services (`DeviceManager`, `*Automation`, `LowBatteryNotifier`) and the parameterless constructors of the
Platform classes (used by `App.xaml.cs`). Do not change it without an issue labelled `contract` approved by the dispatcher.

## Rules for every agent

- Stay inside the project(s) your role owns. If you need a contract change, stop and report it to the dispatcher.
- One issue → one branch `<area>/<issue#>-<slug>` → one PR whose body contains `Closes #<issue#>`.
- Commit messages: imperative, English, end with the `Co-Authored-By` trailer from the session.
- There is usually **no local .NET SDK**. CI (`windows-latest`) is the compiler: write code carefully, double-check
  `using`s, nullable annotations, WPF XAML namespaces, and WinRT type names. If `dotnet` exists at `~/.dotnet/dotnet`
  or on PATH, build before pushing.
- Never add heavy dependencies. Allowed: CommunityToolkit.Mvvm, xUnit. Anything else needs dispatcher approval.
- Code, comments, docs, issues: English. UI strings: never hard-code — add keys to `src/WinPods.App/Resources/Strings.resx` **and** `Strings.de.resx` (use `L.Get(...)` / `{l:Loc Key}`; German uses "Sie"). See docs/DESIGN.md "Localization".
- No Apple logos, Apple artwork or SF fonts in the repo. Apple-*style* (HIG) visuals drawn by us are fine.

## Docs

- `docs/ARCHITECTURE.md` — data flow and threading
- `docs/PROTOCOL.md` — BLE proximity pairing + AAP packet reference
- `docs/DESIGN.md` — Apple-HIG design tokens for WPF
- `docs/ROADMAP.md` — milestones; GitHub issues are the source of truth for tasks
- `docs/DISPATCH.md` — how the dispatcher loop works
