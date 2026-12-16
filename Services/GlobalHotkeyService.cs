using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MultiAudioRouter.Services;

/// <summary>
/// Registers lightweight Win32 global hotkeys on the main window handle:
/// - Ctrl + Alt + S : Toggle Multi-Output Routing Start/Stop
/// - Ctrl + Alt + 1 : Activate Saved Preset #1
/// - Ctrl + Alt + 2 : Activate Saved Preset #2
/// - Ctrl + Alt + 3 : Activate Saved Preset #3
/// Zero polling; OS notifies via WM_HOTKEY only when pressed.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;

    private const int IdToggleRouting = 9101;
    private const int IdPreset1 = 9102;
    private const int IdPreset2 = 9103;
    private const int IdPreset3 = 9104;

    private const uint VkS = 0x53;
    private const uint Vk1 = 0x31;
    private const uint Vk2 = 0x32;
    private const uint Vk3 = 0x33;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _registered;
    private bool _disposed;

    public event Action? ToggleRoutingPressed;
    public event Action<int>? PresetHotkeyPressed;

    public void Attach(Window window, bool enabled)
    {
        if (_disposed || window is null)
        {
            return;
        }

        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        SetEnabled(enabled);
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (enabled && !_registered)
        {
            uint mods = ModControl | ModAlt | ModNoRepeat;
            _ = RegisterHotKey(_hwnd, IdToggleRouting, mods, VkS);
            _ = RegisterHotKey(_hwnd, IdPreset1, mods, Vk1);
            _ = RegisterHotKey(_hwnd, IdPreset2, mods, Vk2);
            _ = RegisterHotKey(_hwnd, IdPreset3, mods, Vk3);
            _registered = true;
        }
        else if (!enabled && _registered)
        {
            UnregisterAll();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            switch (id)
            {
                case IdToggleRouting:
                    ToggleRoutingPressed?.Invoke();
                    handled = true;
                    break;
                case IdPreset1:
                    PresetHotkeyPressed?.Invoke(0);
                    handled = true;
                    break;
                case IdPreset2:
                    PresetHotkeyPressed?.Invoke(1);
                    handled = true;
                    break;
                case IdPreset3:
                    PresetHotkeyPressed?.Invoke(2);
                    handled = true;
                    break;
            }
        }

        return IntPtr.Zero;
    }

    private void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        try { UnregisterHotKey(_hwnd, IdToggleRouting); } catch { }
        try { UnregisterHotKey(_hwnd, IdPreset1); } catch { }
        try { UnregisterHotKey(_hwnd, IdPreset2); } catch { }
        try { UnregisterHotKey(_hwnd, IdPreset3); } catch { }
        _registered = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        if (_hwndSource is not null)
        {
            try { _hwndSource.RemoveHook(WndProc); } catch { }
            _hwndSource = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
