using System.Net.Http;
using System.Text;
using System.Text.Json;
using Island.Platform.Network;

namespace Island.Platform.Translate;

/// <param name="From">Язык исходного текста, двухбуквенный код.</param>
public sealed record Translation(string Source, string Text, string From, string To);

/// <summary>
/// Перевод текста без ключей. Основной путь — общедоступная точка Google Translate
/// (сама определяет язык), запасной — MyMemory. Текст уходит на эти сервисы, поэтому
/// перевод запускается только по явному действию пользователя.
/// </summary>
public sealed class Translator
{
    public const int MaxLength = 4500;
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    public static readonly (string Code, string Name)[] Languages =
    [
        ("ru", "Русский"), ("en", "Английский"), ("de", "Немецкий"), ("fr", "Французский"),
        ("es", "Испанский"), ("it", "Итальянский"), ("uk", "Украинский"), ("tr", "Турецкий"),
        ("zh-CN", "Китайский"), ("ja", "Японский")
    ];

    public static string LanguageName(string code)
    {
        foreach (var (key, name) in Languages)
        {
            if (key.Equals(code, StringComparison.OrdinalIgnoreCase) || key.Split('-')[0].Equals(code, StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return code.ToUpperInvariant();
    }

    /// <summary>
    /// Переводит на язык <paramref name="to"/>. Если текст уже на нём, переводит на
    /// <paramref name="alternative"/> — так одна кнопка работает в обе стороны.
    /// </summary>
    public async Task<Translation?> TranslateAsync(string text, string to, string alternative, CancellationToken cancel = default)
    {
        text = text.Trim();
        if (text.Length == 0)
            return null;
        if (text.Length > MaxLength)
            text = text[..MaxLength];

        try
        {
            var first = await GoogleAsync(text, to, cancel);
            if (first is not null && SameLanguage(first.From, to) && !SameLanguage(alternative, to))
                first = await GoogleAsync(text, alternative, cancel) ?? first;
            if (first is not null)
                return first;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
        }

        return await MyMemoryAsync(text, to, alternative, cancel);
    }

    private static async Task<Translation?> GoogleAsync(string text, string to, CancellationToken cancel)
    {
        var url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={Uri.EscapeDataString(to)}&dt=t";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("q", text)])
        };

        var (status, body) = await PlatformHttp.SendStatusLimitedAsync(request, MaxResponseBytes, Timeout, cancel, allowHttp: false);
        if ((int)status is < 200 or >= 300 || body.Length == 0)
            return null;

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array)
            return null;

        var result = new StringBuilder();
        foreach (var segment in root[0].EnumerateArray())
        {
            if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0 && segment[0].ValueKind == JsonValueKind.String)
                result.Append(segment[0].GetString());
        }

        var from = root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String ? root[2].GetString() ?? "" : "";
        return result.Length == 0 ? null : new Translation(text, result.ToString().Trim(), from, to);
    }

    /// <summary>Запасной сервис MyMemory: определяем язык по алфавиту и проверяем responseStatus == 200.</summary>
    private static async Task<Translation?> MyMemoryAsync(string text, string to, string alternative, CancellationToken cancel)
    {
        try
        {
            var from = DetectLanguage(text);
            if (SameLanguage(from, to))
                to = alternative;
            if (SameLanguage(from, to))
                return null;

            var query = text.Length > 480 ? text[..480] : text;
            var url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(query)}&langpair={Uri.EscapeDataString(from)}|{Uri.EscapeDataString(to)}";
            var json = await PlatformHttp.GetStringLimitedAsync(url, MaxResponseBytes, Timeout, cancel, allowHttp: false);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (!IsStatus200(root))
                return null;
            if (root.TryGetProperty("quotaFinished", out var quota) && quota.ValueKind == JsonValueKind.True)
                return null;
            if (!root.TryGetProperty("responseData", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("translatedText", out var textNode)
                || textNode.ValueKind != JsonValueKind.String)
                return null;

            var translated = textNode.GetString();
            return string.IsNullOrWhiteSpace(translated) ? null : new Translation(text, translated.Trim(), from, to);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            return null;
        }
    }

    private static bool IsStatus200(JsonElement root)
    {
        if (!root.TryGetProperty("responseStatus", out var status))
            return false;

        return status.ValueKind switch
        {
            JsonValueKind.Number => status.TryGetInt32(out var code) && code == 200,
            JsonValueKind.String => status.GetString() == "200",
            _ => false
        };
    }

    private static string DetectLanguage(string text)
    {
        var hasCyrillic = false;
        var hasUkrainian = false;
        var hasCjk = false;
        var hasKana = false;
        var hasTurkish = false;
        var hasGerman = false;
        var hasSpanish = false;
        var hasFrench = false;

        foreach (var ch in text)
        {
            if (ch is (>= '\u3040' and <= '\u309F') or (>= '\u30A0' and <= '\u30FF'))
                hasKana = true;
            else if (ch is >= '\u4E00' and <= '\u9FFF')
                hasCjk = true;
            else if (ch is 'є' or 'Є' or 'і' or 'І' or 'ї' or 'Ї' or 'ґ' or 'Ґ')
                hasUkrainian = true;
            else if (ch is (>= 'А' and <= 'я') or 'ё' or 'Ё')
                hasCyrillic = true;
            else if (ch is 'ğ' or 'Ğ' or 'ş' or 'Ş' or 'ı' or 'İ')
                hasTurkish = true;
            else if (ch is 'ß' or 'ä' or 'Ä' or 'ö' or 'Ö' or 'ü' or 'Ü')
                hasGerman = true;
            else if (ch is 'ñ' or 'Ñ' or '¿' or '¡')
                hasSpanish = true;
            else if (ch is 'ç' or 'Ç' or 'œ' or 'Œ' or 'ê' or 'Ê' or 'è' or 'È' or 'é' or 'É' or 'à' or 'À' or 'ù' or 'Ù')
                hasFrench = true;
        }

        if (hasKana)
            return "ja";
        if (hasCjk)
            return "zh-CN";
        if (hasUkrainian)
            return "uk";
        if (hasCyrillic)
            return "ru";
        if (hasTurkish)
            return "tr";
        if (hasSpanish)
            return "es";
        if (hasGerman)
            return "de";
        if (hasFrench)
            return "fr";
        return "en";
    }

    private static bool SameLanguage(string left, string right)
    {
        return left.Split('-')[0].Equals(right.Split('-')[0], StringComparison.OrdinalIgnoreCase);
    }
}
