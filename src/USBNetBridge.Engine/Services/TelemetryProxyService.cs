using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

/// <summary>
/// High-throughput zero-copy loopback TCP proxy between ADB reverse (127.0.0.1:&lt;ListenPort&gt;)
/// and Rust gnirehtet.exe relay (127.0.0.1:&lt;TargetRelayPort&gt;).
/// Directionality:
///   - relay -&gt; phone = Download (TotalDownloadBytes)
///   - phone -&gt; relay = Upload   (TotalUploadBytes)
/// </summary>
public sealed class TelemetryProxyService : IAsyncDisposable
{
    private const int BufferSize = 65536;
    private const int SocketBufferBytes = 262144;

    private readonly Action<LogLevel, string, string>? _log;
    private readonly ConcurrentDictionary<Guid, (Socket Client, Socket Upstream)> _activeSessions = new();
    private readonly object _stateSync = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _runCts;
    private Task? _acceptLoopTask;

    private int _listenPort;
    private int _targetRelayPort;
    private long _totalDownloadBytes;
    private long _totalUploadBytes;
    private int _activeClientCount;
    private int _hasSeenClient;

    public TelemetryProxyService(Action<LogLevel, string, string>? log = null)
    {
        _log = log;
    }

    public int ListenPort => Volatile.Read(ref _listenPort);
    public int TargetRelayPort => Volatile.Read(ref _targetRelayPort);
    public int ActiveClientCount => Volatile.Read(ref _activeClientCount);
    public long TotalDownloadBytes => Interlocked.Read(ref _totalDownloadBytes);
    public long TotalUploadBytes => Interlocked.Read(ref _totalUploadBytes);
    public bool HasSeenClientConnection => Volatile.Read(ref _hasSeenClient) != 0;
    public bool IsRunning => _listener != null;

    public event Action? ClientConnected;
    public event Action? AllClientsDisconnected;

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _totalDownloadBytes, 0);
        Interlocked.Exchange(ref _totalUploadBytes, 0);
        Interlocked.Exchange(ref _hasSeenClient, 0);
    }

    public Task StartAsync(int preferredListenPort, int targetRelayPort, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        lock (_stateSync)
        {
            if (_listener != null)
            {
                throw new InvalidOperationException("TelemetryProxyService is already running.");
            }

            _targetRelayPort = targetRelayPort;
            ResetCounters();

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, preferredListenPort);
                listener.Server.NoDelay = true;
                listener.Start(backlog: 64);
            }
            catch (SocketException ex) when (preferredListenPort != 0 &&
                (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied))
            {
                _log?.Invoke(LogLevel.Warning, "Proxy",
                    $"Loopback port {preferredListenPort} unavailable ({ex.SocketErrorCode}); falling back to dynamic free port.");
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Server.NoDelay = true;
                listener.Start(backlog: 64);
            }

            _listener = listener;
            _listenPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _runCts = new CancellationTokenSource();
            var token = _runCts.Token;
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);

            _log?.Invoke(LogLevel.Info, "Proxy",
                $"Telemetry proxy listening on 127.0.0.1:{_listenPort} -> 127.0.0.1:{_targetRelayPort}");
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptTask;

        lock (_stateSync)
        {
            listener = _listener;
            cts = _runCts;
            acceptTask = _acceptLoopTask;
            _listener = null;
            _runCts = null;
            _acceptLoopTask = null;
            _listenPort = 0;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (listener != null)
        {
            try { listener.Stop(); } catch { }
        }

        foreach (var kvp in _activeSessions)
        {
            if (_activeSessions.TryRemove(kvp.Key, out var pair))
            {
                SafeCloseSocket(pair.Client);
                SafeCloseSocket(pair.Upstream);
            }
        }

        if (acceptTask != null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch { }
        }

        cts?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket clientSocket;
            try
            {
                clientSocket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(clientSocket, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(Socket clientSocket, CancellationToken ct)
    {
        var sessionId = Guid.NewGuid();
        Socket? upstreamSocket = null;
        bool countedClient = false;

        try
        {
            ConfigureSocket(clientSocket);

            upstreamSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            ConfigureSocket(upstreamSocket);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await upstreamSocket.ConnectAsync(IPAddress.Loopback, _targetRelayPort, connectCts.Token).ConfigureAwait(false);

            _activeSessions[sessionId] = (clientSocket, upstreamSocket);
            countedClient = true;
            Interlocked.Increment(ref _activeClientCount);
            Interlocked.Exchange(ref _hasSeenClient, 1);

            try { ClientConnected?.Invoke(); } catch { }

            // Upload: phone -> relay
            var uploadTask = PumpAsync(clientSocket, upstreamSocket, isDownload: false, ct);
            // Download: relay -> phone
            var downloadTask = PumpAsync(upstreamSocket, clientSocket, isDownload: true, ct);

            await Task.WhenAll(uploadTask, downloadTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _log?.Invoke(LogLevel.Debug, "Proxy", $"Tunnel session ended: {ex.Message}");
            }
        }
        finally
        {
            _activeSessions.TryRemove(sessionId, out _);
            SafeCloseSocket(clientSocket);
            if (upstreamSocket != null) SafeCloseSocket(upstreamSocket);

            if (countedClient)
            {
                if (Interlocked.Decrement(ref _activeClientCount) == 0 && !ct.IsCancellationRequested)
                {
                    try { AllClientsDisconnected?.Invoke(); } catch { }
                }
            }
        }
    }

    private async Task PumpAsync(Socket src, Socket dst, bool isDownload, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            Memory<byte> mem = buffer;
            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await src.ReceiveAsync(mem, SocketFlags.None, ct).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read <= 0)
                {
                    // Clean half-close propagation (FIN)
                    try { dst.Shutdown(SocketShutdown.Send); } catch { }
                    break;
                }

                int sentTotal = 0;
                while (sentTotal < read)
                {
                    int sent = await dst.SendAsync(mem.Slice(sentTotal, read - sentTotal), SocketFlags.None, ct).ConfigureAwait(false);
                    if (sent <= 0) return;
                    sentTotal += sent;
                }

                if (isDownload)
                {
                    Interlocked.Add(ref _totalDownloadBytes, read);
                }
                else
                {
                    Interlocked.Add(ref _totalUploadBytes, read);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop
        }
        catch (SocketException)
        {
            // Peer reset
        }
        catch (ObjectDisposedException)
        {
            // Socket closed
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ConfigureSocket(Socket socket)
    {
        socket.NoDelay = true;
        socket.ReceiveBufferSize = SocketBufferBytes;
        socket.SendBufferSize = SocketBufferBytes;
    }

    private static void SafeCloseSocket(Socket s)
    {
        try { s.Shutdown(SocketShutdown.Both); } catch { }
        try { s.Close(); } catch { }
        try { s.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
