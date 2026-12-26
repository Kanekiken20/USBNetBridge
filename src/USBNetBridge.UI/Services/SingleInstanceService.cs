using System.Threading;

namespace USBNetBridge.UI.Services;

/// <summary>
/// Ensures only a single desktop instance runs per user session.
/// Launching a second instance signals the primary instance to restore its window from the tray.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = @"Local\USBNetBridge_SingleInstance";
    private const string ShowEventName = @"Local\USBNetBridge_ShowWindow";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showEvent;
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private Thread? _listenerThread;
    private bool _disposed;

    public bool IsPrimaryInstance { get; }

    public SingleInstanceService()
    {
        _mutex = new Mutex(initiallyOwned: true, name: MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
    }

    public void SignalPrimaryInstanceToShow()
    {
        try
        {
            _showEvent.Set();
        }
        catch
        {
            // Ignore cross-process signaling errors during exit.
        }
    }

    public void StartListening(Action onShowRequested)
    {
        if (!IsPrimaryInstance || _listenerThread is not null)
        {
            return;
        }

        _listenerThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showEvent, _stopEvent.WaitHandle };
            while (!_stopEvent.IsSet)
            {
                try
                {
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0)
                    {
                        onShowRequested();
                    }
                    else
                    {
                        break;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "USBNetBridge.SingleInstanceListener"
        };

        _listenerThread.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _stopEvent.Set();
        }
        catch
        {
        }

        _listenerThread?.Join(TimeSpan.FromMilliseconds(300));
        _stopEvent.Dispose();
        _showEvent.Dispose();

        if (IsPrimaryInstance)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
            }
        }

        _mutex.Dispose();
    }
}
