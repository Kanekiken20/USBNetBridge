# USBNetBridge

[![Windows CI](https://github.com/Kanekiken20/USBNetBridge/actions/workflows/ci.yml/badge.svg)](https://github.com/Kanekiken20/USBNetBridge/actions/workflows/ci.yml)

Native Windows 10/11 (.NET 8 WPF) desktop application and headless CLI for sharing a PC's wired **Ethernet** connection with an **Android** device over **USB Type-C** reverse tethering — zero root, deterministic teardown, and strict Ethernet-only routing.

Download the latest CI-verified Windows x64 build and `SHA256SUMS.txt` from [**GitHub Releases**](https://github.com/Kanekiken20/USBNetBridge/releases/latest).

## Runtime Architecture

```mermaid
flowchart LR
    A[Android Apps] --> B[Android VpnService<br/>gnirehtet 2.5.1-autostop]
    B --> C[ADB USB-C Reverse Tunnel]
    C --> D[In-Process Loopback Proxy<br/>127.0.0.1 Telemetry]
    D --> E[Upstream gnirehtet Relay<br/>Windows Job Object]
    E --> F[Host Ethernet NIC<br/>Routing Guard]
```

## Design Decisions & Tradeoffs

- **In-process `127.0.0.1` loopback proxy over Npcap / WinDivert (`TelemetryProxyService`):** Measures live per-direction throughput and 60-second sparkline samples entirely in user space without installing kernel packet-capture drivers or requiring driver signing.
- **Windows Job Objects over PID files (`JobObjectManager`):** Assigning managed `adb.exe` and `gnirehtet.exe` child processes to a Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` guarantees the OS kernel terminates child relays even if the desktop process crashes abruptly.
- **Session-scoped (`store=active`) interface metrics (`EthernetGuardService`):** When locking Ethernet route priority over Wi-Fi, modifying only the active route store guarantees Windows automatically reverts to default metrics on reboot even if teardown never runs.
- **SHA-256 runtime provisioning over vendoring binaries (`BinaryProvisionerService`):** Keeps source control clean and auditable while verifying official upstream Android Platform Tools and `gnirehtet` binaries against pinned checksums before execution.

## Core Components

- **Orchestrator** — [`BridgeEngine.cs`](src/USBNetBridge.Engine/BridgeEngine.cs) coordinates ADB device discovery, APK readiness, tunnel lifecycle, and telemetry updates behind [`IBridgeEngine.cs`](src/USBNetBridge.Engine/Contracts/IBridgeEngine.cs).
- **Ethernet-Only Routing Guard** — [`EthernetGuardService.cs`](src/USBNetBridge.Engine/Services/EthernetGuardService.cs) inspects the active wired NIC, IPv4 gateway, and Windows default route. Strict mode pauses the tunnel if Ethernet drops or routing falls back to Wi-Fi.
- **In-Process Loopback Telemetry Proxy** — [`TelemetryProxyService.cs`](src/USBNetBridge.Engine/Services/TelemetryProxyService.cs) proxies `127.0.0.1` traffic between ADB and the upstream `gnirehtet` relay for live `↓ / ↑ Mbps`, peak throughput, and session totals.
- **Deterministic Zero-Orphan Teardown** — [`JobObjectManager.cs`](src/USBNetBridge.Engine/Services/JobObjectManager.cs) pairs kernel Job Object containment with ordered cleanup (`STOP` intent → `adb reverse --remove` → relay/ADB shutdown → metric restore).
- **Auto-Start & SHA-256 Provisioning** — [`AutoStartController.cs`](src/USBNetBridge.Engine/Services/AutoStartController.cs) retries plug-in tethering across boot-time NIC delays; [`BinaryProvisionerService.cs`](src/USBNetBridge.Engine/Services/BinaryProvisionerService.cs) downloads and SHA-256 verifies official upstream tools.
- **Diagnostics & Automated Tests** — [`DiagnosticsService.cs`](src/USBNetBridge.Engine/Services/DiagnosticsService.cs) checks Ethernet route, binaries, driver status, ADB daemon, and local loopback throughput; [`tests/USBNetBridge.Tests/Program.cs`](tests/USBNetBridge.Tests/Program.cs) runs automated tests (`--ci` for hosted runners, full suite locally).

## Repository Layout

| Path | Contents |
| --- | --- |
| `src/USBNetBridge.Engine` | Core networking, ADB, Job Object, firewall, provisioning, and diagnostics services. |
| `src/USBNetBridge.Engine.Cli` | Headless CLI (`connect`, `disconnect`, `diagnostics`, `benchmark`, elevated route/firewall helpers). |
| `src/USBNetBridge.UI` | Native WPF MVVM desktop UI, real-time [`SpeedSparklineControl.cs`](src/USBNetBridge.UI/Controls/SpeedSparklineControl.cs), system tray mode, and setup wizard. |
| `tests/USBNetBridge.Tests` | Automated test runner verifying core engine and startup services. |
| `scripts/` | Offline/zero-NuGet toolchain provisioning ([`setup-tools.ps1`](scripts/setup-tools.ps1)) and Release staging ([`build-dist.ps1`](scripts/build-dist.ps1)). |
| `android/build-apk.ps1` | Reproducible APK build & signing script for the `2.5.1-autostop` `gnirehtet` Android companion (`USBNETBRIDGE_KEYSTORE_PASSWORD`). |

## Quick Start (Windows 10/11)

```powershell
# 1. Build Engine, CLI, and Desktop UI (.NET 8 SDK)
dotnet build src/USBNetBridge.Engine/USBNetBridge.Engine.csproj -c Release
dotnet build src/USBNetBridge.UI/USBNetBridge.UI.csproj -c Release

# 2. Run automated tests (hardware-independent CI suite)
dotnet run --project tests/USBNetBridge.Tests/USBNetBridge.Tests.csproj -c Release -- --ci

# Or stage a full standalone distribution with SHA-256 verified upstream tools:
.\scripts\setup-tools.ps1
.\scripts\build-dist.ps1
```

Sample CI test output (`--ci`):

```text
[PASS] 4. TelemetryProxy 64 MB Loopback Throughput Benchmark (>=1000 Mbps, 0 byte diff) (262 ms)
       Streamed 64 MB in 125.0 ms (4296.1 Mbps) | DownloadCounter=67108864/67108864 (diff=0)
[PASS] 5. TelemetryProxy Dynamic Port Fallback & Half-Close FIN (52 ms)
[PASS] 9. ADB Device Output & Track-Devices Parser (102 ms)
[PASS] 11. AutoStartOnPlugIn Persistent Retry & Manual-Stop Reset on Unplug (4 ms)
[PASS] 12. StartupService Windows HKCU Run Registry Behavior (116 ms)
[PASS] 13. AdbService INSTALL_FAILED_UPDATE_INCOMPATIBLE Seamless Upgrade & Version Parser (88 ms)
[PASS] 14. BinaryProvisionerService Patched APK Manifest Safety (799 ms)
[PASS] 15. DeviceDetails Cache Invalidation, Non-Destructive VPN Approval Wait & Pre-Init Config (426 ms)
=== SUMMARY: 8 PASSED, 0 FAILED ===
```

## Licensing

- **USBNetBridge** (`src/`, `tests/`, `scripts/`, `android/build-apk.ps1`) is licensed under the **MIT License** — see [`LICENSE`](LICENSE).
- **Genymobile/gnirehtet** (upstream relay and Android VPN companion) is licensed under the **Apache License 2.0** — see [`NOTICE`](NOTICE).
