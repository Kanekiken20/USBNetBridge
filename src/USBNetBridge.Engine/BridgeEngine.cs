using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.Engine.Services;

namespace USBNetBridge.Engine;

/// <summary>
/// Orchestrates Ethernet verification, ADB device tracking, Rust gnirehtet.exe relay,
/// zero-copy loopback TelemetryProxyService, auto-reconnect, strict Ethernet-only kill-switch,
/// and deterministic <= 3.0s clean teardown.
/// </summary>
public sealed class BridgeEngine : IBridgeEngine
{
    private readonly EnginePaths _paths;
    private readonly JobObjectManager _jobObject;
    private readonly BinaryProvisionerService _binaries;
    private readonly EthernetGuardService _ethernet;
    private readonly DriverDetectorService _drivers;
    private readonly AdbService _adb;
    private readonly TelemetryProxyService _proxy;
    private readonly GnirehtetRelayService _relay;
    private readonly FirewallService _firewall;
    private readonly DiagnosticsService _diagnostics;
    private readonly AutoStartController _autoStart = new();

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _snapshotSync = new();

    private CancellationTokenSource? _monitorCts;
    private CancellationTokenSource? _activeOpCts;
    private Task? _telemetryLoopTask;
    private Task? _adbWatchTask;

    private BridgeConfig _config = new();
    private TelemetrySnapshot _snapshot;
    private IReadOnlyList<AdbDeviceEntry> _lastAdbDevices = Array.Empty<AdbDeviceEntry>();
    private DeviceDetails? _cachedDeviceDetails;
    private string? _cachedDetailsSerial;
    private DateTimeOffset _cachedDetailsUtc = DateTimeOffset.MinValue;

    private string? _activeSerial;
    private bool _desiredConnected;
    private bool _pausedForEthernetLoss;
    private bool _initialized;
    private bool _disposed;

    // Throughput calculation state
    private long _prevDownloadBytes;
    private long _prevUploadBytes;
    private DateTimeOffset _prevSampleTime = DateTimeOffset.UtcNow;
    private double _peakDownloadMbps;
    private readonly Stopwatch _uptimeWatch = new();
    private int _autoReconnectInProgress;
    private int _autoStartInProgress;

    public BridgeEngine(EnginePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _jobObject = new JobObjectManager();
        _binaries = new BinaryProvisionerService(_paths.BinDir, EmitLog);
        _ethernet = new EthernetGuardService(_paths.StateDir, EmitLog);
        _drivers = new DriverDetectorService();
        _adb = new AdbService(_paths.BinDir, _jobObject, EmitLog);
        _proxy = new TelemetryProxyService(EmitLog);
        _relay = new GnirehtetRelayService(_binaries.GnirehtetExePath, _jobObject, EmitLog);
        _firewall = new FirewallService(_binaries.GnirehtetExePath, EmitLog);
        _diagnostics = new DiagnosticsService(_binaries, _ethernet, _drivers, _adb, _firewall);

        _proxy.ClientConnected += OnProxyClientConnected;
        _proxy.AllClientsDisconnected += OnProxyAllClientsDisconnected;
        _relay.UnexpectedExit += OnRelayUnexpectedExit;

        _snapshot = new TelemetrySnapshot(
            Timestamp: DateTimeOffset.UtcNow,
            State: ConnectionState.Disconnected,
            SubState: BridgeSubState.Idle,
            StatusMessage: "Initializing...",
            DownloadMbps: 0,
            UploadMbps: 0,
            PeakDownloadMbps: 0,
            TotalDownloadBytes: 0,
            TotalUploadBytes: 0,
            Uptime: TimeSpan.Zero,
            Ethernet: EthernetInfo.Empty,
            Phone: PhoneInfo.Empty);
    }

    public EnginePaths Paths => _paths;

    public TelemetrySnapshot CurrentSnapshot
    {
        get
        {
            lock (_snapshotSync) return _snapshot;
        }
    }

    public event Action<TelemetrySnapshot>? TelemetryUpdated;
    public event Action<LogEntry>? LogEmitted;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;

            EmitLog(LogLevel.Info, "Engine", $"Initializing USBNetBridge Engine (BinDir={_paths.BinDir}, StateDir={_paths.StateDir})");

            // 1. Crash recovery for Ethernet metric backup
            await _ethernet.RecoverMetricBackupIfPresentAsync(ct).ConfigureAwait(false);

            // 2. Initial network + driver probe
            var eth = _ethernet.InspectEthernet();
            var drv = _drivers.Probe();

            var (binsOk, binsDetail) = _binaries.VerifyBinaries();
            if (binsOk)
            {
                await _adb.EnsureServerRunningAsync(ct).ConfigureAwait(false);
                _lastAdbDevices = await _adb.ListDevicesAsync(ct).ConfigureAwait(false);
            }
            else
            {
                EmitLog(LogLevel.Warning, "Engine", binsDetail);
            }

            var phone = await BuildPhoneInfoAsync(_lastAdbDevices, drv, ct).ConfigureAwait(false);
            var initialState = phone.AdbState == AdbDeviceState.Unauthorized
                ? ConnectionState.Unauthorized
                : ConnectionState.Disconnected;

            string msg = BuildIdleStatusMessage(eth, phone, binsOk);
            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = initialState,
                SubState = BridgeSubState.Idle,
                StatusMessage = msg,
                Ethernet = eth,
                Phone = phone
            });

            _monitorCts = new CancellationTokenSource();
            var monitorToken = _monitorCts.Token;
            _adbWatchTask = Task.Run(() => _adb.RunDeviceMonitorLoopAsync(OnAdbDevicesUpdated, monitorToken), CancellationToken.None);
            _telemetryLoopTask = Task.Run(() => TelemetryMonitorLoopAsync(monitorToken), CancellationToken.None);

            _initialized = true;
            EmitLog(LogLevel.Info, "Engine", $"Engine ready. Ethernet={eth.AdapterName} ({eth.LinkSpeedMbps} Mbps), Phone={phone.Serial} ({phone.AdbState})");
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<OperationResult> EnsureBinariesAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var result = await _binaries.EnsureBinariesAsync(progress, ct).ConfigureAwait(false);
        if (result.Success)
        {
            await _adb.EnsureServerRunningAsync(ct).ConfigureAwait(false);
        }
        return result;
    }

    public async Task<OperationResult> ConnectAsync(BridgeConfig config, CancellationToken ct = default)
    {
        _config = config ?? new BridgeConfig();
        _autoStart.OnManualStartOrReconnect();
        CancelActiveOperation();

        using var linkedCts = CreateActiveOperationCts(ct);
        var opCt = linkedCts.Token;

        await _opLock.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            _desiredConnected = true;
            _pausedForEthernetLoss = false;
            var res = await ConnectCoreAsync(_config, isReconnect: false, opCt).ConfigureAwait(false);
            if (res.Success && CurrentSnapshot.State == ConnectionState.Tethered)
            {
                _autoStart.OnTethered();
            }
            return res;
        }
        catch (OperationCanceledException)
        {
            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return new OperationResult(false, "Connection cancelled.", "CANCELLED");
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        var currentSerial = _activeSerial ?? CurrentSnapshot.Phone.Serial;
        _autoStart.OnManualStop(currentSerial);
        _desiredConnected = false;
        _pausedForEthernetLoss = false;
        CancelActiveOperation();

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EmitLog(LogLevel.Info, "Engine", "Disconnecting reverse tether...");
            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2.5)).ConfigureAwait(false);

            var eth = _ethernet.InspectEthernet();
            var drv = _drivers.Probe();
            var phone = await BuildPhoneInfoAsync(_lastAdbDevices, drv, ct).ConfigureAwait(false);
            var idleState = phone.AdbState == AdbDeviceState.Unauthorized
                ? ConnectionState.Unauthorized
                : ConnectionState.Disconnected;

            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = idleState,
                SubState = BridgeSubState.Idle,
                StatusMessage = BuildIdleStatusMessage(eth, phone, _binaries.VerifyBinaries().AllValid),
                DownloadMbps = 0,
                UploadMbps = 0,
                Uptime = TimeSpan.Zero,
                Ethernet = eth,
                Phone = phone
            });

            EmitLog(LogLevel.Info, "Engine", "Disconnected cleanly.");
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<OperationResult> ReconnectAsync(CancellationToken ct = default)
    {
        _autoStart.OnManualStartOrReconnect();
        CancelActiveOperation();
        using var linkedCts = CreateActiveOperationCts(ct);
        var opCt = linkedCts.Token;

        await _opLock.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            _desiredConnected = true;
            _pausedForEthernetLoss = false;

            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = ConnectionState.Connecting,
                SubState = BridgeSubState.Reconnecting,
                StatusMessage = "Reconnecting USB tunnel..."
            });

            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return await ConnectCoreAsync(_config, isReconnect: true, opCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return new OperationResult(false, "Reconnect cancelled.", "CANCELLED");
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<OperationResult> InstallOrUpdateApkAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var binRes = await _binaries.EnsureBinariesAsync(null, ct).ConfigureAwait(false);
            if (!binRes.Success) return binRes;

            await _adb.EnsureServerRunningAsync(ct).ConfigureAwait(false);
            _lastAdbDevices = await _adb.ListDevicesAsync(ct).ConfigureAwait(false);

            var selected = SelectDevice(_lastAdbDevices, _config.PreferredSerial);
            if (selected == null)
            {
                return new OperationResult(false, "No Android phone detected over USB. Connect your phone and enable USB Debugging.", "NO_DEVICE");
            }
            if (selected.State == AdbDeviceState.Unauthorized)
            {
                return new OperationResult(false, "Phone is Unauthorized. Tap 'Allow USB debugging' on your phone screen first.", "UNAUTHORIZED");
            }
            if (selected.State != AdbDeviceState.Authorized)
            {
                return new OperationResult(false, $"Phone {selected.Serial} is {selected.State}. Replug the USB-C cable.", "DEVICE_OFFLINE");
            }

            var details = await _adb.QueryDeviceDetailsAsync(selected.Serial, ct).ConfigureAwait(false);
            var installRes = await _adb.InstallOrUpdateApkAsync(selected.Serial, details.SdkInt, _binaries.GnirehtetApkPath, ct).ConfigureAwait(false);

            // Refresh cached device details
            _cachedDetailsSerial = null;
            _cachedDeviceDetails = null;
            var refreshed = await BuildPhoneInfoAsync(_lastAdbDevices, _drivers.Probe(), ct).ConfigureAwait(false);
            UpdateSnapshot(s => s with { Timestamp = DateTimeOffset.UtcNow, Phone = refreshed });

            return installRes;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public Task UpdateConfigAsync(BridgeConfig config)
    {
        _config = config ?? new BridgeConfig();
        EmitLog(LogLevel.Info, "Engine",
            $"Config updated: AutoStartOnPlugIn={_config.AutoStartOnPlugIn}, AutoReconnect={_config.AutoReconnect}, StrictEthernet={_config.StrictEthernetOnly}, DNS={_config.DnsPreset}");
        return Task.CompletedTask;
    }

    public Task<DiagnosticsReport> RunDiagnosticsAsync(bool runLoopbackBenchmark = true, CancellationToken ct = default)
        => _diagnostics.RunDiagnosticsAsync(runLoopbackBenchmark, ct);

    public Task<OperationResult> ApplyFirewallRulesAsync(CancellationToken ct = default)
        => _firewall.ApplyRulesAsync(ct);

    public Task<OperationResult> RemoveFirewallRulesAsync(CancellationToken ct = default)
        => _firewall.RemoveRulesAsync(ct);

    public async Task<OperationResult> ApplyEthernetPriorityAsync(CancellationToken ct = default)
    {
        var eth = _ethernet.InspectEthernet();
        if (!eth.IsConnected)
        {
            return new OperationResult(false, "No active Ethernet adapter detected.", "NO_ETHERNET");
        }
        var res = await _ethernet.LockEthernetMetricAsync(eth.InterfaceIndex, ct).ConfigureAwait(false);
        var refreshed = _ethernet.InspectEthernet();
        UpdateSnapshot(s => s with { Timestamp = DateTimeOffset.UtcNow, Ethernet = refreshed });
        return res;
    }

    public async Task<OperationResult> RestoreEthernetPriorityAsync(CancellationToken ct = default)
    {
        var res = await _ethernet.RestoreMetricAsync(ct).ConfigureAwait(false);
        var refreshed = _ethernet.InspectEthernet();
        UpdateSnapshot(s => s with { Timestamp = DateTimeOffset.UtcNow, Ethernet = refreshed });
        return res;
    }

    private async Task<OperationResult> ConnectCoreAsync(BridgeConfig config, bool isReconnect, CancellationToken ct)
    {
        // 1. Ensure required binaries exist
        var binRes = await _binaries.EnsureBinariesAsync(null, ct).ConfigureAwait(false);
        if (!binRes.Success)
        {
            SetErrorState(binRes.Message);
            return binRes;
        }

        // 2. Verify Ethernet adapter & route priority
        UpdateSnapshot(s => s with
        {
            Timestamp = DateTimeOffset.UtcNow,
            State = ConnectionState.Connecting,
            SubState = isReconnect ? BridgeSubState.Reconnecting : BridgeSubState.CheckingNetwork,
            StatusMessage = "Verifying Ethernet route..."
        });

        var eth = _ethernet.InspectEthernet();
        if (!eth.IsConnected)
        {
            const string msg = "Ethernet cable disconnected or no IPv4 gateway. Plug in Ethernet first.";
            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = ConnectionState.Disconnected,
                SubState = BridgeSubState.EthernetLost,
                StatusMessage = msg,
                Ethernet = eth
            });
            return new OperationResult(false, msg, "NO_ETHERNET");
        }

        if ((config.StrictEthernetOnly && !eth.IsDefaultRoute) || (eth.WifiAlsoConnected && eth.IsElevated && !eth.MetricLocked))
        {
            if (eth.IsElevated)
            {
                var lockRes = await _ethernet.LockEthernetMetricAsync(eth.InterfaceIndex, ct).ConfigureAwait(false);
                if (!lockRes.Success && config.StrictEthernetOnly && !eth.IsDefaultRoute)
                {
                    SetErrorState(lockRes.Message);
                    return lockRes;
                }
                eth = _ethernet.InspectEthernet();
            }
            else if (config.StrictEthernetOnly && !eth.IsDefaultRoute)
            {
                const string msg =
                    "Wi-Fi currently has route priority over Ethernet. Click 'Prioritize Ethernet (Admin)' or disconnect laptop Wi-Fi so phone traffic uses Ethernet.";
                SetErrorState(msg);
                return new OperationResult(false, msg, "ELEVATION_REQUIRED");
            }
        }

        if (config.StrictEthernetOnly && !eth.IsDefaultRoute)
        {
            const string msg = "Default route still does not point to Ethernet. Disconnect Wi-Fi or check Ethernet gateway.";
            SetErrorState(msg);
            return new OperationResult(false, msg, "ETH_NOT_DEFAULT_ROUTE");
        }

        // 3. Verify ADB server & phone authorization
        await _adb.EnsureServerRunningAsync(ct).ConfigureAwait(false);
        _lastAdbDevices = await _adb.ListDevicesAsync(ct).ConfigureAwait(false);
        var drv = _drivers.Probe();
        var phone = await BuildPhoneInfoAsync(_lastAdbDevices, drv, ct).ConfigureAwait(false);

        var selected = SelectDevice(_lastAdbDevices, config.PreferredSerial);
        if (selected == null)
        {
            string msg = drv.AppleDevicePresent
                ? "Apple iPhone detected — iOS blocks software USB reverse tethering without jailbreak."
                : "No Android phone detected via ADB. Connect USB-C cable and enable USB Debugging.";
            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = ConnectionState.Disconnected,
                SubState = BridgeSubState.Idle,
                StatusMessage = msg,
                Ethernet = eth,
                Phone = phone
            });
            return new OperationResult(false, msg, "NO_DEVICE");
        }

        if (selected.State == AdbDeviceState.Unauthorized)
        {
            const string msg = "Phone is Unauthorized — unlock your phone and tap 'Allow USB debugging'.";
            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = ConnectionState.Unauthorized,
                SubState = BridgeSubState.Idle,
                StatusMessage = msg,
                Ethernet = eth,
                Phone = phone
            });
            return new OperationResult(false, msg, "UNAUTHORIZED");
        }

        if (selected.State != AdbDeviceState.Authorized)
        {
            string msg = $"Phone {selected.Serial} is {selected.State}. Unplug and reconnect USB-C cable.";
            SetErrorState(msg);
            return new OperationResult(false, msg, "DEVICE_OFFLINE");
        }

        _activeSerial = selected.Serial;

        // 4. Start Rust gnirehtet relay + zero-copy loopback TelemetryProxy
        UpdateSnapshot(s => s with
        {
            Timestamp = DateTimeOffset.UtcNow,
            State = ConnectionState.Connecting,
            SubState = BridgeSubState.StartingRelay,
            StatusMessage = "Starting Rust gnirehtet relay & telemetry proxy...",
            Ethernet = eth,
            Phone = phone
        });

        var relayRes = await _relay.StartAsync(config.RelayPort, config.ProxyPort, ct).ConfigureAwait(false);
        if (!relayRes.Success)
        {
            SetErrorState(relayRes.Message);
            return relayRes;
        }

        try
        {
            await _proxy.StartAsync(config.ProxyPort, _relay.ActualRelayPort, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _relay.StopAsync().ConfigureAwait(false);
            string msg = $"Failed to start loopback telemetry proxy: {ex.Message}";
            SetErrorState(msg);
            return new OperationResult(false, msg, "PROXY_START_FAILED");
        }

        _prevDownloadBytes = 0;
        _prevUploadBytes = 0;
        _prevSampleTime = DateTimeOffset.UtcNow;
        _peakDownloadMbps = 0;

        // 5. Install gnirehtet.apk if not already installed, and whitelist Doze
        if (!phone.GnirehtetInstalled)
        {
            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = ConnectionState.Connecting,
                SubState = BridgeSubState.InstallingApk,
                StatusMessage = "Installing gnirehtet.apk onto phone..."
            });

            var installRes = await _adb.InstallOrUpdateApkAsync(selected.Serial, phone.SdkInt, _binaries.GnirehtetApkPath, ct).ConfigureAwait(false);
            if (!installRes.Success)
            {
                await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                SetErrorState(installRes.Message);
                return installRes;
            }

            _cachedDetailsSerial = null;
            phone = await BuildPhoneInfoAsync(_lastAdbDevices, drv, ct).ConfigureAwait(false);
        }
        else if (!phone.DozeWhitelisted)
        {
            bool whitelisted = await _adb.TryWhitelistDozeAsync(selected.Serial, ct).ConfigureAwait(false);
            if (whitelisted)
            {
                phone = phone with { DozeWhitelisted = true };
            }
        }

        // 6. Configure ADB reverse tunnel -> TelemetryProxy loopback port
        var revRes = await _adb.SetupReverseAsync(selected.Serial, _proxy.ListenPort, ct).ConfigureAwait(false);
        if (!revRes.Success)
        {
            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            SetErrorState(revRes.Message);
            return revRes;
        }

        // 7. Launch Gnirehtet VPN client with IPv4-only DNS servers
        var dnsServers = EthernetGuardService.BuildDnsServerList(config.DnsPreset, eth);
        var startRes = await _adb.StartGnirehtetClientAsync(selected.Serial, dnsServers, ct).ConfigureAwait(false);
        if (!startRes.Success)
        {
            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            SetErrorState(startRes.Message);
            return startRes;
        }

        // 8. Wait up to 3s for phone VPN client to open tunnel socket into TelemetryProxy
        var waitDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < waitDeadline && !ct.IsCancellationRequested)
        {
            if (_proxy.HasSeenClientConnection)
            {
                _uptimeWatch.Restart();
                string okMsg = $"Tethered via {eth.AdapterName} ({eth.LinkSpeedMbps} Mbps) | DNS: {string.Join(", ", dnsServers)}";
                UpdateSnapshot(s => s with
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    State = ConnectionState.Tethered,
                    SubState = BridgeSubState.Active,
                    StatusMessage = okMsg,
                    Ethernet = eth,
                    Phone = phone
                });
                EmitLog(LogLevel.Info, "Engine", okMsg);
                return new OperationResult(true, okMsg);
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        // Tunnel not yet accepted after 3s -> Android VPN approval prompt is likely showing on phone
        const string vpnMsg = "Tap OK on your phone's 'Connection request' VPN prompt to complete tethering.";
        UpdateSnapshot(s => s with
        {
            Timestamp = DateTimeOffset.UtcNow,
            State = ConnectionState.Connecting,
            SubState = BridgeSubState.WaitingForVpnApproval,
            StatusMessage = vpnMsg,
            Ethernet = eth,
            Phone = phone
        });
        EmitLog(LogLevel.Info, "Engine", vpnMsg);
        return new OperationResult(true, vpnMsg, "VPN_PENDING");
    }

    private async Task TeardownTunnelOnlyAsync(TimeSpan budget)
    {
        var serial = _activeSerial;
        _activeSerial = null;
        _uptimeWatch.Reset();

        // Enforce strict per-step caps inside budget
        if (!string.IsNullOrWhiteSpace(serial))
        {
            await _adb.StopGnirehtetClientAsync(serial, TimeSpan.FromMilliseconds(Math.Min(800, budget.TotalMilliseconds * 0.35))).ConfigureAwait(false);
            await _adb.RemoveReverseAsync(serial, TimeSpan.FromMilliseconds(Math.Min(600, budget.TotalMilliseconds * 0.25))).ConfigureAwait(false);
        }

        await _proxy.StopAsync().ConfigureAwait(false);
        await _relay.StopAsync().ConfigureAwait(false);

        using var restoreCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        try
        {
            await _ethernet.RestoreMetricAsync(restoreCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private void OnProxyClientConnected()
    {
        _autoStart.OnTethered();
        var snap = CurrentSnapshot;
        if (snap.State == ConnectionState.Connecting || snap.SubState == BridgeSubState.WaitingForVpnApproval)
        {
            _uptimeWatch.Restart();
            var eth = _ethernet.InspectEthernet();
            string msg = $"Tethered via {eth.AdapterName} ({eth.LinkSpeedMbps} Mbps) — USB-C tunnel active";
            UpdateSnapshot(s => s with
            {
                Timestamp = DateTimeOffset.UtcNow,
                State = ConnectionState.Tethered,
                SubState = BridgeSubState.Active,
                StatusMessage = msg,
                Ethernet = eth
            });
            EmitLog(LogLevel.Info, "Engine", "Phone VPN connected to loopback telemetry proxy — status is now Tethered.");
        }
    }

    private void OnProxyAllClientsDisconnected()
    {
        if (!_desiredConnected || _disposed) return;

        var snap = CurrentSnapshot;
        if (snap.State == ConnectionState.Tethered)
        {
            EmitLog(LogLevel.Warning, "Engine", "Phone VPN tunnel disconnected.");
            if (_config.AutoReconnect)
            {
                TriggerAutoReconnect("Phone VPN tunnel dropped; reconnecting...");
            }
            else
            {
                _desiredConnected = false;
                _ = Task.Run(() => DisconnectAsync(CancellationToken.None));
            }
        }
    }

    private void OnRelayUnexpectedExit(int exitCode)
    {
        if (!_desiredConnected || _disposed) return;
        EmitLog(LogLevel.Warning, "Engine", $"Relay exited unexpectedly (code={exitCode}).");
        if (_config.AutoReconnect)
        {
            TriggerAutoReconnect("Relay process exited; auto-reconnecting...");
        }
    }

    private void OnAdbDevicesUpdated(IReadOnlyList<AdbDeviceEntry> devices)
    {
        _lastAdbDevices = devices;
        if (_disposed) return;

        var selected = SelectDevice(devices, _config.PreferredSerial);
        var current = CurrentSnapshot;

        // Clear device detail cache if serial changed or unplugged
        if (selected == null || !string.Equals(selected.Serial, _cachedDetailsSerial, StringComparison.Ordinal))
        {
            _cachedDetailsSerial = null;
            _cachedDeviceDetails = null;
            _cachedDetailsUtc = DateTimeOffset.MinValue;
        }

        // Unplugging the phone always resets the per-connection manual Stop pause flag
        // so replugging the phone immediately auto-starts reverse tethering again.
        if (selected == null)
        {
            _autoStart.OnPhoneDisconnected();
        }

        // Handle unplug while active
        bool tunnelActive = current.State == ConnectionState.Tethered ||
                            current.State == ConnectionState.Connecting ||
                            _proxy.IsRunning ||
                            _relay.IsRunning ||
                            !string.IsNullOrWhiteSpace(_activeSerial);

        if ((_desiredConnected || tunnelActive) && (selected == null || selected.State != AdbDeviceState.Authorized))
        {
            if (tunnelActive)
            {
                EmitLog(LogLevel.Warning, "ADB", selected == null
                    ? "USB phone disconnected — cleaning up PC tunnel state."
                    : $"USB phone state changed to {selected.State} — cleaning up PC tunnel state.");

                _ = Task.Run(async () =>
                {
                    await _opLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        var eth = _ethernet.InspectEthernet();
                        var phone = await BuildPhoneInfoAsync(_lastAdbDevices, _drivers.Probe(), CancellationToken.None).ConfigureAwait(false);
                        var newState = selected?.State == AdbDeviceState.Unauthorized
                            ? ConnectionState.Unauthorized
                            : ConnectionState.Disconnected;
                        bool waitingReplug = (_desiredConnected && _config.AutoReconnect) || _config.AutoStartOnPlugIn;
                        UpdateSnapshot(s => s with
                        {
                            Timestamp = DateTimeOffset.UtcNow,
                            State = newState,
                            SubState = (_desiredConnected && _config.AutoReconnect) ? BridgeSubState.Reconnecting : BridgeSubState.Idle,
                            StatusMessage = waitingReplug
                                ? "Phone disconnected — plug in via USB-C to auto-start tethering."
                                : "Phone disconnected.",
                            DownloadMbps = 0,
                            UploadMbps = 0,
                            Uptime = TimeSpan.Zero,
                            Ethernet = eth,
                            Phone = phone
                        });
                    }
                    finally
                    {
                        _opLock.Release();
                    }
                });
            }
            return;
        }

        // Handle replug auto-reconnect when desiredConnected is still true
        if (_desiredConnected && _config.AutoReconnect &&
            selected != null && selected.State == AdbDeviceState.Authorized &&
            current.State != ConnectionState.Tethered &&
            current.State != ConnectionState.Connecting &&
            !_pausedForEthernetLoss)
        {
            TriggerAutoReconnect($"Authorized phone {selected.Serial} reconnected; restoring tunnel...");
            return;
        }

        // Instant plug-in probe for AutoStartOnPlugIn so we don't wait for the next 1Hz tick
        if (_config.AutoStartOnPlugIn &&
            selected != null && selected.State == AdbDeviceState.Authorized &&
            current.State != ConnectionState.Tethered &&
            current.State != ConnectionState.Connecting &&
            !_autoStart.ManualStopPaused)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var phone = await BuildPhoneInfoAsync(_lastAdbDevices, _drivers.Probe(), CancellationToken.None).ConfigureAwait(false);
                    UpdateSnapshot(s => s with { Timestamp = DateTimeOffset.UtcNow, Phone = phone });
                    var snapNow = CurrentSnapshot;
                    bool inProg = Volatile.Read(ref _autoStartInProgress) != 0 || Volatile.Read(ref _autoReconnectInProgress) != 0;
                    if (_autoStart.ShouldAttemptAutoStart(DateTimeOffset.UtcNow, _config, snapNow, inProg, out int attempt))
                    {
                        TriggerPersistentAutoStart(attempt);
                    }
                }
                catch { }
            });
        }
    }

    private void TriggerPersistentAutoStart(int attemptNumber)
    {
        if (Interlocked.CompareExchange(ref _autoStartInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            bool reachedTethered = false;
            bool vpnPending = false;
            try
            {
                if (_disposed || !_config.AutoStartOnPlugIn || _autoStart.ManualStopPaused)
                {
                    return;
                }

                // Check Ethernet quickly so boot-time Ethernet bring-up retries cleanly without noisy error alerts
                var eth = _ethernet.InspectEthernet();
                if (!eth.IsConnected || (_config.StrictEthernetOnly && !eth.IsDefaultRoute))
                {
                    string waitMsg = !eth.IsConnected
                        ? $"Auto-start waiting for Ethernet link (attempt #{attemptNumber})..."
                        : $"Auto-start waiting for Ethernet default route (attempt #{attemptNumber})...";

                    if (attemptNumber == 1 || attemptNumber % 4 == 0)
                    {
                        EmitLog(LogLevel.Info, "Engine", waitMsg);
                    }
                    else
                    {
                        EmitLog(LogLevel.Debug, "Engine", waitMsg);
                    }

                    UpdateSnapshot(s => s with
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        State = ConnectionState.Disconnected,
                        SubState = BridgeSubState.EthernetLost,
                        StatusMessage = waitMsg,
                        Ethernet = eth
                    });
                    return;
                }

                EmitLog(LogLevel.Info, "Engine",
                    attemptNumber == 1
                        ? "Authorized phone with gnirehtet.apk detected — auto-starting reverse tethering..."
                        : $"Auto-start retry #{attemptNumber} — starting reverse tethering...");

                using var linkedCts = CreateActiveOperationCts(CancellationToken.None);
                var opCt = linkedCts.Token;

                await _opLock.WaitAsync(opCt).ConfigureAwait(false);
                try
                {
                    if (_disposed || !_config.AutoStartOnPlugIn || _autoStart.ManualStopPaused)
                    {
                        return;
                    }

                    if (CurrentSnapshot.State == ConnectionState.Tethered)
                    {
                        reachedTethered = true;
                        return;
                    }

                    // Non-destructive nudge when already WaitingForVpnApproval and relay+proxy are alive:
                    // NEVER send STOP / tear down while user may be tapping OK on Android's VPN dialog!
                    if (CurrentSnapshot.State == ConnectionState.Connecting &&
                        CurrentSnapshot.SubState == BridgeSubState.WaitingForVpnApproval &&
                        _proxy.IsRunning &&
                        _relay.IsRunning &&
                        !string.IsNullOrWhiteSpace(_activeSerial))
                    {
                        var ethNow = _ethernet.InspectEthernet();
                        var dnsServers = EthernetGuardService.BuildDnsServerList(_config.DnsPreset, ethNow);
                        EmitLog(LogLevel.Info, "Engine", "Still awaiting VPN approval — nudging phone VPN client without tearing down tunnel...");
                        await _adb.SetupReverseAsync(_activeSerial, _proxy.ListenPort, opCt).ConfigureAwait(false);
                        await _adb.StartGnirehtetClientAsync(_activeSerial, dnsServers, opCt).ConfigureAwait(false);

                        var nudgeDeadline = DateTime.UtcNow.AddSeconds(1.5);
                        while (DateTime.UtcNow < nudgeDeadline && !opCt.IsCancellationRequested)
                        {
                            if (_proxy.HasSeenClientConnection || CurrentSnapshot.State == ConnectionState.Tethered)
                            {
                                reachedTethered = true;
                                return;
                            }
                            await Task.Delay(100, opCt).ConfigureAwait(false);
                        }

                        vpnPending = true;
                        return;
                    }

                    // If Connecting in a broken/half-started state (proxy or relay dead), tear down cleanly first
                    if (CurrentSnapshot.State == ConnectionState.Connecting)
                    {
                        await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
                    }

                    _desiredConnected = true;
                    _pausedForEthernetLoss = false;
                    var res = await ConnectCoreAsync(_config, isReconnect: attemptNumber > 1, opCt).ConfigureAwait(false);
                    reachedTethered = res.Success && CurrentSnapshot.State == ConnectionState.Tethered;
                    vpnPending = res.Success && string.Equals(res.ErrorCode, "VPN_PENDING", StringComparison.Ordinal);

                    if (!res.Success && !opCt.IsCancellationRequested)
                    {
                        EmitLog(LogLevel.Warning, "Engine",
                            $"Auto-start attempt #{attemptNumber} did not connect ({res.Message}) — will retry in 2.5s.");
                    }
                }
                finally
                {
                    _opLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by manual Stop or shutdown
            }
            catch (Exception ex)
            {
                EmitLog(LogLevel.Warning, "Engine", $"Auto-start attempt #{attemptNumber} error: {ex.Message}");
            }
            finally
            {
                _autoStart.OnAttemptFinished(reachedTethered, vpnPending, DateTimeOffset.UtcNow);
                Interlocked.Exchange(ref _autoStartInProgress, 0);
            }
        });
    }

    private void TriggerAutoReconnect(string reason)
    {
        if (Interlocked.CompareExchange(ref _autoReconnectInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                EmitLog(LogLevel.Info, "Engine", reason);
                await Task.Delay(1200).ConfigureAwait(false);
                if (_disposed || !_desiredConnected || !_config.AutoReconnect) return;
                await ReconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                EmitLog(LogLevel.Warning, "Engine", $"Auto-reconnect attempt failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _autoReconnectInProgress, 0);
            }
        });
    }

    private async Task TelemetryMonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;

                var now = DateTimeOffset.UtcNow;
                var eth = _ethernet.InspectEthernet();
                var drv = _drivers.Probe();
                var phone = await BuildPhoneInfoAsync(_lastAdbDevices, drv, ct).ConfigureAwait(false);

                // Compute live phone-only throughput from TelemetryProxy atomic counters
                long curDown = _proxy.TotalDownloadBytes;
                long curUp = _proxy.TotalUploadBytes;
                double dt = Math.Max((now - _prevSampleTime).TotalSeconds, 0.2);

                double downMbps = 0;
                double upMbps = 0;
                if (_proxy.IsRunning)
                {
                    long deltaDown = Math.Max(0, curDown - _prevDownloadBytes);
                    long deltaUp = Math.Max(0, curUp - _prevUploadBytes);
                    downMbps = (deltaDown * 8.0) / (dt * 1_000_000.0);
                    upMbps = (deltaUp * 8.0) / (dt * 1_000_000.0);
                    if (downMbps > _peakDownloadMbps) _peakDownloadMbps = downMbps;
                }

                _prevDownloadBytes = curDown;
                _prevUploadBytes = curUp;
                _prevSampleTime = now;

                var snap = CurrentSnapshot;

                // Strict Ethernet-Only Kill-Switch
                if (_desiredConnected && _config.StrictEthernetOnly &&
                    (snap.State == ConnectionState.Tethered || snap.State == ConnectionState.Connecting) &&
                    (!eth.IsConnected || !eth.IsDefaultRoute))
                {
                    EmitLog(LogLevel.Warning, "Ethernet",
                        "Strict Ethernet Kill-Switch triggered: Ethernet disconnected or route flipped away from Ethernet. Stopping tunnel immediately.");
                    _pausedForEthernetLoss = true;
                    _ = Task.Run(async () =>
                    {
                        await _opLock.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            await TeardownTunnelOnlyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                            UpdateSnapshot(s => s with
                            {
                                Timestamp = DateTimeOffset.UtcNow,
                                State = ConnectionState.Disconnected,
                                SubState = BridgeSubState.EthernetLost,
                                StatusMessage = "Ethernet lost or route shifted to Wi-Fi — tunnel paused (Strict Ethernet mode).",
                                DownloadMbps = 0,
                                UploadMbps = 0,
                                Uptime = TimeSpan.Zero,
                                Ethernet = _ethernet.InspectEthernet()
                            });
                        }
                        finally
                        {
                            _opLock.Release();
                        }
                    });
                    continue;
                }

                // Auto-resume when Ethernet recovers after kill-switch pause (coordinated so AutoStart doesn't overlap)
                bool autoReconnectLaunched = false;
                if (_pausedForEthernetLoss)
                {
                    if (_desiredConnected && _config.AutoReconnect &&
                        eth.IsConnected && eth.IsDefaultRoute &&
                        phone.AdbState == AdbDeviceState.Authorized)
                    {
                        _pausedForEthernetLoss = false;
                        autoReconnectLaunched = true;
                        TriggerAutoReconnect("Ethernet link restored — resuming USB-C tether...");
                    }
                    else if (eth.IsConnected && (!_config.StrictEthernetOnly || eth.IsDefaultRoute))
                    {
                        _pausedForEthernetLoss = false;
                    }
                }

                // Persistent Auto-Start on Plug-In: retry every 2.5s until Tethered while an authorized phone with APK stays connected
                var snapWithLatest = snap with { Ethernet = eth, Phone = phone };
                bool busyAuto = autoReconnectLaunched ||
                                Volatile.Read(ref _autoStartInProgress) != 0 ||
                                Volatile.Read(ref _autoReconnectInProgress) != 0;
                if (!_pausedForEthernetLoss &&
                    _autoStart.ShouldAttemptAutoStart(now, _config, snapWithLatest, busyAuto, out int autoAttempt))
                {
                    TriggerPersistentAutoStart(autoAttempt);
                }

                // Keep idle ConnectionState accurately synchronized with ADB status
                var nextState = snap.State;
                var nextMsg = snap.StatusMessage;
                if (snap.State == ConnectionState.Disconnected || snap.State == ConnectionState.Unauthorized)
                {
                    nextState = phone.AdbState == AdbDeviceState.Unauthorized
                        ? ConnectionState.Unauthorized
                        : ConnectionState.Disconnected;

                    if (snap.SubState == BridgeSubState.Idle)
                    {
                        nextMsg = BuildIdleStatusMessage(eth, phone, _binaries.VerifyBinaries().AllValid);
                    }
                }

                UpdateSnapshot(s => s with
                {
                    Timestamp = now,
                    State = nextState,
                    StatusMessage = nextMsg,
                    DownloadMbps = Math.Round(downMbps, 2),
                    UploadMbps = Math.Round(upMbps, 2),
                    PeakDownloadMbps = Math.Round(_peakDownloadMbps, 2),
                    TotalDownloadBytes = curDown,
                    TotalUploadBytes = curUp,
                    Uptime = _uptimeWatch.IsRunning ? _uptimeWatch.Elapsed : TimeSpan.Zero,
                    Ethernet = eth,
                    Phone = phone
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep 1Hz monitor alive
            }
        }
    }

    private async Task<PhoneInfo> BuildPhoneInfoAsync(
        IReadOnlyList<AdbDeviceEntry> devices,
        DriverProbeResult drv,
        CancellationToken ct)
    {
        var selected = SelectDevice(devices, _config.PreferredSerial);
        if (selected == null)
        {
            return new PhoneInfo(
                IsConnected: drv.SamsungUsbPresent,
                AdbState: AdbDeviceState.None,
                Serial: string.Empty,
                Model: drv.SamsungUsbPresent ? "Samsung USB Device (enable USB Debugging)" : string.Empty,
                AndroidVersion: string.Empty,
                SdkInt: 0,
                SamsungDriverInstalled: drv.SamsungDriverInstalled,
                AppleDeviceDetected: drv.AppleDevicePresent,
                GnirehtetInstalled: false,
                DozeWhitelisted: false,
                GnirehtetVersion: string.Empty);
        }

        DeviceDetails? details = null;
        if (selected.State == AdbDeviceState.Authorized)
        {
            var nowUtc = DateTimeOffset.UtcNow;
            if (!ShouldRefreshDeviceDetails(_cachedDetailsSerial, _cachedDeviceDetails, _cachedDetailsUtc, selected.Serial, nowUtc))
            {
                details = _cachedDeviceDetails;
            }
            else
            {
                details = await _adb.QueryDeviceDetailsAsync(selected.Serial, ct).ConfigureAwait(false);
                // Never cache failed/transient boot queries (SdkInt == 0)
                if (details.SdkInt > 0)
                {
                    _cachedDetailsSerial = selected.Serial;
                    _cachedDeviceDetails = details;
                    _cachedDetailsUtc = nowUtc;
                }
                else
                {
                    _cachedDetailsSerial = null;
                    _cachedDeviceDetails = null;
                    _cachedDetailsUtc = DateTimeOffset.MinValue;
                }
            }
        }

        string model = !string.IsNullOrWhiteSpace(details?.Model)
            ? details.Model
            : (!string.IsNullOrWhiteSpace(selected.Model) ? selected.Model : selected.Serial);

        return new PhoneInfo(
            IsConnected: true,
            AdbState: selected.State,
            Serial: selected.Serial,
            Model: model,
            AndroidVersion: details?.AndroidVersion ?? string.Empty,
            SdkInt: details?.SdkInt ?? 0,
            SamsungDriverInstalled: drv.SamsungDriverInstalled,
            AppleDeviceDetected: drv.AppleDevicePresent,
            GnirehtetInstalled: details?.GnirehtetInstalled ?? false,
            DozeWhitelisted: details?.DozeWhitelisted ?? false,
            GnirehtetVersion: details?.GnirehtetVersion ?? string.Empty);
    }

    public static bool ShouldRefreshDeviceDetails(
        string? cachedSerial,
        DeviceDetails? cachedDetails,
        DateTimeOffset cachedAtUtc,
        string currentSerial,
        DateTimeOffset nowUtc)
    {
        if (cachedDetails is null || !string.Equals(cachedSerial, currentSerial, StringComparison.Ordinal))
        {
            return true;
        }

        // Never treat a failed/empty boot-time query as valid cache
        if (cachedDetails.SdkInt <= 0)
        {
            return true;
        }

        // Periodically refresh if APK is not installed yet or version is missing (e.g. installed externally)
        if ((!cachedDetails.GnirehtetInstalled || string.IsNullOrWhiteSpace(cachedDetails.GnirehtetVersion)) &&
            (nowUtc - cachedAtUtc) >= TimeSpan.FromSeconds(5))
        {
            return true;
        }

        return false;
    }

    private static AdbDeviceEntry? SelectDevice(IReadOnlyList<AdbDeviceEntry> devices, string? preferredSerial)
    {
        if (devices.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferredSerial))
        {
            var match = devices.FirstOrDefault(d => d.Serial.Equals(preferredSerial, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return devices.FirstOrDefault(d => d.State == AdbDeviceState.Authorized) ?? devices[0];
    }

    private static string BuildIdleStatusMessage(EthernetInfo eth, PhoneInfo phone, bool binariesOk)
    {
        if (!binariesOk) return "Required binaries missing — click Start to auto-download.";
        if (phone.AppleDeviceDetected) return "Apple device detected — iOS does not support software USB reverse tethering.";
        if (!eth.IsConnected) return "Waiting for Ethernet connection...";
        if (phone.AdbState == AdbDeviceState.Unauthorized) return "Phone Unauthorized — tap 'Allow USB debugging' on your phone.";
        if (phone.AdbState == AdbDeviceState.Authorized) return $"Ready — {phone.Model} connected on USB-C, Ethernet {eth.LinkSpeedMbps} Mbps.";
        return "Connect your Samsung phone via USB-C and enable USB Debugging.";
    }

    private void SetErrorState(string message)
    {
        EmitLog(LogLevel.Error, "Engine", message);
        UpdateSnapshot(s => s with
        {
            Timestamp = DateTimeOffset.UtcNow,
            State = ConnectionState.Disconnected,
            SubState = BridgeSubState.Error,
            StatusMessage = message
        });
    }

    private void UpdateSnapshot(Func<TelemetrySnapshot, TelemetrySnapshot> mutator)
    {
        TelemetrySnapshot updated;
        lock (_snapshotSync)
        {
            _snapshot = mutator(_snapshot);
            updated = _snapshot;
        }

        try { TelemetryUpdated?.Invoke(updated); } catch { }
    }

    private void EmitLog(LogLevel level, string source, string message)
    {
        var entry = new LogEntry(DateTimeOffset.UtcNow, level, source, message);
        try { LogEmitted?.Invoke(entry); } catch { }
    }

    private CancellationTokenSource CreateActiveOperationCts(CancellationToken externalCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var prev = Interlocked.Exchange(ref _activeOpCts, linked);
        try { prev?.Cancel(); } catch { }
        prev?.Dispose();
        return linked;
    }

    private void CancelActiveOperation()
    {
        var prev = Interlocked.Exchange(ref _activeOpCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    /// <summary>
    /// Strict <= 3.0s deterministic clean exit:
    /// STOP intent (800ms) -> adb reverse remove (600ms) -> close proxy -> kill relay ->
    /// adb kill-server (700ms) -> Job Object close + path-scoped sweep -> restore Ethernet metric (700ms).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _desiredConnected = false;

        CancelActiveOperation();
        try { _monitorCts?.Cancel(); } catch { }

        var sw = Stopwatch.StartNew();

        // Wait briefly for any in-flight op to release after cancellation
        bool acquired = await _opLock.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
        try
        {
            var serial = _activeSerial;
            _activeSerial = null;

            if (!string.IsNullOrWhiteSpace(serial))
            {
                await _adb.StopGnirehtetClientAsync(serial, TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);
                await _adb.RemoveReverseAsync(serial, TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);
            }

            await _proxy.DisposeAsync().ConfigureAwait(false);
            await _relay.DisposeAsync().ConfigureAwait(false);
            await _adb.DisposeAsync().ConfigureAwait(false);

            // Close Job Object (immediately kills all attached child processes) + path-scoped safety sweep
            _jobObject.Dispose();
            _adb.KillBundledBinProcesses();

            using var restoreCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            try
            {
                await _ethernet.RestoreMetricAsync(restoreCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        finally
        {
            if (acquired) _opLock.Release();
        }

        if (_telemetryLoopTask != null)
        {
            try { await _telemetryLoopTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
        }
        if (_adbWatchTask != null)
        {
            try { await _adbWatchTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
        }

        _monitorCts?.Dispose();
        _opLock.Dispose();
        sw.Stop();
    }
}
