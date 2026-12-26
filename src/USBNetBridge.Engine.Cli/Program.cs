using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.Engine.Services;

namespace USBNetBridge.Engine.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        bool asJson = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
        string? binOverride = GetArgValue(args, "--bin");
        string? stateOverride = GetArgValue(args, "--state");

        var defaults = BridgeEngineFactory.ResolveDefaultPaths();
        var paths = new EnginePaths(
            BinDir: string.IsNullOrWhiteSpace(binOverride) ? defaults.BinDir : binOverride,
            StateDir: string.IsNullOrWhiteSpace(stateOverride) ? defaults.StateDir : stateOverride);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        // Fast standalone benchmark command (doesn't require ADB server startup)
        if (cmd == "benchmark")
        {
            int mb = int.TryParse(GetArgValue(args, "--mb"), out int parsedMb) && parsedMb > 0 ? parsedMb : 64;
            var bench = await DiagnosticsService.RunLoopbackBenchmarkAsync(mb, cts.Token).ConfigureAwait(false);
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(bench, JsonOptions));
            }
            else
            {
                Console.WriteLine($"Loopback Benchmark ({mb} MB): {(bench.Passed ? "PASS" : "FAIL")} — {bench.Detail}");
            }
            return bench.Passed ? 0 : 1;
        }

        await using var engine = BridgeEngineFactory.Create(paths);
        if (!asJson)
        {
            engine.LogEmitted += entry =>
            {
                if (entry.Level != LogLevel.Debug)
                {
                    Console.Error.WriteLine($"[{entry.Timestamp:HH:mm:ss}] [{entry.Level}] [{entry.Source}] {entry.Message}");
                }
            };
        }

        switch (cmd)
        {
            case "status":
            {
                await engine.InitializeAsync(cts.Token).ConfigureAwait(false);
                var snap = engine.CurrentSnapshot;
                if (asJson)
                {
                    Console.WriteLine(JsonSerializer.Serialize(snap, JsonOptions));
                }
                else
                {
                    Console.WriteLine($"State:    {snap.State} ({snap.SubState}) — {snap.StatusMessage}");
                    Console.WriteLine($"Ethernet: {(snap.Ethernet.IsConnected ? $"{snap.Ethernet.AdapterName} ({snap.Ethernet.Description}) {snap.Ethernet.LinkSpeedMbps} Mbps IP={snap.Ethernet.IpAddress} GW={snap.Ethernet.Gateway} IfIndex={snap.Ethernet.InterfaceIndex} Metric={snap.Ethernet.CurrentMetric} DefaultRoute={snap.Ethernet.IsDefaultRoute}" : "Disconnected")}");
                    Console.WriteLine($"Phone:    {(snap.Phone.IsConnected ? $"{snap.Phone.Model} [{snap.Phone.Serial}] ADB={snap.Phone.AdbState} Android={snap.Phone.AndroidVersion} (SDK {snap.Phone.SdkInt}) APK={snap.Phone.GnirehtetInstalled}{(string.IsNullOrWhiteSpace(snap.Phone.GnirehtetVersion) ? string.Empty : $" (v{snap.Phone.GnirehtetVersion})")}" : "Not connected")}");
                    Console.WriteLine($"Drivers:  SamsungDriver={snap.Phone.SamsungDriverInstalled}, AppleUSB={snap.Phone.AppleDeviceDetected}");
                }
                return 0;
            }

            case "ensure-bins":
            {
                var progress = asJson ? null : new Progress<string>(msg => Console.Error.WriteLine(msg));
                var res = await engine.EnsureBinariesAsync(progress, cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                return res.Success ? 0 : 1;
            }

            case "diag":
            {
                bool runBench = !args.Any(a => a.Equals("--no-benchmark", StringComparison.OrdinalIgnoreCase));
                var report = await engine.RunDiagnosticsAsync(runBench, cts.Token).ConfigureAwait(false);
                if (asJson)
                {
                    Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
                }
                else
                {
                    Console.WriteLine($"Diagnostics ({report.Timestamp:O}) — AllPassed={report.AllPassed}, Loopback={report.ProxyLoopbackMbps:F1} Mbps");
                    foreach (var c in report.Checks)
                    {
                        Console.WriteLine($"  [{(c.Passed ? "PASS" : "FAIL")}] {c.Name}: {c.Detail}");
                    }
                }
                return report.AllPassed ? 0 : 1;
            }

            case "apply-net-priority":
            {
                var res = await engine.ApplyEthernetPriorityAsync(cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                return res.Success ? 0 : 1;
            }

            case "cleanup-net":
            {
                var res = await engine.RestoreEthernetPriorityAsync(cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                return res.Success ? 0 : 1;
            }

            case "apply-fw":
            {
                var res = await engine.ApplyFirewallRulesAsync(cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                return res.Success ? 0 : 1;
            }

            case "remove-fw":
            case "cleanup-fw":
            {
                var res = await engine.RemoveFirewallRulesAsync(cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                return res.Success ? 0 : 1;
            }

            case "install-apk":
            {
                await engine.InitializeAsync(cts.Token).ConfigureAwait(false);
                var res = await engine.InstallOrUpdateApkAsync(cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                return res.Success ? 0 : 1;
            }

            case "connect":
            {
                await engine.InitializeAsync(cts.Token).ConfigureAwait(false);
                bool strict = !args.Any(a => a.Equals("--no-strict", StringComparison.OrdinalIgnoreCase));
                var dnsStr = GetArgValue(args, "--dns")?.ToLowerInvariant();
                var preset = dnsStr switch
                {
                    "cloudflare" => DnsPreset.Cloudflare,
                    "google" => DnsPreset.Google,
                    _ => DnsPreset.EthernetAutoPlusCloudflare
                };

                var cfg = new BridgeConfig(
                    AutoReconnect: true,
                    StrictEthernetOnly: strict,
                    DnsPreset: preset);

                var res = await engine.ConnectAsync(cfg, cts.Token).ConfigureAwait(false);
                OutputResult(res, asJson);
                if (!res.Success) return 1;

                int? durationSec = int.TryParse(GetArgValue(args, "--duration"), out int d) ? d : null;
                if (durationSec.HasValue)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(durationSec.Value), cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                else
                {
                    Console.Error.WriteLine("Connected. Press Ctrl+C to disconnect cleanly...");
                    try { await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }

                await engine.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                return 0;
            }

            case "disconnect":
            {
                await engine.InitializeAsync(cts.Token).ConfigureAwait(false);
                await engine.DisconnectAsync(cts.Token).ConfigureAwait(false);
                OutputResult(new OperationResult(true, "Disconnected and cleaned up."), asJson);
                return 0;
            }

            default:
                Console.Error.WriteLine($"Unknown command: {cmd}");
                PrintUsage();
                return 2;
        }
    }

    private static void OutputResult(OperationResult res, bool asJson)
    {
        if (asJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(res, JsonOptions));
        }
        else
        {
            Console.WriteLine($"[{(res.Success ? "OK" : "ERROR")}] {res.Message}" +
                              (string.IsNullOrWhiteSpace(res.ErrorCode) ? string.Empty : $" ({res.ErrorCode})"));
        }
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("USBNetBridge.Engine.Cli");
        Console.WriteLine("Commands:");
        Console.WriteLine("  status [--json]");
        Console.WriteLine("  diag [--no-benchmark] [--json]");
        Console.WriteLine("  benchmark [--mb 64] [--json]");
        Console.WriteLine("  ensure-bins [--json]");
        Console.WriteLine("  install-apk [--json]");
        Console.WriteLine("  connect [--no-strict] [--dns auto|cloudflare|google] [--duration <sec>] [--json]");
        Console.WriteLine("  disconnect [--json]");
        Console.WriteLine("  apply-net-priority [--json]");
        Console.WriteLine("  cleanup-net [--json]");
        Console.WriteLine("  apply-fw [--json]");
        Console.WriteLine("  remove-fw | cleanup-fw [--json]");
    }
}
