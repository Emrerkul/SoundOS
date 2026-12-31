using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Services;
using MultiAudioRouter.ViewModels;

namespace MultiAudioRouter;

public partial class App : System.Windows.Application
{
    private static readonly TimeSpan SessionEndingAudioTeardownTimeout = TimeSpan.FromMilliseconds(500);

    private SingleInstanceService? _singleInstance;
    private AudioRouterEngine? _audioEngine;
    private AppAudioPolicyService? _appPolicyService;
    private AppAudioSessionService? _appSessionService;
    private SyncAssistantService? _syncAssistant;
    private MicNoiseSuppressorService? _micDenoiser;
    private LanDeviceConnectService? _lanMixer;
    private GlobalHotkeyService? _hotkeys;
    private MainViewModel? _mainViewModel;
    private TrayIconService? _trayIcon;
    private MainWindow? _mainWindow;
    private MiniPanel? _miniPanel;
    private volatile bool _isShuttingDown;
    private int _teardownStarted;

    public static bool IsShuttingDown => Current is App app && app._isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        SessionEnding += OnSessionEnding;
        Exit += OnApplicationExit;

        base.OnStartup(e);

        if (UpdateInstaller.Apply(e.Args))
        {
            Shutdown(0);
            return;
        }
        AppIdentityService.Register();

        AppSettings settings = SettingsService.Load();
        if (settings.StartWithWindows)
        {
            StartupService.SyncCurrentPathIfEnabled();
        }

        LocalizationService.Instance.Initialize(settings.LanguageCode);
        ThemeService.Instance.Initialize(settings.ThemeMode, Dispatcher);

        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.IsPrimaryInstance)
        {
            SingleInstanceService.SignalPrimaryInstance();
            SafeDispose(_singleInstance);
            _singleInstance = null;
            _isShuttingDown = true;
            Shutdown(0);
            return;
        }

        _audioEngine = new AudioRouterEngine();
        _appPolicyService = new AppAudioPolicyService();
        _appSessionService = new AppAudioSessionService(_appPolicyService);
        _syncAssistant = new SyncAssistantService();
        _micDenoiser = new MicNoiseSuppressorService();
        _lanMixer = new LanDeviceConnectService();
        _hotkeys = new GlobalHotkeyService();

        _mainViewModel = new MainViewModel(
            _audioEngine,
            _appPolicyService,
            _appSessionService,
            _syncAssistant,
            _micDenoiser,
            _lanMixer,
            Dispatcher,
            settings);
        _trayIcon = new TrayIconService();

        _mainWindow = new MainWindow(_mainViewModel, _trayIcon, _hotkeys, ExitApplication);
        MainWindow = _mainWindow;

        _mainViewModel.RoutingUiStateChanged += (isRouting, status) =>
        {
            if (!_isShuttingDown)
            {
                _trayIcon?.UpdateState(isRouting, status);
            }
        };

        _mainViewModel.TrayQuickMenuChanged += (outputs, presets) =>
        {
            if (!_isShuttingDown)
            {
                _trayIcon?.UpdateQuickMenus(outputs, presets);
            }
        };

        _mainViewModel.HotkeysEnabledChanged += enabled =>
        {
            if (!_isShuttingDown)
            {
                _hotkeys?.SetEnabled(enabled);
            }
        };

        _hotkeys.ToggleRoutingPressed += () => SafeBeginInvoke(() => _mainViewModel?.ToggleRouting());
        _hotkeys.PresetHotkeyPressed += idx => SafeBeginInvoke(() => _mainViewModel?.ApplyPresetByIndex(idx));

        _trayIcon.MiniPanelRequested += () => SafeBeginInvoke(ShowMiniPanel);
        _mainWindow.MiniPanelRequested += ShowMiniPanel;
        _trayIcon.RestoreRequested += () => SafeBeginInvoke(RestoreMainWindow);
        _trayIcon.ToggleRoutingRequested += () => SafeBeginInvoke(() => _mainViewModel?.ToggleRouting());
        _trayIcon.OutputToggleRequested += id => SafeBeginInvoke(() => _mainViewModel?.ToggleOutputById(id));
        _trayIcon.PresetApplyRequested += name => SafeBeginInvoke(() => _mainViewModel?.ApplyPresetByName(name));
        _trayIcon.ExitRequested += () => SafeBeginInvoke(ExitApplication);

        _singleInstance.ActivationRequested += () => SafeBeginInvoke(RestoreMainWindow);

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMinimized && _mainViewModel.MinimizeToTray)
        {
            // Ensure HWND initializes so global hotkeys still register even when launched minimized.
            _mainWindow.ShowInTaskbar = false;
            _mainWindow.WindowState = WindowState.Minimized;
            _mainWindow.Show();
            _mainWindow.Hide();
            _mainWindow.ShowInTaskbar = true;
            _mainViewModel.SetWindowVisible(false);
        }
        else
        {
            _mainWindow.Show();
        }
        _mainViewModel.Updates.Restart += ExitApplication;
        _mainViewModel.Updates.Start();
        UpdateInstaller.ReportReady(e.Args, Dispatcher);
    }

    private void SafeBeginInvoke(Action action)
    {
        if (_isShuttingDown || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        try { _ = Dispatcher.BeginInvoke(action); }
        catch { }
    }

    private void ShowMiniPanel()
    {
        if (_isShuttingDown || _mainViewModel == null) return;
        _miniPanel ??= new MiniPanel(_mainViewModel, RestoreMainWindow);
        _miniPanel.Reveal();
    }

    private void RestoreMainWindow()
    {
        if (_isShuttingDown) return;
        if (_miniPanel is { IsVisible: true, Topmost: false }) _miniPanel.Hide();
        _mainWindow?.RestoreFromTray();
    }

    private void ExitApplication()
    {
        if (_isShuttingDown) return;

        _isShuttingDown = true;
        _mainWindow?.PrepareForExit();

        try { _mainWindow?.Close(); } catch { }
        try { Shutdown(0); } catch { }
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        _isShuttingDown = true;
        e.Cancel = false;
        _mainWindow?.PrepareForExit();
        PerformTeardown(isSessionEnding: true);
    }

    private void OnApplicationExit(object? sender, ExitEventArgs e)
    {
        _isShuttingDown = true;
        PerformTeardown(isSessionEnding: false);

        SessionEnding -= OnSessionEnding;
        Exit -= OnApplicationExit;
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }

    private void PerformTeardown(bool isSessionEnding)
    {
        if (Interlocked.Exchange(ref _teardownStarted, 1) != 0)
        {
            return;
        }

        _miniPanel?.Hide();
        SafeDispose(_hotkeys);
        SafeDispose(_mainViewModel);
        SafeDispose(ThemeService.Instance);
        SafeDispose(_trayIcon);

        AudioRouterEngine? engine = _audioEngine;
        AppAudioSessionService? sessionService = _appSessionService;
        AppAudioPolicyService? policyService = _appPolicyService;
        SyncAssistantService? syncAssistant = _syncAssistant;
        MicNoiseSuppressorService? micDenoiser = _micDenoiser;
        LanDeviceConnectService? lanMixer = _lanMixer;

        void DisposeAudioServices()
        {
            SafeDispose(syncAssistant);
            SafeDispose(micDenoiser);
            SafeDispose(lanMixer);
            SafeDispose(engine);
            SafeDispose(sessionService);
            SafeDispose(policyService);
        }

        if (isSessionEnding)
        {
            try
            {
                Task audioTeardownTask = Task.Run(DisposeAudioServices);
                audioTeardownTask.Wait(SessionEndingAudioTeardownTimeout);
            }
            catch { }
        }
        else
        {
            DisposeAudioServices();
        }

        SafeDispose(_singleInstance);
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        if (disposable is null) return;
        try { disposable.Dispose(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SoundOS] Suppressed dispose exception: {ex.Message}");
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Debug.WriteLine($"[SoundOS] DispatcherUnhandledException: {e.Exception}");
        if (_mainWindow is null || !_mainWindow.IsLoaded)
        {
            e.Handled = true;
            try
            {
                System.Windows.MessageBox.Show(
                    $"SoundOS failed to start:\n\n{e.Exception.Message}",
                    "SoundOS Startup Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { }

            _isShuttingDown = true;
            PerformTeardown(isSessionEnding: false);
            Shutdown(1);
            return;
        }

        e.Handled = true;
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Debug.WriteLine($"[SoundOS] AppDomain UnhandledException: {e.ExceptionObject}");
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Debug.WriteLine($"[SoundOS] Suppressed UnobservedTaskException: {e.Exception}");
        e.SetObserved();
    }
}
