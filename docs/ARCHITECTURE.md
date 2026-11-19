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

BLE uses a random resolvable address, so it cannot be matched to the classic address directly. Heuristic:
connected classic device named like AirPods **and** proximity broadcast with matching model, RSSI ≥ threshold,
seen within the last ~30 s. The strongest matching broadcast wins.

## The HFP problem (why the mic matters)

When any app opens the AirPods microphone, Windows switches the AirPods from A2DP (stereo, AAC/SBC) to the Hands-Free
profile (mono, 16 kHz). WinPods:
1. shows which app uses the mic (orange dot, like iOS),
2. offers **Keep high-quality audio**: disables the AirPods hands-free capture endpoint and sets a fallback mic as
   default communications device, so playback never degrades.
