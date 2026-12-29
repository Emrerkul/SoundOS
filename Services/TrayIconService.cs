using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using MultiAudioRouter.Localization;
using Forms = System.Windows.Forms;

namespace MultiAudioRouter.Services;

public readonly record struct TrayOutputItem(string Id, string Name, bool IsSelected);

/// <summary>
/// Manages the Windows system tray icon, dynamic active/idle icon state,
/// left-click mini panel, double-click restore, and rich right-click context menu with quick output toggles & presets.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _openMenuItem;
    private readonly Forms.ToolStripMenuItem _toggleRoutingMenuItem;
    private readonly Forms.ToolStripMenuItem _outputsMenuItem;
    private readonly Forms.ToolStripMenuItem _presetsMenuItem;
    private readonly Forms.ToolStripMenuItem _exitMenuItem;
    private readonly Icon _idleIcon;
    private readonly Icon _activeIcon;
    private bool _isRouting;
    private string? _lastStatusText;
    private bool _disposed;

    public event Action? MiniPanelRequested;
    public event Action? RestoreRequested;
    public event Action? ToggleRoutingRequested;
    public event Action<string>? OutputToggleRequested;
    public event Action<string>? PresetApplyRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _idleIcon = CreateAppIcon(isActive: false);
        _activeIcon = CreateAppIcon(isActive: true);

        LocalizationService loc = LocalizationService.Instance;

        _openMenuItem = new Forms.ToolStripMenuItem(loc["tray.openApp"]);
        _openMenuItem.Font = new Font(_openMenuItem.Font, FontStyle.Bold);
        _openMenuItem.Click += (_, _) => RestoreRequested?.Invoke();

        _toggleRoutingMenuItem = new Forms.ToolStripMenuItem(loc["tray.startRouting"]);
        _toggleRoutingMenuItem.Click += (_, _) => ToggleRoutingRequested?.Invoke();

        _outputsMenuItem = new Forms.ToolStripMenuItem(loc["tray.outputs"]);
        _outputsMenuItem.Enabled = false;

        _presetsMenuItem = new Forms.ToolStripMenuItem(loc["tray.presets"]);
        _presetsMenuItem.Enabled = false;

        _exitMenuItem = new Forms.ToolStripMenuItem(loc["tray.exit"]);
        _exitMenuItem.Click += (_, _) => ExitRequested?.Invoke();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_openMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_toggleRoutingMenuItem);
        menu.Items.Add(_outputsMenuItem);
        menu.Items.Add(_presetsMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exitMenuItem);

        string idleTooltip = $"SoundOS – {loc["status.idleShort"]}";
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _idleIcon,
            Text = idleTooltip.Length > 63 ? idleTooltip[..63] : idleTooltip,
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.MouseClick += OnTrayMouseClick;
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) RestoreRequested?.Invoke();
        };

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public void UpdateState(bool isRouting, string statusText)
    {
        if (_disposed)
        {
            return;
        }

        _isRouting = isRouting;
        _lastStatusText = statusText;
        ApplyTrayTexts();
    }

    public void UpdateQuickMenus(IReadOnlyList<TrayOutputItem> outputs, IReadOnlyList<string> presetNames)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _outputsMenuItem.DropDownItems.Clear();
            if (outputs.Count == 0)
            {
                _outputsMenuItem.Enabled = false;
            }
            else
            {
                _outputsMenuItem.Enabled = true;
                foreach (TrayOutputItem item in outputs)
                {
                    string capturedId = item.Id;
                    var mi = new Forms.ToolStripMenuItem(item.Name)
                    {
                        Checked = item.IsSelected
                    };
                    mi.Click += (_, _) => OutputToggleRequested?.Invoke(capturedId);
                    _outputsMenuItem.DropDownItems.Add(mi);
                }
            }

            _presetsMenuItem.DropDownItems.Clear();
            if (presetNames.Count == 0)
            {
                _presetsMenuItem.Enabled = false;
            }
            else
            {
                _presetsMenuItem.Enabled = true;
                foreach (string name in presetNames)
                {
                    string capturedName = name;
                    var mi = new Forms.ToolStripMenuItem(capturedName);
                    mi.Click += (_, _) => PresetApplyRequested?.Invoke(capturedName);
                    _presetsMenuItem.DropDownItems.Add(mi);
                }
            }
        }
        catch
        {
        }
    }

    private void OnLanguageChanged()
    {
        if (_disposed)
        {
            return;
        }

        ApplyTrayTexts();
    }

    private void ApplyTrayTexts()
    {
        try
        {
            LocalizationService loc = LocalizationService.Instance;
            _notifyIcon.Icon = _isRouting ? _activeIcon : _idleIcon;
            _openMenuItem.Text = loc["tray.openApp"];
            _toggleRoutingMenuItem.Text = _isRouting ? loc["tray.stopRouting"] : loc["tray.startRouting"];
            _outputsMenuItem.Text = loc["tray.outputs"];
            _presetsMenuItem.Text = loc["tray.presets"];
            _exitMenuItem.Text = loc["tray.exit"];

            string status = string.IsNullOrWhiteSpace(_lastStatusText)
                ? loc["status.idleShort"]
                : _lastStatusText;
            string tooltip = $"SoundOS – {status}";
            _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (COMException) { }
        catch (Exception) { }
    }

    public void ShowMinimizedTip()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.ShowBalloonTip(
                1800,
                "SoundOS",
                LocalizationService.Instance["tray.minimizedTip"],
                Forms.ToolTipIcon.None);
        }
        catch { }
    }

    private void OnTrayMouseClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            MiniPanelRequested?.Invoke();
        }
    }

    private static Icon CreateAppIcon(bool isActive)
    {
        Icon? baseIcon = LoadEmbeddedAppIcon();
        if (baseIcon is not null)
        {
            if (!isActive)
            {
                return baseIcon;
            }

            try
            {
                using (baseIcon)
                using (var bitmap = new Bitmap(32, 32))
                using (Graphics g = Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.Clear(Color.Transparent);
                    g.DrawIcon(baseIcon, new Rectangle(0, 0, 32, 32));

                    using var haloBrush = new SolidBrush(Color.FromArgb(240, 15, 23, 42));
                    using var dotBrush = new SolidBrush(Color.FromArgb(255, 16, 185, 129));
                    g.FillEllipse(haloBrush, 19, 19, 12, 12);
                    g.FillEllipse(dotBrush, 21, 21, 8, 8);

                    IntPtr hIcon = bitmap.GetHicon();
                    try
                    {
                        using Icon temp = Icon.FromHandle(hIcon);
                        return (Icon)temp.Clone();
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                Icon? fallback = LoadEmbeddedAppIcon();
                if (fallback is not null)
                {
                    return fallback;
                }
            }
        }

        using var fallbackBitmap = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(fallbackBitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color bgColor = Color.FromArgb(255, 24, 28, 38);
            Color accentColor = isActive
                ? Color.FromArgb(255, 16, 185, 129)
                : Color.FromArgb(255, 59, 130, 246);

            using var bgBrush = new SolidBrush(bgColor);
            using var borderPen = new Pen(accentColor, 2.2f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(borderPen, 2, 2, 28, 28);
        }

        IntPtr hFallback = fallbackBitmap.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hFallback);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hFallback);
        }
    }

    private static Icon? LoadEmbeddedAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/SoundOS;component/Assets/SoundOS.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream, new Size(32, 32));
            }
        }
        catch { }

        try
        {
            string? processPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(processPath))
            {
                return Icon.ExtractAssociatedIcon(processPath);
            }
        }
        catch { }

        return null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;

        try { _notifyIcon.Visible = false; } catch { }
        try { _notifyIcon.ContextMenuStrip?.Dispose(); } catch { }
        try { _notifyIcon.Dispose(); } catch { }
        try { _idleIcon.Dispose(); } catch { }
        try { _activeIcon.Dispose(); } catch { }
    }
}
