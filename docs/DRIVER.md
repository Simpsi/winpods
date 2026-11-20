# WinPods AAP driver (KMDF L2CAP profile driver)

Status: **spike** (issue #14). The driver in `driver/WinPodsAap/` builds in CI, but nobody has run it on
hardware yet. The user-mode bridge (`DriverAapTransport`, issue #15) is implemented against the IOCTL
contract below (§3) and is equally untested on hardware.

## TL;DR: go / no-go

**Go, as an opt-in, test-signed "experimental" feature. No-go as a default end-user feature until we have
a signing path.**

- **Technically feasible.** AirPods publish an SDP record named "AAP Server" with UUID
  `74ec2172-0bad-4d01-8f77-997b2be0722a` on L2CAP PSM `0x1001` [6]. Windows' Bluetooth enumerator creates a
  devnode for that record, and a client profile driver can bind to it [2]. That driver can open PSM
  `0x1001` with `BRB_L2CA_OPEN_CHANNEL` [1][3]. Three independent open-source Windows projects use this
  approach, and two of them report it working on real AirPods [8][9][10]. MagicPods ships a closed-source
  driver for the same purpose [11].
- **Blocker for normal users: signing.** A test-signed driver needs test mode, and test mode needs Secure
  Boot turned off [13]. Signing for retail machines needs either an EV certificate plus attestation signing
  (which Microsoft now describes as "for testing purposes only" [14][15]) or WHCP/HLK certification.
  Microsoft is tightening kernel trust: cross-signed drivers lost default trust from the April 2026 update
  onwards [16], and that change broke MagicPods' community-signed driver [11].

## 1. Research findings

### 1.1 Why a kernel driver

Windows exposes RFCOMM to user mode through Winsock and WinRT, but it has no user-mode API for raw L2CAP.
Microsoft's sample says it plainly: L2CAP profiles are kernel-mode profile drivers that use the BRB DDIs,
and "RFCOMM based profiles must be developed and accessed using user-mode socket APIs" [1]. AAP runs
directly on L2CAP PSM `0x1001` (4097) [6][7], so it needs a kernel-mode profile driver.

### 1.2 Is the AAP service in SDP? Yes

An `sdptool browse` dump of AirPods on Linux [6] shows:

```
Service Name: AAP Server
Service Class ID List:   UUID 128: 74ec2172-0bad-4d01-8f77-997b2be0722a
Protocol Descriptor List: "L2CAP" (0x0100)  PSM: 4097
Profile Descriptor List:  4b6f7c74-07f4-49de-b0b9-ab4304728f29  Version: 0x0100
```

LibrePods and several Linux/Android tools use the same UUID to find the service [7]. One Windows proof of
concept reports that its SDP parser did not find the PSM on its AirPods Pro [9]. **The driver therefore
hardcodes PSM `0x1001`** and does not parse SDP.

**Not yet verified:** that the record exists on the AirPods Max specifically. MagicAAP lists noise control
for the AirPods Max [11], which suggests it does. This is validation gate 1 in §8.

### 1.3 How a profile driver gets loaded for a remote service

For every service class UUID in a paired device's SDP records, the Bluetooth stack generates PnP IDs [2]:

- hardware IDs `BTHENUM\{ServiceGUID}_VID&nnnnnnnn_PID&nnnn` (VID/PID come from the remote's PnP Information
  record; for Apple this is `_VID&0001004c_PID&<model>`, e.g. `PID&200a` for AirPods Max) and
  `BTHENUM\{ServiceGUID}_LOCALMFG&nnnn`
- the compatible ID `BTHENUM\{ServiceGUID}`, which is the most generic match.

All three Windows projects observed that Windows creates this devnode for paired AirPods without any
driver installed, typically shown as an unknown Bluetooth device [8][9][10]. Our INF matches the
**compatible ID** `BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}`, so one INF covers every AirPods and
Beats model that publishes the record. The driver becomes the function driver above the BthEnum PDO, which
gives us:

- the remote address, via `IOCTL_INTERNAL_BTHENUM_GET_DEVINFO`;
- the profile driver DDI, via `GUID_BTHDDI_PROFILE_DRIVER_INTERFACE`;
- one devnode per paired AirPods, which appears and disappears with pairing.

Other load mechanisms we looked at:

| Option | When to use | Notes |
|---|---|---|
| **A. Client profile driver on the remote's SDP devnode (chosen)** | Default | No filter driver and no extra user step. This is the same setup as the `bthecho` client [1]. |
| B. `BluetoothSetServiceState(..., &AAP_UUID, BLUETOOTH_SERVICE_ENABLE)` | If a model does not get the devnode automatically | Asks BthEnum to enumerate the service [5]. The docs warn that unsupported GUIDs return `ERROR_SERVICE_DOES_NOT_EXIST`, so this needs testing. |
| C. Local service (`BluetoothSetLocalServiceInfo` creates a `BTHENUM\{guid}` devnode for the local radio) | If the remote record is missing entirely | The same driver could open the channel to the address passed in `CONNECT`, and the IOCTL contract already carries it. Needs an installer step with `SE_LOAD_DRIVER_NAME` [2]. |
| D. Lower filter on the radio (BthPS3PSM style [12]) | Never for AAP | Only needed to intercept *incoming* connections on reserved PSMs (the PS3 controller case). Much more invasive. |

### 1.4 How others do it

| Project | Approach | State |
|---|---|---|
| **MagicPods** (closed source) [11] | Separate "MagicAAP" driver for noise control, conversation awareness and accurate battery | The official build is unsigned and "requires Windows to be in Test Mode". A community-signed build "works on Windows versions prior to the April 2026 update". |
| **ntpods** (GPL-3.0) [8] | KMDF profile driver bound to `BTHENUM\{74ec2172-…}`, `BRB_L2CA_OPEN_CHANNEL` to `0x1001` | Reported working day to day: battery, ANC, ear detection. Findings: ERTM never reaches the wire, so use Basic mode. The inbound MTU in `ConfigIn` matters (1691, like Android). Opening an extra idle ATT channel stalled AAP. We use their findings only, no code (license). |
| **mousepods** `aap-poc` (MS-PL + Apache-2.0) [9] | Modified Microsoft `bthecho` client: INF bound to the same compatible ID, PSM fixed to `0x1001`, Basic mode | Tested on AirPods Pro in a Windows 11 VM with a USB dongle (motion stream at about 83 packets/s). Builds with VS 2022 and WDK NuGet 10.0.26100. |
| **librepods-windows** [10] | KMDF skeleton that matches `{74ec2172-…}` (and a second Apple UUID, `4715650b-…`), real BRBs | Not validated on hardware. |
| **BthPS3** (BSD-3) [12] | Profile driver plus lower filter on the radio; production-signed installer | A different problem: incoming L2CAP on reserved PSMs. It shows that a signed, community-maintained Bluetooth profile driver can be shipped. |

## 2. Driver design

```
 WinPods.App ── DriverAapTransport ──(DeviceIoControl, GUID_DEVINTERFACE_WINPODS_AAP)──┐
                                                                                      v
                                       ┌───────────────────────────────────────────────────┐
                                       │ WinPodsAap.sys (KMDF FDO, exclusive handle)       │
                                       │  default queue (parallel, PASSIVE) -> BRBs        │
                                       └──────────────────────┬────────────────────────────┘
                                         IOCTL_INTERNAL_BTH_SUBMIT_BRB (default I/O target)
                                       ┌──────────────────────v────────────────────────────┐
                                       │ BthEnum PDO  BTHENUM\{74ec2172-…}_VID&0001004c_…  │
                                       ├───────────────────────────────────────────────────┤
                                       │ bthport.sys -> bthusb / radio ─── ACL ─── AirPods │
                                       └───────────────────────────────────────────────────┘
```

### 2.1 Files

| File | Content |
|---|---|
| `driver/WinPodsAap/Public.h` | **Shared contract:** interface GUID, IOCTL codes, structs (kernel and user mode) |
| `driver/WinPodsAap/Driver.h` | Device context, prototypes |
| `driver/WinPodsAap/Driver.c` | `DriverEntry`, `EvtDeviceAdd`, PnP/power/file callbacks |
| `driver/WinPodsAap/Queue.c` | Queues, IOCTL dispatch with buffer validation, `EvtIoStop` |
| `driver/WinPodsAap/L2cap.c` | Channel state machine, open/close/transfer BRBs, indication callback |
| `driver/WinPodsAap/WinPodsAap.inf` | Binds to `BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}`, device SDDL, KMDF 1.15 |
| `driver/WinPodsAap/WinPodsAap.vcxproj` | KMDF project, x64 + ARM64, Debug/Release, test-signed |
| `driver/WinPodsAap/install.ps1` | Install/uninstall, test mode on/off, BitLocker check, certificate cleanup (§5) |
| `driver/tests/Test-InstallScript.ps1` | CI smoke tests for `install.ps1` (§5.6) |

### 2.2 Device interface and IOCTLs

Device interface GUID: **`{a049fdf2-309e-496e-a914-5206f78f740c}`** (`GUID_DEVINTERFACE_WINPODS_AAP`).
Each paired AirPods with the AAP record gets its own devnode and interface instance. The device is
**exclusive**: only one handle can be open at a time. All IOCTLs use `METHOD_BUFFERED`.

| IOCTL | Code | Access | Input | Output | Behaviour |
|---|---|---|---|---|---|
| `CONNECT` | `0x8A50E000` | R/W | `WINPODS_AAP_CONNECT_IN` (16 bytes, exact) | none | Opens the channel to PSM `0x1001` and pends until it is open. Cancel it with `CancelIoEx`. Succeeds immediately if this handle already holds an open channel. |
| `SEND` | `0x8A50A004` | W | raw AAP packet, 1–2048 bytes and ≤ negotiated out MTU | none | Completes when the stack has accepted the packet. |
| `RECEIVE` | `0x8A506008` | R | none | buffer **≥ 2048** bytes | Pends until one L2CAP packet arrives; `Information` = packet length. Fails when the channel closes. |
| `DISCONNECT` | `0x8A50E00C` | R/W | none | none | Closes the channel and completes once it is closed. Succeeds if the channel is already closed. |
| `GET_STATUS` | `0x8A506010` | R | none | `WINPODS_AAP_STATUS` (40 bytes) | Snapshot of state, remote address, MTUs and counters. |

```c
typedef struct _WINPODS_AAP_CONNECT_IN {   // 16 bytes
    ULONG     Size;              // = 16
    ULONG     Flags;             // WINPODS_AAP_CONNECT_FLAG_REQUIRE_ACL (0x1); other bits rejected
    ULONGLONG BluetoothAddress;  // expected remote BTH_ADDR, 0 = this devnode's device
} WINPODS_AAP_CONNECT_IN;

typedef struct _WINPODS_AAP_STATUS {       // 40 bytes
    ULONG     Size;              // = 40
    ULONG     InterfaceVersion;  // 1
    ULONG     State;             // 0 Disconnected, 1 Connecting, 2 Connected, 3 Disconnecting
    LONG      LastStatus;        // NTSTATUS of the last channel event
    ULONGLONG RemoteAddress;     // BTH_ADDR of this devnode's AirPods (0 = unknown)
    USHORT    Psm;               // 0x1001
    USHORT    InMtu, OutMtu;     // negotiated, 0 when not connected
    USHORT    Reserved;
    ULONG     PacketsSent, PacketsReceived;
} WINPODS_AAP_STATUS;
```

`WINPODS_AAP_CONNECT_FLAG_REQUIRE_ACL` makes the driver check `BDIF_CONNECTED` first. If Windows has no
ACL link to the AirPods, `CONNECT` fails with `STATUS_DEVICE_NOT_CONNECTED` instead of paging them. Paging
could pull the AirPods away from a phone. The bridge should always set this flag.

Errors (NTSTATUS, and the Win32 error that `DeviceIoControl` reports):

| Situation | NTSTATUS | Win32 |
|---|---|---|
| Bad sizes, flags or address | `STATUS_INFO_LENGTH_MISMATCH` / `STATUS_INVALID_PARAMETER` / `STATUS_INVALID_BUFFER_SIZE` / `STATUS_BUFFER_TOO_SMALL` | 24 / 87 / 1784 / 122 |
| Channel not open (SEND/RECEIVE), or no ACL link with `REQUIRE_ACL` | `STATUS_DEVICE_NOT_CONNECTED` | 1167 |
| Channel busy (connecting/disconnecting, or owned by another handle) | `STATUS_INVALID_DEVICE_STATE` | 1 or 22, depending on mapping; treat as "retry later" |
| Remote address unknown or BthEnum query failed | `STATUS_DEVICE_NOT_READY` | 21 |
| Cancelled (CancelIoEx, power-down, removal) | `STATUS_CANCELLED` | 995 |
| Channel closed under a pending RECEIVE | stack status, e.g. `STATUS_CONNECTION_DISCONNECTED` | various |

Read `GET_STATUS.LastStatus` for the reason behind a disconnect: `STATUS_REMOTE_DISCONNECT` (`0xC000013C`)
means the AirPods closed the channel, `STATUS_LOCAL_DISCONNECT` (`0xC000013B`) means we did.

### 2.3 Channel lifecycle

```
Disconnected ──CONNECT──> Connecting ──open ok──> Connected
     ^                        │                        │  DISCONNECT, handle cleanup, remote
     │        open failed /   │                        │  disconnect, power-down, removal
     │        cancelled       v                        v
     └──────────────── Disconnected <──close done── Disconnecting
```

- **Open:** `BRB_L2CA_OPEN_CHANNEL` with the remote address from BthEnum and PSM `0x1001`, in **Basic mode**
  (no ERTM; see §1.4). `ConfigIn.Mtu` proposes an inbound MTU of 1691 and `ConfigOut.Mtu` accepts 48–672.
  The BRB also sets `CALLBACK_DISCONNECT`, `ReferenceObject` = our WDM device object, and
  `IncomingQueueDepth` = 32. The `CONNECT` request itself carries the BRB, so `CancelIoEx` cancels the
  open inside bthport.
- **Transfers:** each `SEND`/`RECEIVE` request carries a `BRB_L2CA_ACL_TRANSFER` in its request context
  (no allocations on the I/O path) and is forwarded to bthport. A `RECEIVE` stays pending in bthport until
  data arrives. While no `RECEIVE` is pending, bthport buffers up to 32 packets.
- **Close:** `BRB_L2CA_CLOSE_CHANNEL` from a preallocated request. Five things trigger it: `DISCONNECT`;
  cleanup of the owning handle (the app exits or crashes); `IndicationRemoteDisconnect` (the AirPods went
  to sleep, switched host, or lost the link); `EvtDeviceSelfManagedIoSuspend` (sleep or disable); and
  `EvtDeviceSelfManagedIoCleanup` (removal, where the driver waits until the channel is closed).
  A close requested while the channel is still `Connecting` sets `CloseOnConnect`, so the open completion
  closes it straight away.

### 2.4 Safety measures

- **Buffer validation:** exact input size for `CONNECT` (`Size` and `Flags` are re-checked on a private
  copy), 1–2048 bytes and ≤ out MTU for `SEND`, ≥ 2048 bytes for `RECEIVE` (packets are never truncated),
  and ≥ 40 bytes for `GET_STATUS`. Unknown IOCTLs get `STATUS_INVALID_DEVICE_REQUEST`.
- **No stale `Information`:** every completion sets `Information` explicitly (`0`, the packet length, or
  `sizeof(STATUS)`). With `METHOD_BUFFERED`, a value inherited from the lower driver would make the I/O
  manager copy too many bytes back to user mode. A received length larger than the buffer passed down is
  rejected.
- **IRQL:** queue callbacks run at `PASSIVE_LEVEL` (`CONNECT` may query BthEnum synchronously, with a 5 s
  timeout). Completion routines and the indication callback are DISPATCH-safe: spinlock only, no waits,
  no paged code. Waiting for the close happens only in PnP/power callbacks at PASSIVE.
- **Surprise removal and power:** `EvtIoStop` cancels sent requests, so removal and sleep never wait for
  the AirPods. The pattern comes from `bthecho`, whose comment says that without it "Queue stop would wait
  indefinitely … during surprise remove" [1]. `DISCONNECT` waiters sit in a non-power-managed manual queue.
  If a send fails because the target is already stopped, the close completes inline.
- **Access control:** the INF sets the device SDDL `D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)`: SYSTEM and
  admins get full access, interactive users get read/write (the tray app runs unelevated), nobody else
  gets anything. The device also uses `FILE_DEVICE_SECURE_OPEN`, an exclusive handle, and IOCTL access
  bits (`SEND` needs write access, `RECEIVE`/`GET_STATUS` need read access). The driver can only reach
  PSM `0x1001` on the one device it is bound to.
- **Compatibility:** KMDF 1.15 on x64 (Windows 10 1507+) and 1.23 on ARM64. No pool allocations, which
  keeps the driver compatible with Memory Integrity (HVCI); still to be verified with HVCI on.

## 3. User-mode bridge: `DriverAapTransport` (issue #15)

Implemented in `src/WinPods.Platform.Windows/Aap/`. `DriverAapTransport` implements Core's `IAapTransport`
and stays a raw pipe: Core sends the handshake and notification requests from PROTOCOL.md §2 through
`SendAsync` and parses what `PacketReceived` delivers.

| File | Content |
|---|---|
| `AapDriverInterop.cs` | C# mirror of `Public.h`: interface GUID, IOCTL codes, `AapConnectIn` (16 bytes) and `AapStatus` (40 bytes) with `LayoutKind.Explicit` and an offset table, cfgmgr32 `CM_Get_Device_Interface_List(_Size)W`, kernel32 `CreateFileW`/`DeviceIoControl`/`GetOverlappedResult`/`CancelIoEx`, and a blocking overlapped IOCTL helper |
| `DriverAapTransport.cs` | Availability probe, event raising |
| `DriverAapTransport.Channel.cs` | Connect, send, disconnect, dispose, reader thread |

- **Availability.** `IsAvailable` is true when `CM_Get_Device_Interface_List` returns at least one present
  instance of `{a049fdf2-…}`. Otherwise `UnavailableReason` is "WinPods Bluetooth driver not installed —
  see docs/DRIVER.md" (no `HKLM\SYSTEM\CurrentControlSet\Services\WinPodsAap` key) or "Driver installed,
  but the AirPods AAP service was not found". `UnavailableKind` is the machine-readable counterpart:
  `DriverNotInstalled` or `ServiceNotFound` respectively, and `None` while available. The same probe sets
  the kind and the reason together, so they always match. The probe runs in the constructor and every 10 s
  on a timer; Core's `DeviceManager` re-reads the properties on its own 5 s refresh.
- **ConnectAsync(address).** Opens every interface instance with `CreateFile(GENERIC_READ|GENERIC_WRITE,
  share 0, FILE_FLAG_OVERLAPPED)`, reads `GET_STATUS` (interface version must be 1) and keeps the handle
  whose `RemoteAddress` equals the address; a devnode that reports address 0 is the fallback. Then
  `CONNECT {16, REQUIRE_ACL, address}` with a 15 s timeout; the `CancellationToken` maps to `CancelIoEx`.
  Failures are logged (1167 means Windows has no ACL link, so the driver refused to page the AirPods) and
  return `false`. On success: `ConnectionChanged(true)`, then the reader thread starts.
- **Overlapped I/O, blocking waits.** The handle must be overlapped: on a synchronous handle the I/O
  manager serializes all requests, so a pending `RECEIVE` would block every `SEND`. Each IOCTL waits on its
  own event. Buffers and the `OVERLAPPED` live in native memory and are freed only after the request has
  completed; a request that ignores `CancelIoEx` for 5 s has its memory leaked on purpose instead of freed
  under the kernel. The `SafeFileHandle` is ref-counted for the duration of each request.
- **Reader.** One background thread issues one blocking `RECEIVE` (2048-byte buffer) at a time and raises
  `PacketReceived` with a copy of the bytes. When `RECEIVE` fails without us stopping it, the driver has
  closed the channel (remote disconnect, link loss, sleep, removal): the reader logs `GET_STATUS.LastStatus`,
  sends `DISCONNECT`, closes the handle and raises `ConnectionChanged(false)`. Core's `DeviceManager` then
  reconnects on its own. It starts an AAP session in three cases: a device connects, the transport reconnects
  by itself, or the driver interface becomes available while a device is connected. The last case is checked
  on the 5 s refresh, so a driver that is installed while the AirPods are connected is picked up without a
  reconnect. A failed connect or setup, or a channel that closes while the device stays connected, is
  retried with backoff (2 s, 4 s, 8 s … capped at 60 s). The backoff restarts after a successful setup, a
  disconnect or a device change. Nothing is retried while the transport is unavailable; its return starts a
  session right away. The default noise mode (`DefaultNoiseControlOnConnect`) is applied once per device
  connection, after the first successful setup. A session re-established after a dropped channel keeps
  whatever mode was set in the meantime.
- **SendAsync.** 1–2048 bytes, `SEND` with a 5 s timeout. Throws `InvalidOperationException` when no channel
  is open and `IOException` when the driver rejects the packet; Core catches and logs both.
- **DisconnectAsync / DisposeAsync.** `CancelIoEx`, `DISCONNECT` (3 s), join the reader for up to 2 s while
  repeating `CancelIoEx` (it only cancels requests that were already issued), close the handle and raise
  `ConnectionChanged(false)`. Never throws. `DisposeAsync` also stops the availability timer.
- **Events** fire on thread-pool threads or the reader thread, never under a lock, and handler exceptions are
  logged and swallowed. `ConnectionChanged(false)` is raised exactly once per channel, whichever side closed it.

## 4. Build

- **CI:** `.github/workflows/driver.yml`, on `windows-2022`. Build matrix: Release/Debug × x64/ARM64. The
  runner image ships Visual Studio 2022 17.14 with the Spectre-mitigated libraries, **Windows Driver Kit
  10.1.26100.4202, the WDK VS extension 10.0.26100.16** and SDK 10.0.26100.0 [17], so no WDK download is
  needed. The workflow builds `driver\WinPodsAap\WinPodsAap.vcxproj` with `msbuild` and uploads the
  test-signed package (`.sys`, `.inf`, `.cat`, `.cer`, `.pdb`, `install.ps1`) as an artifact. A second job,
  `install-script`, lints and smoke-tests `install.ps1` against that package (§5.6). Release packages are
  attached only when both jobs pass. The workflow runs only when `driver/**` or the workflow changes. The .NET
  workflow (`ci.yml`) is untouched, and the driver project is not part of `WinPods.slnx`.
- **WDK tooling quirks on this image:**
  - The MSBuild InfVerif task cannot load `x86\InfVerif.dll`. It logs an error without failing the
    build, so the workflow runs the standalone `infverif.exe /w` (Windows Driver rules) on the stamped
    INF as a separate step.
  - ApiValidator fails for ARM64 binaries on an x64 host (`aitstatic` exit 193). It is disabled for
    ARM64 in the vcxproj; x64 keeps the WDK default.
- **If the WDK disappears from the image:** restore the NuGet packages `Microsoft.Windows.SDK.CPP`,
  `Microsoft.Windows.SDK.CPP.x64` and `Microsoft.Windows.WDK.x64` (10.0.26100.x; 10.0.28000 needs VS 2026)
  with `nuget restore`, as Microsoft's own samples CI and [9] do, and point msbuild at them.
- **Local build:** VS 2022 with "Desktop development with C++", the Spectre-mitigated libraries, the
  Windows SDK 10.0.26100 and the WDK 10.0.26100 (installer or NuGet). Then run
  `msbuild driver\WinPodsAap\WinPodsAap.vcxproj /p:Configuration=Release /p:Platform=x64`. The output goes
  to `driver\WinPodsAap\build\x64\Release\WinPodsAap\`, and the test certificate to `...\Release\WinPodsAap.cer`.

## 5. Install (test signing, development machines only)

> Test mode lowers system security. Use a spare machine or VM with Bluetooth passthrough. Some anti-cheat
> software refuses to run in test mode. Have the BitLocker recovery key at hand before you change Secure Boot
> or the boot configuration (<https://aka.ms/myrecoverykey>, or `manage-bde -protectors -get C:` as
> administrator).

`driver/WinPodsAap/install.ps1` does every step. It ships next to the driver files in the CI artifact and in
the release zip (`WinPodsAap-<platform>-Release-testsigned.zip`). Run it from an elevated **Windows
PowerShell** (5.1, the one `runas` starts); it keeps `#Requires -RunAsAdministrator`.
`Get-Help .\install.ps1 -Full` shows the same reference as this section.

### 5.1 First install

1. `.\install.ps1 -SuspendBitLocker`: suspends BitLocker on the Windows drive for the next two restarts. It
   does nothing if BitLocker does not protect the drive.
2. Turn off **Secure Boot** in the firmware settings. Otherwise `bcdedit` answers "The value is protected by
   Secure Boot policy" [13], and the script stops with exit code 21.
3. `.\install.ps1 -EnableTestSigning -SuspendBitLocker`, then restart. A "Test Mode" watermark appears.
   `-EnableTestSigning` only turns test mode on; it never installs the driver.
4. Pair the AirPods in Settings and connect them once. Device Manager then shows a devnode
   `BTHENUM\{74EC2172-0BAD-4D01-8F77-997B2BE0722A}_VID&0001004C_PID&…` without a driver.
5. `.\install.ps1`. The script first checks that `WinPodsAap.cer` signed `WinPodsAap.cat`; it refuses to trust
   any other certificate. It then removes the older WinPods test certificates it can prove are WinPods' (§5.5), trusts
   `WinPodsAap.cer` in `LocalMachine\Root` and `LocalMachine\TrustedPublisher`, and runs
   `pnputil /add-driver WinPodsAap.inf /install`. Last, it lists the AAP devnodes and the driver each one uses.
6. Check that Device Manager shows "WinPods AAP (AirPods accessory protocol)" under *Bluetooth* without an
   error. The debug output (DebugView, IHVDRIVER filter) shows `WinPodsAap: started for <address>`.

To install a newer build, repeat step 5.

### 5.2 Back to normal

1. Run `.\install.ps1 -Uninstall -DisableTestSigning -SuspendBitLocker`. The script:
   - checks BitLocker first; if that check refuses, nothing is removed,
   - removes every `WinPodsAap.inf` package: `Get-WindowsDriver` finds the `oemNN.inf`, then
     `pnputil /delete-driver oemNN.inf /uninstall /force` removes it,
   - removes the WinPods test certificates (§5.5). If you installed a released package (`v0.1.0-alpha.2`)
     with an older script, add `-RemoveLegacyWinPodsCerts` to remove its certificate too,
   - runs `bcdedit /set testsigning off`. If removing the driver failed, it skips this and leaves the boot
     configuration unchanged.
2. Restart, then turn Secure Boot back on in the firmware settings. BitLocker resumes by itself after the
   second restart.

`-Uninstall` alone keeps test mode on. `-DisableTestSigning` alone only turns test mode off.

### 5.3 Parameters

| Parameter | Effect |
|---|---|
| *(no action switch)* | **Install** (§5.1 step 5). Needs test mode (exit 20 otherwise) and a complete package. |
| `-EnableTestSigning` | `bcdedit /set testsigning on`, nothing else. Does nothing (exit 0) if the current boot is already in test mode. Exit 21 while Secure Boot is on. Runs the BitLocker check first. Restart afterwards. |
| `-DisableTestSigning` | `bcdedit /set testsigning off`, after the BitLocker check. Does nothing (exit 0) if Secure Boot is on and test mode is not active, because Windows ignores test signing then. Restart afterwards and turn Secure Boot back on. |
| `-Uninstall` | Removes all `WinPodsAap.inf` packages and the provably-WinPods test certificates (§5.5). With `-DisableTestSigning`, the same run turns test mode off afterwards. |
| `-RemoveLegacyWinPodsCerts` | Only with install or `-Uninstall`: also remove the certificates of released WinPods packages, matched by their hardcoded thumbprints (§5.5). Without it they are listed as "not removed (use -RemoveLegacyWinPodsCerts)", and the result message says how many were kept. |
| `-SuspendBitLocker` | With `-EnableTestSigning` / `-DisableTestSigning`: suspend BitLocker for the next **2** restarts before `bcdedit` runs (`Suspend-BitLocker -RebootCount 2`, or `manage-bde -protectors -disable C: -RebootCount 2`). An existing suspension is renewed. **On its own:** only suspend, e.g. before you change Secure Boot in the firmware. |
| `-IUnderstandBitLockerRisk` | Only with `-EnableTestSigning` / `-DisableTestSigning`: continue when the BitLocker status **cannot be determined**. It never overrides a drive that is known to be protected. |
| `-PackageDir <folder>` | Package folder. Default: the script's folder. Required for install. `-Uninstall` uses it, if it exists, to recognize that build's certificate. The other actions ignore it. |
| `-LogPath <file>` | Transcript path. Default: `%ProgramData%\WinPods\install-<yyyyMMdd-HHmmss>.log`. An existing file is overwritten, so one file holds one run. The script refuses symbolic links and junctions. |
| `-PauseOnError` | On failure, wait for Enter before the window closes. |
| `-WhatIf` | Dry run: every check runs and the script prints what it would change, without changing anything. The exit codes match a real run (e.g. 30 if BitLocker would block), so it works as a preflight. |

**Allowed combinations:**

- Exactly one action.
- On the two test mode actions, optionally `-SuspendBitLocker`, `-IUnderstandBitLockerRisk`, or both.
- On install and `-Uninstall`, optionally `-RemoveLegacyWinPodsCerts`.
- `-PackageDir`, `-LogPath`, `-PauseOnError` and `-WhatIf` on any action.
- `-Uninstall -DisableTestSigning` is the one combined action.

Everything else exits with 2. Examples: `-EnableTestSigning -DisableTestSigning`,
`-EnableTestSigning -Uninstall`, `-IUnderstandBitLockerRisk` without a test mode action,
`-Uninstall -SuspendBitLocker` without `-DisableTestSigning`, or `-RemoveLegacyWinPodsCerts` with
`-EnableTestSigning`, with `-DisableTestSigning` alone, or with `-SuspendBitLocker` alone.

### 5.4 Result line, log and exit codes

Every run writes a transcript and ends with exactly one line on the success output stream. That line is also
the last line of the log:

```
WINPODS_RESULT=<exit code>;<message>
```

The message is a single line written for the user. Split at the **first** `;`. The app starts the script
through ShellExecute `runas`, so it cannot read stdout. It should pass `-LogPath` and, after the process
exits, read the last line of that file that starts with `WINPODS_RESULT=`. The log also contains:

- the script's detailed output,
- `ERROR: <message>` on failure,
- the output of `bcdedit`, `pnputil` and `manage-bde`.

| Code | Meaning | What the user can do |
|---|---|---|
| 0 | Success. The message says if a restart is needed: always after a real `-EnableTestSigning` / `-DisableTestSigning`, and after an install or removal that `pnputil` reports with 3010. | Follow the message. |
| 1 | Unexpected error. PowerShell itself also returns 1, **without a log**, when the parameters cannot be bound or the script is not elevated. | Show the log. |
| 2 | Invalid parameter combination (§5.3). | Bug in the caller. |
| 3 | 32-bit PowerShell on 64-bit Windows. | Start `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`. |
| 10 | Driver package incomplete: folder, `WinPodsAap.inf`, `.sys` or `.cat` missing. | Choose the extracted package folder. |
| 11 | Package certificate problem: `WinPodsAap.cer` missing or unreadable, or it did not sign `WinPodsAap.cat`. | Download the package again. |
| 20 | Test mode is not active (install). | Run `-EnableTestSigning`, restart. |
| 21 | Secure Boot is on, so test mode cannot be turned on. | `-SuspendBitLocker`, turn off Secure Boot in the firmware, try again. |
| 22 | `bcdedit` failed (its first output line is in the message). | Show the log. |
| 30 | BitLocker protects the Windows drive and is not suspended. Nothing was changed. | Run again with `-SuspendBitLocker`. |
| 31 | BitLocker status unknown (no BitLocker cmdlets, no WMI class, `manage-bde` missing or its output localized). Nothing was changed. | Run again with `-SuspendBitLocker` (recommended) or `-IUnderstandBitLockerRisk`. |
| 32 | Suspending BitLocker failed or is not possible, or the drive still reports protection on afterwards. Nothing was changed. | Suspend it in Control Panel, then run again. |
| 40 | Adding or removing a certificate failed. | Show the log. |
| 50 | `pnputil` could not install the driver, or it added the package but the AAP devnode kept another driver (`pnputil` 259 while a devnode exists). | Show the log and `%windir%\INF\setupapi.dev.log`. |
| 51 | A driver package could not be removed, or the driver store could not be read. | Show the log. |

If `pnputil /add-driver` returns 259 while no AAP devnode exists yet, the script reports success: the
package is staged and binds when the AirPods' devnode appears.

**BitLocker check.** Before any `bcdedit` change, the script reads the protection status of the Windows
drive. It tries three sources in order:

1. `Get-BitLockerVolume`,
2. WMI `Win32_EncryptableVolume`,
3. `manage-bde -status`. Only English output counts; anything else is treated as unknown.

It never changes the boot configuration while protection is on and not suspended. "Off" covers both a
decrypted drive and a suspended one.

### 5.5 Test certificates

The WDK test-signs every CI build with a new self-signed certificate,
`CN="WDKTestCert runneradmin,<FILETIME>"`. `runneradmin` is the GitHub runner account. The private key dies
with the runner. Trusting the certificate as a root on a dev machine is acceptable for testing. **It is not a
distribution mechanism.**

Other projects built on GitHub-hosted Windows runners get the same kind of subject. The script therefore
removes only certificates it can prove are WinPods'. It looks in `LocalMachine\Root` and
`LocalMachine\TrustedPublisher` and lists every match in the log with its action and reason:

| Certificate | Default | With `-RemoveLegacyWinPodsCerts` |
|---|---|---|
| Signed this package's catalog, or a `WinPodsAap.inf` package in the driver store | removed | removed |
| Has the friendly name `WinPods AAP test certificate`, which the script gives every certificate it trusts | removed | removed |
| Signer of a released WinPods package, matched by thumbprint (below) | listed as "not removed (use -RemoveLegacyWinPodsCerts)" | removed |
| Any other self-signed `WDKTestCert runneradmin,<digits>` certificate | listed as "not provably WinPods; not removed" | listed, not removed |

Install never removes the certificate it is about to trust. Reinstalling a newer build still replaces the
previous build's certificate, because the previous package is in the driver store (rule 1).

Signers of the released driver packages, read from each release zip's `.cer` and checked against its `.cat`.
`v0.1.0-alpha.1` shipped no driver package.

| Release package | Subject | Thumbprint (SHA-1) |
|---|---|---|
| `v0.1.0-alpha.2` x64 | `WDKTestCert runneradmin,134395985897874732` | `2924E615707C84D918C71CEA3A123B5ED814CD7B` |
| `v0.1.0-alpha.2` ARM64 | `WDKTestCert runneradmin,134395985863530623` | `A5A1B548561EC11C69E52689342FF71DF110F2B1` |

Older installers trusted these certificates without the friendly name. Packages from this version on are
marked when they are trusted, so later releases don't need entries here.

### 5.6 CI checks

The `install-script` job in `driver.yml` runs on Windows PowerShell 5.1:

- It checks that `install.ps1` is ASCII and parses.
- It runs PSScriptAnalyzer on `install.ps1`. Errors fail the build.
- It runs `driver/tests/Test-InstallScript.ps1`, which exercises the script against the x64 Release package
  on the disposable, elevated runner.

The test script covers usage errors, package and certificate checks, and `-WhatIf` runs of every boot path.
It also runs real uninstalls against these certificates:

- a marked certificate,
- the build's own CI certificate,
- the real `v0.1.0-alpha.2` x64 certificate, which the job downloads from the release,
- a `WDKTestCert someone,…` decoy and an unrelated certificate.

The default uninstall must remove only the marked certificate. With `-PackageDir` pointing at the package,
the CI certificate goes too. The alpha.2 certificate goes only with `-RemoveLegacyWinPodsCerts`. The decoys
survive every run. Each run must end with a `WINPODS_RESULT` line that matches its exit code and appears in
its log.

## 6. Risks

| Risk | Impact | Mitigation |
|---|---|---|
| **Signing / distribution** | Test mode requires Secure Boot off [13]. That is unacceptable for normal users and breaks some anti-cheat software and Windows security features. Attestation signing needs an EV certificate and a Partner Center account, and is now labelled "for testing purposes only" (it still loads on Windows 10/11 desktop) [14][15]. Retail/Windows Update distribution needs WHCP/HLK. From April 2026, Windows 11 24H2+ only trusts WHCP-signed and allow-listed kernel drivers by default; how this treats attestation signatures is unclear [16]. | Ship the driver as an **optional, clearly labelled experimental** add-on. Keep everything in M1 working without it (it already does). Decide on an EV certificate plus attestation signing before any public release, and re-check the kernel trust policy at that point. |
| **Windows updates** | Microsoft could stop enumerating the vendor UUID (for example by adding it to `bth.inf`'s unsupported list [2]), change bthport behaviour (ERTM handling, MTU negotiation), or tighten driver policy (see the MagicPods breakage [11]). | Use only documented DDIs (BRB, KMDF). Make the bridge degrade to "driver unavailable" instead of failing. Keep load mechanisms B and C (§1.3) as fallbacks. Run a CI build against each new WDK. |
| **HFP/A2DP coexistence** | AAP is one more L2CAP channel on the existing ACL link, next to A2DP/AVRCP/HFP, just as on iOS, macOS and Linux [7]. Three risks remain. Opening the channel *pages* the AirPods when no link exists, which could steal them from a phone. Apple uses AAP for automatic switching, so holding the channel may change the AirPods' switching decisions. A second idle channel has been seen to stall AAP [8]. | `REQUIRE_ACL` (connect only while Windows is already connected). Exactly one channel, and no other L2CAP/ATT channels. The handle closes when the app exits. Test switching between the PC and an iPhone. |
| **Model / firmware variance** | The AirPods Max (H1) SDP record is unverified. The PSM is missing from SDP on some models [9]. MTU requirements differ between models [8][9]. | PSM hardcoded to `0x1001`. Inbound MTU 1691. Validation gate 1 below. |
| **Kernel bugs** | Any crash is a bugcheck. | Small surface: about 900 lines, no pool allocations, every length validated. Before shipping: Driver Verifier plus KMDF Verifier, CodeQL/SDV, and stress testing (sleep/resume, Bluetooth off/on, unpair while connected, app crash). |
| **Exclusive handle** | A second tool (diagnostics) cannot open the device while WinPods runs. | Intended for now. Revisit if needed (multi-handle would need per-file ownership, which the state machine already tracks). |
| **Non-Microsoft Bluetooth stacks** | Legacy vendor stacks (Widcomm/Toshiba) don't implement the BRB DDIs. | Unsupported. Current Intel, Realtek, MediaTek and Qualcomm radios use the in-box Microsoft stack. |

Known gaps in the skeleton (all deliberate for a spike):

- `CONNECT` cannot be cancelled by the driver itself, only through the caller's `CancelIoEx` or `EvtIoStop`.
- A pending `CONNECT` that succeeds during power-down is closed best-effort.
- No WPP tracing (only `DbgPrintEx`).
- Not yet built with `/analyze`.

## 7. Recommendation

**Go**, with the scope limited as follows:

1. Do #15 (`DriverAapTransport`) against this IOCTL contract.
2. Run the hardware validation gates below on a test-mode machine with AirPods Max. If gate 1 or 2 fails,
   try fallback B or C (§1.3) before giving up.
3. In parallel, the project owner decides whether to buy an EV code-signing certificate for attestation
   signing (yearly cost plus Partner Center registration). Without it, noise control remains a
   developer/enthusiast feature that needs test mode. That is what MagicPods' official MagicAAP build does
   today [11].

## 8. Hardware validation gates (for #15)

1. The paired **AirPods Max** show a devnode `BTHENUM\{74ec2172-…}` (check with
   `Get-PnpDevice | ? InstanceId -like 'BTHENUM\{74EC2172*'`).
2. The driver starts, `GET_STATUS.RemoteAddress` is correct, and `CONNECT` succeeds while the AirPods are
   connected. It fails with 1167 when they are not.
3. The handshake gets a response. Battery (`0x0004`), ear detection (`0x0006`) and listening mode
   (`0x0009/0x0D`) arrive, and setting ANC / Transparency works.
4. The driver survives sleep/resume, Bluetooth off/on, AirPods into the case/sleep, unpair while
   connected, and the app being killed. Driver Verifier stays clean throughout.
5. Music playback (A2DP) and a call (HFP) are not disturbed. Automatic switching to and from an iPhone
   still works.

## Sources

1. Microsoft, *Bluetooth Echo L2CAP Profile Driver* (`bthecho`) sample, Windows-driver-samples:
   <https://github.com/microsoft/Windows-driver-samples/tree/main/bluetooth/bthecho>
2. Microsoft Learn, *Installing a Bluetooth Device* (PnP IDs, client- and server-side installation):
   <https://learn.microsoft.com/en-us/windows-hardware/drivers/bluetooth/installing-a-bluetooth-device>
3. Microsoft Learn, `_BRB_L2CA_OPEN_CHANNEL`:
   <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_l2ca_open_channel>;
   `PFNBTHPORT_INDICATION_CALLBACK`:
   <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/nc-bthddi-pfnbthport_indication_callback>
4. Microsoft Learn, `_BRB_L2CA_REGISTER_SERVER` (server-side, for contrast):
   <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_l2ca_register_server>
5. Microsoft Learn, `BluetoothSetServiceState`:
   <https://learn.microsoft.com/en-us/windows/win32/api/bluetoothapis/nf-bluetoothapis-bluetoothsetservicestate>
6. AirPods SDP record dump (`sdptool browse`, Linux), Hoamail/Earphone:
   <https://github.com/Hoamail/Earphone/blob/HEAD/data/sdp-linux.txt>
7. LibrePods (AAP definitions; Android service uses the AAP UUID):
   <https://github.com/librepods-org/librepods>
8. arctumn/ntpods, `windows/drivers/aap` (NTPodsAAP KMDF driver, GPL-3.0; findings cited, no code used):
   <https://github.com/arctumn/ntpods/tree/HEAD/windows/drivers/aap>
9. starman-tech/mousepods, `windows/aap-poc` (bthecho-based AAP proof of concept):
   <https://github.com/starman-tech/mousepods/tree/HEAD/windows/aap-poc>
10. ivLis-Studio/librepods-windows, `native/driver/kmdf`:
    <https://github.com/ivLis-Studio/librepods-windows/tree/HEAD/native/driver/kmdf>
11. MagicPods for Windows: <https://github.com/steam3d/MagicPods-Windows>; MagicAAP driver page:
    <https://magicpods.app/magicaap/>
12. nefarius/BthPS3 (Bluetooth profile + filter drivers): <https://github.com/nefarius/BthPS3>
13. Microsoft Learn, *Loading Test Signed Code* (TESTSIGNING, Secure Boot note):
    <https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option>
14. Microsoft Learn, *Driver Signing Options* (2026-03):
    <https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings>
15. Microsoft Learn, *Attestation Sign Windows Drivers*:
    <https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-attestation>
16. Microsoft Windows IT Pro Blog, *Advancing Windows driver security: removing trust for the cross-signed
    driver program* (2026-03):
    <https://techcommunity.microsoft.com/blog/windows-itpro-blog/advancing-windows-driver-security-removing-trust-for-the-cross-signed-driver-pro/4504818>
17. GitHub Actions runner image, Windows Server 2022 (installed software):
    <https://github.com/actions/runner-images/blob/main/images/windows/Windows2022-Readme.md>
