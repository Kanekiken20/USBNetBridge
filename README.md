# USBNetBridge

A native Windows 10/11 (.NET 8 WPF) desktop application and engine for sharing a PC's wired **Ethernet** internet connection directly with an **Android** device over **USB Type-C** reverse tethering — zero root, zero terminal commands, and deterministic process teardown.

---

## Architecture

```text
Android Apps
  └─▶ Android VpnService (gnirehtet 2.5.1-autostop APK)
        └─▶ ADB USB Reverse Tunnel (USB-C)
              └─▶ In-Process Loopback Telemetry Proxy (127.0.0.1)
                    └─▶ Rust gnirehtet.exe Relay (Windows Job Object)
                          └─▶ Host Ethernet NIC (Ethernet-Only Routing Guard)
```

### Repository Layout

| Path | Responsibility |
| --- | --- |
| `src/USBNetBridge.Engine` | Core engine (`BridgeEngine`), ADB orchestration, `EthernetGuardService`, `TelemetryProxyService`, `JobObjectManager`, `AutoStartController`, `BinaryProvisionerService`, `FirewallService`, and `DiagnosticsService`. |
| `src/USBNetBridge.Engine.Cli` | Headless CLI companion (`connect`, `disconnect`, `diagnostics`, `benchmark`, elevated firewall/metric helpers). |
| `src/USBNetBridge.UI` | Native WPF desktop interface (MVVM, live speed sparkline, system tray mode, setup wizard, diagnostics dialog). |
| `tests/USBNetBridge.Tests` | Automated test suite covering auto-start retry gating, loopback telemetry, diagnostics, and startup registry sync. |
| `scripts/` | Offline/zero-NuGet toolchain setup (`setup-tools.ps1`) and release staging (`build-dist.ps1`). |
| `android/build-apk.ps1` | Reproducible APK build & signing script for the `2.5.1-autostop` `gnirehtet` Android companion (reads signing passphrase from `USBNETBRIDGE_KEYSTORE_PASSWORD`). |

---

## Key Engineering Highlights

- **Ethernet-Only Routing Guard (`EthernetGuardService`)** — Detects the host's active wired Ethernet NIC, link speed, IPv4 gateway, and default IPv4 route. Strict Ethernet mode pauses the tunnel immediately if Ethernet drops or Windows falls back to Wi-Fi; optional session-scoped (`store=active`) metric locking prioritizes Ethernet and restores original interface metrics on teardown.
- **In-Process Loopback Telemetry Proxy (`TelemetryProxyService`)** — Sits on `127.0.0.1` between the ADB reverse tunnel and the Rust `gnirehtet` relay to measure real-time `↓ / ↑ Mbps`, peak throughput, session MB, and 60-second sparkline history with >1,000 Mbps loopback capacity.
- **Deterministic Zero-Orphan Teardown (`JobObjectManager`)** — Binds managed `adb.exe` and `gnirehtet.exe` processes to a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) and runs ordered cleanup (`STOP` intent → `adb reverse --remove` → relay/ADB shutdown → metric restore) within 3 seconds.
- **Persistent Auto-Start & Unplug Auto-Stop (`AutoStartController`)** — Automatically initiates tethering on USB plug-in with 2.5-second retry backoff across boot-time NIC delays, and pairs with the `2.5.1-autostop` Android APK so unplugging USB-C closes the Android VPN cleanly.
- **SHA-256 Verified Provisioning (`BinaryProvisionerService`)** — Downloads and SHA-256 verifies official Android Platform Tools and the Rust `gnirehtet` v2.5.1 relay from upstream releases rather than committing binaries to source control.

---

## Building from Source (Windows 10/11)

```powershell
# 1. Download & SHA-256 verify portable .NET 8 SDK, Android Platform Tools, and Rust gnirehtet v2.5.1
.\scripts\setup-tools.ps1

# 2. Build Release binaries, stage dist\USBNetBridge\, and verify runtime
.\scripts\build-dist.ps1
```

To build the optional `2.5.1-autostop` Android APK locally:

```powershell
$env:USBNETBRIDGE_KEYSTORE_PASSWORD = "<your-local-keystore-password>"
.\android\build-apk.ps1
```

---

## Licensing

- **USBNetBridge** (`src/`, `tests/`, `scripts/`, `android/build-apk.ps1`) is licensed under the **MIT License** — see [`LICENSE`](LICENSE).
- **Genymobile/gnirehtet** (upstream Rust relay and Android VPN companion) is licensed under the **Apache License 2.0** — see [`NOTICE`](NOTICE).
