using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MultiAudioRouter.ViewModels;
using Forms = System.Windows.Forms;

namespace MultiAudioRouter;

public partial class MiniPanel : Window
{
    private readonly Action _openMain;

    public MiniPanel(MainViewModel model, Action openMain)
    {
        InitializeComponent();
        DataContext = model;
        _openMain = openMain;
        SizeChanged += KeepOnScreen;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public void Reveal()
    {
        if (!IsVisible)
        {
            var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            // Move to the target monitor first so WPF measures in that monitor's DPI.
            const uint moveOnly = 0x0001 | 0x0004 | 0x0010;
            SetWindowPos(hwnd, IntPtr.Zero, area.Left, area.Top, 0, 0, moveOnly);
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            MaxHeight = Math.Max(1, area.Height / dpi.DpiScaleY - 24);
            MaxWidth = Math.Max(1, area.Width / dpi.DpiScaleX - 24);
            Show();
            UpdateLayout();
            SetWindowPos(hwnd, IntPtr.Zero, area.Right - (int)((ActualWidth + 12) * dpi.DpiScaleX),
                area.Bottom - (int)((ActualHeight + 12) * dpi.DpiScaleY), 0, 0, moveOnly);
        }
        Activate();
    }

    private void KeepOnScreen(object sender, SizeChangedEventArgs e)
    {
        if (!IsVisible || !e.HeightChanged) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var area = Forms.Screen.FromHandle(hwnd).WorkingArea;
        var origin = PointToScreen(new System.Windows.Point());
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        int bottomLimit = area.Bottom - (int)((ActualHeight + 12) * dpi.DpiScaleY);
        if (origin.Y > bottomLimit)
            SetWindowPos(hwnd, IntPtr.Zero, (int)origin.X, Math.Max(area.Top, bottomLimit), 0, 0, 0x0015);
    }

    private void MovePanel(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void ResetDevice(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OutputDeviceViewModel device })
            device.VolumePercent = 100;
        e.Handled = true;
    }

    private void OpenMain(object sender, RoutedEventArgs e) => _openMain();
    private void HidePanel(object sender, RoutedEventArgs e) => Hide();
    private void OnLostActivation(object? sender, EventArgs e)
    {
        if (!Topmost && IsVisible && !App.IsShuttingDown) Hide();
    }

    private void OnKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Profiles.IsDropDownOpen) return;
        Hide();
        e.Handled = true;
    }

    private void OnClosingPanel(object? sender, CancelEventArgs e)
    {
        if (App.IsShuttingDown) return;
        e.Cancel = true;
        Hide();
    }
}
