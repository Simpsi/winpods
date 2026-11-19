# Design system — Apple HIG for WPF

Goal: it should feel like macOS Control Center / iOS Settings on Windows 11. Native Windows chrome where it matters
(rounded corners, Mica/Acrylic backdrop, system theme), Apple's visual language for everything inside.

## Tokens (`src/WinPods.App/Theme/Tokens.Light.xaml` / `Tokens.Dark.xaml`)

### Colors (Apple system colors)

| Token | Light | Dark |
|---|---|---|
| `Accent` (systemBlue: non-text fills, glyphs, focus rings) | `#007AFF` | `#0A84FF` |
| `AccentText` (links, tinted-button text) | `#0062CC` | `#409CFF` |
| `AccentFill` (filled buttons and highlighted menu rows with white text) | `#0071E3` | `#0071E3` |
| `Green` (toggle on, charging) | `#34C759` | `#30D158` |
| `Orange` (mic indicator) | `#FF9500` | `#FF9F0A` |
| `Red` (low battery) | `#FF3B30` | `#FF453A` |
| `DestructiveText` (red button text, e.g. "Remove Driver") | `#D70015` | `#FF6961` |
| `Label` | `#000000` | `#FFFFFF` |
| `SecondaryLabel` (footnotes, captions, hints) | `#6E6E73` | `#98989D` |
| `TertiaryLabel` (decoration only, never text) | `#4D3C3C43` (30 %) | `#4DEBEBF5` |
| `Separator` | `#4A3C3C43` | `#99545458` |
| `GroupedBackground` | `#F2F2F7` | `#000000` / Mica |
| `SecondaryGroupedBackground` (cards) | `#FFFFFF` | `#1C1C1E` |
| `TertiaryFill` (segmented track, toggle off) | `#1F767680` | `#3D767680` |
| `FlyoutBackground` (flyout material, tray menu) | `#E5E5EA` | `#1C1C1E` |
| `ControlCenterTile` (flyout tiles, lighter than the material) | `#B3FFFFFF` | `#2C2C2E` |
| `Gray` / `Pink` / `Indigo` (sidebar icon tiles) | `#8E8E93` / `#FF2D55` / `#5856D6` | `#8E8E93` / `#FF375F` / `#5E5CE6` |
| `SidebarBackground` (settings sidebar without Mica) | `#F9F9FB` | `#1C1C1E` |
| `MicaContentTint` (settings content pane over Mica) | `#B3F2F2F7` | `#99000000` |

Status colors: battery ≤ 20 % → `Red` capsule fill, charging → `Green` fill + bolt, otherwise `Label`. The
percentage always stays `Label`: `Red` text is below 4.5:1 on the light tile (iOS also keeps the number neutral).

Accent rules: systemBlue (`Accent`) is below 4.5:1 as text on our surfaces and as a background for white text, so
text uses `AccentText` and filled buttons use `AccentFill` (white on it is 4.70:1). `Accent` stays for non-text
fills, glyph circles, slider fills and focus rings, where 3:1 is enough. Dark flyout: the material is `#1C1C1E`
and tiles are opaque `#2C2C2E`, so tiles read as raised modules, as in Control Center.

`SecondaryLabel` is opaque on purpose: Apple's 60 % alpha drops below 4.5:1 on grouped backgrounds, so it is
pre-blended (≥ 4.5:1 on `GroupedBackground` and cards in both themes). `TertiaryLabel` is for non-essential
decoration only — capsule outlines, idle status dots, scroll thumbs — never for text a user needs to read.

### Typography

SF Pro is licensed for Apple platforms only, so use **Segoe UI Variable** (fallback `Segoe UI`) with Apple's scale:

| Style | Size / weight |
|---|---|
| LargeTitle | 26 / SemiBold |
| Title2 | 20 / SemiBold |
| Headline | 14 / SemiBold |
| Body | 14 / Regular |
| Callout | 13 / Regular |
| Footnote | 12 / Regular, `SecondaryLabel` |
| Caption | 11 / Regular, `SecondaryLabel` |

### Spacing, radii, elevation

- Spacing scale: 4 · 8 · 12 · 16 · 20 · 24 · 32. Card padding 16, list row height 44, section gap 24.
- Radii: controls 8, cards 12, flyout window 16, round buttons = circle.
- Shadows: flyout `BlurRadius 30, Depth 8, Opacity .18`; toggle knob `BlurRadius 4, Depth 1, Opacity .25`.

### Motion

- Toggles, segmented selection: 200 ms, `CubicEase EaseOut` (or a spring-like `BackEase Amplitude .3`).
- Flyout open: fade + 8 px slide up, 220 ms. Close: 150 ms fade.
- Nothing above 300 ms. Honour `SystemParameters.ClientAreaAnimation` (reduce motion): ToggleSwitch,
  NoiseControlButton (both via `Controls/Motion.cs`) and SegmentedControl animate from code, never from template
  storyboards, and jump straight to the end state when Windows animations are off.
- Noise-control selection: fill and white glyph fade in together (200 ms), so the glyph never turns white early.

## Components

- **ToggleSwitch** — iOS pill, 44×26, knob 22, `Green` on, `TertiaryFill` off.
- **SegmentedControl** — rounded track `TertiaryFill`, sliding white (dark: `#636366`) thumb with shadow.
- **NoiseControlButtons** — Control Center style: three 56 px circles with glyph + caption underneath
  (Off / Noise Cancellation / Transparency), selected circle filled `Accent`, glyph white.
- **Card / GroupedList** — inset grouped list like iOS Settings: rows 44 px, hairline separators inset 16 px.
- **BatteryIndicator** — capsule battery glyph + percent, charging bolt in `Green`.
- **SettingsRow** — grouped-list row: Body title, optional Footnote description, control on the right.
- **SidebarItem** — settings sidebar page: 24 px rounded icon tile (white glyph on a system color) + name;
  selection is a soft `TertiaryFill` pill so the page content, not the sidebar, wins the eye.
- **Pop-up button** (ComboBox) — `TertiaryFill` capsule with up/down chevrons; menu rows highlight `AccentFill`
  with white text, the selected row carries a checkmark.
- **Slider** — 4 px `TertiaryFill` track, `Accent` fill, 22 px white knob with the toggle-knob shadow.
- **ProgressBar** — same 4 px `TertiaryFill` track with an `Accent` fill, determinate only, not focusable. Used
  under a grouped-list row while it works (diagnostics export: time-based, held at 90 % until done).
- **StatusIndicator** — 8 px dot + Callout label in `SecondaryLabel` ("● Installed"): `TertiaryLabel` dot for
  neutral/off, `Green` for done/on, `Orange` for needs attention. The label always carries the meaning; UIA sees
  one Text element named after the label, so it can be a live region.
- **DestructiveButton** — `SecondaryButton` shape with `DestructiveText` (systemRed is below 4.5:1 as text). Keep
  destructive rows in their own group, apart from the steps that add things.
- **Setup sheet** — modal dialog over the settings window (600 wide, height to content, scrolls on small
  screens): 48 px `Accent` icon tile + Title2 + Callout intro, then grouped lists. Only the next step's button
  is filled (`AccentFill`); the rest are gray. A disabled step says why in its description. The outcome of the
  last action sits next to **Done** (`IsCancel`, Esc) as a live `StatusIndicator`; initial focus is on Done.
- **Device hero** — our own vector illustration of an over-ear headset (XAML `Path`), no Apple artwork.
- **Tray menu** — WinForms `ContextMenuStrip` painted from the live tokens (`Tray/TrayMenuRenderer.cs`):
  `FlyoutBackground`, `Label` text, `HoverOverlay` rounded highlight inset 4 px, `Separator` hairline, Segoe UI 9 pt,
  32 px rows, no image margin; small rounded corners and a `FlyoutBorder` DWM border on Windows 11. Items: **Open
  WinPods** (bold default), Settings…, separator, Quit WinPods. Enter/Space on the focused tray icon opens the flyout
  directly; focus moves to the flyout's first control and returns on Esc.

## Surfaces

1. **Tray flyout** (~360×auto) — device hero + name + battery; noise-control buttons; mic status row (orange dot +
   app names, "Keep high quality" quick toggle); wear detection toggle; "Settings…" footer link (no app-name
   label: it repeats what the user just clicked).
2. **Settings window** — macOS System Settings layout: left sidebar (device summary, then General, Audio, Wear
   Detection, Noise Control, Notifications, About), right grouped lists under a Title2 page title. Windows 11:
   Mica behind the sidebar, `MicaContentTint` over the content pane, dark title bar, rounded corners; Windows 10:
   `SidebarBackground` / `GroupedBackground`. One window at a time; Esc closes it.
   - **Noise Control page** — "Status" group: WinPods driver / Test mode / AirPods noise-control service, each a
     `StatusIndicator`. Below it a Footnote summary with the next step and **Set Up Noise Control…** (the page's
     primary button until all three are good, then gray), which opens the setup sheet. The flyout's noise-control
     "Learn more" opens this page. Anything that runs as administrator (`install.ps1` via UAC) starts only from a
     sheet button whose label says what happens.
   - **About page** — "Diagnostics" row: **Export Diagnostics…** toggles to **Cancel** while collecting (same
     button, so focus stays), with a progress bar and "about N seconds left"; when done, File Explorer shows the
     file and the path is on the clipboard.
3. **Disconnected state** — hero greyed, "AirPods Max not connected", button "Open Bluetooth settings"
   (`ms-settings:bluetooth`).

## Review

UI changes get a review pass with the `ui-ux-designer` skill (hierarchy → spacing → density → states → motion → a11y →
microcopy). Accessibility: every icon-only button has `AutomationProperties.Name`, visible focus rings, contrast ≥ 4.5:1.
