using System;
using System.Threading;
using System.Threading.Tasks;

namespace USBNetBridge.Engine.Contracts;

public interface IBridgeEngine : IAsyncDisposable
{
    EnginePaths Paths { get; }
    TelemetrySnapshot CurrentSnapshot { get; }

    event Action<TelemetrySnapshot>? TelemetryUpdated;
    event Action<LogEntry>? LogEmitted;

    Task InitializeAsync(CancellationToken ct = default);
    Task<OperationResult> EnsureBinariesAsync(IProgress<string>? progress = null, CancellationToken ct = default);
    Task<OperationResult> ConnectAsync(BridgeConfig config, CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task<OperationResult> ReconnectAsync(CancellationToken ct = default);
    Task<OperationResult> InstallOrUpdateApkAsync(CancellationToken ct = default);
    Task UpdateConfigAsync(BridgeConfig config);
    Task<DiagnosticsReport> RunDiagnosticsAsync(bool runLoopbackBenchmark = true, CancellationToken ct = default);
    Task<OperationResult> ApplyFirewallRulesAsync(CancellationToken ct = default);
    Task<OperationResult> RemoveFirewallRulesAsync(CancellationToken ct = default);
    Task<OperationResult> ApplyEthernetPriorityAsync(CancellationToken ct = default);
    Task<OperationResult> RestoreEthernetPriorityAsync(CancellationToken ct = default);
}
