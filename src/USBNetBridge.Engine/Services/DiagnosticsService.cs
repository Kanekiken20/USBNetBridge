using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

public sealed record LoopbackBenchmarkResult(
    bool Passed,
    double ThroughputMbps,
    long ExpectedBytes,
    long ObservedDownloadBytes,
    long ObservedUploadBytes,
    double ElapsedSeconds,
    string Detail);

/// <summary>
/// Runs live system diagnostics and a real 64 MB loopback proxy throughput &amp; byte-accuracy benchmark.
/// </summary>
public sealed class DiagnosticsService
{
    private readonly BinaryProvisionerService _binaries;
    private readonly EthernetGuardService _ethernet;
    private readonly DriverDetectorService _drivers;
    private readonly AdbService _adb;
    private readonly FirewallService _firewall;

    public DiagnosticsService(
        BinaryProvisionerService binaries,
        EthernetGuardService ethernet,
        DriverDetectorService drivers,
        AdbService adb,
        FirewallService firewall)
    {
        _binaries = binaries;
        _ethernet = ethernet;
        _drivers = drivers;
        _adb = adb;
        _firewall = firewall;
    }

    public async Task<DiagnosticsReport> RunDiagnosticsAsync(
        bool runLoopbackBenchmark = true,
        CancellationToken ct = default)
    {
        var checks = new List<DiagnosticCheck>();

        // 1. Bundled binaries + SHA-256 verification
        var (binsOk, binsDetail) = _binaries.VerifyBinaries();
        checks.Add(new DiagnosticCheck("Bundled Binaries (SHA-256)", binsOk, binsDetail));

        // 2. Ethernet adapter discovery & route proof
        var eth = _ethernet.InspectEthernet();
        checks.Add(new DiagnosticCheck(
            "Ethernet Adapter",
            eth.IsConnected,
            eth.IsConnected
                ? $"{eth.AdapterName} ({eth.Description}) | {eth.LinkSpeedMbps} Mbps | IP {eth.IpAddress} | GW {eth.Gateway} | IfIndex={eth.InterfaceIndex} | Metric={eth.CurrentMetric}"
                : "No active Ethernet adapter with IPv4 gateway detected."));

        checks.Add(new DiagnosticCheck(
            "Ethernet Default Route (1.1.1.1)",
            eth.IsConnected && eth.IsDefaultRoute,
            eth.IsConnected
                ? (eth.IsDefaultRoute
                    ? $"Verified via iphlpapi GetBestInterface(1.1.1.1) -> IfIndex={eth.InterfaceIndex} (WiFiConnected={eth.WifiAlsoConnected})"
                    : $"Default route is NOT Ethernet IfIndex={eth.InterfaceIndex} (WiFiConnected={eth.WifiAlsoConnected}; enable Ethernet Priority lock).")
                : "Ethernet disconnected."));

        // 3. Samsung USB Driver & live USB probe (zero WMI)
        var drv = _drivers.Probe();
        checks.Add(new DiagnosticCheck(
            "Samsung USB / ADB Driver",
            drv.SamsungDriverInstalled,
            drv.Detail));

        // 4. ADB server & device visibility
        if (binsOk)
        {
            await _adb.EnsureServerRunningAsync(ct).ConfigureAwait(false);
            var devices = await _adb.ListDevicesAsync(ct).ConfigureAwait(false);
            var first = devices.FirstOrDefault();
            bool hasAuth = first != null && first.State == AdbDeviceState.Authorized;
            string adbDetail = first == null
                ? "ADB server running; no phone currently reported by adb devices."
                : $"Device {first.Serial} state={first.State} model={first.Model}";
            checks.Add(new DiagnosticCheck("ADB Device Detection", first != null, adbDetail + (hasAuth ? " (ready)" : string.Empty)));
        }
        else
        {
            checks.Add(new DiagnosticCheck("ADB Device Detection", false, "Skipped because binaries are missing."));
        }

        // 5. Windows Firewall rules status (informational - pass if elevated not required or rules present)
        int fwCount = await _firewall.CountMatchingRulesAsync(ct).ConfigureAwait(false);
        checks.Add(new DiagnosticCheck(
            "Windows Firewall Rules",
            true,
            fwCount >= 2
                ? $"Scoped relay firewall rules installed ({fwCount} rules active)."
                : $"Not installed ({fwCount} rules). Optional: click Apply Firewall Rules (Admin) to block non-loopback inbound TCP to gnirehtet.exe."));

        // 6. Loopback Telemetry Proxy Benchmark (64 MB)
        double loopbackMbps = 0;
        if (runLoopbackBenchmark)
        {
            var bench = await RunLoopbackBenchmarkAsync(megabytes: 64, ct).ConfigureAwait(false);
            loopbackMbps = bench.ThroughputMbps;
            checks.Add(new DiagnosticCheck("Telemetry Proxy 64 MB Loopback Benchmark", bench.Passed, bench.Detail));
        }

        bool allPassed = checks.All(c => c.Passed);
        return new DiagnosticsReport(
            Timestamp: DateTimeOffset.UtcNow,
            AllPassed: allPassed,
            ProxyLoopbackMbps: Math.Round(loopbackMbps, 1),
            Checks: checks);
    }

    /// <summary>
    /// Streams <paramref name="megabytes"/> MB through a real TelemetryProxyService on 127.0.0.1
    /// and verifies exact byte-count integrity (0 byte discrepancy) and high throughput (&gt;= 1,000 Mbps).
    /// </summary>
    public static async Task<LoopbackBenchmarkResult> RunLoopbackBenchmarkAsync(
        int megabytes = 64,
        CancellationToken ct = default)
    {
        long totalBytes = (long)megabytes * 1024L * 1024L;
        const int chunkSize = 65536;

        // Upstream dummy relay server on 127.0.0.1:0 (sends totalBytes -> Download direction)
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Server.NoDelay = true;
        upstreamListener.Start();
        int upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;

        await using var proxy = new TelemetryProxyService();
        await proxy.StartAsync(preferredListenPort: 0, targetRelayPort: upstreamPort, ct).ConfigureAwait(false);
        int proxyPort = proxy.ListenPort;

        var sw = Stopwatch.StartNew();
        long clientReceived = 0;

        try
        {
            var serverTask = Task.Run(async () =>
            {
                using var serverSock = await upstreamListener.AcceptSocketAsync(ct).ConfigureAwait(false);
                serverSock.NoDelay = true;
                serverSock.SendBufferSize = 262144;
                var payload = new byte[chunkSize];
                new Random(42).NextBytes(payload);

                // Receive a small 4 KB upload ping first to also verify upload counter accuracy
                var pingBuf = new byte[4096];
                int got = 0;
                while (got < pingBuf.Length)
                {
                    int r = await serverSock.ReceiveAsync(pingBuf.AsMemory(got), SocketFlags.None, ct).ConfigureAwait(false);
                    if (r <= 0) break;
                    got += r;
                }

                long remaining = totalBytes;
                while (remaining > 0)
                {
                    int toSend = (int)Math.Min(chunkSize, remaining);
                    int offset = 0;
                    while (offset < toSend)
                    {
                        int sent = await serverSock.SendAsync(payload.AsMemory(offset, toSend - offset), SocketFlags.None, ct).ConfigureAwait(false);
                        if (sent <= 0) throw new IOException("Benchmark send closed early.");
                        offset += sent;
                    }
                    remaining -= toSend;
                }

                serverSock.Shutdown(SocketShutdown.Send);
            }, ct);

            using var clientSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            clientSock.NoDelay = true;
            clientSock.ReceiveBufferSize = 262144;
            await clientSock.ConnectAsync(IPAddress.Loopback, proxyPort, ct).ConfigureAwait(false);

            // Send 4096-byte upload payload (phone -> relay)
            var uploadChunk = new byte[4096];
            int upSent = 0;
            while (upSent < uploadChunk.Length)
            {
                upSent += await clientSock.SendAsync(uploadChunk.AsMemory(upSent), SocketFlags.None, ct).ConfigureAwait(false);
            }

            sw.Restart();
            var recvBuf = new byte[chunkSize];
            while (true)
            {
                int r = await clientSock.ReceiveAsync(recvBuf, SocketFlags.None, ct).ConfigureAwait(false);
                if (r <= 0) break;
                clientReceived += r;
            }
            sw.Stop();

            await serverTask.ConfigureAwait(false);
            clientSock.Shutdown(SocketShutdown.Both);
            clientSock.Close();

            // Wait briefly for proxy pump to flush final atomic counter update
            var waitUntil = DateTime.UtcNow.AddMilliseconds(500);
            while (proxy.TotalDownloadBytes < totalBytes && DateTime.UtcNow < waitUntil)
            {
                await Task.Delay(5, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await proxy.StopAsync().ConfigureAwait(false);
            upstreamListener.Stop();
        }

        double elapsedSec = Math.Max(sw.Elapsed.TotalSeconds, 0.0001);
        double mbps = (clientReceived * 8.0) / (elapsedSec * 1_000_000.0);
        long obsDown = proxy.TotalDownloadBytes;
        long obsUp = proxy.TotalUploadBytes;

        bool byteExact = clientReceived == totalBytes && obsDown == totalBytes && obsUp == 4096;
        bool speedOk = mbps >= 1000.0;
        bool passed = byteExact && speedOk;

        string detail =
            $"Streamed {megabytes} MB in {elapsedSec * 1000.0:F1} ms ({mbps:F1} Mbps) | " +
            $"DownloadCounter={obsDown}/{totalBytes} (diff={obsDown - totalBytes}), UploadCounter={obsUp}/4096";

        return new LoopbackBenchmarkResult(
            Passed: passed,
            ThroughputMbps: mbps,
            ExpectedBytes: totalBytes,
            ObservedDownloadBytes: obsDown,
            ObservedUploadBytes: obsUp,
            ElapsedSeconds: elapsedSec,
            Detail: detail);
    }
}
