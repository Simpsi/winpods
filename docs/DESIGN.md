# Design system — Apple HIG for WPF

Goal: it should feel like macOS Control Center / iOS Settings on Windows 11. Native Windows chrome where it matters
(rounded corners, Mica/Acrylic backdrop, system theme), Apple's visual language for everything inside.

## Tokens (`src/WinPods.App/Theme/Tokens.Light.xaml` / `Tokens.Dark.xaml`)

### Colors (Apple system colors)

| Token | Light | Dark |
|---|---|---|
| `Accent` (systemBlue) | `#007AFF` | `#0A84FF` |
| `Green` (toggle on, charging) | `#34C759` | `#30D158` |
| `Orange` (mic indicator) | `#FF9500` | `#FF9F0A` |
| `Red` (low battery) | `#FF3B30` | `#FF453A` |
| `Label` | `#000000` | `#FFFFFF` |
| `SecondaryLabel` | `#993C3C43` (60 %) | `#99EBEBF5` |
| `TertiaryLabel` | `#4D3C3C43` (30 %) | `#4DEBEBF5` |
| `Separator` | `#4A3C3C43` | `#99545458` |
| `GroupedBackground` | `#F2F2F7` | `#000000` / Mica |
| `SecondaryGroupedBackground` (cards) | `#FFFFFF` | `#1C1C1E` |
| `TertiaryFill` (segmented track, toggle off) | `#1F767680` | `#3D767680` |
| `ControlCenterTile` (flyout tiles) | `#B3FFFFFF` | `#801C1C1E` |

Status colors: battery ≤ 20 % → `Red`, charging → `Green`, otherwise `Label`.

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
- Nothing above 300 ms. Honour `SystemParameters.ClientAreaAnimation` (reduce motion).

## Components

- **ToggleSwitch** — iOS pill, 44×26, knob 22, `Green` on, `TertiaryFill` off.
- **SegmentedControl** — rounded track `TertiaryFill`, sliding white (dark: `#636366`) thumb with shadow.
- **NoiseControlButtons** — Control Center style: three 56 px circles with glyph + caption underneath
  (Off / Noise Cancellation / Transparency), selected circle filled `Accent`, glyph white.
- **Card / GroupedList** — inset grouped list like iOS Settings: rows 44 px, hairline separators inset 16 px.
- **BatteryIndicator** — capsule battery glyph + percent, charging bolt in `Green`.
- **Device hero** — our own vector illustration of an over-ear headset (XAML `Path`), no Apple artwork.

## Surfaces

1. **Tray flyout** (~360×auto) — device hero + name + battery; noise-control buttons; mic status row (orange dot +
   app names, "Keep high quality" quick toggle); wear detection toggle; "Settings…" footer.
2. **Settings window** — macOS System Settings layout: left sidebar (General, Audio, Wear Detection, Noise Control,
   Notifications, About), right grouped lists.
3. **Disconnected state** — hero greyed, "AirPods Max not connected", button "Open Bluetooth settings"
   (`ms-settings:bluetooth`).

## Review

UI changes get a review pass with the `ui-ux-designer` skill (hierarchy → spacing → density → states → motion → a11y →
microcopy). Accessibility: every icon-only button has `AutomationProperties.Name`, visible focus rings, contrast ≥ 4.5:1.
