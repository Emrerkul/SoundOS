namespace MultiAudioRouter.Localization;

public sealed record LanguageInfo(
    string Code,
    string ShortCode,
    string NativeName,
    string EnglishName,
    bool IsRtl = false);

/// <summary>
/// Compact static manifest of all 40 supported languages.
/// Allows instant language picker rendering and search without loading any locale JSON files.
/// </summary>
public static class LanguageManifest
{
    public static readonly LanguageInfo[] All =
    [
        new("en", "EN", "English", "English"),
        new("tr", "TR", "Türkçe", "Turkish"),
        new("zh-CN", "ZH-CN", "简体中文", "Chinese (Simplified)"),
        new("zh-TW", "ZH-TW", "繁體中文", "Chinese (Traditional)"),
        new("es", "ES", "Español", "Spanish"),
        new("hi", "HI", "हिन्दी", "Hindi"),
        new("ar", "AR", "العربية", "Arabic", IsRtl: true),
        new("pt-BR", "PT-BR", "Português (Brasil)", "Portuguese (Brazil)"),
        new("pt-PT", "PT-PT", "Português (Portugal)", "Portuguese (Portugal)"),
        new("bn", "BN", "বাংলা", "Bengali"),
        new("ru", "RU", "Русский", "Russian"),
        new("ja", "JA", "日本語", "Japanese"),
        new("de", "DE", "Deutsch", "German"),
        new("fr", "FR", "Français", "French"),
        new("ko", "KO", "한국어", "Korean"),
        new("it", "IT", "Italiano", "Italian"),
        new("id", "ID", "Bahasa Indonesia", "Indonesian"),
        new("vi", "VI", "Tiếng Việt", "Vietnamese"),
        new("pl", "PL", "Polski", "Polish"),
        new("uk", "UK", "Українська", "Ukrainian"),
        new("nl", "NL", "Nederlands", "Dutch"),
        new("th", "TH", "ไทย", "Thai"),
        new("fa", "FA", "فارسی", "Persian (Farsi)", IsRtl: true),
        new("ur", "UR", "اردو", "Urdu", IsRtl: true),
        new("ms", "MS", "Bahasa Melayu", "Malay"),
        new("fil", "FIL", "Filipino", "Filipino (Tagalog)"),
        new("sv", "SV", "Svenska", "Swedish"),
        new("nb", "NB", "Norsk (Bokmål)", "Norwegian (Bokmål)"),
        new("da", "DA", "Dansk", "Danish"),
        new("fi", "FI", "Suomi", "Finnish"),
        new("cs", "CS", "Čeština", "Czech"),
        new("sk", "SK", "Slovenčina", "Slovak"),
        new("hu", "HU", "Magyar", "Hungarian"),
        new("ro", "RO", "Română", "Romanian"),
        new("el", "EL", "Ελληνικά", "Greek"),
        new("bg", "BG", "Български", "Bulgarian"),
        new("hr", "HR", "Hrvatski", "Croatian"),
        new("sr", "SR", "Српски", "Serbian"),
        new("he", "HE", "עברית", "Hebrew", IsRtl: true),
        new("az", "AZ", "Azərbaycan dili", "Azerbaijani")
    ];

    public static LanguageInfo Default => All[0];

    public static bool TryGetByCode(string? code, out LanguageInfo info)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            foreach (LanguageInfo item in All)
            {
                if (string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    info = item;
                    return true;
                }
            }
        }

        info = Default;
        return false;
    }
}
