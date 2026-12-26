using System.Windows;
using System.Windows.Media;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.UI.ViewModels;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace USBNetBridge.UI;

public partial class SetupWizardWindow : Window
{
    private static readonly WpfBrush OkFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x34, 0xD3, 0x99)));
    private static readonly WpfBrush OkBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x10, 0xB9, 0x81)));
    private static readonly WpfBrush WarnFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24)));
    private static readonly WpfBrush WarnBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0xF5, 0x9E, 0x0B)));
    private static readonly WpfBrush IdleFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x94, 0xA3, 0xB8)));
    private static readonly WpfBrush IdleBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x64, 0x74, 0x8B)));

    private readonly MainViewModel _viewModel;

    public SetupWizardWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _viewModel.SnapshotApplied += OnSnapshotApplied;
        ApplySnapshot(_viewModel.Snapshot);
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.SnapshotApplied -= OnSnapshotApplied;
        base.OnClosed(e);
    }

    private void OnSnapshotApplied(TelemetrySnapshot snapshot, bool _)
    {
        Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(TelemetrySnapshot s)
    {
        var p = s.Phone;

        // Step 1: Samsung Driver
        if (p.SamsungDriverInstalled)
        {
            Step1Detail.Text = "Samsung Mobile USB / Android ADB Driver is installed and active on this PC.";
            SetBadge(Step1Badge, Step1BadgeText, "Installed", OkFg, OkBg);
        }
        else
        {
            Step1Detail.Text = "Samsung USB driver not detected yet. Install SAMSUNG_USB_Driver_for_Mobile_Phones if your Galaxy A25 5G does not appear in ADB.";
            SetBadge(Step1Badge, Step1BadgeText, "Not Found", WarnFg, WarnBg);
        }

        // Step 2: USB Debugging & RSA
        if (p.AdbState == AdbDeviceState.Authorized)
        {
            SetBadge(Step2Badge, Step2BadgeText, "Authorized", OkFg, OkBg);
        }
        else if (p.AdbState == AdbDeviceState.Unauthorized)
        {
            SetBadge(Step2Badge, Step2BadgeText, "Tap Allow", WarnFg, WarnBg);
        }
        else
        {
            SetBadge(Step2Badge, Step2BadgeText, "Plug USB-C", IdleFg, IdleBg);
        }

        // Step 3: APK
        if (p.GnirehtetInstalled)
        {
            bool isAutoStop = p.GnirehtetVersion.Contains("autostop", StringComparison.OrdinalIgnoreCase);
            string badge = isAutoStop
                ? $"v{p.GnirehtetVersion}"
                : (string.IsNullOrWhiteSpace(p.GnirehtetVersion) ? "APK Ready" : $"v{p.GnirehtetVersion} (Update)");
            SetBadge(Step3Badge, Step3BadgeText, badge, isAutoStop ? OkFg : WarnFg, isAutoStop ? OkBg : WarnBg);
        }
        else if (p.AdbState == AdbDeviceState.Authorized)
        {
            SetBadge(Step3Badge, Step3BadgeText, "Not Installed", WarnFg, WarnBg);
        }
        else
        {
            SetBadge(Step3Badge, Step3BadgeText, "Waiting", IdleFg, IdleBg);
        }

        // Step 4: VPN / Tethered
        if (s.State == ConnectionState.Tethered)
        {
            SetBadge(Step4Badge, Step4BadgeText, "Tethered", OkFg, OkBg);
        }
        else if (s.SubState == BridgeSubState.WaitingForVpnApproval)
        {
            SetBadge(Step4Badge, Step4BadgeText, "Tap OK Now", WarnFg, WarnBg);
        }
        else
        {
            SetBadge(Step4Badge, Step4BadgeText, "Ready", IdleFg, IdleBg);
        }

        LiveStatusFooter.Text = $"Live status: {s.State} • Phone: {p.AdbState} • Ethernet: {(s.Ethernet.IsConnected ? $"{s.Ethernet.LinkSpeedMbps} Mbps" : "Offline")}";
    }

    private static void SetBadge(System.Windows.Controls.Border border, System.Windows.Controls.TextBlock text, string label, WpfBrush fg, WpfBrush bg)
    {
        text.Text = label;
        text.Foreground = fg;
        border.Background = bg;
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.InstallOrUpdateApkAsync();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static WpfBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
