using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace USBNetBridge.Engine.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionState
{
    Disconnected,
    Unauthorized,
    Connecting,
    Tethered
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BridgeSubState
{
    Idle,
    CheckingNetwork,
    StartingRelay,
    InstallingApk,
    WaitingForVpnApproval,
    Active,
    Reconnecting,
    EthernetLost,
    Error
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AdbDeviceState
{
    None,
    Unauthorized,
    Offline,
    Authorized
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DnsPreset
{
    EthernetAutoPlusCloudflare,
    Cloudflare,
    Google
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LogLevel
{
    Info,
    Warning,
    Error,
    Debug
}

public sealed record EnginePaths(
    string BinDir,
    string StateDir);

public sealed record BridgeConfig(
    bool AutoReconnect = true,
    bool StrictEthernetOnly = true,
    DnsPreset DnsPreset = DnsPreset.EthernetAutoPlusCloudflare,
    int ProxyPort = 31416,
    int RelayPort = 31417,
    string? PreferredSerial = null,
    bool AutoStartOnPlugIn = true);

public sealed record OperationResult(
    bool Success,
    string Message,
    string? ErrorCode = null,
    string? Detail = null);

public sealed record EthernetInfo(
    bool IsConnected,
    string AdapterName,
    string Description,
    int InterfaceIndex,
    long LinkSpeedMbps,
    string IpAddress,
    string Gateway,
    string[] Ipv4DnsServers,
    int CurrentMetric,
    bool IsDefaultRoute,
    bool MetricLocked,
    bool IsElevated,
    bool WifiAlsoConnected)
{
    public static EthernetInfo Empty => new(
        IsConnected: false,
        AdapterName: string.Empty,
        Description: "No Ethernet adapter detected",
        InterfaceIndex: 0,
        LinkSpeedMbps: 0,
        IpAddress: string.Empty,
        Gateway: string.Empty,
        Ipv4DnsServers: Array.Empty<string>(),
        CurrentMetric: 0,
        IsDefaultRoute: false,
        MetricLocked: false,
        IsElevated: false,
        WifiAlsoConnected: false);
}

public sealed record PhoneInfo(
    bool IsConnected,
    AdbDeviceState AdbState,
    string Serial,
    string Model,
    string AndroidVersion,
    int SdkInt,
    bool SamsungDriverInstalled,
    bool AppleDeviceDetected,
    bool GnirehtetInstalled,
    bool DozeWhitelisted,
    string GnirehtetVersion = "")
{
    public static PhoneInfo Empty => new(
        IsConnected: false,
        AdbState: AdbDeviceState.None,
        Serial: string.Empty,
        Model: string.Empty,
        AndroidVersion: string.Empty,
        SdkInt: 0,
        SamsungDriverInstalled: false,
        AppleDeviceDetected: false,
        GnirehtetInstalled: false,
        DozeWhitelisted: false,
        GnirehtetVersion: string.Empty);
}

public sealed record TelemetrySnapshot(
    DateTimeOffset Timestamp,
    ConnectionState State,
    BridgeSubState SubState,
    string StatusMessage,
    double DownloadMbps,
    double UploadMbps,
    double PeakDownloadMbps,
    long TotalDownloadBytes,
    long TotalUploadBytes,
    TimeSpan Uptime,
    EthernetInfo Ethernet,
    PhoneInfo Phone);

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Source,
    string Message);

public sealed record DiagnosticCheck(
    string Name,
    bool Passed,
    string Detail);

public sealed record DiagnosticsReport(
    DateTimeOffset Timestamp,
    bool AllPassed,
    double ProxyLoopbackMbps,
    IReadOnlyList<DiagnosticCheck> Checks);
