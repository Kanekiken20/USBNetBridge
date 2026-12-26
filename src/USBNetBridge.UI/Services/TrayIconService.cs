using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using USBNetBridge.Engine.Contracts;
using WpfApplication = System.Windows.Application;

namespace USBNetBridge.UI.Services;

/// <summary>
/// Manages the Windows System Tray NotifyIcon and context menu with deterministic disposal.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusHeaderItem;
    private readonly ToolStripMenuItem _showItem;
    private readonly ToolStripMenuItem _startStopItem;
    private readonly ToolStripMenuItem _reconnectItem;
    private readonly ToolStripMenuItem _installApkItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _startWithWindowsItem;
    private readonly ToolStripMenuItem _exitItem;
    private readonly Icon? _ownedIcon;
    private bool _balloonShown;
    private bool _suppressToggleEvents;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? StartStopRequested;
    public event Action? ReconnectRequested;
    public event Action? InstallApkRequested;
    public event Action<bool>? AutoStartOnPlugInToggled;
    public event Action<bool>? StartWithWindowsToggled;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _menu = new ContextMenuStrip();

        _statusHeaderItem = new ToolStripMenuItem("Status: Initializing...")
        {
            Enabled = false
        };

        _showItem = new ToolStripMenuItem("Show USBNetBridge");
        _showItem.Font = new Font(_showItem.Font, System.Drawing.FontStyle.Bold);
        _showItem.Click += (_, _) => ShowRequested?.Invoke();

        _startStopItem = new ToolStripMenuItem("Start Tethering");
        _startStopItem.Click += (_, _) => StartStopRequested?.Invoke();

        _reconnectItem = new ToolStripMenuItem("Reconnect Tunnel");
        _reconnectItem.Click += (_, _) => ReconnectRequested?.Invoke();

        _installApkItem = new ToolStripMenuItem("Install / Update APK");
        _installApkItem.Click += (_, _) => InstallApkRequested?.Invoke();

        _autoStartItem = new ToolStripMenuItem("Auto-Start on Plug-In")
        {
            CheckOnClick = true,
            Checked = true
        };
        _autoStartItem.CheckedChanged += (_, _) =>
        {
            if (!_suppressToggleEvents)
            {
                AutoStartOnPlugInToggled?.Invoke(_autoStartItem.Checked);
            }
        };

        _startWithWindowsItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = true
        };
        _startWithWindowsItem.CheckedChanged += (_, _) =>
        {
            if (!_suppressToggleEvents)
            {
                StartWithWindowsToggled?.Invoke(_startWithWindowsItem.Checked);
            }
        };

        _exitItem = new ToolStripMenuItem("Exit (Clean Shutdown)");
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(_statusHeaderItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_showItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_startStopItem);
        _menu.Items.Add(_reconnectItem);
        _menu.Items.Add(_installApkItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_autoStartItem);
        _menu.Items.Add(_startWithWindowsItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        _ownedIcon = TryLoadAppIcon();

        _notifyIcon = new NotifyIcon
        {
            Icon = _ownedIcon ?? SystemIcons.Application,
            Text = "USBNetBridge — Disconnected",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    public void UpdateState(TelemetrySnapshot snapshot, bool isBusy)
    {
        if (_disposed)
        {
            return;
        }

        string tooltip = snapshot.State switch
        {
            ConnectionState.Tethered => $"USBNetBridge — Tethered | ↓{snapshot.DownloadMbps:0.0} ↑{snapshot.UploadMbps:0.0} Mbps",
            ConnectionState.Connecting => "USBNetBridge — Connecting...",
            ConnectionState.Unauthorized => "USBNetBridge — Phone Unauthorized",
            _ => snapshot.Ethernet.IsConnected
                ? $"USBNetBridge — Ready ({snapshot.Ethernet.LinkSpeedMbps} Mbps Eth)"
                : "USBNetBridge — Disconnected"
        };

        // Windows NotifyIcon.Text strictly requires <= 63 characters.
        if (tooltip.Length > 63)
        {
            tooltip = tooltip[..63];
        }

        _notifyIcon.Text = tooltip;

        bool isActive = snapshot.State is ConnectionState.Tethered or ConnectionState.Connecting;
        string apkVer = string.IsNullOrWhiteSpace(snapshot.Phone.GnirehtetVersion)
            ? string.Empty
            : $" (v{snapshot.Phone.GnirehtetVersion})";
        _statusHeaderItem.Text = snapshot.State switch
        {
            ConnectionState.Tethered => $"Status: Tethered{apkVer}",
            ConnectionState.Connecting => "Status: Connecting...",
            ConnectionState.Unauthorized => "Status: Phone Unauthorized",
            _ => snapshot.Phone.AdbState == AdbDeviceState.Authorized
                ? $"Status: Ready — {snapshot.Phone.Model}{apkVer}"
                : "Status: Waiting for phone..."
        };

        bool needsAutoStopUpgrade = snapshot.Phone.AdbState == AdbDeviceState.Authorized &&
                                    snapshot.Phone.GnirehtetInstalled &&
                                    !string.IsNullOrWhiteSpace(snapshot.Phone.GnirehtetVersion) &&
                                    !snapshot.Phone.GnirehtetVersion.Contains("autostop", StringComparison.OrdinalIgnoreCase);

        _startStopItem.Text = isActive ? "Stop Tethering" : "Start Tethering";
        _startStopItem.Enabled = !isBusy || isActive;
        _reconnectItem.Enabled = !isBusy && (isActive || snapshot.Phone.AdbState == AdbDeviceState.Authorized);
        _installApkItem.Text = needsAutoStopUpgrade ? "Upgrade APK (Auto-Stop)" : "Install / Update APK";
        _installApkItem.Enabled = !isBusy && snapshot.Phone.AdbState == AdbDeviceState.Authorized;
    }

    public void UpdateToggles(bool autoStartOnPlugIn, bool startWithWindows)
    {
        if (_disposed)
        {
            return;
        }

        _suppressToggleEvents = true;
        try
        {
            _autoStartItem.Checked = autoStartOnPlugIn;
            _startWithWindowsItem.Checked = startWithWindows;
        }
        finally
        {
            _suppressToggleEvents = false;
        }
    }

    public void ShowMinimizedNotification(bool isActive = true)
    {
        if (_disposed || _balloonShown)
        {
            return;
        }

        _balloonShown = true;
        try
        {
            string title = isActive ? "USBNetBridge is still active" : "USBNetBridge running in tray";
            string body = isActive
                ? "Reverse tethering continues in the system tray. Double-click the icon to restore."
                : "Auto-Start on Plug-In stays ready in the system tray. Plug in your phone anytime, or choose Exit to quit.";
            _notifyIcon.ShowBalloonTip(2500, title, body, ToolTipIcon.Info);
        }
        catch
        {
            // Ignore balloon failures on restricted Windows shells.
        }
    }

    private static Icon? TryLoadAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/AppIcon.ico", UriKind.Absolute);
            var streamInfo = WpfApplication.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream);
            }
        }
        catch
        {
            // Fall back to SystemIcons.Application.
        }

        return null;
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
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
        }
        catch
        {
        }

        try
        {
            _menu.Dispose();
        }
        catch
        {
        }

        try
        {
            _ownedIcon?.Dispose();
        }
        catch
        {
        }
    }
}
