using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using USBNetBridge.Engine;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.Engine.Services;
using USBNetBridge.UI.Services;

namespace USBNetBridge.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        bool ciMode = Array.Exists(args, a => string.Equals(a, "--ci", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"=== USBNetBridge Engine Automated Verification & Benchmark Suite {(ciMode ? "(CI Mode)" : "(Full Local Mode)")} ===");
        var paths = BridgeEngineFactory.ResolveDefaultPaths();
        Console.WriteLine($"BinDir:   {paths.BinDir}");
        Console.WriteLine($"StateDir: {paths.StateDir}");
        Console.WriteLine($"Elevated: {EthernetGuardService.IsElevated()}");
        Console.WriteLine();

        if (!ciMode)
        {
            await RunTestAsync("1. Bundled Binaries & SHA-256 Manifest", () => TestBinariesManifest(paths.BinDir));
            await RunTestAsync("2. Ethernet Discovery, Route Proof & IPv4 DNS Filtering", () => TestEthernetDiscovery(paths.StateDir));
            await RunTestAsync("3. Ethernet Metric Lock/Restore & Crash Recovery (store=active)", () => TestMetricLockAndCrashRecovery());
        }
        await RunTestAsync("4. TelemetryProxy 64 MB Loopback Throughput Benchmark (>=1000 Mbps, 0 byte diff)", TestLoopbackBenchmark64MB);
        await RunTestAsync("5. TelemetryProxy Dynamic Port Fallback & Half-Close FIN", TestProxyFallbackAndHalfClose);
        if (!ciMode)
        {
            await RunTestAsync("6. Windows Firewall Idempotency & Clean Removal", () => TestFirewallIdempotency(paths.BinDir));
            await RunTestAsync("7. Windows Job Object Zero-Orphan Enforcement (gnirehtet.exe)", () => TestJobObjectOrphanKill(paths.BinDir));
            await RunTestAsync("8. Zero-WMI Samsung Driver & Apple iOS Detector", TestDriverDetector);
        }
        await RunTestAsync("9. ADB Device Output & Track-Devices Parser", TestAdbParsers);
        if (!ciMode)
        {
            await RunTestAsync("10. BridgeEngine Lifecycle & <=3.0s Zero-Orphan Teardown", () => TestEngineLifecycleAndTeardown(paths));
        }
        await RunTestAsync("11. AutoStartOnPlugIn Persistent Retry & Manual-Stop Reset on Unplug", TestAutoStartPersistentRetryAndUnplugReset);
        await RunTestAsync("12. StartupService Windows HKCU Run Registry Behavior", TestStartupServiceRegistry);
        await RunTestAsync("13. AdbService INSTALL_FAILED_UPDATE_INCOMPATIBLE Seamless Upgrade & Version Parser", TestAdbIncompatibleUpgradeAndVersionParser);
        await RunTestAsync("14. BinaryProvisionerService Patched APK Manifest Safety", TestPatchedApkManifestSafety);
        await RunTestAsync("15. DeviceDetails Cache Invalidation, Non-Destructive VPN Approval Wait & Pre-Init Config", TestV2Round1Fixes);

        Console.WriteLine();
        Console.WriteLine($"=== SUMMARY: {_passed} PASSED, {_failed} FAILED ===");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task<string>> test)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string detail = await test().ConfigureAwait(false);
            sw.Stop();
            _passed++;
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            if (!string.IsNullOrWhiteSpace(detail))
            {
                Console.WriteLine($"       {detail}");
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            _failed++;
            Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms)");
            Console.WriteLine($"       {ex.Message}");
        }
    }

    private static Task<string> TestBinariesManifest(string binDir)
    {
        var provisioner = new BinaryProvisionerService(binDir);
        var (valid, detail) = provisioner.VerifyBinaries();
        AssertTrue(valid, detail);
        AssertTrue(File.Exists(provisioner.ManifestPath), $"manifest.json missing at {provisioner.ManifestPath}");
        return Task.FromResult(detail);
    }

    private static Task<string> TestEthernetDiscovery(string stateDir)
    {
        var guard = new EthernetGuardService(stateDir);
        var eth = guard.InspectEthernet();
        AssertTrue(eth.IsConnected, "Expected active Ethernet adapter on target PC.");
        AssertTrue(eth.InterfaceIndex > 0, $"Invalid InterfaceIndex: {eth.InterfaceIndex}");
        AssertTrue(eth.LinkSpeedMbps >= 100, $"Expected >=100 Mbps Ethernet link, got {eth.LinkSpeedMbps}");
        AssertTrue(!string.IsNullOrWhiteSpace(eth.IpAddress), "Expected valid IPv4 address.");
        AssertTrue(!string.IsNullOrWhiteSpace(eth.Gateway), "Expected valid IPv4 gateway.");
        AssertTrue(eth.IsDefaultRoute, $"Expected Ethernet IfIndex={eth.InterfaceIndex} to be default route to 1.1.1.1.");

        var dnsList = EthernetGuardService.BuildDnsServerList(DnsPreset.EthernetAutoPlusCloudflare, eth);
        AssertTrue(dnsList.Length >= 1, "Expected at least 1 IPv4 DNS server.");
        foreach (var d in dnsList)
        {
            AssertTrue(IPAddress.TryParse(d, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork,
                $"Non-IPv4 DNS leaked into list: {d}");
        }

        return Task.FromResult(
            $"{eth.AdapterName} ({eth.Description}) | {eth.LinkSpeedMbps} Mbps | IP={eth.IpAddress} | GW={eth.Gateway} | IfIndex={eth.InterfaceIndex} | Metric={eth.CurrentMetric} | DNS=[{string.Join(", ", dnsList)}]");
    }

    private static async Task<string> TestMetricLockAndCrashRecovery()
    {
        if (!EthernetGuardService.IsElevated())
        {
            return "SKIPPED (not elevated; run elevated to verify live netsh metric lock/restore).";
        }

        var tempState = Path.Combine(Path.GetTempPath(), $"USBNetBridge_metric_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempState);
        try
        {
            var guard1 = new EthernetGuardService(tempState);
            var before = guard1.InspectEthernet();
            AssertTrue(before.IsConnected, "Ethernet must be connected for metric test.");
            int origMetric = before.CurrentMetric;

            // Lock metric -> 5
            var lockRes = await guard1.LockEthernetMetricAsync(before.InterfaceIndex).ConfigureAwait(false);
            AssertTrue(lockRes.Success, $"LockEthernetMetricAsync failed: {lockRes.Message}");
            AssertTrue(File.Exists(guard1.BackupFilePath), "net_backup.json was not written.");

            await Task.Delay(150).ConfigureAwait(false);
            var during = guard1.InspectEthernet();
            AssertTrue(during.CurrentMetric <= 5 || during.CurrentMetric < origMetric || origMetric == 5,
                $"Expected locked metric <=5, observed {during.CurrentMetric} (orig={origMetric})");

            // Restore cleanly
            var restoreRes = await guard1.RestoreMetricAsync().ConfigureAwait(false);
            AssertTrue(restoreRes.Success, $"RestoreMetricAsync failed: {restoreRes.Message}");
            AssertTrue(!File.Exists(guard1.BackupFilePath), "net_backup.json was not deleted after restore.");

            await Task.Delay(150).ConfigureAwait(false);
            var afterRestore = guard1.InspectEthernet();
            AssertTrue(afterRestore.CurrentMetric == origMetric,
                $"Metric not restored to original {origMetric}; got {afterRestore.CurrentMetric}");

            // Simulate crash recovery: lock again, drop guard1, recover with fresh guard2
            var lockRes2 = await guard1.LockEthernetMetricAsync(before.InterfaceIndex).ConfigureAwait(false);
            AssertTrue(lockRes2.Success, $"Second lock failed: {lockRes2.Message}");
            AssertTrue(File.Exists(guard1.BackupFilePath), "Backup missing before simulated crash.");

            var guard2 = new EthernetGuardService(tempState);
            var recoverRes = await guard2.RecoverMetricBackupIfPresentAsync().ConfigureAwait(false);
            AssertTrue(recoverRes.Success, $"Crash recovery failed: {recoverRes.Message}");
            AssertTrue(!File.Exists(guard2.BackupFilePath), "Backup file still present after crash recovery.");

            await Task.Delay(150).ConfigureAwait(false);
            var afterCrash = guard2.InspectEthernet();
            AssertTrue(afterCrash.CurrentMetric == origMetric,
                $"Crash recovery metric mismatch: expected {origMetric}, got {afterCrash.CurrentMetric}");

            return $"Original={origMetric} -> Locked={during.CurrentMetric} -> Restored={afterRestore.CurrentMetric} -> CrashRecovered={afterCrash.CurrentMetric} (store=active)";
        }
        finally
        {
            try { Directory.Delete(tempState, recursive: true); } catch { }
        }
    }

    private static async Task<string> TestLoopbackBenchmark64MB()
    {
        var result = await DiagnosticsService.RunLoopbackBenchmarkAsync(megabytes: 64).ConfigureAwait(false);
        AssertTrue(result.Passed, $"64 MB loopback benchmark failed: {result.Detail}");
        AssertTrue(result.ThroughputMbps >= 1000.0, $"Expected >=1000 Mbps, got {result.ThroughputMbps:F1} Mbps");
        AssertTrue(result.ObservedDownloadBytes == 64L * 1024L * 1024L,
            $"Byte discrepancy: expected {64L * 1024L * 1024L}, got {result.ObservedDownloadBytes}");
        AssertTrue(result.ObservedUploadBytes == 4096,
            $"Upload byte discrepancy: expected 4096, got {result.ObservedUploadBytes}");
        return result.Detail;
    }

    private static async Task<string> TestProxyFallbackAndHalfClose()
    {
        // Occupy a loopback port so TelemetryProxyService must dynamically fall back
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        int occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        // Simple echo-then-half-close upstream server
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upstreamPort = ((IPEndPoint)upstream.LocalEndpoint).Port;

        await using var proxy = new TelemetryProxyService();
        await proxy.StartAsync(occupiedPort, upstreamPort).ConfigureAwait(false);
        AssertTrue(proxy.ListenPort != occupiedPort && proxy.ListenPort > 0,
            $"Expected dynamic fallback away from occupied port {occupiedPort}, got {proxy.ListenPort}");

        var serverTask = Task.Run(async () =>
        {
            using var s = await upstream.AcceptSocketAsync().ConfigureAwait(false);
            var buf = new byte[1024];
            int total = 0;
            while (true)
            {
                int r = await s.ReceiveAsync(buf.AsMemory(total), SocketFlags.None).ConfigureAwait(false);
                if (r <= 0) break; // Client half-closed (FIN)!
                total += r;
            }
            // Still able to send response after client sent FIN!
            byte[] reply = Encoding.UTF8.GetBytes($"ECHO:{total}");
            await s.SendAsync(reply, SocketFlags.None).ConfigureAwait(false);
            s.Shutdown(SocketShutdown.Send);
        });

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, proxy.ListenPort).ConfigureAwait(false);
        byte[] payload = Encoding.UTF8.GetBytes("HELLO-USBNETBRIDGE-HALFCLOSE");
        await client.SendAsync(payload, SocketFlags.None).ConfigureAwait(false);
        client.Shutdown(SocketShutdown.Send); // Half-close write side

        var respBuf = new byte[256];
        int respRead = 0;
        while (true)
        {
            int r = await client.ReceiveAsync(respBuf.AsMemory(respRead), SocketFlags.None).ConfigureAwait(false);
            if (r <= 0) break;
            respRead += r;
        }

        await serverTask.ConfigureAwait(false);
        string replyStr = Encoding.UTF8.GetString(respBuf, 0, respRead);
        AssertTrue(replyStr == $"ECHO:{payload.Length}", $"Unexpected half-close reply: '{replyStr}'");

        await proxy.StopAsync().ConfigureAwait(false);
        return $"Fallback port {occupiedPort} -> {proxy.ListenPort}; half-close FIN reply='{replyStr}'";
    }

    private static async Task<string> TestFirewallIdempotency(string binDir)
    {
        if (!EthernetGuardService.IsElevated())
        {
            return "SKIPPED (not elevated; run elevated to verify firewall rule add/remove).";
        }

        var fw = new FirewallService(Path.Combine(binDir, "gnirehtet.exe"));
        try
        {
            var r1 = await fw.ApplyRulesAsync().ConfigureAwait(false);
            AssertTrue(r1.Success, $"First ApplyRulesAsync failed: {r1.Message}");
            var r2 = await fw.ApplyRulesAsync().ConfigureAwait(false);
            AssertTrue(r2.Success, $"Second ApplyRulesAsync failed: {r2.Message}");

            int countAfterDoubleApply = await fw.CountMatchingRulesAsync().ConfigureAwait(false);
            AssertTrue(countAfterDoubleApply == 2, $"Expected exactly 2 firewall rules after double apply, got {countAfterDoubleApply}");

            var rem = await fw.RemoveRulesAsync().ConfigureAwait(false);
            AssertTrue(rem.Success, $"RemoveRulesAsync failed: {rem.Message}");

            int countAfterRemove = await fw.CountMatchingRulesAsync().ConfigureAwait(false);
            AssertTrue(countAfterRemove == 0, $"Expected 0 firewall rules after remove, got {countAfterRemove}");

            return $"Double-apply count={countAfterDoubleApply}, post-remove count={countAfterRemove}";
        }
        finally
        {
            // Guarantee clean state even on failure
            await fw.RemoveRulesAsync().ConfigureAwait(false);
        }
    }

    private static async Task<string> TestJobObjectOrphanKill(string binDir)
    {
        string gnExe = Path.Combine(binDir, "gnirehtet.exe");
        AssertTrue(File.Exists(gnExe), $"gnirehtet.exe missing at {gnExe}");

        int pid;
        bool loopbackOnly;
        int port;

        using (var job = new JobObjectManager())
        {
            var relay = new GnirehtetRelayService(gnExe, job);
            var startRes = await relay.StartAsync(preferredPort: 0, excludePort: 0).ConfigureAwait(false);
            AssertTrue(startRes.Success, $"GnirehtetRelayService start failed: {startRes.Message}");
            AssertTrue(relay.ProcessId.HasValue, "Relay PID missing.");
            pid = relay.ProcessId!.Value;
            port = relay.ActualRelayPort;

            bool listening = GnirehtetRelayService.IsLoopbackPortListening(port, out loopbackOnly);
            AssertTrue(listening, $"gnirehtet.exe not listening on port {port}");
            AssertTrue(loopbackOnly, $"gnirehtet.exe bound non-loopback address on port {port}!");

            // Intentionally do NOT call relay.StopAsync() — dispose JobObject directly to prove OS kills child!
        }

        // Wait up to 2s for OS to finish terminating PID
        bool exited = false;
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) { exited = true; break; }
            }
            catch (ArgumentException)
            {
                exited = true;
                break;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }

        AssertTrue(exited, $"Orphan gnirehtet.exe PID {pid} survived JobObject close!");
        return $"gnirehtet.exe PID={pid} bound 127.0.0.1:{port} (loopbackOnly={loopbackOnly}) and terminated immediately on Job close.";
    }

    private static Task<string> TestDriverDetector()
    {
        var sw = Stopwatch.StartNew();
        var detector = new DriverDetectorService();
        var res = detector.Probe();
        sw.Stop();

        AssertTrue(sw.ElapsedMilliseconds < 500, $"DriverDetectorService took too long ({sw.ElapsedMilliseconds} ms); expected fast non-WMI.");
        AssertTrue(res.SamsungDriverInstalled, $"Expected Samsung USB driver detected on target PC: {res.Detail}");
        AssertTrue(!res.AppleDevicePresent, $"Unexpected Apple USB device flagged: {res.Detail}");
        return Task.FromResult($"{res.Detail} (probed in {sw.ElapsedMilliseconds} ms)");
    }

    private static Task<string> TestAdbParsers()
    {
        const string sampleDevices =
            "List of devices attached\r\n" +
            "RZCX60ENLJF            device product:a25xnsxx model:SM_A256E device:a25x transport_id:1\r\n" +
            "ABC123456              unauthorized transport_id:2\r\n" +
            "OFF999                 offline\r\n";

        var parsed = AdbService.ParseDevicesOutput(sampleDevices);
        AssertTrue(parsed.Count == 3, $"Expected 3 devices, got {parsed.Count}");
        AssertTrue(parsed[0].Serial == "RZCX60ENLJF" && parsed[0].State == AdbDeviceState.Authorized && parsed[0].Model == "SM A256E",
            $"Device 0 parse mismatch: {parsed[0]}");
        AssertTrue(parsed[1].Serial == "ABC123456" && parsed[1].State == AdbDeviceState.Unauthorized,
            $"Device 1 parse mismatch: {parsed[1]}");
        AssertTrue(parsed[2].Serial == "OFF999" && parsed[2].State == AdbDeviceState.Offline,
            $"Device 2 parse mismatch: {parsed[2]}");

        const string sampleTrack = "RZCX60ENLJF\tdevice\nXYZ\tunauthorized\n";
        var tracked = AdbService.ParseTrackDevicesPayload(sampleTrack);
        AssertTrue(tracked.Count == 2 && tracked[0].State == AdbDeviceState.Authorized && tracked[1].State == AdbDeviceState.Unauthorized,
            "Track-devices parser mismatch.");

        return Task.FromResult("Parsed device/unauthorized/offline states cleanly.");
    }

    private static async Task<string> TestEngineLifecycleAndTeardown(EnginePaths paths)
    {
        var tempState = Path.Combine(Path.GetTempPath(), $"USBNetBridge_eng_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempState);
        try
        {
            var testPaths = new EnginePaths(paths.BinDir, tempState);
            var engine = BridgeEngineFactory.Create(testPaths);
            await engine.InitializeAsync().ConfigureAwait(false);
            var snap = engine.CurrentSnapshot;
            AssertTrue(snap.Ethernet.IsConnected, "Engine snapshot should show Ethernet connected.");

            var sw = Stopwatch.StartNew();
            await engine.DisposeAsync().ConfigureAwait(false);
            sw.Stop();

            AssertTrue(sw.ElapsedMilliseconds <= 3000, $"DisposeAsync exceeded 3000 ms budget ({sw.ElapsedMilliseconds} ms)!");

            // Verify zero orphaned gnirehtet.exe or bundled adb.exe
            int leftover = CountBinProcesses(paths.BinDir);
            AssertTrue(leftover == 0, $"Found {leftover} leftover process(es) in {paths.BinDir} after DisposeAsync!");

            return $"Initialized & disposed in {sw.ElapsedMilliseconds} ms (<=3000 ms budget), leftover bin processes={leftover}, phone={snap.Phone.Serial} ({snap.Phone.AdbState})";
        }
        finally
        {
            try { Directory.Delete(tempState, recursive: true); } catch { }
        }
    }

    private static int CountBinProcesses(string binDir)
    {
        int count = 0;
        var norm = Path.GetFullPath(binDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var name in new[] { "gnirehtet", "adb" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) && path.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        return count;
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Task<string> TestAutoStartPersistentRetryAndUnplugReset()
    {
        var ctrl = new AutoStartController(
            retryInterval: TimeSpan.FromMilliseconds(2500),
            vpnPendingRetryInterval: TimeSpan.FromSeconds(10));

        var cfgOn = new BridgeConfig(AutoStartOnPlugIn: true);
        var cfgOff = new BridgeConfig(AutoStartOnPlugIn: false);
        var t0 = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

        static TelemetrySnapshot MakeSnap(ConnectionState state, BridgeSubState sub, AdbDeviceState adb, bool apkInstalled, string serial = "RZCX60ENLJF") =>
            new(
                Timestamp: DateTimeOffset.UtcNow,
                State: state,
                SubState: sub,
                StatusMessage: string.Empty,
                DownloadMbps: 0,
                UploadMbps: 0,
                PeakDownloadMbps: 0,
                TotalDownloadBytes: 0,
                TotalUploadBytes: 0,
                Uptime: TimeSpan.Zero,
                Ethernet: EthernetInfo.Empty,
                Phone: new PhoneInfo(
                    IsConnected: adb != AdbDeviceState.None,
                    AdbState: adb,
                    Serial: adb == AdbDeviceState.None ? string.Empty : serial,
                    Model: "SM-A256E",
                    AndroidVersion: "15",
                    SdkInt: 35,
                    SamsungDriverInstalled: true,
                    AppleDeviceDetected: false,
                    GnirehtetInstalled: apkInstalled,
                    DozeWhitelisted: true,
                    GnirehtetVersion: apkInstalled ? "2.5.1-autostop" : string.Empty));

        // 1. Disabled config or APK missing or unauthorized -> must NOT auto-start
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0, cfgOff, MakeSnap(ConnectionState.Disconnected, BridgeSubState.Idle, AdbDeviceState.Authorized, true), false, out _),
            "Should not auto-start when AutoStartOnPlugIn=false.");
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0, cfgOn, MakeSnap(ConnectionState.Disconnected, BridgeSubState.Idle, AdbDeviceState.Authorized, false), false, out _),
            "Should not auto-start when GnirehtetInstalled=false.");
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0, cfgOn, MakeSnap(ConnectionState.Unauthorized, BridgeSubState.Idle, AdbDeviceState.Unauthorized, true), false, out _),
            "Should not auto-start when phone is Unauthorized.");

        // 2. Authorized phone + APK installed -> immediate attempt #1
        var readySnap = MakeSnap(ConnectionState.Disconnected, BridgeSubState.Idle, AdbDeviceState.Authorized, true);
        AssertTrue(ctrl.ShouldAttemptAutoStart(t0, cfgOn, readySnap, false, out int a1) && a1 == 1,
            $"Expected attempt #1 on plug-in, got {a1}.");

        // Failed attempt (e.g., Ethernet still coming up at boot) -> throttled until +2.5s, then retries persistently
        ctrl.OnAttemptFinished(reachedTethered: false, vpnPending: false, nowUtc: t0);
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0.AddSeconds(1.0), cfgOn, readySnap, false, out _),
            "Should wait 2.5s before retry #2.");
        AssertTrue(ctrl.ShouldAttemptAutoStart(t0.AddSeconds(2.6), cfgOn, readySnap, false, out int a2) && a2 == 2,
            $"Expected persistent retry #2 at +2.6s, got {a2}.");

        // Failed again -> retries #3 at +5.2s
        ctrl.OnAttemptFinished(reachedTethered: false, vpnPending: false, nowUtc: t0.AddSeconds(2.6));
        AssertTrue(ctrl.ShouldAttemptAutoStart(t0.AddSeconds(5.2), cfgOn, readySnap, false, out int a3) && a3 == 3,
            $"Expected persistent retry #3 at +5.2s, got {a3}.");

        // Reaches Tethered -> stops retrying & resets attempt counter
        ctrl.OnAttemptFinished(reachedTethered: true, vpnPending: false, nowUtc: t0.AddSeconds(5.3));
        AssertTrue(ctrl.AttemptCount == 0, "AttemptCount should reset when Tethered.");
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0.AddSeconds(10), cfgOn, MakeSnap(ConnectionState.Tethered, BridgeSubState.Active, AdbDeviceState.Authorized, true), false, out _),
            "Should not auto-start while already Tethered.");

        // 3. Manual Stop pauses auto-start while same phone stays plugged in
        ctrl.OnManualStop("RZCX60ENLJF");
        AssertTrue(ctrl.ManualStopPaused, "ManualStopPaused should be true after manual Stop.");
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0.AddSeconds(20), cfgOn, readySnap, false, out _),
            "Should NOT fight manual Stop while phone stays connected.");

        // 4. Unplugging resets manual-stop pause -> replugging immediately triggers attempt #1
        ctrl.OnPhoneDisconnected();
        AssertTrue(!ctrl.ManualStopPaused, "ManualStopPaused should clear when phone is unplugged.");
        AssertTrue(ctrl.ShouldAttemptAutoStart(t0.AddSeconds(21), cfgOn, readySnap, false, out int afterReplug) && afterReplug == 1,
            $"Expected immediate auto-start attempt #1 after unplug+replug, got {afterReplug}.");

        // 5. Manual Stop again -> Manual Start clears pause
        ctrl.OnManualStop("RZCX60ENLJF");
        ctrl.OnManualStartOrReconnect();
        AssertTrue(!ctrl.ManualStopPaused, "ManualStartOrReconnect should clear ManualStopPaused.");

        return Task.FromResult("Verified 2.5s persistent retry (#1->#2->#3->Tethered), APK/auth gating, manual-stop pause, and unplug/replug reset.");
    }

    private static Task<string> TestStartupServiceRegistry()
    {
        string testSubKey = $@"Software\USBNetBridge_UnitTest_{Guid.NewGuid():N}";
        var svc = new StartupService(testSubKey, "USBNetBridgeTest");
        string fakeExe = Path.Combine(Path.GetTempPath(), "USBNetBridge", "USBNetBridge.exe");

        try
        {
            AssertTrue(!svc.IsEnabled(), "Fresh test registry key should not be enabled.");

            var (enOk, enMsg) = svc.SetEnabled(true, fakeExe);
            AssertTrue(enOk, $"SetEnabled(true) failed: {enMsg}");
            AssertTrue(svc.IsEnabled(), "IsEnabled() should be true after SetEnabled(true).");

            string? cmd = svc.GetRegisteredCommand();
            string expected = $"\"{Path.GetFullPath(fakeExe)}\" --startup";
            AssertTrue(string.Equals(cmd, expected, StringComparison.Ordinal),
                $"Registry command mismatch: expected '{expected}', got '{cmd}'.");

            var (syncOk, _) = svc.Sync(true, fakeExe);
            AssertTrue(syncOk && svc.IsEnabled(), "Sync(true) should preserve enabled command.");

            var (disOk, disMsg) = svc.SetEnabled(false);
            AssertTrue(disOk, $"SetEnabled(false) failed: {disMsg}");
            AssertTrue(!svc.IsEnabled(), "IsEnabled() should be false after SetEnabled(false).");
            AssertTrue(svc.GetRegisteredCommand() == null, "Registry value should be deleted after SetEnabled(false).");

            return Task.FromResult($"HKCU temp key enable -> verify '{expected}' -> disable passed cleanly.");
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
        }
    }

    private static async Task<string> TestAdbIncompatibleUpgradeAndVersionParser()
    {
        // 1. Verify ParseDeviceDetailsOutput extracts 2.5.1-autostop
        const string sampleDetails =
            "MODEL=SM-A256E\r\n" +
            "REL=15\r\n" +
            "SDK=35\r\n" +
            "PKG=package:/data/app/~~abc==/com.genymobile.gnirehtet-xyz==/base.apk\r\n" +
            "DOZE=user,com.genymobile.gnirehtet,10321\r\n" +
            "    versionName=2.5.1-autostop\r\n";

        var parsed = AdbService.ParseDeviceDetailsOutput(sampleDetails);
        AssertTrue(parsed.Model == "SM-A256E" && parsed.SdkInt == 35 && parsed.GnirehtetInstalled && parsed.DozeWhitelisted,
            $"DeviceDetails parse mismatch: {parsed}");
        AssertTrue(parsed.GnirehtetVersion == "2.5.1-autostop",
            $"Expected GnirehtetVersion='2.5.1-autostop', got '{parsed.GnirehtetVersion}'.");

        // 2. Verify INSTALL_FAILED_UPDATE_INCOMPATIBLE triggers automatic uninstall + clean reinstall
        var tempApk = Path.Combine(Path.GetTempPath(), $"USBNetBridge_test_{Guid.NewGuid():N}.apk");
        File.WriteAllBytes(tempApk, new byte[2048]);
        var invoked = new List<string>();
        int installCalls = 0;

        try
        {
            using var job = new JobObjectManager();
            await using var adb = new AdbService(
                Path.GetTempPath(),
                job,
                log: null,
                commandRunnerOverride: (args, _, _) =>
                {
                    invoked.Add(args);
                    if (args.Contains(" install ", StringComparison.Ordinal))
                    {
                        installCalls++;
                        if (installCalls == 1)
                        {
                            return Task.FromResult((1, string.Empty, "adb: failed to install gnirehtet.apk: Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: Existing package com.genymobile.gnirehtet signatures do not match newer version]"));
                        }
                        return Task.FromResult((0, "Performing Streamed Install\nSuccess", string.Empty));
                    }

                    if (args.Contains(" uninstall ", StringComparison.Ordinal))
                    {
                        return Task.FromResult((0, "Success", string.Empty));
                    }

                    if (args.Contains("deviceidle whitelist", StringComparison.Ordinal))
                    {
                        return Task.FromResult((0, "Added: com.genymobile.gnirehtet", string.Empty));
                    }

                    if (args.Contains("versionName=", StringComparison.Ordinal))
                    {
                        return Task.FromResult((0, "    versionName=2.5.1-autostop\n", string.Empty));
                    }

                    return Task.FromResult((0, string.Empty, string.Empty));
                });

            var res = await adb.InstallOrUpdateApkAsync("RZCX60ENLJF", 35, tempApk).ConfigureAwait(false);
            AssertTrue(res.Success, $"Expected seamless upgrade success, got: {res.Message}");
            AssertTrue(installCalls == 2, $"Expected 2 install calls, got {installCalls}");
            AssertTrue(invoked.Exists(c => c.Contains("uninstall com.genymobile.gnirehtet", StringComparison.Ordinal)),
                "Expected automatic 'adb uninstall com.genymobile.gnirehtet' after INSTALL_FAILED_UPDATE_INCOMPATIBLE.");
            AssertTrue(res.Message.Contains("2.5.1-autostop", StringComparison.OrdinalIgnoreCase),
                $"Expected success message to mention 2.5.1-autostop, got: {res.Message}");

            return $"Simulated INSTALL_FAILED_UPDATE_INCOMPATIBLE -> auto-uninstall -> reinstall succeeded ({res.Message}).";
        }
        finally
        {
            try { File.Delete(tempApk); } catch { }
        }
    }

    private static async Task<string> TestPatchedApkManifestSafety()
    {
        var tempBin = Path.Combine(Path.GetTempPath(), $"USBNetBridge_manifest_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBin);
        try
        {
            var filesMap = new Dictionary<string, object>();
            byte[] patchedApkBytes = new byte[4096];
            new Random(2026).NextBytes(patchedApkBytes);

            foreach (var name in BinaryProvisionerService.RequiredFiles)
            {
                string p = Path.Combine(tempBin, name);
                byte[] content = name == "gnirehtet.apk" ? patchedApkBytes : Encoding.UTF8.GetBytes(new string('A', 2048));
                File.WriteAllBytes(p, content);
                filesMap[name] = new
                {
                    sha256 = BinaryProvisionerService.ComputeSha256(p),
                    sizeBytes = content.Length
                };
            }

            string patchedHash = BinaryProvisionerService.ComputeSha256(Path.Combine(tempBin, "gnirehtet.apk"));
            var manifest = new
            {
                generatedAtUtc = DateTimeOffset.UtcNow.ToString("o"),
                gnirehtetVersion = "gnirehtet 2.5.1 (rust-win64)",
                gnirehtetApkVersion = "2.5.1-autostop",
                files = filesMap
            };
            File.WriteAllText(Path.Combine(tempBin, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

            var prov = new BinaryProvisionerService(tempBin);
            var (valid, detail) = prov.VerifyBinaries();
            AssertTrue(valid, $"Patched APK manifest verification failed: {detail}");
            AssertTrue(prov.ReadBundledApkVersion() == "2.5.1-autostop", "ReadBundledApkVersion mismatch.");

            // EnsureBinariesAsync must succeed offline without overwriting patched gnirehtet.apk
            var res = await prov.EnsureBinariesAsync().ConfigureAwait(false);
            AssertTrue(res.Success, $"EnsureBinariesAsync failed: {res.Message}");
            string afterHash = BinaryProvisionerService.ComputeSha256(Path.Combine(tempBin, "gnirehtet.apk"));
            AssertTrue(string.Equals(patchedHash, afterHash, StringComparison.OrdinalIgnoreCase),
                "Patched gnirehtet.apk was unexpectedly overwritten!");

            return $"Patched APK (2.5.1-autostop, sha256={patchedHash[..12]}...) verified and preserved untouched by EnsureBinariesAsync.";
        }
        finally
        {
            try { Directory.Delete(tempBin, recursive: true); } catch { }
        }
    }

    private static async Task<string> TestV2Round1Fixes()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 1, 0, 0, TimeSpan.Zero);

        // 1. DeviceDetails caching: transient SdkInt == 0 MUST always refresh
        var failedDetails = new DeviceDetails(string.Empty, string.Empty, 0, false, false, string.Empty);
        AssertTrue(BridgeEngine.ShouldRefreshDeviceDetails("S1", failedDetails, t0, "S1", t0.AddMilliseconds(100)),
            "Failed boot-time DeviceDetails (SdkInt==0) must never stay cached.");

        // 2. Installed=false or empty version MUST refresh after 5s (e.g. external APK install)
        var noApkDetails = new DeviceDetails("SM-A256E", "16", 36, false, false, string.Empty);
        AssertTrue(!BridgeEngine.ShouldRefreshDeviceDetails("S1", noApkDetails, t0, "S1", t0.AddSeconds(2)),
            "Should avoid hammering ADB within 5s when APK not installed.");
        AssertTrue(BridgeEngine.ShouldRefreshDeviceDetails("S1", noApkDetails, t0, "S1", t0.AddSeconds(6)),
            "Should refresh DeviceDetails after 5s when GnirehtetInstalled==false.");

        // 3. Complete details (installed + version) stay cached for same serial, refresh on serial change
        var goodDetails = new DeviceDetails("SM-A256E", "16", 36, true, true, "2.5.1-autostop");
        AssertTrue(!BridgeEngine.ShouldRefreshDeviceDetails("S1", goodDetails, t0, "S1", t0.AddMinutes(5)),
            "Valid complete DeviceDetails should stay cached for same serial.");
        AssertTrue(BridgeEngine.ShouldRefreshDeviceDetails("S1", goodDetails, t0, "S2", t0.AddSeconds(1)),
            "Different serial must invalidate DeviceDetails cache.");

        // 4. WaitingForVpnApproval respects 10s grace period before non-destructive nudge
        var ctrl = new AutoStartController(TimeSpan.FromMilliseconds(2500), TimeSpan.FromSeconds(10));
        var cfg = new BridgeConfig(AutoStartOnPlugIn: true);
        var vpnSnap = new TelemetrySnapshot(
            t0, ConnectionState.Connecting, BridgeSubState.WaitingForVpnApproval, "Tap OK",
            0, 0, 0, 0, 0, TimeSpan.Zero, EthernetInfo.Empty,
            new PhoneInfo(true, AdbDeviceState.Authorized, "S1", "SM-A256E", "16", 36, true, false, true, true, "2.5.1-autostop"));

        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0, cfg, vpnSnap, false, out _),
            "First tick in WaitingForVpnApproval must NOT interrupt user immediately.");
        AssertTrue(!ctrl.ShouldAttemptAutoStart(t0.AddSeconds(5), cfg, vpnSnap, false, out _),
            "Should wait full 10s grace window while user taps OK on Android VPN dialog.");
        AssertTrue(ctrl.ShouldAttemptAutoStart(t0.AddSeconds(11), cfg, vpnSnap, false, out int nudge) && nudge == 1,
            "Should allow non-destructive nudge after 10s if phone missed START intent.");

        // 5. UpdateConfigAsync works cleanly BEFORE InitializeAsync (no race with tick 0)
        var tempState = Path.Combine(Path.GetTempPath(), $"USBNetBridge_preinit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempState);
        try
        {
            var paths = BridgeEngineFactory.ResolveDefaultPaths();
            await using var eng = BridgeEngineFactory.Create(new EnginePaths(paths.BinDir, tempState));
            await eng.UpdateConfigAsync(new BridgeConfig(AutoStartOnPlugIn: false, StrictEthernetOnly: true)).ConfigureAwait(false);
            await eng.InitializeAsync().ConfigureAwait(false);
            AssertTrue(eng.CurrentSnapshot.State != ConnectionState.Tethered,
                "Engine with AutoStartOnPlugIn=false set before InitializeAsync must not auto-start.");
        }
        finally
        {
            try { Directory.Delete(tempState, recursive: true); } catch { }
        }

        return "Verified non-caching of SdkInt=0, 5s refresh on missing APK, 10s non-destructive VPN wait, and config-before-init order.";
    }
}
