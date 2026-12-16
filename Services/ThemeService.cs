using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MultiAudioRouter.Services;

public enum AppTheme
{
    Dark,
    Light
}

/// <summary>
/// Manages dynamic Dark/Light theme switching, Windows system theme detection,
/// and live synchronization when following the OS preference.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private const string PersonalizeRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private static readonly Uri DarkThemeUri = new("pack://application:,,,/SoundOS;component/Themes/DarkTheme.xaml", UriKind.Absolute);
    private static readonly Uri LightThemeUri = new("pack://application:,,,/SoundOS;component/Themes/LightTheme.xaml", UriKind.Absolute);

    private Dispatcher? _dispatcher;
    private bool _followSystem = true;
    private bool _isSubscribed;
    private bool _disposed;

    public static ThemeService Instance { get; } = new();

    private ThemeService()
    {
    }

    public AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public bool IsDarkTheme => CurrentTheme == AppTheme.Dark;

    public bool IsLightTheme => CurrentTheme == AppTheme.Light;

    public event Action<AppTheme>? ThemeChanged;

    public void Initialize(string? preferredThemeMode, Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;

        AppTheme initialTheme;
        if (string.Equals(preferredThemeMode, "Light", StringComparison.OrdinalIgnoreCase))
        {
            _followSystem = false;
            initialTheme = AppTheme.Light;
        }
        else if (string.Equals(preferredThemeMode, "Dark", StringComparison.OrdinalIgnoreCase))
        {
            _followSystem = false;
            initialTheme = AppTheme.Dark;
        }
        else
        {
            _followSystem = true;
            initialTheme = DetectSystemTheme();
        }

        ApplyThemeDictionary(initialTheme, forceApply: true);

        if (!_isSubscribed)
        {
            try
            {
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                _isSubscribed = true;
            }
            catch
            {
                // Ignore if OS system events are unavailable.
            }
        }
    }

    public void SetTheme(AppTheme theme, bool isUserOverride = true)
    {
        if (_disposed)
        {
            return;
        }

        if (isUserOverride)
        {
            _followSystem = false;
        }

        ApplyThemeDictionary(theme, forceApply: false);
    }

    public AppTheme ToggleTheme()
    {
        AppTheme next = CurrentTheme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark;
        SetTheme(next, isUserOverride: true);
        return next;
    }

    public static AppTheme DetectSystemTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeRegistryPath);
            object? value = key?.GetValue(AppsUseLightThemeValue);
            if (value is int intVal)
            {
                return intVal != 0 ? AppTheme.Light : AppTheme.Dark;
            }
        }
        catch
        {
            // Fall back to Dark theme if the registry key is unavailable.
        }

        return AppTheme.Dark;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed || !_followSystem || e.Category != UserPreferenceCategory.General)
        {
            return;
        }

        Dispatcher? dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(() =>
            {
                if (_disposed || !_followSystem)
                {
                    return;
                }

                ApplyThemeDictionary(DetectSystemTheme(), forceApply: false);
            });
        }
        catch
        {
            // Ignore shutdown races.
        }
    }

    private void ApplyThemeDictionary(AppTheme theme, bool forceApply)
    {
        if (!forceApply && CurrentTheme == theme)
        {
            return;
        }

        System.Windows.Application? app = System.Windows.Application.Current;
        if (app is not null)
        {
            Uri targetUri = theme == AppTheme.Light ? LightThemeUri : DarkThemeUri;
            var newDictionary = new ResourceDictionary { Source = targetUri };

            var merged = app.Resources.MergedDictionaries;
            int existingIndex = -1;
            for (int i = 0; i < merged.Count; i++)
            {
                string? source = merged[i].Source?.OriginalString;
                if (source is not null &&
                    (source.EndsWith("Themes/DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                     source.EndsWith("Themes/LightTheme.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                merged[existingIndex] = newDictionary;
            }
            else
            {
                merged.Insert(0, newDictionary);
            }
        }

        bool changed = CurrentTheme != theme;
        CurrentTheme = theme;
        if (changed || forceApply)
        {
            ThemeChanged?.Invoke(theme);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_isSubscribed)
        {
            _isSubscribed = false;
            try
            {
                SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            }
            catch
            {
            }
        }
    }
}
