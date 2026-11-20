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
| `HudMaterial` (noise-control HUD, Windows 11 with transparency effects; else `FlyoutBackground`) | `#E0F2F2F7` (88 %) | `#E01C1C1E` |
| `Gray` / `Pink` / `Indigo` (sidebar icon tiles) | `#8E8E93` / `#FF2D55` / `#5856D6` | `#8E8E93` / `#FF375F` / `#5E5CE6` |
| `SidebarBackground` (settings sidebar without Mica) | `#F9F9FB` | `#1C1C1E` |
| `MicaContentTint` (settings content pane over Mica) | `#B3F2F2F7` | `#99000000` |
| `ControlStroke` (outline of fills below 3:1, e.g. the toggle off track) | `#8E8E93` | `#8E8E93` |
| `HighContrastStroke` / `HighContrastBorderThickness` (High Contrast only) | transparent / 0 | transparent / 0 |

Non-text contrast (WCAG 1.4.11, 3:1): `TertiaryFill` alone is ~1.2:1 on tiles, so a control whose shape is only that
fill gets a `ControlStroke` outline (toggle off track: 3.05:1 on the light tile, 4.27:1 on the dark tile). Noise
circles keep the pure Control Center look: their glyph (`Label`) and caption identify them.

### High Contrast

When `SystemParameters.HighContrast` is on, `ThemeManager` merges `Tokens.HighContrast.xaml` instead of Light/Dark
(and again on every color change, since switching between High Contrast themes keeps the mode). Every token maps to
a system color: text, separators and strokes → `WindowText`; backgrounds, cards, tiles and fills → `Window`; `Accent`,
`AccentFill`, status colors and toggle on → `Highlight` with `HighlightText` on top; `AccentText` → `HotTrack`;
`TertiaryLabel` → `GrayText`. `SecondaryLabel` is `WindowText`, because `GrayText` means "disabled" in High Contrast.
Hover overlays are transparent (focus rings stay). `HighContrastStroke` (`WindowText`, 1 px) outlines cards, tiles,
buttons, pop-up buttons, segmented and slider tracks, noise circles and the sidebar selection, which would otherwise
vanish into `Window`. No Mica in High Contrast; the tray menu uses the system's menu renderer and colors.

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
- ActivityIndicator: a continuous indicator, not a transition, so it turns once a second; it stands still when
  Windows animations are off.
- Noise-control HUD: fade in 150 ms (`EaseOut`), visible 1.2 s, fade out 200 ms (`EaseIn`); a new message while it is
  up restarts the clock without fading again. Appears and disappears at once when Windows animations are off.

## Components

- **ToggleSwitch** — iOS pill, 44×26, knob 22, `Green` on, `TertiaryFill` off with a 1 px `ControlStroke` outline.
  Its explanation goes in a tooltip on the row and `AutomationProperties.HelpText`, so Narrator reads it with the switch.
- **SegmentedControl** — rounded track `TertiaryFill`, sliding white (dark: `#636366`) thumb with shadow.
- **NoiseControlButtons** — in a `RadioButtonGroup`: one Tab stop that lands on the selected mode, arrows and
  Home/End move between modes, Space/Enter selects (arrows do not switch the device); UIA Group with the Selection
  pattern. The focus ring circles the 56 px circle (`FocusRingNoiseButton`), not the whole cell.
  Control Center style: three 56 px circles with glyph + caption underneath
  (Off / Noise Cancellation / Transparency), selected circle filled `Accent`, glyph white.
- **Card / GroupedList** — inset grouped list like iOS Settings: rows 44 px, hairline separators inset 16 px.
- **BatteryIndicator** — capsule battery glyph + percent, charging bolt in `Green`.
- **SettingsRow** — grouped-list row: Body title, optional Footnote description, optional `Note` under it (a
  Footnote with a link that belongs to this row, e.g. "Open the WinPods releases"), control on the right. When the
  text would get narrower than 200 DIP (small window, wide pop-up), the control moves under the text, left-aligned
  (`RowLayoutPanel`; also the Noise Control summary line, at 240). For screen readers the row binds its control's
  `HelpText` to the description (unless the control sets its own) and names a value shown as `StatusIndicator` or
  `TextBlock` "Title: value" ("WinPods driver: Installed").
- **SidebarItem** — settings sidebar page: 24 px rounded icon tile (white glyph on a system color) + name;
  selection is a soft `TertiaryFill` pill so the page content, not the sidebar, wins the eye.
- **Pop-up button** (ComboBox) — `TertiaryFill` capsule with up/down chevrons; menu rows highlight `AccentFill`
  with white text, the selected row carries a checkmark.
- **Slider** — 4 px `TertiaryFill` track, `Accent` fill, 22 px white knob with the toggle-knob shadow.
- **ProgressBar** — same 4 px `TertiaryFill` track with an `Accent` fill, determinate only, not focusable. Used
  under a grouped-list row while it works (diagnostics export: time-based, held at 90 % until done).
- **ActivityIndicator** — 16 px `Accent` arc on a `TertiaryLabel` ring, left of the status text it belongs to
  ("Looking for your AirPods Max…"). Not focusable; the text carries the meaning.
- **StatusIndicator** — 8 px dot + Callout label in `SecondaryLabel` ("● Installed"): `TertiaryLabel` dot for
  neutral/off, `Green` for done/on, `Orange` for needs attention. The label always carries the meaning and wraps
  (the dot stays on the first line); UIA sees one Text element named after the label, so it can be a live region.
- **DestructiveButton** — `SecondaryButton` shape with `DestructiveText` (systemRed is below 4.5:1 as text). Keep
  destructive rows in their own group, apart from the steps that add things.
- **Elevated button** — any button that runs something as administrator (UAC) shows the 16 px Windows shield
  before its label (`ElevatedButtonContent` template, shield from the shell's stock icon). The label stays the
  string `Content`, so it is the automation name; the shield is decorative. Its tooltip shows the exact command.
- **ShortcutRecorder** — records a global shortcut (macOS shortcut-recorder pattern): a `TertiaryFill` capsule like
  the pop-up button, min 176 × 32, `Label` text "Ctrl + Alt + N" ("Record Shortcut" when off). Click, Space or Enter
  starts recording: 2 px `Accent` outline, "Press a shortcut…", then the modifiers held so far ("Ctrl + Alt + …").
  It needs Ctrl, Alt or Windows plus one key ("Add Ctrl, Alt or Win" otherwise). Esc cancels, Backspace turns the
  shortcut off, Tab, Shift+Tab or a click elsewhere leave it unchanged (focus is never trapped); handled keys never
  reach the window (Esc does not close Settings). UIA: a button (Invoke records) named "Name: shortcut" with a read-only Value.
- **Tag** — small capsule next to a title, e.g. "Experimental": `TertiaryFill`, radius 8, padding 8 × 2, Caption 11
  SemiBold in `Label` (`TagBorder` + `TagText`).
- **Setup sheet** — modal dialog over the settings window (600 wide, height to content, scrolls on small
  screens): 48 px `Accent` icon tile + Title2 + "Experimental" tag + Callout intro, then grouped lists:
  1. **Before you start** — what the change does to the PC, the meaning in the row titles: "Lowers Windows
     security" (any test-signed driver loads; anti-cheat; not on work or school PCs), "Adds a trusted root
     certificate" (Trusted Root + Trusted Publishers; Remove Driver takes it out), the watermark, "You can undo
     this". Footer link to the manual install/undo steps.
  2. **Steps**, all numbered, including the ones that happen outside WinPods: 1 Get the driver package (releases
     link under the row; "Included with WinPods." with the path in a tooltip), 2 Suspend BitLocker (protection
     status read without elevation; "Find your recovery key" link to aka.ms/myrecoverykey), 3 Turn off Secure Boot
     (status), 4 Turn on test mode, 5 Restart Windows (status), 6 Install the driver. Footer: shields ask for
     administrator permission and the prompt names "Windows PowerShell".
  3. **Undo** — red, apart from the steps: Remove Driver and Turn Off Test Mode, both elevated. Footer: restart,
     then turn Secure Boot back on.

  Only the next step's button is filled (`AccentFill`), and only while it can run (the step style also refuses
  a filled disabled button); the rest are gray. When the next step happens outside WinPods (Secure Boot in the
  firmware, the restart), nothing is filled and that row's orange status leads. While the user undoes (after Remove
  Driver or Turn Off Test Mode, or when opened from the page's Undo row) nothing is filled either, so the sheet
  never pushes a reinstall. A disabled step says why in its
  description. The outcome of the last action sits next to **Done** (`IsCancel`, Esc) as a live
  `StatusIndicator` ("Couldn't turn on test mode. Secure Boot is on…"), built from the script's exit code and
  `WINPODS_RESULT` line, with **Open Log** under it; initial focus is on Done (on the first Undo button that can
  run when opened from the page's Undo row).
- **Device hero** — our own vector illustration of an over-ear headset (XAML `Path`), no Apple artwork.
- **Tray icon** (#17) — drawn at runtime (`Tray/TrayIconRenderer.cs`, no .ico in the repo) at the size the
  notification area asks for: `SM_CXSMICON` at the effective DPI of the primary taskbar's monitor (16 / 20 / 24 /
  32 px), never a scaled 16 px bitmap. A hidden top-level window re-checks the size after `WM_DPICHANGED`,
  `WM_DISPLAYCHANGE`, `WM_SETTINGCHANGE` and `TaskbarCreated`, and so does every device update.
  - Colors follow the taskbar (`SystemUsesLightTheme`), not the app theme: glyph `#1C1C1E` on a light taskbar, white
    on a dark one; `Red` / `Green` come from the token dictionary of the taskbar's theme.
  - Connected with a known level: a shorter headset above a capsule bar along the bottom edge (2 px tall at 16 px,
    4 px at 32 px, snapped to whole pixels), filled to the level in 5 % steps (at least 5 % while above 0 %). Fill in
    the glyph color, `Red` at or below 20 % (like the flyout's battery), `Green` while charging plus a small bolt in
    the glyph color between the ear cups. The empty track is the glyph color at 35 %, and a one-pixel gap separates
    it from the fill, so the level reads from the shape, not from color.
  - Level unknown, or General → "Show battery in tray icon" off (default on, `app-ui.json`, applies right away):
    the full-size headset without the bar. Disconnected: the full-size headset dimmed (alpha 140), no bar.
  - High Contrast: system colors only, no alpha: `WindowText` glyph and bolt, `GrayText` track and disconnected
    glyph, `Highlight` fill for low and charging (as `Tokens.HighContrast.xaml` maps the status colors); the fill's
    length and the bolt carry the meaning.
  - A new icon is rendered only when what it shows changes (5 % step, low, charging, connection, size, colors).
    HICONs are owned by `SafeIconHandle` (`DestroyIcon`) and lent to `NotifyIcon` through `Icon.FromHandle`; the old
    one is destroyed after the shell has its copy, so re-rendering never leaks GDI handles.
  - Tooltip: "AirPods Max · 80%", "… · Charging", "WinPods · Not connected" (localized, max. 63 characters).
- **Tray menu** — WinForms `ContextMenuStrip` painted from the live tokens (`Tray/TrayMenuRenderer.cs`):
  `FlyoutBackground`, `Label` text, `HoverOverlay` rounded highlight inset 4 px, `Separator` hairline, Segoe UI 9 pt,
  32 px rows, no image margin; small rounded corners and a `FlyoutBorder` DWM border on Windows 11. Items: **Open
  WinPods** (bold default), Settings…, separator, Quit WinPods. Enter/Space on the focused tray icon opens the flyout
  directly; focus moves to the flyout's first control and returns on Esc.

## Surfaces

1. **Tray flyout** (~360×auto) — a glance surface: it shows what is happening now; explanations live in tooltips and
   `AutomationProperties.HelpText`, not on the surface.
   - Device hero: illustration, name (Title2, up to two lines, tooltip with the full name), battery, wear status.
   - Noise control: the mode buttons. Temporarily unavailable (e.g. still connecting): disabled buttons with the
     reason and "Learn more" underneath. A setup problem (`NoiseControlUnavailableKind`): one compact row instead,
     "Noise Control / Requires the WinPods driver" with a gray **Set Up…** button (DriverNotInstalled), or "AirPods
     noise-control service not found" with **Learn More…** (ServiceNotFound); both open the Noise Control page.
     A model without noise control (NotSupportedByModel) hides the tile. A change the device rejects
     snaps back with an orange-dot note for 4 s ("Couldn't switch to Transparency. Try again.").
   - Microphone row only while an app records (orange dot + app names), like the iOS privacy indicator.
   - "Keep high-quality audio" quick toggle; a Footnote with an orange dot appears under it only while sound is
     reduced (headset microphone in use and the toggle off).
   - Wear detection toggle = the pause half only (`AutoPauseOnRemoval`). Resume acts only on media WinPods paused,
     so it stays a Settings choice and the flyout can never re-enable it.
   - "Settings…" footer link (no app-name label: it repeats what the user just clicked).
   - Placement: 12 DIP from the corner next to the notification area, on the taskbar edge from
     `SHAppBarMessage(ABM_GETTASKBARPOS)`; an auto-hide taskbar's thickness is kept clear (`ABM_GETSTATE`). Opens
     that do not come from a tray click (keyboard, menu, notification, `--demo`) use the taskbar's monitor. The height
     is capped to the work area minus 12 DIP at both ends: hero and footer stay pinned, the tiles between them scroll.
2. **Settings window** — macOS System Settings layout: left sidebar (device summary, then General, Audio, Wear
   Detection, Noise Control, Notifications, About), right grouped lists under a Title2 page title. The page title is
   part of each page (UI Automation does not see text in the TabControl template) and a level 1 heading; section
   headers are level 2. The sidebar's device name wraps to two lines (then trims) with the full name in a tooltip;
   its "Not connected" line is `Label`, since gray text on bare Mica can fall below 4.5:1. Windows 11:
   Mica behind the sidebar, `MicaContentTint` over the content pane, dark title bar, rounded corners; Windows 10:
   `SidebarBackground` / `GroupedBackground`. One window at a time; Esc closes it.
   - **Noise Control page** — "Status" group: WinPods driver / Test mode / AirPods noise-control service, each a
     `StatusIndicator`. Test mode is green only while the installed driver needs it; on its own it is orange "On,
     not needed". Below it a Footnote summary with the next step, starting with a bold "Experimental:" while nothing
     is set up, and an always-gray button: **Set Up…**, or **Manage Driver…** once the driver or test mode is on.
     Experimental, system-altering entry points are never a page's primary action; the filled step buttons live in
     the sheet, after the risks. While the driver is installed or test mode is on, an "Undo" group (last on the page)
     offers **Remove Driver…** / **Turn Off Test Mode…** (red), which opens the sheet on its Undo group. The flyout's
     noise-control "Learn more", "Learn More…" and "Set Up…" open this page. Anything that runs as administrator
     (`install.ps1` via UAC) starts only from a sheet button with the shield whose label says what happens.
     A "Keyboard shortcut" group (before Undo): "Switch noise control", the connected model's modes in the
     description ("Switches between Off, Noise Cancellation and Transparency from any app.") and a
     `ShortcutRecorder` (200 wide, like the pop-up above it; default Ctrl+Alt+N). Only when the shortcut doesn't
     work, an orange live `StatusIndicator` under the description: "Ctrl + Alt + N is already used by another app.
     Choose another shortcut." How to record is in the footer ("…Esc cancels, Backspace turns the shortcut off.")
     and the recorder's HelpText, never in a line that comes and goes, so the row and the recorder never jump. A
     "Use Ctrl + Alt + N" link appears once the shortcut differs from the default. The global hotkey is released
     while recording and retried when the page opens. Stored App-side in `%APPDATA%\WinPods\app-ui.json` until
     `AppSettings` gets the field.
   - **About page** — "Troubleshooting" group: Log files, then "Diagnostics report": **Export Diagnostics** (no
     ellipsis, no dialog follows) toggles to **Cancel** while collecting (same button, so focus stays), with a
     progress bar and "about N seconds left" in the description. Then "Hide addresses and device names" (on by
     default): an App-side pass over the report text keeps only the last byte of every Bluetooth address and turns
     paired device names into "Device 1", "Device 2"; plain model names ("AirPods Pro") stay. `WinPods.exe --diagnose`
     redacts the same way by default (`--no-redact` saves the full report) and its message box says which one was
     saved; if redaction fails, nothing is saved. The footer says what the report reveals before anyone exports it.
     The result appears under the row as a live `StatusIndicator` (saved / "Export cancelled. Nothing was saved." /
     "Couldn't save the report…" with the next step): on success File Explorer shows the file and **Copy Path** puts
     its path on the clipboard on request (never silently); a failure offers **Show Details** with the technical
     error.
3. **Disconnected state** — hero greyed. For the first 6 s after start: ActivityIndicator + "Looking for your AirPods
   Max…" and no button (it would contradict the search). Then "AirPods Max not connected", a Footnote and the button
   "Open Bluetooth settings"
   (`ms-settings:bluetooth`).
4. **Noise-control HUD** (#16) — the global shortcut (`RegisterHotKey` on a message-only window) cycles the modes the
   connected model supports (AirPods Max: Off → Noise Cancellation → Transparency; Adaptive last where supported).
   An Apple volume-HUD style overlay confirms it: a 200 × 200 rounded square (radius 16, taller only for a long
   message) at the bottom center of the foreground window's monitor, 48 DIP above the work area's bottom. The
   72 px mode glyph from `Icons.xaml` (the 24 px grid at 3×) wins the eye, the mode name under it in Headline
   ("Noise Cancellation", "Transparency", "Noise Control Off"). Material: `HudMaterial` on Windows 11 with
   transparency effects on, `FlyoutBackground` on Windows 10 or with transparency off; a `FlyoutBorder` hairline
   instead of a shadow (a shadow caster would show through the translucent fill). A layered window cannot host
   DWM Acrylic, and the HUD must be layered to fade and let clicks through, so the material is a translucent token
   fill without blur; at 88 % `Label` text stays above 4.5:1 over any backdrop. Never activated or hit-tested
   (`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW`, topmost): it never takes focus or a click. When
   nothing can change, the glyph dims to 40 % and the text says why: "Noise control needs the WinPods driver",
   "AirPods noise-control service not found", "AirPods Max not connected", "Connecting to noise control…"; a
   rejected change shows "Couldn't switch to Transparency". The message is an assertive live region (it answers the
   user's keypress and is gone in 1.4 s; announced even when the same text repeats). High Contrast: `Window` fill, `WindowText` hairline, glyph and text. Works in `--demo`.

## Localization

- **Strings** live in `src/WinPods.App/Resources/Strings.resx` (English, the neutral language) and `Strings.de.resx`
  (German), embedded by the SDK and read through `Resources/L.cs` (`L.Get`, `L.Format`) or `{l:Loc Key}` in XAML
  (`xmlns:l="clr-namespace:WinPods.App.Resources"`). No designer-generated class. Keys are `Surface_Thing`
  (`Flyout_`, `General_`, `Noise_`, `Setup_`, `Hud_`, `Diag_`, `Tray_`, `Common_`, `Mode_`, `Key_` …); every key exists
  in both files with the same `{0}` placeholders, and a comment says what each placeholder holds. Whole sentences per
  case, never English fragments glued together ("{0} is using {1}" / "{0} verwendet {1}").
- **Language**: the Windows display language (`CultureInfo.CurrentUICulture`): German for any `de-*`, English
  otherwise. General → Language (System (Deutsch) / English / Deutsch) overrides it; stored as `Language` in
  `app-ui.json` and read once at start-up, so the row says "Takes effect after restarting WinPods". `L.Initialize`
  also sets the elements' `xml:lang`, so Narrator picks a matching voice.
- **German copy**: formal "Sie", short, macOS German. Glossary: Noise Control → Geräuschkontrolle, Noise
  Cancellation → Geräuschunterdrückung, Transparency → Transparenzmodus, Adaptive → Adaptiv, Off → Aus, Settings… →
  Einstellungen…, Quit WinPods → WinPods beenden, Automatic Head/Ear Detection → Automatische Kopf-/Ohrerkennung, Low
  battery → Batterie schwach, Wear Detection → Trageerkennung, test mode → Testmodus (as the Windows watermark says),
  keyboard shortcut → Tastaturkurzbefehl / Kurzbefehl, Undo → Rückgängig machen, notification area → Infobereich, the
  flyout → WinPods-Fenster. Key names as printed on German keyboards (Strg, Umschalt, Entf, Pos1). Never translated:
  AirPods model names, WinPods, BitLocker, Secure Boot, Windows PowerShell; languages are named in their own language.
  Typography: „…“ quotes, "…" without a space, a no-break space before "%".
- **Length**: German runs about 30 % longer, so text wraps instead of trimming: row titles and descriptions, flyout
  toggles and status lines, button labels (the button template wraps a label that lacks room), the shortcut recorder,
  and the HUD (taller, never wider). Long compounds in narrow places carry soft hyphens (U+00AD), German only: the
  noise-control captions (`*_Caption`) and HUD texts (`Hud_*`); their automation names are the plain words.
- **Core texts** are English and Core stays unchanged: the App picks the text for `NoiseControlUnavailableReason` by
  `NoiseControlUnavailableKind` and Core's known reason texts (`DeviceText.NoiseControlReason`; an unknown reason of
  kind Other shows as it is in English and as "not available right now" in German), and matches the low-battery
  notification by its title and wording (`TrayNotificationService.Localize`).
- **Stays English**: install.ps1's result messages (inline in English; in German under the heading "Meldung des
  Setup-Skripts (Englisch):", marked `xml:lang="en"`, after the sheet's own German outcome), the diagnostics report
  and its placeholders ("Device 1"), log files, technical error details (Show Details), command lines in tooltips, and
  the demo's fake data.

## Review

UI changes get a review pass with the `ui-ux-designer` skill (hierarchy → spacing → density → states → motion → a11y →
microcopy). Accessibility: every icon-only button has `AutomationProperties.Name`, visible focus rings, contrast ≥ 4.5:1.

- Focus visuals are always the `Accent` ring, never the system's dotted rectangle (invisible in dark): `FocusRing`
  (radius 11), `FocusRingPill`, `FocusRingCircle`, `FocusRingNoiseButton`, and `FocusRingLink` (radius 4, set by the
  `TextLink` style for inline links).
- Status text that changes while visible (microphone use, the noise-control failure note, searching → not connected)
  is a live region: `AutomationProperties.LiveSetting="Polite"` plus `controls:LiveRegion.Announce` bound to the same
  text, which raises `LiveRegionChanged` (WPF does not on its own).
- Text that moves off a surface into a tooltip also goes into `AutomationProperties.HelpText` of its control.
