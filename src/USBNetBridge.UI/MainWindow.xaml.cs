using System.ComponentModel;
using System.Windows;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.UI.Services;
using USBNetBridge.UI.ViewModels;

namespace USBNetBridge.UI;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly TrayIconService _trayService;
    private bool _allowClose;

    public MainWindow(MainViewModel viewModel, TrayIconService trayService)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _trayService = trayService;
        DataContext = _viewModel;

        _viewModel.ThroughputSampleReceived += OnThroughputSample;
        _viewModel.SnapshotApplied += OnSnapshotApplied;
        _viewModel.LogAppended += OnLogAppended;

        StateChanged += OnWindowStateChanged;
        Loaded += OnWindowLoaded;
    }

    public void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void HideToTray(bool showBalloon)
    {
        Hide();
        ShowInTaskbar = false;
        if (showBalloon)
        {
            _trayService.ShowMinimizedNotification(_viewModel.IsActiveOrConnecting);
        }
    }

    public void PrepareForCleanExit()
    {
        _allowClose = true;
    }

    public void OpenSetupWizard()
    {
        var dialog = new SetupWizardWindow(_viewModel) { Owner = this };
        dialog.ShowDialog();
    }

    public void OpenDiagnostics()
    {
        var dialog = new DiagnosticsWindow(_viewModel) { Owner = this };
        dialog.ShowDialog();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose && (_viewModel.IsActiveOrConnecting || _viewModel.AutoStartOnPlugIn))
        {
            // Keep active tunnel or plug-in auto-start watcher alive in system tray when user clicks X;
            // Exit (Clean Shutdown) button or tray menu performs full quit.
            e.Cancel = true;
            HideToTray(showBalloon: true);
            return;
        }

        _viewModel.ThroughputSampleReceived -= OnThroughputSample;
        _viewModel.SnapshotApplied -= OnSnapshotApplied;
        _viewModel.LogAppended -= OnLogAppended;
        base.OnClosing(e);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _viewModel.IsActiveOrConnecting)
        {
            HideToTray(showBalloon: true);
        }
    }

    private void OnThroughputSample(double downloadMbps, double uploadMbps)
    {
        Sparkline.AddSample(downloadMbps, uploadMbps);
    }

    private void OnSnapshotApplied(TelemetrySnapshot snapshot, bool isBusy)
    {
        _trayService.UpdateState(snapshot, isBusy);
    }

    private void OnLogAppended()
    {
        if (_viewModel.LogsExpanded && LogListBox.Items.Count > 0)
        {
            LogListBox.ScrollIntoView(LogListBox.Items[^1]);
        }
    }

    private void OpenSetupGuide_Click(object sender, RoutedEventArgs e)
    {
        OpenSetupWizard();
    }

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        OpenDiagnostics();
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        HideToTray(showBalloon: _viewModel.IsActiveOrConnecting);
    }

    private async void ExitCleanly_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
        {
            await app.ShutdownCleanlyAsync();
        }
        else
        {
            _allowClose = true;
            Close();
        }
    }
}
