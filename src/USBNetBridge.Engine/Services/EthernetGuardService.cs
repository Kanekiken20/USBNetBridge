using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

/// <summary>
/// Non-WMI Ethernet discovery, Win32 iphlpapi.dll route verification,
/// IPv4 DNS filtering, and crash-safe active-store Ethernet metric lock/restore.
/// </summary>
public sealed class EthernetGuardService
{
    private const int LockedMetricValue = 5;

    private static readonly string[] ExcludedAdapterKeywords =
    {
        "virtual", "vethernet", "hyper-v", "wsl", "loopback", "vmware", "virtualbox",
        "vbox", "tap-", "tun", "wireguard", "tailscale", "zerotier", "hamachi",
        "bluetooth", "ndis", "npcap", "cisco anyconnect", "fortinet", "openvpn"
    };

    private readonly string _backupFilePath;
    private readonly Action<LogLevel, string, string>? _log;
    private readonly object _lockSync = new();
    private bool _metricLockedByUs;
    private int _lockedIfIndex;

    public EthernetGuardService(string stateDir, Action<LogLevel, string, string>? log = null)
    {
        Directory.CreateDirectory(stateDir);
        _backupFilePath = Path.Combine(stateDir, "net_backup.json");
        _log = log;
    }

    public string BackupFilePath => _backupFilePath;

    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public EthernetInfo InspectEthernet()
    {
        bool isElevated = IsElevated();
        NetworkInterface[] allNics;
        try
        {
            allNics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return EthernetInfo.Empty with { IsElevated = isElevated };
        }

        bool wifiConnected = false;
        NetworkInterface? bestEth = null;
        int bestEthScore = int.MinValue;

        foreach (var nic in allNics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;

            if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            {
                if (HasUsableIpv4(nic))
                {
                    wifiConnected = true;
                }
                continue;
            }

            if (nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet &&
                nic.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet &&
                nic.NetworkInterfaceType != NetworkInterfaceType.FastEthernetT &&
                nic.NetworkInterfaceType != NetworkInterfaceType.FastEthernetFx)
            {
                continue;
            }

            if (IsVirtualAdapter(nic)) continue;

            var props = SafeGetIpProps(nic);
            if (props == null) continue;

            var ipv4 = GetPrimaryIpv4(props);
            if (ipv4 == null) continue;

            var gw = GetPrimaryIpv4Gateway(props);
            int score = 0;
            if (gw != null) score += 100;
            if (nic.Speed >= 1_000_000_000) score += 20;
            else if (nic.Speed >= 100_000_000) score += 10;
            if (nic.Name.Equals("Ethernet", StringComparison.OrdinalIgnoreCase)) score += 15;

            if (score > bestEthScore)
            {
                bestEthScore = score;
                bestEth = nic;
            }
        }

        if (bestEth == null)
        {
            return EthernetInfo.Empty with
            {
                IsElevated = isElevated,
                WifiAlsoConnected = wifiConnected
            };
        }

        var ethProps = bestEth.GetIPProperties();
        var ipv4Props = ethProps.GetIPv4Properties();
        int ifIndex = ipv4Props?.Index ?? 0;
        var ipAddr = GetPrimaryIpv4(ethProps)?.ToString() ?? string.Empty;
        var gateway = GetPrimaryIpv4Gateway(ethProps)?.ToString() ?? string.Empty;
        var ipv4Dns = ethProps.DnsAddresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Select(a => a.ToString())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        long linkSpeedMbps = bestEth.Speed > 0 ? bestEth.Speed / 1_000_000L : 0;

        // Win32 iphlpapi.dll route proof for 1.1.1.1 (zero WMI)
        bool isDefaultRoute = CheckRouteUsesInterface(ifIndex);
        int currentMetric = GetDefaultRouteMetricForInterface(ifIndex);

        bool metricLocked;
        lock (_lockSync)
        {
            metricLocked = _metricLockedByUs && _lockedIfIndex == ifIndex;
        }

        return new EthernetInfo(
            IsConnected: !string.IsNullOrEmpty(ipAddr) && !string.IsNullOrEmpty(gateway),
            AdapterName: bestEth.Name,
            Description: bestEth.Description,
            InterfaceIndex: ifIndex,
            LinkSpeedMbps: linkSpeedMbps,
            IpAddress: ipAddr,
            Gateway: gateway,
            Ipv4DnsServers: ipv4Dns,
            CurrentMetric: currentMetric,
            IsDefaultRoute: isDefaultRoute,
            MetricLocked: metricLocked,
            IsElevated: isElevated,
            WifiAlsoConnected: wifiConnected);
    }

    public static string[] BuildDnsServerList(DnsPreset preset, EthernetInfo eth)
    {
        var list = new List<string>();
        void AddIfValidIpv4(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            if (!IPAddress.TryParse(candidate.Trim(), out var ip)) return;
            if (ip.AddressFamily != AddressFamily.InterNetwork) return;
            if (IPAddress.IsLoopback(ip)) return;
            var s = ip.ToString();
            if (!list.Contains(s, StringComparer.Ordinal))
            {
                list.Add(s);
            }
        }

        switch (preset)
        {
            case DnsPreset.Cloudflare:
                AddIfValidIpv4("1.1.1.1");
                AddIfValidIpv4("1.0.0.1");
                break;
            case DnsPreset.Google:
                AddIfValidIpv4("8.8.8.8");
                AddIfValidIpv4("8.8.4.4");
                break;
            case DnsPreset.EthernetAutoPlusCloudflare:
            default:
                foreach (var dns in eth.Ipv4DnsServers)
                {
                    AddIfValidIpv4(dns);
                }
                AddIfValidIpv4("1.1.1.1");
                AddIfValidIpv4("8.8.8.8");
                break;
        }

        if (list.Count == 0)
        {
            list.Add("1.1.1.1");
            list.Add("8.8.8.8");
        }

        return list.Take(3).ToArray();
    }

    /// <summary>
    /// On startup, if net_backup.json exists from an unexpected crash, restores the saved Ethernet metric.
    /// </summary>
    public async Task<OperationResult> RecoverMetricBackupIfPresentAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_backupFilePath))
        {
            return new OperationResult(true, "No pending Ethernet metric backup to recover.");
        }

        _log?.Invoke(LogLevel.Warning, "Ethernet", "Found leftover net_backup.json from previous run; restoring Ethernet metric.");
        return await RestoreMetricAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically snapshots Ethernet's original IPv4 metric to state\net_backup.json
    /// and applies metric=5 with store=active (so even a hard power loss cannot persist changes).
    /// </summary>
    public async Task<OperationResult> LockEthernetMetricAsync(int interfaceIndex, CancellationToken ct = default)
    {
        if (interfaceIndex <= 0)
        {
            return new OperationResult(false, "Invalid Ethernet interface index.", "NO_ETHERNET");
        }

        if (!IsElevated())
        {
            return new OperationResult(
                false,
                "Administrator privileges required to lock Ethernet interface metric.",
                "ELEVATION_REQUIRED");
        }

        // Only snapshot if we haven't already saved a backup for this session
        if (!File.Exists(_backupFilePath))
        {
            var original = await ReadNetshInterfaceMetricAsync(interfaceIndex, ct).ConfigureAwait(false);
            var backup = new MetricBackupRecord(
                InterfaceIndex: interfaceIndex,
                WasAutomatic: original.IsAutomatic,
                OriginalMetric: original.Metric,
                SavedAtUtc: DateTimeOffset.UtcNow);

            WriteBackupAtomically(backup);
            _log?.Invoke(LogLevel.Info, "Ethernet",
                $"Backed up IfIndex={interfaceIndex} metric (Auto={original.IsAutomatic}, Metric={original.Metric}) to {_backupFilePath}");
        }

        var (exitCode, stdout, stderr) = await RunNetshAsync(
            $"interface ipv4 set interface {interfaceIndex} metric={LockedMetricValue} store=active",
            ct).ConfigureAwait(false);

        if (exitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            _log?.Invoke(LogLevel.Error, "Ethernet", $"Failed to lock Ethernet metric: {err}");
            return new OperationResult(false, $"netsh metric lock failed: {err.Trim()}", "METRIC_LOCK_FAILED");
        }

        lock (_lockSync)
        {
            _metricLockedByUs = true;
            _lockedIfIndex = interfaceIndex;
        }

        _log?.Invoke(LogLevel.Info, "Ethernet", $"Locked Ethernet IfIndex={interfaceIndex} metric={LockedMetricValue} (store=active).");
        return new OperationResult(true, $"Ethernet IfIndex={interfaceIndex} metric locked to {LockedMetricValue} (active store).");
    }

    public async Task<OperationResult> RestoreMetricAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_backupFilePath))
        {
            lock (_lockSync)
            {
                _metricLockedByUs = false;
                _lockedIfIndex = 0;
            }
            return new OperationResult(true, "No Ethernet metric lock active.");
        }

        if (!IsElevated())
        {
            return new OperationResult(
                false,
                "Administrator privileges required to restore Ethernet metric.",
                "ELEVATION_REQUIRED");
        }

        MetricBackupRecord? backup;
        try
        {
            var json = await File.ReadAllTextAsync(_backupFilePath, ct).ConfigureAwait(false);
            backup = JsonSerializer.Deserialize<MetricBackupRecord>(json);
        }
        catch (Exception ex)
        {
            _log?.Invoke(LogLevel.Error, "Ethernet", $"Corrupt net_backup.json: {ex.Message}");
            try { File.Delete(_backupFilePath); } catch { }
            return new OperationResult(false, $"Failed to read backup file: {ex.Message}", "BACKUP_CORRUPT");
        }

        if (backup == null || backup.InterfaceIndex <= 0)
        {
            try { File.Delete(_backupFilePath); } catch { }
            return new OperationResult(true, "Backup was empty; cleared.");
        }

        string args;
        if (backup.WasAutomatic || backup.OriginalMetric <= 0)
        {
            // Restore automatic metric in active store (netsh accepts metric=automatic or store=active)
            args = $"interface ipv4 set interface {backup.InterfaceIndex} metric=automatic store=active";
        }
        else
        {
            args = $"interface ipv4 set interface {backup.InterfaceIndex} metric={backup.OriginalMetric} store=active";
        }

        var (exitCode, stdout, stderr) = await RunNetshAsync(args, ct).ConfigureAwait(false);

        // Some Windows 10 builds reject `metric=automatic`; fallback to explicit original numeric metric if known, or default automatic via omitting store
        if (exitCode != 0 && backup.WasAutomatic)
        {
            if (backup.OriginalMetric > 0)
            {
                (exitCode, stdout, stderr) = await RunNetshAsync(
                    $"interface ipv4 set interface {backup.InterfaceIndex} metric={backup.OriginalMetric} store=active",
                    ct).ConfigureAwait(false);
            }
            if (exitCode != 0)
            {
                // Fallback: PowerShell Set-NetIPInterface -AutomaticMetric Enabled (only runs once on restore fallback)
                (exitCode, stdout, stderr) = await RunProcessAsync(
                    "powershell.exe",
                    $"-NoProfile -NonInteractive -Command \"Set-NetIPInterface -InterfaceIndex {backup.InterfaceIndex} -AddressFamily IPv4 -AutomaticMetric Enabled\"",
                    ct).ConfigureAwait(false);
            }
        }

        if (exitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            _log?.Invoke(LogLevel.Error, "Ethernet", $"Failed to restore metric for IfIndex={backup.InterfaceIndex}: {err}");
            return new OperationResult(false, $"Metric restore failed: {err.Trim()}", "METRIC_RESTORE_FAILED");
        }

        try { File.Delete(_backupFilePath); } catch { }
        lock (_lockSync)
        {
            _metricLockedByUs = false;
            _lockedIfIndex = 0;
        }

        _log?.Invoke(LogLevel.Info, "Ethernet",
            $"Restored Ethernet IfIndex={backup.InterfaceIndex} metric (Auto={backup.WasAutomatic}, Original={backup.OriginalMetric}).");
        return new OperationResult(true, $"Restored Ethernet IfIndex={backup.InterfaceIndex} original metric.");
    }

    private void WriteBackupAtomically(MetricBackupRecord backup)
    {
        var dir = Path.GetDirectoryName(_backupFilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = _backupFilePath + ".tmp";
        var json = JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json);
        File.Move(tmp, _backupFilePath, overwrite: true);
    }

    private static async Task<(bool IsAutomatic, int Metric)> ReadNetshInterfaceMetricAsync(int ifIndex, CancellationToken ct)
    {
        int metricFromTable = GetDefaultRouteMetricForInterface(ifIndex);
        var (exitCode, stdout, _) = await RunNetshAsync($"interface ipv4 show interface {ifIndex}", ct).ConfigureAwait(false);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return (true, metricFromTable);
        }

        int parsedMetric = metricFromTable;
        var mMatch = Regex.Match(stdout, @"Metric\s*:\s*(\d+)", RegexOptions.IgnoreCase);
        if (mMatch.Success && int.TryParse(mMatch.Groups[1].Value, out int parsed))
        {
            parsedMetric = parsed;
        }

        // Check via netsh dump whether interface has explicit static metric configured
        var (dumpCode, dumpOut, _) = await RunNetshAsync("interface ipv4 dump", ct).ConfigureAwait(false);
        bool hasExplicitMetric = false;
        if (dumpCode == 0 && !string.IsNullOrWhiteSpace(dumpOut))
        {
            // Look for lines like: set interface interface="Ethernet" ... metric=5
            foreach (var line in dumpOut.Split('\n'))
            {
                if (line.Contains($"interface={ifIndex}", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("metric=", StringComparison.OrdinalIgnoreCase))
                {
                    hasExplicitMetric = true;
                    break;
                }
            }
        }

        return (!hasExplicitMetric, parsedMetric);
    }

    private static bool CheckRouteUsesInterface(int ifIndex)
    {
        if (ifIndex <= 0) return false;
        try
        {
            // 1.1.1.1 in network byte order (IPAddr)
            uint destIp = BitConverter.ToUInt32(new byte[] { 1, 1, 1, 1 }, 0);
            uint res = GetBestInterface(destIp, out uint bestIfIndex);
            return res == 0 && bestIfIndex == (uint)ifIndex;
        }
        catch
        {
            return false;
        }
    }

    public static int GetDefaultRouteMetricForInterface(int ifIndex)
    {
        if (ifIndex <= 0) return 0;
        try
        {
            uint size = 0;
            uint res = GetIpForwardTable(IntPtr.Zero, ref size, false);
            if (size == 0) return 0;

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                res = GetIpForwardTable(buffer, ref size, false);
                if (res != 0) return 0;

                int count = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf<MIB_IPFORWARDROW>();
                IntPtr rowPtr = IntPtr.Add(buffer, 4);

                int bestMetric = int.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_IPFORWARDROW>(rowPtr);
                    if (row.dwForwardDest == 0 && row.dwForwardMask == 0 && row.dwForwardIfIndex == (uint)ifIndex)
                    {
                        int m = (int)row.dwForwardMetric1;
                        if (m < bestMetric) bestMetric = m;
                    }
                    rowPtr = IntPtr.Add(rowPtr, rowSize);
                }

                return bestMetric == int.MaxValue ? 0 : bestMetric;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsVirtualAdapter(NetworkInterface nic)
    {
        var combined = $"{nic.Name} {nic.Description}".ToLowerInvariant();
        foreach (var kw in ExcludedAdapterKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool HasUsableIpv4(NetworkInterface nic)
    {
        var props = SafeGetIpProps(nic);
        return props != null && GetPrimaryIpv4(props) != null && GetPrimaryIpv4Gateway(props) != null;
    }

    private static IPInterfaceProperties? SafeGetIpProps(NetworkInterface nic)
    {
        try { return nic.GetIPProperties(); }
        catch { return null; }
    }

    private static IPAddress? GetPrimaryIpv4(IPInterfaceProperties props)
    {
        foreach (var u in props.UnicastAddresses)
        {
            if (u.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(u.Address) &&
                !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            {
                return u.Address;
            }
        }
        return null;
    }

    private static IPAddress? GetPrimaryIpv4Gateway(IPInterfaceProperties props)
    {
        foreach (var g in props.GatewayAddresses)
        {
            if (g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.Any.Equals(g.Address))
            {
                return g.Address;
            }
        }
        return null;
    }

    private static Task<(int ExitCode, string StdOut, string StdErr)> RunNetshAsync(string arguments, CancellationToken ct)
        => RunProcessAsync("netsh.exe", arguments, ct);

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        string arguments,
        CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, "Command timed out or cancelled.");
        }

        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private sealed record MetricBackupRecord(
        int InterfaceIndex,
        bool WasAutomatic,
        int OriginalMetric,
        DateTimeOffset SavedAtUtc);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPFORWARDROW
    {
        public uint dwForwardDest;
        public uint dwForwardMask;
        public uint dwForwardPolicy;
        public uint dwForwardNextHop;
        public uint dwForwardIfIndex;
        public uint dwForwardType;
        public uint dwForwardProto;
        public uint dwForwardAge;
        public uint dwForwardNextHopAS;
        public uint dwForwardMetric1;
        public uint dwForwardMetric2;
        public uint dwForwardMetric3;
        public uint dwForwardMetric4;
        public uint dwForwardMetric5;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetIpForwardTable(IntPtr pIpForwardTable, ref uint pdwSize, bool bOrder);
}
