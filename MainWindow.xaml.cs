using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using MultiAudioRouter.Services;
using MultiAudioRouter.ViewModels;

namespace MultiAudioRouter;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;
    private const int SmCxFrame = 32;
    private const int SmCxPaddedBorder = 92;

    private static readonly System.Windows.Media.Geometry MaximizeGlyph = CreateFrozenGeometry("M1,1 H9 V9 H1 Z");
    private static readonly System.Windows.Media.Geometry RestoreGlyph = CreateFrozenGeometry("M1,3 H7 V9 H1 Z M3,3 V1 H9 V7 H7");

    private readonly MainViewModel _viewModel;
    private readonly TrayIconService _trayIcon;
    private readonly GlobalHotkeyService _hotkeys;
    private readonly Action _exitApplication;
    private bool _isExplicitExit;
    private bool _hasShownTrayTip;

    public MainWindow(
        MainViewModel viewModel,
        TrayIconService trayIcon,
        GlobalHotkeyService hotkeys,
        Action exitApplication)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _trayIcon = trayIcon;
        _hotkeys = hotkeys;
        _exitApplication = exitApplication;
        DataContext = _viewModel;

        IsVisibleChanged += OnWindowVisibilityChanged;
        ThemeService.Instance.ThemeChanged += OnThemeChanged;
    }

    internal event Action? MiniPanelRequested;
    private void ShowMiniPanel(object sender, RoutedEventArgs e) => MiniPanelRequested?.Invoke();

    private void OpenDeviceCheck(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OutputDeviceViewModel device })
            new DeviceCheckWindow(_viewModel, device) { Owner = this }.ShowDialog();
    }

    private void OpenDeviceMemory(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OutputDeviceViewModel device })
            new DeviceMemoryWindow(_viewModel, device) { Owner = this }.ShowDialog();
    }

    private async void CopyLanValue(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not string value || string.IsNullOrWhiteSpace(value) || value == "—")
            return;

        try
        {
            System.Windows.Clipboard.SetText(value);
        }
        catch (ExternalException)
        {
            System.Windows.MessageBox.Show(this, Localization.LocalizationService.Instance["lan.copyFailed"],
                "SoundOS", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        button.Content = "\uE73E";
        await Task.Delay(1200);
        button.ClearValue(System.Windows.Controls.ContentControl.ContentProperty);
    }

    public void PrepareForExit()
    {
        _isExplicitExit = true;
    }

    public void RestoreFromTray()
    {
        if (App.IsShuttingDown)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        _viewModel.SetWindowVisible(true);
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowChromeTheme(ThemeService.Instance.IsDarkTheme);
        UpdateMaximizedLayout();
        _hotkeys.Attach(this, _viewModel.HotkeysEnabled);
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeService.Instance.ThemeChanged -= OnThemeChanged;
        base.OnClosed(e);
    }

    private void OnThemeChanged(AppTheme theme)
    {
        ApplyWindowChromeTheme(theme == AppTheme.Dark);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateMaximizedLayout();

        if (WindowState == WindowState.Minimized && _viewModel.MinimizeToTray && !App.IsShuttingDown)
        {
            HideToTray();
        }
        else
        {
            _viewModel.SetWindowVisible(IsVisible && WindowState != WindowState.Minimized);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (App.IsShuttingDown || _isExplicitExit)
        {
            // Never cancel window close during OS shutdown/restart or explicit exit.
            e.Cancel = false;
            _viewModel.SetWindowVisible(false);
            base.OnClosing(e);
            return;
        }

        if (_viewModel.MinimizeToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _viewModel.SetWindowVisible(false);
        base.OnClosing(e);
        _exitApplication();
    }

    private void OnWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _viewModel.SetWindowVisible(IsVisible && WindowState != WindowState.Minimized);
    }

    private void OnAppVolumeDragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppAudioItemViewModel item })
        {
            item.IsDraggingSlider = true;
        }
    }

    private void OnAppVolumeDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppAudioItemViewModel item })
        {
            item.IsDraggingSlider = false;
        }
    }

    private void OnLanguageSearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        _viewModel.IsLanguagePopupOpen = false;
        LanguagePickerButton.Focus();
        e.Handled = true;
    }

    private void OnLanguagePopupOpened(object? sender, EventArgs e)
    {
        LanguageSearchBox.Focus();
        LanguageSearchBox.SelectAll();
    }

    private void OnOutputVolumeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OutputDeviceViewModel vm } && vm.AreControlsEnabled)
        {
            vm.VolumePercent = 100.0;
            e.Handled = true;
        }
    }

    private void OnOutputDelayDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OutputDeviceViewModel vm } && vm.AreControlsEnabled)
        {
            vm.DelayMs = 0;
            e.Handled = true;
        }
    }

    private void OnEqBandDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EqBandViewModel band })
        {
            band.GainDb = 0.0;
            e.Handled = true;
        }
    }

    private void OnAppVolumeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppAudioItemViewModel item })
        {
            item.VolumePercent = 100.0;
            e.Handled = true;
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void UpdateMaximizedLayout()
    {
        if (RootLayoutBorder is null)
        {
            return;
        }

        bool isMaximized = WindowState == WindowState.Maximized;
        if (isMaximized)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            double padPx = GetSystemMetrics(SmCxFrame) + GetSystemMetrics(SmCxPaddedBorder);
            double padX = Math.Max(6.0, padPx / Math.Max(1.0, dpi.DpiScaleX));
            double padY = Math.Max(6.0, padPx / Math.Max(1.0, dpi.DpiScaleY));
            RootLayoutBorder.Padding = new Thickness(padX, padY, padX, padY);
        }
        else
        {
            RootLayoutBorder.Padding = new Thickness(0);
        }

        if (MaximizeGlyphPath is not null)
        {
            MaximizeGlyphPath.Data = isMaximized ? RestoreGlyph : MaximizeGlyph;
        }
    }

    private static System.Windows.Media.Geometry CreateFrozenGeometry(string data)
    {
        var geo = System.Windows.Media.Geometry.Parse(data);
        geo.Freeze();
        return geo;
    }

    private void HideToTray()
    {
        _viewModel.SetWindowVisible(false);
        Hide();
        if (!_hasShownTrayTip)
        {
            _hasShownTrayTip = true;
            _trayIcon.ShowMinimizedTip();
        }
    }

    private void ApplyWindowChromeTheme(bool isDark)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int useDarkMode = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));

            // Authentic Windows 11 rounded corners + shadow with WindowStyle="None"
            int cornerPreference = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

            // Subtle 1px window border matching current studio theme (BGR format)
            // Dark: #2A304D -> 0x004D302A | Light: #C2D0E4 -> 0x00E4D0C2
            int borderColor = isDark ? 0x004D302A : 0x00E4D0C2;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        }
        catch
        {
            // Older Windows builds safely ignore newer DWM attributes.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
