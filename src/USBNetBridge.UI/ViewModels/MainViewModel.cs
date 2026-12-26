using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.UI.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;

namespace USBNetBridge.UI.ViewModels;

public sealed record DnsPresetOption(DnsPreset Preset, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed class LogItemViewModel
{
    private static readonly WpfBrush InfoBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xCB, 0xD5, 0xE1)));
    private static readonly WpfBrush WarnBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24)));
    private static readonly WpfBrush ErrorBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xFB, 0x71, 0x85)));
    private static readonly WpfBrush DebugBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x64, 0x74, 0x8B)));

    public LogItemViewModel(LogEntry entry)
    {
        Entry = entry;
        TimestampText = entry.Timestamp.ToLocalTime().ToString("HH:mm:ss");
        LevelTag = entry.Level switch
        {
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERR ",
            LogLevel.Debug => "DBG ",
            _ => "INFO"
        };
        Source = string.IsNullOrWhiteSpace(entry.Source) ? "Engine" : entry.Source;
        Message = entry.Message;
        LevelBrush = entry.Level switch
        {
            LogLevel.Warning => WarnBrush,
            LogLevel.Error => ErrorBrush,
            LogLevel.Debug => DebugBrush,
            _ => InfoBrush
        };
    }

    public LogEntry Entry { get; }
    public string TimestampText { get; }
    public string LevelTag { get; }
    public string Source { get; }
    public string Message { get; }
    public WpfBrush LevelBrush { get; }

    public string FullLine => $"[{TimestampText}] [{LevelTag.Trim()}] [{Source}] {Message}";

    private static WpfBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

public sealed class MainViewModel : ViewModelBase
{
    private const int MaxLogItems = 500;

    private static readonly WpfBrush DisconnectedBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x64, 0x74, 0x8B)));
    private static readonly WpfBrush DisconnectedBgBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x64, 0x74, 0x8B)));
    private static readonly WpfBrush UnauthorizedBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xF5, 0x9E, 0x0B)));
    private static readonly WpfBrush UnauthorizedBgBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0xF5, 0x9E, 0x0B)));
    private static readonly WpfBrush ConnectingBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8)));
    private static readonly WpfBrush ConnectingBgBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x38, 0xBD, 0xF8)));
    private static readonly WpfBrush TetheredBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x10, 0xB9, 0x81)));
    private static readonly WpfBrush TetheredBgBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x10, 0xB9, 0x81)));
    private static readonly WpfBrush ErrorBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xF4, 0x3F, 0x5E)));
    private static readonly WpfBrush ErrorBgBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0xF4, 0x3F, 0x5E)));
    private static readonly WpfBrush StartButtonBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x10, 0xB9, 0x81)));
    private static readonly WpfBrush StopButtonBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xE1, 0x1D, 0x48)));

    private readonly IBridgeEngine _engine;
    private readonly UiSettingsService _settingsService;
    private readonly UiSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly StartupService _startupService;
    private readonly List<LogItemViewModel> _allLogs = new(MaxLogItems);

    private TelemetrySnapshot _snapshot;
    private int _initializeStarted;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private bool _showFirstRunBanner;
    private bool _logsExpanded;
    private bool _warningsOnlyLogs;
    private string _alertTitle = string.Empty;
    private string _alertBody = string.Empty;
    private bool _hasAlert;
    private bool _isAlertError;
    private string _binariesSummary = "Checking /bin...";
    private bool _binariesReady;
    private bool _startWithWindows;
    private bool _autoStartOnPlugIn;
    private bool _autoReconnect;
    private bool _strictEthernetOnly;
    private DnsPresetOption _selectedDnsPreset;

    public event Action<double, double>? ThroughputSampleReceived;
    public event Action<TelemetrySnapshot, bool>? SnapshotApplied;
    public event Action? LogAppended;

    public MainViewModel(
        IBridgeEngine engine,
        UiSettingsService settingsService,
        UiSettings settings,
        Dispatcher dispatcher,
        StartupService? startupService = null)
    {
        _engine = engine;
        _settingsService = settingsService;
        _settings = settings;
        _dispatcher = dispatcher;
        _startupService = startupService ?? new StartupService();

        DnsPresets = new List<DnsPresetOption>
        {
            new(DnsPreset.EthernetAutoPlusCloudflare, "Auto + Cloudflare"),
            new(DnsPreset.Cloudflare, "Cloudflare (1.1.1.1)"),
            new(DnsPreset.Google, "Google (8.8.8.8)")
        };

        _startWithWindows = settings.StartWithWindows;
        _autoStartOnPlugIn = settings.AutoStartOnPlugIn;
        _autoReconnect = settings.AutoReconnect;
        _strictEthernetOnly = settings.StrictEthernetOnly;
        _logsExpanded = settings.LogsExpanded;
        _showFirstRunBanner = !settings.FirstRunShown;
        _selectedDnsPreset = DnsPresets.FirstOrDefault(p => p.Preset.ToString().Equals(settings.DnsPreset, StringComparison.OrdinalIgnoreCase))
            ?? DnsPresets[0];

        _snapshot = engine.CurrentSnapshot;

        VisibleLogs = new ObservableCollection<LogItemViewModel>();

        ToggleStartStopCommand = new AsyncRelayCommand(ToggleStartStopAsync, () => !IsBusy || IsActiveOrConnecting);
        ReconnectCommand = new AsyncRelayCommand(ReconnectAsync, () => !IsBusy && (IsActiveOrConnecting || Snapshot.Phone.AdbState == AdbDeviceState.Authorized));
        InstallApkCommand = new AsyncRelayCommand(InstallOrUpdateApkAsync, () => !IsBusy && Snapshot.Phone.AdbState == AdbDeviceState.Authorized);
        EnsureBinariesCommand = new AsyncRelayCommand(EnsureBinariesAsync, () => !IsBusy);
        PrioritizeEthernetCommand = new AsyncRelayCommand(PrioritizeEthernetAsync, () => !IsBusy && Snapshot.Ethernet.IsConnected);
        ApplyFirewallCommand = new AsyncRelayCommand(ApplyFirewallRulesAsync, () => !IsBusy);
        DismissFirstRunCommand = new RelayCommand(DismissFirstRun);
        DismissAlertCommand = new RelayCommand(ClearAlert);
        ToggleLogsCommand = new RelayCommand(() => LogsExpanded = !LogsExpanded);
        CopyLogsCommand = new RelayCommand(CopyLogs);
        ClearLogsCommand = new RelayCommand(ClearLogs);

        _engine.TelemetryUpdated += OnEngineTelemetryUpdated;
        _engine.LogEmitted += OnEngineLogEmitted;

        RefreshBinariesSummary();
    }

    public IBridgeEngine Engine => _engine;
    public IReadOnlyList<DnsPresetOption> DnsPresets { get; }
    public ObservableCollection<LogItemViewModel> VisibleLogs { get; }

    public AsyncRelayCommand ToggleStartStopCommand { get; }
    public AsyncRelayCommand ReconnectCommand { get; }
    public AsyncRelayCommand InstallApkCommand { get; }
    public AsyncRelayCommand EnsureBinariesCommand { get; }
    public AsyncRelayCommand PrioritizeEthernetCommand { get; }
    public AsyncRelayCommand ApplyFirewallCommand { get; }
    public RelayCommand DismissFirstRunCommand { get; }
    public RelayCommand DismissAlertCommand { get; }
    public RelayCommand ToggleLogsCommand { get; }
    public RelayCommand CopyLogsCommand { get; }
    public RelayCommand ClearLogsCommand { get; }

    public TelemetrySnapshot Snapshot => _snapshot;

    public bool IsActiveOrConnecting => _snapshot.State is ConnectionState.Tethered or ConnectionState.Connecting;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommandStates();
                SnapshotApplied?.Invoke(_snapshot, _isBusy);
            }
        }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetProperty(ref _busyMessage, value);
    }

    public bool ShowFirstRunBanner
    {
        get => _showFirstRunBanner;
        set => SetProperty(ref _showFirstRunBanner, value);
    }

    public bool LogsExpanded
    {
        get => _logsExpanded;
        set
        {
            if (SetProperty(ref _logsExpanded, value))
            {
                _settings.LogsExpanded = value;
                _settingsService.Save(_settings);
                OnPropertyChanged(nameof(LogsToggleChevron));
            }
        }
    }

    public string LogsToggleChevron => LogsExpanded ? "▾" : "▸";

    public bool WarningsOnlyLogs
    {
        get => _warningsOnlyLogs;
        set
        {
            if (SetProperty(ref _warningsOnlyLogs, value))
            {
                RebuildVisibleLogs();
            }
        }
    }

    public int TotalLogCount => _allLogs.Count;

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (SetProperty(ref _startWithWindows, value))
            {
                _settings.StartWithWindows = value;
                _settingsService.Save(_settings);
                var (ok, msg) = _startupService.SetEnabled(value);
                if (!ok)
                {
                    SetAlert("Windows Startup Warning", msg, isError: true);
                }
            }
        }
    }

    public bool AutoStartOnPlugIn
    {
        get => _autoStartOnPlugIn;
        set
        {
            if (SetProperty(ref _autoStartOnPlugIn, value))
            {
                _settings.AutoStartOnPlugIn = value;
                _settingsService.Save(_settings);
                _ = PushConfigAsync();
            }
        }
    }

    public bool AutoReconnect
    {
        get => _autoReconnect;
        set
        {
            if (SetProperty(ref _autoReconnect, value))
            {
                _settings.AutoReconnect = value;
                _settingsService.Save(_settings);
                _ = PushConfigAsync();
            }
        }
    }

    public bool StrictEthernetOnly
    {
        get => _strictEthernetOnly;
        set
        {
            if (SetProperty(ref _strictEthernetOnly, value))
            {
                _settings.StrictEthernetOnly = value;
                _settingsService.Save(_settings);
                _ = PushConfigAsync();
            }
        }
    }

    public DnsPresetOption SelectedDnsPreset
    {
        get => _selectedDnsPreset;
        set
        {
            if (value is not null && SetProperty(ref _selectedDnsPreset, value))
            {
                _settings.DnsPreset = value.Preset.ToString();
                _settingsService.Save(_settings);
                _ = PushConfigAsync();
            }
        }
    }

    public bool HasAlert
    {
        get => _hasAlert;
        private set => SetProperty(ref _hasAlert, value);
    }

    public string AlertTitle
    {
        get => _alertTitle;
        private set => SetProperty(ref _alertTitle, value);
    }

    public string AlertBody
    {
        get => _alertBody;
        private set => SetProperty(ref _alertBody, value);
    }

    public bool IsAlertError
    {
        get => _isAlertError;
        private set
        {
            if (SetProperty(ref _isAlertError, value))
            {
                OnPropertyChanged(nameof(AlertBorderBrush));
                OnPropertyChanged(nameof(AlertBackgroundBrush));
            }
        }
    }

    public WpfBrush AlertBorderBrush => IsAlertError ? ErrorBrush : UnauthorizedBrush;
    public WpfBrush AlertBackgroundBrush => IsAlertError ? ErrorBgBrush : UnauthorizedBgBrush;

    public string BinariesSummary
    {
        get => _binariesSummary;
        private set => SetProperty(ref _binariesSummary, value);
    }

    public bool BinariesReady
    {
        get => _binariesReady;
        private set => SetProperty(ref _binariesReady, value);
    }

    // ---- Top-Level Status Pill (exact 4 states from #7) ----
    public string PrimaryStateLabel => _snapshot.State switch
    {
        ConnectionState.Tethered => "Tethered",
        ConnectionState.Connecting => "Connecting",
        ConnectionState.Unauthorized => "Unauthorized",
        _ => "Disconnected"
    };

    public string StatusSubtitle
    {
        get
        {
            if (IsBusy && !string.IsNullOrWhiteSpace(BusyMessage))
            {
                return BusyMessage;
            }

            if (!string.IsNullOrWhiteSpace(_snapshot.StatusMessage))
            {
                return _snapshot.StatusMessage;
            }

            return _snapshot.SubState switch
            {
                BridgeSubState.WaitingForVpnApproval => "Tap OK on your phone's Android VPN prompt",
                BridgeSubState.InstallingApk => "Installing gnirehtet.apk onto phone...",
                BridgeSubState.CheckingNetwork => "Verifying active Ethernet route...",
                BridgeSubState.StartingRelay => "Starting Rust gnirehtet relay & ADB reverse...",
                BridgeSubState.Reconnecting => "Reconnecting USB reverse tunnel...",
                BridgeSubState.EthernetLost => "Ethernet disconnected — tunnel paused to prevent Wi-Fi fallback",
                BridgeSubState.Error => "Error encountered — check Activity Log",
                BridgeSubState.Active => "Ethernet internet active over USB Type-C",
                _ => "Ready to bridge laptop Ethernet over USB-C"
            };
        }
    }

    public WpfBrush PrimaryStateBrush => _snapshot.State switch
    {
        ConnectionState.Tethered => TetheredBrush,
        ConnectionState.Connecting => ConnectingBrush,
        ConnectionState.Unauthorized => UnauthorizedBrush,
        _ => _snapshot.SubState is BridgeSubState.Error or BridgeSubState.EthernetLost ? ErrorBrush : DisconnectedBrush
    };

    public WpfBrush PrimaryStateBackground => _snapshot.State switch
    {
        ConnectionState.Tethered => TetheredBgBrush,
        ConnectionState.Connecting => ConnectingBgBrush,
        ConnectionState.Unauthorized => UnauthorizedBgBrush,
        _ => _snapshot.SubState is BridgeSubState.Error or BridgeSubState.EthernetLost ? ErrorBgBrush : DisconnectedBgBrush
    };

    public string StartStopButtonText => IsActiveOrConnecting ? "Stop Tethering" : "Start Tethering";
    public WpfBrush StartStopButtonBrush => IsActiveOrConnecting ? StopButtonBrush : StartButtonBrush;

    public string InstallApkButtonText
    {
        get
        {
            var p = _snapshot.Phone;
            if (p.AdbState == AdbDeviceState.Authorized &&
                p.GnirehtetInstalled &&
                !string.IsNullOrWhiteSpace(p.GnirehtetVersion) &&
                !p.GnirehtetVersion.Contains("autostop", StringComparison.OrdinalIgnoreCase))
            {
                return "Upgrade APK (Auto-Stop)";
            }

            return "Install / Update APK";
        }
    }

    // ---- Ethernet Card ----
    public string EthernetTitle => _snapshot.Ethernet.IsConnected
        ? $"{_snapshot.Ethernet.AdapterName} ({_snapshot.Ethernet.LinkSpeedMbps} Mbps)"
        : "Ethernet Disconnected";

    public string EthernetDescription => string.IsNullOrWhiteSpace(_snapshot.Ethernet.Description)
        ? "Plug an Ethernet cable into this laptop"
        : _snapshot.Ethernet.Description;

    public string EthernetBadgeText
    {
        get
        {
            var e = _snapshot.Ethernet;
            if (!e.IsConnected) return "Offline";
            if (e.MetricLocked) return "Default • Locked";
            if (e.IsDefaultRoute && !e.WifiAlsoConnected) return "Default Route";
            if (e.IsDefaultRoute && e.WifiAlsoConnected) return "Default (Wi-Fi On)";
            return "Route Conflict";
        }
    }

    public WpfBrush EthernetBadgeBrush
    {
        get
        {
            var e = _snapshot.Ethernet;
            if (!e.IsConnected) return ErrorBrush;
            if (e.IsDefaultRoute) return TetheredBrush;
            return UnauthorizedBrush;
        }
    }

    public WpfBrush EthernetBadgeBackground
    {
        get
        {
            var e = _snapshot.Ethernet;
            if (!e.IsConnected) return ErrorBgBrush;
            if (e.IsDefaultRoute) return TetheredBgBrush;
            return UnauthorizedBgBrush;
        }
    }

    public string EthernetDetailsLine => _snapshot.Ethernet.IsConnected
        ? $"IP {_snapshot.Ethernet.IpAddress}  •  GW {_snapshot.Ethernet.Gateway}  •  Metric {_snapshot.Ethernet.CurrentMetric}"
        : "No active IPv4 Ethernet address detected";

    public string EthernetDnsLine
    {
        get
        {
            if (!_snapshot.Ethernet.IsConnected)
            {
                return "DNS: —";
            }

            string dns = _snapshot.Ethernet.Ipv4DnsServers.Length > 0
                ? string.Join(", ", _snapshot.Ethernet.Ipv4DnsServers)
                : "Auto (fallback 1.1.1.1)";
            return $"IPv4 DNS: {dns}";
        }
    }

    public string EthernetHintText
    {
        get
        {
            var e = _snapshot.Ethernet;
            if (!e.IsConnected)
            {
                return "Connect an Ethernet cable to share wired speed with your phone.";
            }

            if (!e.IsDefaultRoute || e.WifiAlsoConnected)
            {
                return "Wi-Fi is active alongside Ethernet. Click 'Lock Ethernet Priority' to guarantee wired egress.";
            }

            if (e.LinkSpeedMbps > 0 && e.LinkSpeedMbps <= 100)
            {
                return "Link negotiated at 100 Mbps (GbE NIC). A Cat5e/6 cable on a Gigabit port unlocks up to 1 Gbps.";
            }

            return "Verified: Windows default IPv4 route exits exclusively through Ethernet.";
        }
    }

    public bool ShowEthernetPriorityAction => _snapshot.Ethernet.IsConnected && (!_snapshot.Ethernet.IsDefaultRoute || _snapshot.Ethernet.WifiAlsoConnected) && !_snapshot.Ethernet.MetricLocked;

    // ---- Phone Card ----
    public string PhoneTitle
    {
        get
        {
            var p = _snapshot.Phone;
            if (p.AppleDeviceDetected && p.AdbState == AdbDeviceState.None)
            {
                return "Apple iOS Device Detected";
            }

            if (p.AdbState == AdbDeviceState.None)
            {
                return "No USB-C Android Phone";
            }

            if (!string.IsNullOrWhiteSpace(p.Model))
            {
                return p.Model;
            }

            return p.AdbState == AdbDeviceState.Unauthorized
                ? "Android Phone (Awaiting USB Trust)"
                : $"Android Device ({p.Serial})";
        }
    }

    public string PhoneSubtitle
    {
        get
        {
            var p = _snapshot.Phone;
            if (p.AppleDeviceDetected && p.AdbState == AdbDeviceState.None)
            {
                return "iOS blocks software USB reverse tethering without jailbreak";
            }

            if (p.AdbState == AdbDeviceState.None)
            {
                return "Connect Samsung Galaxy A25 5G via USB-C with USB Debugging ON";
            }

            if (p.AdbState == AdbDeviceState.Unauthorized)
            {
                return $"Serial {p.Serial}  •  Unlock phone & tap 'Allow USB debugging'";
            }

            string android = !string.IsNullOrWhiteSpace(p.AndroidVersion)
                ? $"Android {p.AndroidVersion} (API {p.SdkInt})"
                : "Android Connected";
            return $"{android}  •  Serial {p.Serial}";
        }
    }

    public string PhoneBadgeText => _snapshot.Phone.AdbState switch
    {
        AdbDeviceState.Authorized => "Authorized",
        AdbDeviceState.Unauthorized => "Unauthorized",
        AdbDeviceState.Offline => "Offline",
        _ => _snapshot.Phone.AppleDeviceDetected ? "iOS Unsupported" : "Not Detected"
    };

    public WpfBrush PhoneBadgeBrush => _snapshot.Phone.AdbState switch
    {
        AdbDeviceState.Authorized => TetheredBrush,
        AdbDeviceState.Unauthorized => UnauthorizedBrush,
        AdbDeviceState.Offline => ErrorBrush,
        _ => _snapshot.Phone.AppleDeviceDetected ? UnauthorizedBrush : DisconnectedBrush
    };

    public WpfBrush PhoneBadgeBackground => _snapshot.Phone.AdbState switch
    {
        AdbDeviceState.Authorized => TetheredBgBrush,
        AdbDeviceState.Unauthorized => UnauthorizedBgBrush,
        AdbDeviceState.Offline => ErrorBgBrush,
        _ => _snapshot.Phone.AppleDeviceDetected ? UnauthorizedBgBrush : DisconnectedBgBrush
    };

    public string PhoneDriverStatus => _snapshot.Phone.SamsungDriverInstalled
        ? "Samsung USB Driver: Installed"
        : "Samsung USB Driver: Not detected";

    public string PhoneApkStatus
    {
        get
        {
            var p = _snapshot.Phone;
            if (p.AdbState != AdbDeviceState.Authorized)
            {
                return "APK: Waiting for ADB";
            }

            if (!p.GnirehtetInstalled)
            {
                return "gnirehtet.apk: Not installed";
            }

            if (string.IsNullOrWhiteSpace(p.GnirehtetVersion))
            {
                return "gnirehtet.apk: Installed";
            }

            if (p.GnirehtetVersion.Contains("autostop", StringComparison.OrdinalIgnoreCase))
            {
                return $"APK: v{p.GnirehtetVersion} (Auto-Stop)";
            }

            return $"APK: v{p.GnirehtetVersion} (Stock — Update)";
        }
    }

    public string PhoneDozeStatus => _snapshot.Phone.AdbState != AdbDeviceState.Authorized
        ? "Battery Opt: —"
        : _snapshot.Phone.DozeWhitelisted
            ? "Doze Exempt: Yes"
            : "Doze Exempt: Pending";

    public string PhoneHintText
    {
        get
        {
            var p = _snapshot.Phone;
            if (p.AppleDeviceDetected && p.AdbState == AdbDeviceState.None)
            {
                return "iOS restricts VPN reverse-tethering APIs; use a USB-C Ethernet dongle or laptop Wi-Fi hotspot for iPhone/iPad.";
            }

            if (p.AdbState == AdbDeviceState.Unauthorized)
            {
                return "Check your phone screen and tap 'Always allow from this computer', then tap Allow.";
            }

            if (_snapshot.SubState == BridgeSubState.WaitingForVpnApproval)
            {
                return "Action required on phone: tap OK on the 'Connection request' VPN prompt to activate Ethernet.";
            }

            if (p.AdbState == AdbDeviceState.Authorized && _snapshot.State == ConnectionState.Tethered)
            {
                return "Tip: Keep Phone Wi-Fi OFF so Android routes 100% of IPv4/IPv6 traffic over USB-C Ethernet.";
            }

            return "Samsung Galaxy A25 5G (USB-C 2.0) supports ~200–350 Mbps over ADB — saturating 100 Mbps Ethernet easily.";
        }
    }

    // ---- Throughput Card ----
    public string DownloadSpeedText => $"{_snapshot.DownloadMbps:0.00}";
    public string UploadSpeedText => $"{_snapshot.UploadMbps:0.00}";
    public string PeakDownloadText => $"Peak ↓ {_snapshot.PeakDownloadMbps:0.0} Mbps";
    public string SessionTransferText => $"Session ↓ {FormatBytes(_snapshot.TotalDownloadBytes)}  •  ↑ {FormatBytes(_snapshot.TotalUploadBytes)}";
    public string UptimeText => _snapshot.State == ConnectionState.Tethered
        ? $"Uptime {_snapshot.Uptime:hh\\:mm\\:ss}"
        : "Uptime 00:00:00";

    public async Task InitializeAsync()
    {
        if (Interlocked.Exchange(ref _initializeStarted, 1) == 1)
        {
            return;
        }

        try
        {
            // Push persisted settings BEFORE starting engine background loops so tick 0 uses saved config
            await _engine.UpdateConfigAsync(BuildConfig());
            await _engine.InitializeAsync();
            ApplySnapshot(_engine.CurrentSnapshot);
            RefreshBinariesSummary();
        }
        catch (Exception ex)
        {
            SetAlert("Engine initialization warning", ex.Message, isError: true);
        }
    }

    public BridgeConfig BuildConfig() => new(
        AutoReconnect: AutoReconnect,
        StrictEthernetOnly: StrictEthernetOnly,
        DnsPreset: SelectedDnsPreset.Preset,
        AutoStartOnPlugIn: AutoStartOnPlugIn);

    public async Task ToggleStartStopAsync()
    {
        if (IsActiveOrConnecting)
        {
            await StopAsync();
            return;
        }

        await StartAsync();
    }

    public async Task StartAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Starting Ethernet reverse tethering...";
        try
        {
            if (!_binariesReady)
            {
                var binResult = await _engine.EnsureBinariesAsync(
                    new Progress<string>(msg => _dispatcher.BeginInvoke(() => BusyMessage = msg)));
                RefreshBinariesSummary();
                if (!binResult.Success)
                {
                    SetAlert("Required binaries missing", binResult.Message, isError: true);
                    return;
                }
            }

            OperationResult result = await _engine.ConnectAsync(BuildConfig());
            if (!result.Success)
            {
                HandleOperationFailure("Could not start tethering", result);
            }
        }
        catch (Exception ex)
        {
            SetAlert("Start failed", ex.Message, isError: true);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public async Task StopAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Stopping reverse tunnel cleanly...";
        try
        {
            await _engine.DisconnectAsync();
        }
        catch (Exception ex)
        {
            SetAlert("Stop warning", ex.Message, isError: true);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public async Task ReconnectAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Reconnecting ADB reverse tunnel & relay...";
        try
        {
            OperationResult result = await _engine.ReconnectAsync();
            if (!result.Success)
            {
                HandleOperationFailure("Reconnect failed", result);
            }
        }
        catch (Exception ex)
        {
            SetAlert("Reconnect error", ex.Message, isError: true);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public async Task InstallOrUpdateApkAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Installing / updating gnirehtet.apk on phone...";
        try
        {
            OperationResult result = await _engine.InstallOrUpdateApkAsync();
            if (result.Success)
            {
                SetAlert("APK Ready", result.Message, isError: false);
            }
            else
            {
                HandleOperationFailure("APK installation failed", result);
            }
        }
        catch (Exception ex)
        {
            SetAlert("APK installation error", ex.Message, isError: true);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public async Task EnsureBinariesAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Checking & downloading official binaries into /bin...";
        try
        {
            OperationResult result = await _engine.EnsureBinariesAsync(
                new Progress<string>(msg => _dispatcher.BeginInvoke(() => BusyMessage = msg)));
            RefreshBinariesSummary();
            SetAlert(
                result.Success ? "Binaries Verified" : "Binary Verification Failed",
                result.Message,
                isError: !result.Success);
        }
        catch (Exception ex)
        {
            SetAlert("Binary check failed", ex.Message, isError: true);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public async Task PrioritizeEthernetAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Locking Ethernet route priority (active session only)...";
        try
        {
            OperationResult result = _snapshot.Ethernet.IsElevated
                ? await _engine.ApplyEthernetPriorityAsync()
                : await ElevatedCliHelper.RunElevatedCommandAsync("apply-net-priority");

            SetAlert(
                result.Success ? "Ethernet Priority Locked" : "Ethernet Priority",
                result.Message,
                isError: !result.Success);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public async Task ApplyFirewallRulesAsync()
    {
        ClearAlert();
        IsBusy = true;
        BusyMessage = "Applying scoped Windows Firewall rules for gnirehtet.exe...";
        try
        {
            OperationResult result = _snapshot.Ethernet.IsElevated
                ? await _engine.ApplyFirewallRulesAsync()
                : await ElevatedCliHelper.RunElevatedCommandAsync("apply-fw");

            SetAlert(
                result.Success ? "Firewall Rules Applied" : "Firewall Rules",
                result.Message,
                isError: !result.Success);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
        }
    }

    public void ShowFirstRunReminder()
    {
        ShowFirstRunBanner = true;
    }

    public void DetachEngineEvents()
    {
        _engine.TelemetryUpdated -= OnEngineTelemetryUpdated;
        _engine.LogEmitted -= OnEngineLogEmitted;
    }

    private void DismissFirstRun()
    {
        ShowFirstRunBanner = false;
        _settings.FirstRunShown = true;
        _settingsService.Save(_settings);
    }

    private async Task PushConfigAsync()
    {
        try
        {
            await _engine.UpdateConfigAsync(BuildConfig());
        }
        catch
        {
            // Ignore config update failures during shutdown.
        }
    }

    private void OnEngineTelemetryUpdated(TelemetrySnapshot snapshot)
    {
        _dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void OnEngineLogEmitted(LogEntry entry)
    {
        _dispatcher.BeginInvoke(() => AppendLog(entry));
    }

    private void ApplySnapshot(TelemetrySnapshot snapshot)
    {
        _snapshot = snapshot;

        OnPropertyChanged(nameof(Snapshot));
        OnPropertyChanged(nameof(IsActiveOrConnecting));
        OnPropertyChanged(nameof(PrimaryStateLabel));
        OnPropertyChanged(nameof(StatusSubtitle));
        OnPropertyChanged(nameof(PrimaryStateBrush));
        OnPropertyChanged(nameof(PrimaryStateBackground));
        OnPropertyChanged(nameof(StartStopButtonText));
        OnPropertyChanged(nameof(StartStopButtonBrush));
        OnPropertyChanged(nameof(InstallApkButtonText));

        OnPropertyChanged(nameof(EthernetTitle));
        OnPropertyChanged(nameof(EthernetDescription));
        OnPropertyChanged(nameof(EthernetBadgeText));
        OnPropertyChanged(nameof(EthernetBadgeBrush));
        OnPropertyChanged(nameof(EthernetBadgeBackground));
        OnPropertyChanged(nameof(EthernetDetailsLine));
        OnPropertyChanged(nameof(EthernetDnsLine));
        OnPropertyChanged(nameof(EthernetHintText));
        OnPropertyChanged(nameof(ShowEthernetPriorityAction));

        OnPropertyChanged(nameof(PhoneTitle));
        OnPropertyChanged(nameof(PhoneSubtitle));
        OnPropertyChanged(nameof(PhoneBadgeText));
        OnPropertyChanged(nameof(PhoneBadgeBrush));
        OnPropertyChanged(nameof(PhoneBadgeBackground));
        OnPropertyChanged(nameof(PhoneDriverStatus));
        OnPropertyChanged(nameof(PhoneApkStatus));
        OnPropertyChanged(nameof(PhoneDozeStatus));
        OnPropertyChanged(nameof(PhoneHintText));

        OnPropertyChanged(nameof(DownloadSpeedText));
        OnPropertyChanged(nameof(UploadSpeedText));
        OnPropertyChanged(nameof(PeakDownloadText));
        OnPropertyChanged(nameof(SessionTransferText));
        OnPropertyChanged(nameof(UptimeText));

        RefreshCommandStates();
        ThroughputSampleReceived?.Invoke(snapshot.DownloadMbps, snapshot.UploadMbps);
        SnapshotApplied?.Invoke(snapshot, _isBusy);
    }

    private void AppendLog(LogEntry entry)
    {
        var item = new LogItemViewModel(entry);
        _allLogs.Add(item);
        if (_allLogs.Count > MaxLogItems)
        {
            _allLogs.RemoveAt(0);
        }

        if (!WarningsOnlyLogs || entry.Level is LogLevel.Warning or LogLevel.Error)
        {
            VisibleLogs.Add(item);
            if (VisibleLogs.Count > MaxLogItems)
            {
                VisibleLogs.RemoveAt(0);
            }
        }

        OnPropertyChanged(nameof(TotalLogCount));
        LogAppended?.Invoke();
    }

    private void RebuildVisibleLogs()
    {
        VisibleLogs.Clear();
        foreach (var item in _allLogs)
        {
            if (!WarningsOnlyLogs || item.Entry.Level is LogLevel.Warning or LogLevel.Error)
            {
                VisibleLogs.Add(item);
            }
        }
    }

    private void CopyLogs()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var item in VisibleLogs)
            {
                sb.AppendLine(item.FullLine);
            }

            WpfClipboard.SetText(sb.ToString());
        }
        catch
        {
        }
    }

    private void ClearLogs()
    {
        _allLogs.Clear();
        VisibleLogs.Clear();
        OnPropertyChanged(nameof(TotalLogCount));
    }

    private void HandleOperationFailure(string title, OperationResult result)
    {
        bool isAutoBlocker =
            string.Equals(result.ErrorCode, "SAMSUNG_AUTO_BLOCKER", StringComparison.OrdinalIgnoreCase) ||
            (result.Message?.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (result.Detail?.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (result.Message?.Contains("Auto Blocker", StringComparison.OrdinalIgnoreCase) ?? false);

        if (isAutoBlocker)
        {
            SetAlert(
                "Samsung One UI Auto Blocker Detected",
                "Your Galaxy A25 5G blocked USB app installation (INSTALL_FAILED_USER_RESTRICTED). On your phone, open Settings → Security and privacy → Auto Blocker → turn OFF temporarily, then click 'Install / Update APK' again.",
                isError: true);
            return;
        }

        string message = result.Message ?? "Operation failed.";
        string body = string.IsNullOrWhiteSpace(result.Detail)
            ? message
            : $"{message} ({result.Detail})";
        SetAlert(title, body, isError: true);
    }

    private void SetAlert(string title, string body, bool isError)
    {
        AlertTitle = title;
        AlertBody = body;
        IsAlertError = isError;
        HasAlert = true;
    }

    private void ClearAlert()
    {
        HasAlert = false;
        AlertTitle = string.Empty;
        AlertBody = string.Empty;
    }

    private void RefreshBinariesSummary()
    {
        string binDir = _engine.Paths.BinDir;
        string[] required = { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "gnirehtet.exe", "gnirehtet.apk" };
        int present = required.Count(f => File.Exists(Path.Combine(binDir, f)));

        BinariesReady = present == required.Length;
        string? apkVersion = new USBNetBridge.Engine.Services.BinaryProvisionerService(binDir).ReadBundledApkVersion();
        string apkLabel = string.IsNullOrWhiteSpace(apkVersion) ? "gnirehtet.apk" : $"gnirehtet.apk (v{apkVersion})";

        BinariesSummary = BinariesReady
            ? $"Bundled /bin ready: adb.exe + gnirehtet.exe (Rust v2.5.1) + {apkLabel}"
            : $"Missing {required.Length - present} file(s) in /bin — click Download / Repair Binaries";
    }

    private void RefreshCommandStates()
    {
        ToggleStartStopCommand.RaiseCanExecuteChanged();
        ReconnectCommand.RaiseCanExecuteChanged();
        InstallApkCommand.RaiseCanExecuteChanged();
        EnsureBinariesCommand.RaiseCanExecuteChanged();
        PrioritizeEthernetCommand.RaiseCanExecuteChanged();
        ApplyFirewallCommand.RaiseCanExecuteChanged();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }

    private static WpfBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
