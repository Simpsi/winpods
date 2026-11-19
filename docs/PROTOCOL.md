# Protocol reference

Sources: public reverse-engineering work (OpenPods, AirPodsDesktop, LibrePods). Verify against real captures when
possible and record findings here.

## 1. BLE proximity pairing message (Apple manufacturer data, company id `0x004C`)

`ManufacturerData` in `AppleAdvertisement` starts **after** the company id.

| Offset | Meaning |
|---|---|
| 0 | type `0x07` (proximity pairing) |
| 1 | remaining length (`0x19` = 25) |
| 2 | prefix `0x01` |
| 3–4 | model id, little-endian (`0A 20` → `0x200A` AirPods Max) |
| 5 | status flags: bit1 `0x02` = this pod in ear / headset worn, bit3 `0x08` = other pod in ear, bit2 `0x04` = both in case, bit5 `0x20` = broadcasting side is **left** (if clear → nibbles flipped) |
| 6 | battery nibbles: low = broadcasting side, high = other side (0–10 → ×10 %, `0xF` = unknown) |
| 7 | high nibble = charging flags (bit0 this side, bit1 other side, bit2 case), low nibble = case battery |
| 8 | lid open counter |
| 9 | device color |
| 10 | `0x00` |
| 11–26 | encrypted payload (needs IRK/encryption key — ignore) |

Known model ids (`uint16`): `0x2002` AirPods 1 · `0x200F` AirPods 2 · `0x2013` AirPods 3 · `0x2019` AirPods 4 ·
`0x201B` AirPods 4 ANC · `0x200E` AirPods Pro · `0x2014` AirPods Pro 2 · `0x2024` AirPods Pro 2 USB‑C ·
`0x2027` AirPods Pro 3 (unverified) · `0x200A` AirPods Max · `0x201F` AirPods Max USB‑C.

**AirPods Max:** one battery. Use whichever battery nibble is not `0xF` as `BatteryStatus.Headset`; case is `0xF`.
Worn state from status bit1.

## 2. AAP — Apple Accessory Protocol (L2CAP PSM `0x1001`)

All multi-byte header fields are little-endian. Every packet after the handshake starts with `04 00 04 00`.

### Setup (send in order after connect)

| Purpose | Bytes |
|---|---|
| Handshake | `00 00 04 00 01 00 02 00 00 00 00 00 00 00 00 00` |
| Enable extended features | `04 00 04 00 4D 00 FF 00 00 00 00 00 00 00` |
| Request notifications | `04 00 04 00 0F 00 FF FF FF FF` |

### Control command (opcode `0x0009`)

`04 00 04 00 09 00 <id> <v1> <v2> <v3> <v4>` — same layout for set (we send) and notify (device sends).

| id | Meaning | Values |
|---|---|---|
| `0x0D` | Listening mode | `01` off · `02` ANC · `03` transparency · `04` adaptive |
| `0x1A` | Modes cycled by the noise-control button | bitmask `01` off · `02` ANC · `04` transparency · `08` adaptive |
| `0x28` | Conversation awareness | `01` on · `02` off |
| `0x1B` | One-bud ANC | `01` on · `02` off |

Example: ANC on → `04 00 04 00 09 00 0D 02 00 00 00`.

### Notifications

| Opcode | Meaning | Payload |
|---|---|---|
| `0x0004` | Battery | `<count>` then per component: `<type> 01 <percent> <status> 01`; type `02` right / single, `04` left, `08` case; status `01` charging, `02` discharging, `04` disconnected |
| `0x0006` | Ear detection | `<primary> <secondary>`: `00` in ear, `01` out of ear, `02` in case |
| `0x0009` | Control command echo | see table above |
| `0x001D` | Device metadata | name, model, firmware strings (NUL separated) |
| `0x004B` | Conversation awareness speaking level | `02 00 01 <level>` |

AirPods Max report the headset battery as a single component (type `02` or `01`, depending on firmware) — handle both.
