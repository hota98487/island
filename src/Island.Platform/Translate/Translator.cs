using System.Net.Http;
using System.Text;
using System.Text.Json;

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

    public static readonly (string Code, string Name)[] Languages =
    [
        ("ru", "Русский"), ("en", "Английский"), ("de", "Немецкий"), ("fr", "Французский"),
        ("es", "Испанский"), ("it", "Итальянский"), ("uk", "Украинский"), ("tr", "Турецкий"),
        ("zh-CN", "Китайский"), ("ja", "Японский")
    ];

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public Translator()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Island");
    }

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
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
        {
            if (cancel.IsCancellationRequested)
                throw new OperationCanceledException(cancel);
        }

        return await MyMemoryAsync(text, to, alternative, cancel);
    }

    private async Task<Translation?> GoogleAsync(string text, string to, CancellationToken cancel)
    {
        var url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={Uri.EscapeDataString(to)}&dt=t";
        using var body = new FormUrlEncodedContent([new KeyValuePair<string, string>("q", text)]);
        using var response = await _http.PostAsync(url, body, cancel);
        if (!response.IsSuccessStatusCode)
            return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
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

    /// <summary>MyMemory язык сам не определяет: считаем текст русским, если в нём есть кириллица.</summary>
    private async Task<Translation?> MyMemoryAsync(string text, string to, string alternative, CancellationToken cancel)
    {
        try
        {
            var cyrillic = text.Any(letter => letter is >= 'А' and <= 'я' or 'ё' or 'Ё');
            var from = cyrillic ? "ru" : "en";
            if (SameLanguage(from, to))
                to = alternative;
            if (SameLanguage(from, to))
                return null;

            var query = text.Length > 480 ? text[..480] : text;
            var url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(query)}&langpair={from}|{Uri.EscapeDataString(to)}";
            using var document = JsonDocument.Parse(await _http.GetStringAsync(url, cancel));
            var translated = document.RootElement.GetProperty("responseData").GetProperty("translatedText").GetString();
            return string.IsNullOrWhiteSpace(translated) ? null : new Translation(text, translated.Trim(), from, to);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        {
            return null;
        }
    }

    private static bool SameLanguage(string left, string right)
    {
        return left.Split('-')[0].Equals(right.Split('-')[0], StringComparison.OrdinalIgnoreCase);
    }
}
