using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

/// <summary>
/// Idempotently manages Windows Defender Firewall rules scoped strictly to the bundled gnirehtet.exe
/// (blocks inbound LAN/external TCP to relay while permitting outbound Ethernet egress; loopback bypasses FW).
/// </summary>
public sealed class FirewallService
{
    public const string InboundBlockRuleName = "USBNetBridge-Relay-BlockLAN-In";
    public const string OutboundAllowRuleName = "USBNetBridge-Relay-Allow-Out";

    private readonly string _gnirehtetExePath;
    private readonly Action<LogLevel, string, string>? _log;

    public FirewallService(string gnirehtetExePath, Action<LogLevel, string, string>? log = null)
    {
        _gnirehtetExePath = Path.GetFullPath(gnirehtetExePath);
        _log = log;
    }

    public async Task<OperationResult> ApplyRulesAsync(CancellationToken ct = default)
    {
        if (!EthernetGuardService.IsElevated())
        {
            return new OperationResult(
                false,
                "Administrator privileges required to configure Windows Firewall rules.",
                "ELEVATION_REQUIRED");
        }

        if (!File.Exists(_gnirehtetExePath))
        {
            return new OperationResult(
                false,
                $"Cannot apply firewall rules: gnirehtet.exe not found at {_gnirehtetExePath}",
                "MISSING_BINARY");
        }

        // Idempotent: remove any prior instances first so calling Apply twice yields exactly 1 rule each
        await DeleteRuleInternalAsync(InboundBlockRuleName, ct).ConfigureAwait(false);
        await DeleteRuleInternalAsync(OutboundAllowRuleName, ct).ConfigureAwait(false);

        var (inCode, inOut, inErr) = await RunNetshAsync(
            $"advfirewall firewall add rule name=\"{InboundBlockRuleName}\" dir=in action=block program=\"{_gnirehtetExePath}\" protocol=TCP profile=any enable=yes",
            ct).ConfigureAwait(false);

        if (inCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(inErr) ? inOut : inErr;
            _log?.Invoke(LogLevel.Error, "Firewall", $"Failed adding inbound block rule: {err.Trim()}");
            return new OperationResult(false, $"Failed to add inbound firewall rule: {err.Trim()}", "FW_ADD_FAILED");
        }

        var (outCode, outOut, outErr) = await RunNetshAsync(
            $"advfirewall firewall add rule name=\"{OutboundAllowRuleName}\" dir=out action=allow program=\"{_gnirehtetExePath}\" profile=any enable=yes",
            ct).ConfigureAwait(false);

        if (outCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(outErr) ? outOut : outErr;
            _log?.Invoke(LogLevel.Error, "Firewall", $"Failed adding outbound allow rule: {err.Trim()}");
            return new OperationResult(false, $"Failed to add outbound firewall rule: {err.Trim()}", "FW_ADD_FAILED");
        }

        _log?.Invoke(LogLevel.Info, "Firewall",
            $"Applied scoped Windows Firewall rules for {_gnirehtetExePath} ({InboundBlockRuleName}, {OutboundAllowRuleName}).");
        return new OperationResult(true, "Windows Firewall rules applied cleanly.");
    }

    public async Task<OperationResult> RemoveRulesAsync(CancellationToken ct = default)
    {
        if (!EthernetGuardService.IsElevated())
        {
            return new OperationResult(
                false,
                "Administrator privileges required to remove Windows Firewall rules.",
                "ELEVATION_REQUIRED");
        }

        await DeleteRuleInternalAsync(InboundBlockRuleName, ct).ConfigureAwait(false);
        await DeleteRuleInternalAsync(OutboundAllowRuleName, ct).ConfigureAwait(false);

        int remaining = await CountMatchingRulesAsync(ct).ConfigureAwait(false);
        if (remaining > 0)
        {
            return new OperationResult(false, $"Expected 0 firewall rules remaining, found {remaining}.", "FW_REMOVE_INCOMPLETE");
        }

        _log?.Invoke(LogLevel.Info, "Firewall", "Removed all USBNetBridge Windows Firewall rules.");
        return new OperationResult(true, "Removed USBNetBridge Windows Firewall rules.");
    }

    public async Task<int> CountMatchingRulesAsync(CancellationToken ct = default)
    {
        int count = 0;
        count += await CountRuleNameAsync(InboundBlockRuleName, ct).ConfigureAwait(false);
        count += await CountRuleNameAsync(OutboundAllowRuleName, ct).ConfigureAwait(false);
        return count;
    }

    private static async Task<int> CountRuleNameAsync(string ruleName, CancellationToken ct)
    {
        var (code, stdout, _) = await RunNetshAsync($"advfirewall firewall show rule name=\"{ruleName}\"", ct).ConfigureAwait(false);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return 0;
        return Regex.Matches(stdout, @"^Rule Name\s*:", RegexOptions.Multiline | RegexOptions.IgnoreCase).Count;
    }

    private static Task<(int ExitCode, string StdOut, string StdErr)> DeleteRuleInternalAsync(string ruleName, CancellationToken ct)
        => RunNetshAsync($"advfirewall firewall delete rule name=\"{ruleName}\"", ct);

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunNetshAsync(string arguments, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "netsh.exe",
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
            return (-1, string.Empty, "netsh timed out.");
        }

        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}
