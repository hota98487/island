using System.Globalization;

namespace Island.Core.Localization;

/// <summary>
/// Лёгкая локализация интерфейса (RU / EN) и определение региональных настроек по умолчанию
/// без внешних зависимостей.
/// </summary>
public static class Strings
{
    private static volatile string _language = "ru";

    /// <summary>Текущий язык интерфейса: «ru» или «en». При записи «auto» выбирается по языку Windows.</summary>
    public static string Language
    {
        get => _language;
        set => _language = Normalize(value);
    }

    public static bool IsEnglish => _language == "en";

    public static bool IsRussian => _language == "ru";

    /// <summary>Возвращает русскую или английскую строку согласно <see cref="Language"/>.</summary>
    public static string T(string ru, string en) => _language == "en" ? en : ru;

    /// <summary>Язык интерфейса по текущей локали Windows: «ru» для русской системы, иначе «en».</summary>
    public static string DetectSystemLanguage(CultureInfo? culture = null)
    {
        var name = (culture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName;
        return name.Equals("ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";
    }

    /// <summary>Нормализует код языка («ru», «en», «auto») к конкретному «ru» или «en».</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "ru";

        return code.Trim().ToLowerInvariant() switch
        {
            "en" => "en",
            "auto" => DetectSystemLanguage(),
            _ => "ru"
        };
    }

    /// <summary>Основная валюта (ISO 4217) по региону Windows — например «RUB», «USD», «EUR», «KZT».</summary>
    public static string DefaultCurrencyForRegion(RegionInfo? region = null)
    {
        try
        {
            var info = region ?? RegionInfo.CurrentRegion;
            var symbol = (info.ISOCurrencySymbol ?? "").Trim().ToUpperInvariant();
            if (symbol.Length == 3 && symbol.All(char.IsAsciiLetterUpper))
                return symbol;
        }
        catch (ArgumentException)
        {
            // Инвариантная или нестандартная локаль без RegionInfo.
        }

        return DetectSystemLanguage() == "ru" ? "RUB" : "USD";
    }

    /// <summary>Основной целевой язык перевода по языку системы (2-буквенный код ISO 639-1).</summary>
    public static string DefaultTranslateTargetForRegion(CultureInfo? culture = null)
    {
        var code = (culture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName.Trim().ToLowerInvariant();
        return code.Length == 2 && code.All(char.IsAsciiLetterLower) ? code : "en";
    }

    /// <summary>Запасной язык перевода, когда исходный текст уже на основном языке.</summary>
    public static string DefaultTranslateAltForRegion(CultureInfo? culture = null)
    {
        var target = DefaultTranslateTargetForRegion(culture);
        return target == "en" ? "ru" : "en";
    }
}
