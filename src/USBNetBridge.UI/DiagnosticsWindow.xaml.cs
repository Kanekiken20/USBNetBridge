using System.Windows;
using System.Windows.Media;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.UI.ViewModels;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace USBNetBridge.UI;

public partial class DiagnosticsWindow : Window
{
    private static readonly WpfBrush PassFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x34, 0xD3, 0x99)));
    private static readonly WpfBrush PassBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x10, 0xB9, 0x81)));
    private static readonly WpfBrush FailFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(0xFB, 0x71, 0x85)));
    private static readonly WpfBrush FailBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0xF4, 0x3F, 0x5E)));

    private readonly MainViewModel _viewModel;

    public DiagnosticsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        Loaded += async (_, _) => await RunAsync();
    }

    private sealed record DiagnosticRow(string Name, string Detail, string BadgeText, WpfBrush BadgeFg, WpfBrush BadgeBg);

    private async Task RunAsync()
    {
        RerunBtn.IsEnabled = false;
        SummaryHeadline.Text = "Running diagnostics & 64 MB proxy benchmark...";
        SummarySubline.Text = "Checking Ethernet route, binaries, ADB, Samsung driver, and loopback throughput.";
        BenchmarkValue.Text = "...";
        ChecksList.ItemsSource = null;

        try
        {
            DiagnosticsReport report = await _viewModel.Engine.RunDiagnosticsAsync(runLoopbackBenchmark: true);

            int passed = report.Checks.Count(c => c.Passed);
            SummaryHeadline.Text = report.AllPassed
                ? $"All {passed}/{report.Checks.Count} checks passed"
                : $"{passed}/{report.Checks.Count} checks passed — review items below";
            SummarySubline.Text = $"Completed at {report.Timestamp.ToLocalTime():HH:mm:ss}";
            BenchmarkValue.Text = report.ProxyLoopbackMbps > 0
                ? $"{report.ProxyLoopbackMbps:0} Mbps"
                : "N/A";

            ChecksList.ItemsSource = report.Checks.Select(c => new DiagnosticRow(
                c.Name,
                c.Detail,
                c.Passed ? "PASS" : "CHECK",
                c.Passed ? PassFg : FailFg,
                c.Passed ? PassBg : FailBg)).ToList();
        }
        catch (Exception ex)
        {
            SummaryHeadline.Text = "Diagnostics failed";
            SummarySubline.Text = ex.Message;
            BenchmarkValue.Text = "ERR";
        }
        finally
        {
            RerunBtn.IsEnabled = true;
        }
    }

    private async void Rerun_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync();
    }

    private async void ApplyFirewall_Click(object sender, RoutedEventArgs e)
    {
        FirewallBtn.IsEnabled = false;
        try
        {
            await _viewModel.ApplyFirewallRulesAsync();
            await RunAsync();
        }
        finally
        {
            FirewallBtn.IsEnabled = true;
        }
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
