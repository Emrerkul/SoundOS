using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;

namespace MultiAudioRouter.Localization;

/// <summary>
/// Ultra-lightweight lazy-loading localization service.
/// Keeps at most two tiny FrozenDictionaries in memory: English fallback + active language (if non-English).
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    private const string ResourcePrefix = "SoundOS.Locales.";
    private static readonly Assembly ResourceAssembly = typeof(LocalizationService).Assembly;

    private readonly object _syncLock = new();
    private FrozenDictionary<string, string> _fallback = FrozenDictionary<string, string>.Empty;
    private FrozenDictionary<string, string>? _active;
    private LanguageInfo _currentLanguage = LanguageManifest.Default;
    private volatile bool _initialized;

    public static LocalizationService Instance { get; } = new();

    private LocalizationService()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event Action? LanguageChanged;

    public LanguageInfo CurrentLanguage => _currentLanguage;

    public System.Windows.FlowDirection CurrentFlowDirection =>
        _currentLanguage.IsRtl
            ? System.Windows.FlowDirection.RightToLeft
            : System.Windows.FlowDirection.LeftToRight;

    /// <summary>
    /// Indexer for direct XAML binding: {Binding Source={x:Static loc:LocalizationService.Instance}, Path=[key]}.
    /// </summary>
    public string this[string key] => Get(key);

    public void Initialize(string? preferredCode)
    {
        lock (_syncLock)
        {
            if (!_initialized)
            {
                _fallback = LoadLocaleDictionary("en") ?? FrozenDictionary<string, string>.Empty;
                _initialized = true;
            }
        }

        string resolved = !string.IsNullOrWhiteSpace(preferredCode) && LanguageManifest.TryGetByCode(preferredCode, out LanguageInfo matched)
            ? matched.Code
            : DetectSystemLanguage();

        SetLanguage(resolved, notifyEvenIfSame: false);
    }

    public void SetLanguage(string code, bool notifyEvenIfSame = false)
    {
        if (!LanguageManifest.TryGetByCode(code, out LanguageInfo target))
        {
            target = LanguageManifest.Default;
        }

        bool changed;
        lock (_syncLock)
        {
            if (!_initialized)
            {
                _fallback = LoadLocaleDictionary("en") ?? FrozenDictionary<string, string>.Empty;
                _initialized = true;
            }

            changed = !string.Equals(_currentLanguage.Code, target.Code, StringComparison.OrdinalIgnoreCase);
            if (!changed && !notifyEvenIfSame)
            {
                return;
            }

            if (string.Equals(target.Code, "en", StringComparison.OrdinalIgnoreCase))
            {
                // Discard previous non-English dictionary immediately.
                _active = null;
            }
            else
            {
                _active = LoadLocaleDictionary(target.Code);
            }

            _currentLanguage = target;
        }

        // Single batched WPF binding refresh for all indexer bindings + direction + ViewModel subscribers.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentFlowDirection)));
        LanguageChanged?.Invoke();
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        if (!_initialized)
        {
            lock (_syncLock)
            {
                if (!_initialized)
                {
                    _fallback = LoadLocaleDictionary("en") ?? FrozenDictionary<string, string>.Empty;
                    _initialized = true;
                }
            }
        }

        FrozenDictionary<string, string>? active = _active;
        if (active is not null && active.TryGetValue(key, out string? localized) && !string.IsNullOrEmpty(localized))
        {
            return localized;
        }

        if (_fallback.TryGetValue(key, out string? fallback) && !string.IsNullOrEmpty(fallback))
        {
            return fallback;
        }

        return key;
    }

    public string Format(string key, params object[] args)
    {
        string template = Get(key);
        if (args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public static string DetectSystemLanguage()
    {
        CultureInfo ui = CultureInfo.CurrentUICulture;
        string name = ui.Name;
        string twoLetter = ui.TwoLetterISOLanguageName;

        // 1. Explicit regional mappings first.
        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("zh-MO", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Hant", StringComparison.OrdinalIgnoreCase))
            {
                return "zh-TW";
            }

            return "zh-CN";
        }

        if (name.StartsWith("pt", StringComparison.OrdinalIgnoreCase))
        {
            return name.Equals("pt-PT", StringComparison.OrdinalIgnoreCase) ? "pt-PT" : "pt-BR";
        }

        if (twoLetter.Equals("tl", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("fil", StringComparison.OrdinalIgnoreCase))
        {
            return "fil";
        }

        if (twoLetter.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            twoLetter.Equals("nb", StringComparison.OrdinalIgnoreCase) ||
            twoLetter.Equals("nn", StringComparison.OrdinalIgnoreCase))
        {
            return "nb";
        }

        // 2. Exact match on full culture name.
        if (LanguageManifest.TryGetByCode(name, out LanguageInfo exact))
        {
            return exact.Code;
        }

        // 3. Fallback to two-letter ISO code.
        if (LanguageManifest.TryGetByCode(twoLetter, out LanguageInfo isoMatch))
        {
            return isoMatch.Code;
        }

        return "en";
    }

    private static FrozenDictionary<string, string>? LoadLocaleDictionary(string code)
    {
        string resourceName = $"{ResourcePrefix}{code}.json";
        using Stream? stream = ResourceAssembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        return parsed is null
            ? null
            : parsed.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
