# Architecture

```
            ┌──────────────────────── WinPods.App (WPF) ────────────────────────┐
            │  TrayIcon ─▶ FlyoutWindow / SettingsWindow  ◀─ ViewModels (MVVM)  │
            │                     ▲ Dispatcher.Invoke                            │
            └─────────────────────┼──────────────────────────────────────────────┘
                                  │ StateChanged(DeviceState)
            ┌─────────────────────┴──────── WinPods.Core ────────────────────────┐
            │ DeviceManager ── merges ──┬─ IConnectionMonitor (classic BT)        │
            │   │                       ├─ IAdvertisementSource → ProximityParser │
            │   │                       ├─ IAapTransport → AapParser / AapPackets │
            │   │                       └─ IMicrophoneUsageMonitor                │
            │   ├─ WearDetectionAutomation ─▶ IMediaController                    │
            │   ├─ AudioAutomation ─────────▶ IAudioEndpointService               │
            │   └─ LowBatteryNotifier ──────▶ INotificationService                │
            └─────────────────────────────────────────────────────────────────────┘
                                  ▲ implements
            ┌─────────────────────┴──── WinPods.Platform.Windows ────────────────┐
            │ WinRT BLE watcher · DeviceWatcher · MMDevice/IPolicyConfig COM ·    │
            │ CapabilityAccessManager registry · GSMTC · Run key · driver bridge  │
            └─────────────────────────────────────────────────────────────────────┘
```

## Data sources and what they give us

| Source | API | Gives | Needs driver? |
|---|---|---|---|
| BLE proximity pairing broadcast | `BluetoothLEAdvertisementWatcher` | battery (10 % steps), charging, wear state, model, color | no |
| Classic connection | `DeviceInformation` watcher on `BluetoothDevice` selector | connected/disconnected, name, address | no |
| Windows battery property | PnP `{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2` (HFP battery) | battery % fallback | no |
| Core Audio | MMDevice API, `IAudioSessionManager2`, `IPolicyConfig` | default device switching, HFP endpoint, mic sessions | no |
| Mic consent store | `HKCU\...\CapabilityAccessManager\ConsentStore\microphone` | which apps use the mic | no |
| AAP (L2CAP PSM 0x1001) | kernel driver ↔ `DeviceIoControl` | noise control get/set, exact battery %, ear detection, name | **yes** |

Windows exposes only RFCOMM to user mode. AAP runs on L2CAP, so noise control needs a small KMDF profile driver
(milestone M2). Everything in M1 works without it, and the UI must degrade gracefully
(`DeviceState.NoiseControlAvailable == false` + `NoiseControlUnavailableReason`).

## Threading

- Platform events fire on thread-pool threads. `DeviceManager` serializes state updates (lock or channel) and raises
  `StateChanged` with an immutable `DeviceState` snapshot.
- The UI marshals with `Dispatcher.InvokeAsync`. View models never call platform code directly — only `IDeviceManager`
  and `ISettingsService`.

## Device identification (no AAP)

BLE uses a random resolvable address, so it cannot be matched to the classic address directly. Heuristic
(`DeviceManager`): a proximity broadcast matches the connected classic device when its model equals the PnP model
hint (the model is *pinned* exactly) or its family matches the device name ("AirPods Max", "AirPods Pro" pin the
family); with neither, any model matches. Broadcasts older than 30 s are dropped. The strongest matching broadcast
with RSSI ≥ `RssiThreshold` (default -75 dBm) is the **strong** broadcast — the only one that drives wear state,
model identification and `LastAdvertisement`.

Battery, per component (`Headset` for single-battery models), from the first source that knows the level:

| # | Source | Rule |
|---|---|---|
| 1 | AAP | exact levels while the AAP channel is up |
| 2 | Strong broadcast | see above |
| 3 | Windows' reading | `ConnectedDevice.BatteryPercent`; single-battery models only (one value can't be attributed to a bud) |
| 4 | Weak broadcast | only without a strong broadcast: ≤ 30 s old, RSSI below the threshold but ≥ -100 dBm, model pinned (hint: exact model, name: family); strongest wins; never when nothing is pinned |
| 5 | Held battery | per component, the last known level from a strong or weak broadcast of this connection, for up to 10 min after that broadcast was last seen (charging flag included); a broadcast of another model replaces it as a whole; cleared on disconnect and device change |

A weak or held reading never feeds wear state: it could be a neighbour's AirPods and trigger auto-pause.

BLE diagnostics in `winpods.log` (a few lines per connection, never one per advertisement): the first broadcast used
(tier, model id, RSSI, threshold, battery, wear); the first time the battery comes from Windows, a weak broadcast or
the held value; and, if no broadcast was used 60 s after connecting, one summary of what arrived since the connection
started — Apple advertisements, proximity messages and, per model id, count, RSSI range and why it was not used
(other model / below threshold with model not pinned / below floor).

## The HFP problem (why the mic matters)

When any app opens the AirPods microphone, Windows switches the AirPods from A2DP (stereo, AAC/SBC) to the Hands-Free
profile (mono, 16 kHz). WinPods:
1. shows which app uses the mic (orange dot, like iOS),
2. offers **Keep high-quality audio**: disables the AirPods hands-free capture endpoint and sets a fallback mic as
   default communications device, so playback never degrades.
