using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

/// <summary>
/// Manages the bundled Rust gnirehtet.exe relay process inside a Windows Job Object,
/// dynamically avoiding port collisions and verifying 127.0.0.1 loopback-only binding.
/// </summary>
public sealed class GnirehtetRelayService : IAsyncDisposable
{
    private readonly string _gnirehtetExePath;
    private readonly JobObjectManager _jobObject;
    private readonly Action<LogLevel, string, string>? _log;
    private readonly object _sync = new();

    private Process? _process;
    private int _actualRelayPort;

    public GnirehtetRelayService(
        string gnirehtetExePath,
        JobObjectManager jobObject,
        Action<LogLevel, string, string>? log = null)
    {
        _gnirehtetExePath = gnirehtetExePath;
        _jobObject = jobObject;
        _log = log;
    }

    public int ActualRelayPort => Volatile.Read(ref _actualRelayPort);

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process != null && !_process.HasExited;
            }
        }
    }

    public int? ProcessId
    {
        get
        {
            lock (_sync)
            {
                try { return _process != null && !_process.HasExited ? _process.Id : null; }
                catch { return null; }
            }
        }
    }

    public event Action<int>? UnexpectedExit;

    public async Task<OperationResult> StartAsync(int preferredPort, int excludePort, CancellationToken ct = default)
    {
        if (!File.Exists(_gnirehtetExePath))
        {
            return new OperationResult(false, $"gnirehtet.exe not found at {_gnirehtetExePath}", "MISSING_BINARY");
        }

        await StopAsync().ConfigureAwait(false);

        int chosenPort = ChooseAvailableLoopbackPort(preferredPort, excludePort);
        var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _gnirehtetExePath,
                Arguments = $"relay -p {chosenPort}",
                WorkingDirectory = Path.GetDirectoryName(_gnirehtetExePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            EnableRaisingEvents = true
        };

        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _log?.Invoke(LogLevel.Debug, "Gnirehtet", e.Data.Trim());
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                var level = e.Data.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                    ? LogLevel.Warning
                    : LogLevel.Debug;
                _log?.Invoke(level, "Gnirehtet", e.Data.Trim());
            }
        };

        proc.Exited += (_, _) =>
        {
            bool wasTracked;
            int code = -1;
            lock (_sync)
            {
                wasTracked = ReferenceEquals(_process, proc);
                try { code = proc.ExitCode; } catch { }
            }
            if (wasTracked)
            {
                _log?.Invoke(LogLevel.Warning, "Gnirehtet", $"Relay process exited unexpectedly (code={code}).");
                try { UnexpectedExit?.Invoke(code); } catch { }
            }
        };

        try
        {
            proc.Start();
            _jobObject.AssignProcess(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            proc.Dispose();
            return new OperationResult(false, $"Failed to start gnirehtet.exe: {ex.Message}", "RELAY_START_FAILED");
        }

        lock (_sync)
        {
            _process = proc;
            _actualRelayPort = chosenPort;
        }

        // Wait until relay actively listens on 127.0.0.1:chosenPort
        var deadline = DateTime.UtcNow.AddSeconds(4);
        bool listening = false;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (proc.HasExited)
            {
                await StopAsync().ConfigureAwait(false);
                return new OperationResult(false, $"gnirehtet.exe exited prematurely with code {proc.ExitCode}.", "RELAY_EXITED");
            }

            if (IsLoopbackPortListening(chosenPort, out bool boundOnlyToLoopback))
            {
                listening = true;
                if (!boundOnlyToLoopback)
                {
                    _log?.Invoke(LogLevel.Warning, "Gnirehtet",
                        $"Relay port {chosenPort} appears bound on non-loopback address; Windows Firewall LAN block is recommended.");
                }
                break;
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        if (!listening)
        {
            await StopAsync().ConfigureAwait(false);
            return new OperationResult(false, $"gnirehtet.exe did not bind 127.0.0.1:{chosenPort} within 4s.", "RELAY_TIMEOUT");
        }

        _log?.Invoke(LogLevel.Info, "Gnirehtet", $"Rust relay started (PID={proc.Id}) on 127.0.0.1:{chosenPort}");
        return new OperationResult(true, $"Rust relay running on 127.0.0.1:{chosenPort} (PID {proc.Id}).");
    }

    public async Task StopAsync()
    {
        Process? proc;
        lock (_sync)
        {
            proc = _process;
            _process = null;
            _actualRelayPort = 0;
        }

        if (proc == null) return;

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    public static bool IsLoopbackPortListening(int port, out bool loopbackOnly)
    {
        loopbackOnly = true;
        bool found = false;
        try
        {
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            foreach (var ep in listeners)
            {
                if (ep.Port == port)
                {
                    found = true;
                    if (!IPAddress.IsLoopback(ep.Address))
                    {
                        loopbackOnly = false;
                    }
                }
            }
        }
        catch
        {
            return false;
        }
        return found;
    }

    private static int ChooseAvailableLoopbackPort(int preferredPort, int excludePort)
    {
        if (preferredPort > 0 && preferredPort != excludePort && CanBindLoopbackPort(preferredPort))
        {
            return preferredPort;
        }

        // Ask OS for a free loopback port
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            if (port != excludePort) return port;
        }

        return preferredPort > 0 ? preferredPort + 10 : 31427;
    }

    private static bool CanBindLoopbackPort(int port)
    {
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
