using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

public sealed record AdbDeviceEntry(
    string Serial,
    AdbDeviceState State,
    string Model);

public sealed record DeviceDetails(
    string Model,
    string AndroidVersion,
    int SdkInt,
    bool GnirehtetInstalled,
    bool DozeWhitelisted,
    string GnirehtetVersion = "");

public delegate Task<(int ExitCode, string StdOut, string StdErr)> AdbCommandRunner(
    string arguments,
    TimeSpan timeout,
    CancellationToken ct);

/// <summary>
/// Manages bundled bin\adb.exe (inside JobObject when port 5037 is free),
/// resilient host:track-devices + fallback polling, Samsung Galaxy A25 5G APK install
/// (Android 14/15 + Auto Blocker detection + Doze whitelist), and Gnirehtet v2.5.1 intents.
/// </summary>
public sealed class AdbService : IAsyncDisposable
{
    public const int AdbPort = 5037;
    public const string GnirehtetPackage = "com.genymobile.gnirehtet";
    public const string GnirehtetActivity = "com.genymobile.gnirehtet/.GnirehtetActivity";

    private readonly string _binDir;
    private readonly string _adbExePath;
    private readonly JobObjectManager _jobObject;
    private readonly Action<LogLevel, string, string>? _log;
    private readonly AdbCommandRunner? _commandRunnerOverride;
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly object _serverSync = new();

    private Process? _ownedServerProcess;
    private bool _ownsAdbServer;

    public AdbService(
        string binDir,
        JobObjectManager jobObject,
        Action<LogLevel, string, string>? log = null,
        AdbCommandRunner? commandRunnerOverride = null)
    {
        _binDir = Path.GetFullPath(binDir);
        _adbExePath = Path.Combine(_binDir, "adb.exe");
        _jobObject = jobObject;
        _log = log;
        _commandRunnerOverride = commandRunnerOverride;
    }

    public string AdbExePath => _adbExePath;
    public bool OwnsAdbServer => _ownsAdbServer;

    public async Task<bool> EnsureServerRunningAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_adbExePath))
        {
            _log?.Invoke(LogLevel.Warning, "ADB", $"adb.exe not found at {_adbExePath}");
            return false;
        }

        if (IsAdbPortListening())
        {
            return true;
        }

        lock (_serverSync)
        {
            if (_ownedServerProcess != null && !_ownedServerProcess.HasExited)
            {
                return true;
            }
        }

        // Port 5037 is free: launch bundled adb.exe in nodaemon mode inside our Job Object
        // so it can NEVER escape as an orphan process on exit or crash.
        try
        {
            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _adbExePath,
                    Arguments = $"-P {AdbPort} nodaemon server",
                    WorkingDirectory = _binDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            proc.Start();
            _jobObject.AssignProcess(proc);

            // Drain streams asynchronously so buffers never block
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (_serverSync)
            {
                _ownedServerProcess = proc;
                _ownsAdbServer = true;
            }

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (IsAdbPortListening())
                {
                    _log?.Invoke(LogLevel.Info, "ADB", $"Started managed ADB server (PID={proc.Id}) inside Job Object on 127.0.0.1:{AdbPort}.");
                    return true;
                }
                if (proc.HasExited) break;
                await Task.Delay(50, ct).ConfigureAwait(false);
            }

            if (IsAdbPortListening()) return true;

            _log?.Invoke(LogLevel.Warning, "ADB", "Managed nodaemon adb server did not bind port 5037; falling back to start-server.");
        }
        catch (Exception ex)
        {
            _log?.Invoke(LogLevel.Warning, "ADB", $"Managed adb server launch warning: {ex.Message}");
        }

        // Fallback: standard start-server
        var (code, _, err) = await RunAdbAsync("start-server", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (code == 0 || IsAdbPortListening())
        {
            _ownsAdbServer = true;
            return true;
        }

        _log?.Invoke(LogLevel.Error, "ADB", $"Failed to start ADB server: {err.Trim()}");
        return false;
    }

    public async Task<IReadOnlyList<AdbDeviceEntry>> ListDevicesAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_adbExePath)) return Array.Empty<AdbDeviceEntry>();

        if (!await _pollLock.WaitAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false))
        {
            return Array.Empty<AdbDeviceEntry>();
        }

        try
        {
            var (code, stdout, _) = await RunAdbAsync("devices -l", TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return Array.Empty<AdbDeviceEntry>();
            }
            return ParseDevicesOutput(stdout);
        }
        finally
        {
            _pollLock.Release();
        }
    }

    /// <summary>
    /// Runs persistent host:track-devices against 127.0.0.1:5037 with automatic reconnect
    /// and a 2-second fallback adb devices poll so device changes are never missed.
    /// </summary>
    public async Task RunDeviceMonitorLoopAsync(
        Action<IReadOnlyList<AdbDeviceEntry>> onSnapshot,
        CancellationToken ct)
    {
        var lastTrackEventUtc = DateTime.MinValue;

        // Background fallback poller (every 2s, only polls when track-devices hasn't pushed recently or every 4s sanity check)
        var fallbackTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    if (!File.Exists(_adbExePath)) continue;
                    await EnsureServerRunningAsync(ct).ConfigureAwait(false);
                    var devices = await ListDevicesAsync(ct).ConfigureAwait(false);
                    onSnapshot(devices);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Continue polling resiliently
                }
            }
        }, CancellationToken.None);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!File.Exists(_adbExePath))
                    {
                        await Task.Delay(2000, ct).ConfigureAwait(false);
                        continue;
                    }

                    await EnsureServerRunningAsync(ct).ConfigureAwait(false);

                    using var tcp = new TcpClient();
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await tcp.ConnectAsync(IPAddress.Loopback, AdbPort, connectCts.Token).ConfigureAwait(false);

                    await using var stream = tcp.GetStream();
                    byte[] req = Encoding.ASCII.GetBytes("0012host:track-devices");
                    await stream.WriteAsync(req, ct).ConfigureAwait(false);

                    var statusBuf = new byte[4];
                    if (!await ReadExactAsync(stream, statusBuf, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    if (Encoding.ASCII.GetString(statusBuf) != "OKAY")
                    {
                        await Task.Delay(1500, ct).ConfigureAwait(false);
                        continue;
                    }

                    var lenBuf = new byte[4];
                    while (!ct.IsCancellationRequested)
                    {
                        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
                        {
                            break;
                        }

                        var hexLen = Encoding.ASCII.GetString(lenBuf);
                        if (!int.TryParse(hexLen, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int payloadLen) ||
                            payloadLen < 0 || payloadLen > 1024 * 1024)
                        {
                            break;
                        }

                        string payload = string.Empty;
                        if (payloadLen > 0)
                        {
                            var payloadBuf = new byte[payloadLen];
                            if (!await ReadExactAsync(stream, payloadBuf, ct).ConfigureAwait(false))
                            {
                                break;
                            }
                            payload = Encoding.UTF8.GetString(payloadBuf);
                        }

                        lastTrackEventUtc = DateTime.UtcNow;
                        var parsed = ParseTrackDevicesPayload(payload);
                        onSnapshot(parsed);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // ADB restarted or disconnected; retry shortly while fallback poll covers the gap
                    try { await Task.Delay(1500, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }
        finally
        {
            try { await fallbackTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
            _ = lastTrackEventUtc;
        }
    }

    public async Task<DeviceDetails> QueryDeviceDetailsAsync(string serial, CancellationToken ct = default)
    {
        const string cmd =
            "\"echo MODEL=$(getprop ro.product.model); " +
            "echo REL=$(getprop ro.build.version.release); " +
            "echo SDK=$(getprop ro.build.version.sdk); " +
            "echo PKG=$(pm path com.genymobile.gnirehtet 2>/dev/null); " +
            "echo DOZE=$(dumpsys deviceidle whitelist 2>/dev/null | grep com.genymobile.gnirehtet); " +
            "dumpsys package com.genymobile.gnirehtet 2>/dev/null | grep versionName=\"";

        var (code, stdout, _) = await RunAdbAsync($"-s {EscapeArg(serial)} shell {cmd}", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return new DeviceDetails(string.Empty, string.Empty, 0, false, false, string.Empty);
        }

        return ParseDeviceDetailsOutput(stdout);
    }

    public static DeviceDetails ParseDeviceDetailsOutput(string stdout)
    {
        string model = string.Empty;
        string rel = string.Empty;
        int sdk = 0;
        bool installed = false;
        bool doze = false;
        string version = string.Empty;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("MODEL=", StringComparison.Ordinal))
                model = line[6..].Trim();
            else if (line.StartsWith("REL=", StringComparison.Ordinal))
                rel = line[4..].Trim();
            else if (line.StartsWith("SDK=", StringComparison.Ordinal))
                int.TryParse(line[4..].Trim(), out sdk);
            else if (line.StartsWith("PKG=", StringComparison.Ordinal))
                installed = line.Contains("package:", StringComparison.OrdinalIgnoreCase);
            else if (line.StartsWith("DOZE=", StringComparison.Ordinal))
                doze = line.Contains(GnirehtetPackage, StringComparison.OrdinalIgnoreCase);
            else if (string.IsNullOrEmpty(version))
            {
                int idx = line.IndexOf("versionName=", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var after = line[(idx + "versionName=".Length)..].Trim();
                    int sp = after.IndexOfAny(new[] { ' ', '\t', '\r' });
                    version = sp >= 0 ? after[..sp] : after;
                }
            }
        }

        if (!installed)
        {
            version = string.Empty;
        }

        return new DeviceDetails(model, rel, sdk, installed, doze, version);
    }

    public async Task<OperationResult> InstallOrUpdateApkAsync(
        string serial,
        int sdkInt,
        string apkPath,
        CancellationToken ct = default)
    {
        if (!File.Exists(apkPath))
        {
            return new OperationResult(false, $"gnirehtet.apk not found at {apkPath}", "MISSING_BINARY");
        }

        _log?.Invoke(LogLevel.Info, "ADB", $"Installing/updating gnirehtet.apk on {serial} (SDK {sdkInt})...");

        bool useLowSdkFlag = sdkInt >= 34 || sdkInt == 0;
        string BuildInstallArgs(bool replaceExisting, bool bypassLowSdk) =>
            bypassLowSdk
                ? $"-s {EscapeArg(serial)} install --bypass-low-target-sdk-block{(replaceExisting ? " -r" : string.Empty)} \"{apkPath}\""
                : $"-s {EscapeArg(serial)} install{(replaceExisting ? " -r" : string.Empty)} \"{apkPath}\"";

        string installArgs = BuildInstallArgs(replaceExisting: true, bypassLowSdk: useLowSdkFlag);
        var (code, stdout, stderr) = await RunAdbAsync(installArgs, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        var combined = $"{stdout}\n{stderr}".Trim();

        // Fallback if older adb/Android rejects --bypass-low-target-sdk-block
        if (code != 0 &&
            useLowSdkFlag &&
            (combined.Contains("Unknown option", StringComparison.OrdinalIgnoreCase) ||
             combined.Contains("Unrecognized option", StringComparison.OrdinalIgnoreCase)))
        {
            useLowSdkFlag = false;
            installArgs = BuildInstallArgs(replaceExisting: true, bypassLowSdk: false);
            _log?.Invoke(LogLevel.Debug, "ADB", "Retrying APK install without --bypass-low-target-sdk-block.");
            (code, stdout, stderr) = await RunAdbAsync(installArgs, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            combined = $"{stdout}\n{stderr}".Trim();
        }

        if (code != 0 || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            if (combined.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Auto Blocker", StringComparison.OrdinalIgnoreCase))
            {
                const string hint =
                    "Samsung Auto Blocker or USB install policy blocked gnirehtet.apk. " +
                    "On your Galaxy phone, open Settings -> Security and privacy -> Auto Blocker -> turn OFF, " +
                    "and ensure Developer options -> Verify apps over USB is OFF, then click Install / Update APK again.";
                _log?.Invoke(LogLevel.Error, "ADB", hint);
                return new OperationResult(false, hint, "AUTO_BLOCKER", combined);
            }

            if (combined.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("signatures do not match", StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke(LogLevel.Warning, "ADB",
                    $"Detected signing/version mismatch ({GnirehtetPackage}) — uninstalling existing APK and reinstalling cleanly...");
                await RunAdbAsync($"-s {EscapeArg(serial)} uninstall {GnirehtetPackage}", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

                string freshInstallArgs = BuildInstallArgs(replaceExisting: false, bypassLowSdk: useLowSdkFlag);
                (code, stdout, stderr) = await RunAdbAsync(freshInstallArgs, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                combined = $"{stdout}\n{stderr}".Trim();
            }
        }

        if (code != 0 || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            _log?.Invoke(LogLevel.Error, "ADB", $"APK install failed: {combined}");
            return new OperationResult(false, $"Failed to install gnirehtet.apk: {combined}", "APK_INSTALL_FAILED", combined);
        }

        // Best-effort Samsung One UI Doze exemption + installed version check
        bool dozeOk = await TryWhitelistDozeAsync(serial, ct).ConfigureAwait(false);
        string installedVer = await QueryGnirehtetVersionAsync(serial, ct).ConfigureAwait(false);
        string verLabel = string.IsNullOrWhiteSpace(installedVer) ? "v2.5.1" : $"v{installedVer}";
        string msg = dozeOk
            ? $"gnirehtet.apk ({verLabel}) installed and exempted from battery Doze."
            : $"gnirehtet.apk ({verLabel}) installed successfully.";

        _log?.Invoke(LogLevel.Info, "ADB", msg);
        return new OperationResult(true, msg, Detail: combined);
    }

    public async Task<string> QueryGnirehtetVersionAsync(string serial, CancellationToken ct = default)
    {
        try
        {
            var (code, stdout, _) = await RunAdbAsync(
                $"-s {EscapeArg(serial)} shell \"dumpsys package {GnirehtetPackage} 2>/dev/null | grep versionName=\"",
                TimeSpan.FromSeconds(4),
                ct).ConfigureAwait(false);
            if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                foreach (var raw in stdout.Split('\n'))
                {
                    int idx = raw.IndexOf("versionName=", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        var after = raw[(idx + "versionName=".Length)..].Trim();
                        int sp = after.IndexOfAny(new[] { ' ', '\t', '\r' });
                        var ver = sp >= 0 ? after[..sp] : after;
                        if (!string.IsNullOrWhiteSpace(ver)) return ver;
                    }
                }
            }
        }
        catch { }
        return string.Empty;
    }

    public async Task<bool> TryWhitelistDozeAsync(string serial, CancellationToken ct = default)
    {
        try
        {
            var (code, stdout, _) = await RunAdbAsync(
                $"-s {EscapeArg(serial)} shell dumpsys deviceidle whitelist +{GnirehtetPackage}",
                TimeSpan.FromSeconds(4),
                ct).ConfigureAwait(false);
            if (code == 0 && (stdout.Contains("Added", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(stdout)))
            {
                _log?.Invoke(LogLevel.Debug, "ADB", $"Applied Doze whitelist for {GnirehtetPackage}.");
                return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<OperationResult> SetupReverseAsync(string serial, int proxyPort, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunAdbAsync(
            $"-s {EscapeArg(serial)} reverse localabstract:gnirehtet tcp:{proxyPort}",
            TimeSpan.FromSeconds(5),
            ct).ConfigureAwait(false);

        if (code != 0)
        {
            var err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return new OperationResult(false, $"adb reverse failed: {err.Trim()}", "ADB_REVERSE_FAILED");
        }

        _log?.Invoke(LogLevel.Info, "ADB", $"Configured reverse tunnel: localabstract:gnirehtet -> 127.0.0.1:{proxyPort}");
        return new OperationResult(true, $"Reverse tunnel mapped to 127.0.0.1:{proxyPort}");
    }

    public async Task RemoveReverseAsync(string serial, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(serial) || !File.Exists(_adbExePath)) return;
        try
        {
            await RunAdbAsync(
                $"-s {EscapeArg(serial)} reverse --remove localabstract:gnirehtet",
                timeout,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<OperationResult> StartGnirehtetClientAsync(
        string serial,
        string[] dnsServers,
        CancellationToken ct = default)
    {
        string dnsCsv = string.Join(",", dnsServers);
        string args = $"-s {EscapeArg(serial)} shell am start -a com.genymobile.gnirehtet.START -n {GnirehtetActivity}";
        if (!string.IsNullOrWhiteSpace(dnsCsv))
        {
            args += $" --esa dnsServers {dnsCsv}";
        }

        var (code, stdout, stderr) = await RunAdbAsync(args, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        var combined = $"{stdout}\n{stderr}".Trim();

        if (code != 0 || combined.Contains("Error:", StringComparison.OrdinalIgnoreCase))
        {
            return new OperationResult(false, $"Failed to start phone VPN client: {combined}", "CLIENT_START_FAILED", combined);
        }

        _log?.Invoke(LogLevel.Info, "ADB", $"Sent Gnirehtet START intent to {serial} (DNS={dnsCsv}).");
        return new OperationResult(true, "Sent VPN start command to phone.");
    }

    public async Task StopGnirehtetClientAsync(string serial, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(serial) || !File.Exists(_adbExePath)) return;
        try
        {
            await RunAdbAsync(
                $"-s {EscapeArg(serial)} shell am start -a com.genymobile.gnirehtet.STOP -n {GnirehtetActivity}",
                timeout,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task ShutdownServerAsync(TimeSpan timeout)
    {
        if (_ownsAdbServer && File.Exists(_adbExePath))
        {
            try
            {
                await RunAdbAsync("kill-server", timeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }

        Process? owned;
        lock (_serverSync)
        {
            owned = _ownedServerProcess;
            _ownedServerProcess = null;
            _ownsAdbServer = false;
        }

        if (owned != null)
        {
            try
            {
                if (!owned.HasExited)
                {
                    owned.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                owned.Dispose();
            }
        }
    }

    /// <summary>
    /// Path-scoped safety sweep: kills any remaining adb.exe or gnirehtet.exe whose executable
    /// path resides inside our local bin\ directory so zero orphans can survive exit.
    /// </summary>
    public int KillBundledBinProcesses()
    {
        int killed = 0;
        var normalizedBin = _binDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            + Path.DirectorySeparatorChar;

        foreach (var procName in new[] { "gnirehtet", "adb" })
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(procName); }
            catch { continue; }

            foreach (var p in procs)
            {
                try
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (!string.IsNullOrWhiteSpace(path) &&
                        path.StartsWith(normalizedBin, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(entireProcessTree: true);
                        killed++;
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }

        return killed;
    }

    public static bool IsAdbPortListening()
    {
        try
        {
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            foreach (var ep in listeners)
            {
                if (ep.Port == AdbPort && IPAddress.IsLoopback(ep.Address))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public static IReadOnlyList<AdbDeviceEntry> ParseDevicesOutput(string stdout)
    {
        var list = new List<AdbDeviceEntry>();
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("*", StringComparison.Ordinal)) continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            string serial = parts[0];
            var state = ParseState(parts[1]);
            string model = string.Empty;
            for (int i = 2; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                {
                    model = parts[i][6..].Replace('_', ' ');
                    break;
                }
            }

            list.Add(new AdbDeviceEntry(serial, state, model));
        }
        return list;
    }

    public static IReadOnlyList<AdbDeviceEntry> ParseTrackDevicesPayload(string payload)
    {
        var list = new List<AdbDeviceEntry>();
        foreach (var raw in payload.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            }
            if (parts.Length < 2) continue;
            list.Add(new AdbDeviceEntry(parts[0], ParseState(parts[1]), string.Empty));
        }
        return list;
    }

    private static AdbDeviceState ParseState(string raw) => raw.ToLowerInvariant() switch
    {
        "device" => AdbDeviceState.Authorized,
        "unauthorized" => AdbDeviceState.Unauthorized,
        "offline" => AdbDeviceState.Offline,
        _ => AdbDeviceState.None
    };

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbAsync(
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (_commandRunnerOverride is not null)
        {
            return await _commandRunnerOverride(arguments, timeout, ct).ConfigureAwait(false);
        }

        if (!File.Exists(_adbExePath))
        {
            return (-1, string.Empty, $"adb.exe not found at {_adbExePath}");
        }

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _adbExePath,
                Arguments = arguments,
                WorkingDirectory = _binDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, "adb command timed out.");
        }

        string stdout = string.Empty;
        string stderr = string.Empty;
        try { stdout = await stdoutTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
        try { stderr = await stderrTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }

        return (proc.ExitCode, stdout, stderr);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private static string EscapeArg(string value)
    {
        return value.Contains(' ') ? $"\"{value}\"" : value;
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownServerAsync(TimeSpan.FromMilliseconds(700)).ConfigureAwait(false);
        _pollLock.Dispose();
    }
}
