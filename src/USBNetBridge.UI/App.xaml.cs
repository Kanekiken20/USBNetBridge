using System.Windows;
using USBNetBridge.Engine.Contracts;
using USBNetBridge.UI.Services;
using USBNetBridge.UI.ViewModels;
using WpfApplication = System.Windows.Application;

namespace USBNetBridge.UI;

public partial class App : WpfApplication
{
    private SingleInstanceService? _singleInstance;
    private TrayIconService? _trayService;
    private IBridgeEngine? _engine;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private int _shuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = new HashSet<string>(e.Args, StringComparer.OrdinalIgnoreCase);
        bool startMinimized = args.Contains("--startup") || args.Contains("--minimized");

        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.IsPrimaryInstance)
        {
            if (!startMinimized)
            {
                _singleInstance.SignalPrimaryInstanceToShow();
            }

            _singleInstance.Dispose();
            Shutdown(0);
            return;
        }

        EnginePaths paths = BridgeEngineFactory.ResolveDefaultPaths(AppContext.BaseDirectory);

        var settingsService = new UiSettingsService(paths.StateDir);
        UiSettings settings = settingsService.Load();

        var startupService = new StartupService();
        if (!args.Contains("--no-startup-sync"))
        {
            startupService.Sync(settings.StartWithWindows);
        }

        // Optional non-invasive UI view arguments (real live engine, no mock data)
        if (args.Contains("--expand-logs"))
        {
            settings.LogsExpanded = true;
        }

        if (args.Contains("--show-first-run"))
        {
            settings.FirstRunShown = false;
        }

        _engine = BridgeEngineFactory.Create(paths);
        _viewModel = new MainViewModel(_engine, settingsService, settings, Dispatcher, startupService);
        _trayService = new TrayIconService();

        _mainWindow = new MainWindow(_viewModel, _trayService);
        MainWindow = _mainWindow;

        _trayService.ShowRequested += () => Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
        _trayService.StartStopRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_viewModel is not null)
            {
                await _viewModel.ToggleStartStopAsync();
            }
        });
        _trayService.ReconnectRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_viewModel is not null)
            {
                await _viewModel.ReconnectAsync();
            }
        });
        _trayService.InstallApkRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_viewModel is not null)
            {
                await _viewModel.InstallOrUpdateApkAsync();
            }
        });
        _trayService.AutoStartOnPlugInToggled += enabled => Dispatcher.BeginInvoke(() =>
        {
            if (_viewModel is not null)
            {
                _viewModel.AutoStartOnPlugIn = enabled;
            }
        });
        _trayService.StartWithWindowsToggled += enabled => Dispatcher.BeginInvoke(() =>
        {
            if (_viewModel is not null)
            {
                _viewModel.StartWithWindows = enabled;
            }
        });
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(async () => await ShutdownCleanlyAsync());
        _trayService.UpdateToggles(_viewModel.AutoStartOnPlugIn, _viewModel.StartWithWindows);
        _viewModel.PropertyChanged += (_, propArgs) =>
        {
            if (propArgs.PropertyName is nameof(MainViewModel.AutoStartOnPlugIn) or nameof(MainViewModel.StartWithWindows))
            {
                _trayService?.UpdateToggles(_viewModel.AutoStartOnPlugIn, _viewModel.StartWithWindows);
            }
        };

        _singleInstance.StartListening(() => Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray()));

        _mainWindow.Closed += async (_, _) =>
        {
            if (Interlocked.CompareExchange(ref _shuttingDown, 0, 0) == 0)
            {
                await ShutdownCleanlyAsync();
            }
        };

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        DispatcherUnhandledException += (_, exArgs) =>
        {
            try
            {
                _trayService?.Dispose();
            }
            catch
            {
            }

            exArgs.Handled = false;
        };

        // Start background engine + auto-connect immediately (even when starting minimized in tray on Windows boot)
        _ = _viewModel.InitializeAsync();

        if (startMinimized)
        {
            _mainWindow.ShowInTaskbar = false;
        }
        else
        {
            _mainWindow.Show();

            if (args.Contains("--open-setup"))
            {
                Dispatcher.BeginInvoke(() => _mainWindow?.OpenSetupWizard(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            else if (args.Contains("--open-diag"))
            {
                Dispatcher.BeginInvoke(() => _mainWindow?.OpenDiagnostics(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
    }

    public async Task ShutdownCleanlyAsync()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1)
        {
            return;
        }

        try
        {
            _viewModel?.DetachEngineEvents();
            _trayService?.Dispose();
            _trayService = null;

            if (_mainWindow is not null)
            {
                _mainWindow.PrepareForCleanExit();
                _mainWindow.Hide();
            }

            if (_engine is not null)
            {
                var disposeTask = _engine.DisposeAsync().AsTask();
                await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(3.0)));
                _engine = null;
            }
        }
        catch
        {
            // Ensure exit never stalls even if USB or ADB is unresponsive.
        }
        finally
        {
            try
            {
                _singleInstance?.Dispose();
                _singleInstance = null;
            }
            catch
            {
            }

            try
            {
                _mainWindow?.Close();
            }
            catch
            {
            }

            Shutdown(0);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            _trayService?.Dispose();
            _singleInstance?.Dispose();
            if (_engine is not null)
            {
                _engine.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2.5));
            }
        }
        catch
        {
        }
    }
}
