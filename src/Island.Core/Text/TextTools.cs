using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace Island.Core.Text;

/// <summary>Преобразование текста для командной строки.</summary>
/// <param name="Keys">Слова, по которым инструмент находится: «base64», «верхний регистр».</param>
public sealed record TextTool(string Id, string Title, string[] Keys);

/// <summary>
/// Инструменты над текстом из буфера или набранным прямо в строке: регистр, Base64, URL,
/// хеши, транслит, подсчёт знаков, сортировка строк, красивый JSON.
/// «sha256» берёт текст из буфера, «sha256 привет» — то, что написано после команды.
/// </summary>
public static class TextTools
{
    private static readonly JsonDocumentOptions JsonReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        // Кириллица остаётся буквами, а не \uXXXX.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static readonly IReadOnlyList<TextTool> All =
    [
        new("upper", "ВЕРХНИЙ РЕГИСТР", ["верхний регистр", "заглавными", "капсом", "upper", "uppercase"]),
        new("lower", "нижний регистр", ["нижний регистр", "строчными", "lower", "lowercase"]),
        new("title", "Каждое Слово С Большой", ["с большой буквы", "каждое слово", "title case", "capitalize"]),
        new("count", "Сколько знаков и слов", ["сколько символов", "сколько знаков", "сколько слов", "символов", "знаков", "счетчик", "count", "length", "длина"]),
        new("translit", "Транслит: кириллица → латиница", ["транслит", "translit"]),
        new("base64", "Base64: закодировать", ["base64", "в base64", "base64 encode"]),
        new("unbase64", "Base64: раскодировать", ["из base64", "base64 decode", "unbase64"]),
        new("urlencode", "URL: закодировать", ["url encode", "urlencode", "закодировать url"]),
        new("urldecode", "URL: раскодировать", ["url decode", "urldecode", "раскодировать url"]),
        new("md5", "MD5", ["md5"]),
        new("sha1", "SHA-1", ["sha1", "sha-1"]),
        new("sha256", "SHA-256", ["sha256", "sha-256", "хеш", "hash"]),
        new("sort", "Отсортировать строки", ["сортировать строки", "отсортировать", "sort lines", "sort"]),
        new("unique", "Убрать повторы строк", ["убрать повторы", "убрать дубли", "уникальные строки", "unique", "dedupe"]),
        new("reverse", "Перевернуть текст", ["перевернуть", "задом наперед", "reverse"]),
        new("json", "JSON: отформатировать", ["json", "форматировать json", "pretty json"]),
        new("minjson", "JSON: сжать в одну строку", ["сжать json", "minify json", "json minify"])
    ];

    // Ключи каждого инструмента отсортированы по убыванию длины один раз при старте — без LINQ на каждом нажатии.
    private static readonly (TextTool Tool, string[] SortedKeys)[] SortedTools =
        [.. All.Select(tool => (tool, tool.Keys.OrderByDescending(key => key.Length).ToArray()))];

    /// <summary>
    /// Инструменты под запрос. Запрос — начало названия («upp», «sha») либо название и текст
    /// после него («md5 привет»): тогда <c>Argument</c> — этот текст.
    /// </summary>
    public static IReadOnlyList<(TextTool Tool, string? Argument)> Match(string query)
    {
        var text = query.Trim().Replace('ё', 'е');
        var found = new List<(TextTool, string?)>();
        if (text.Length < 3)
            return found;

        for (var i = 0; i < SortedTools.Length; i++)
        {
            var (tool, keys) = SortedTools[i];
            // Сначала самые длинные ключи: «base64 decode» не должен разобраться как «base64» с текстом «decode».
            for (var k = 0; k < keys.Length; k++)
            {
                var key = keys[k];
                if (text.Length > key.Length && text[key.Length] == ' ' && text.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    if (HasLongerMatch(text, i, key.Length))
                        break;

                    var argument = text[(key.Length + 1)..].Trim();
                    found.Add((tool, argument.Length > 0 ? argument : null));
                    break;
                }

                if (key.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add((tool, null));
                    break;
                }
            }
        }

        return found;
    }

    private static bool HasLongerMatch(string text, int currentIndex, int keyLength)
    {
        for (var i = 0; i < SortedTools.Length; i++)
        {
            if (i == currentIndex)
                continue;

            var keys = SortedTools[i].SortedKeys;
            for (var k = 0; k < keys.Length; k++)
            {
                var longer = keys[k];
                if (longer.Length <= keyLength)
                    break;

                // Проверяем границу слова: «base64 decoder» не должен перекрываться ключом «base64 decode».
                if (text.StartsWith(longer, StringComparison.OrdinalIgnoreCase)
                    && (text.Length == longer.Length || text[longer.Length] == ' '))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Результат преобразования. null — к этому тексту инструмент неприменим (не Base64, не JSON).</summary>
    public static string? Apply(string id, string text)
    {
        try
        {
            return id switch
            {
                "upper" => text.ToUpper(System.Globalization.CultureInfo.CurrentCulture),
                "lower" => text.ToLower(System.Globalization.CultureInfo.CurrentCulture),
                "title" => TitleCase(text),
                "count" => Count(text),
                "translit" => Translit(text),
                "base64" => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
                "unbase64" => Encoding.UTF8.GetString(Convert.FromBase64String(text.Trim())),
                "urlencode" => Uri.EscapeDataString(text),
                "urldecode" => Uri.UnescapeDataString(text.Replace('+', ' ')),
                "md5" => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text))),
                "sha1" => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text))),
                "sha256" => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
                "sort" => string.Join(Environment.NewLine, Lines(text).OrderBy(line => line, StringComparer.CurrentCultureIgnoreCase)),
                "unique" => string.Join(Environment.NewLine, Lines(text).Distinct()),
                "reverse" => Reverse(text),
                "json" => Json(text, indented: true),
                "minjson" => Json(text, indented: false),
                _ => null
            };
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    private static string TitleCase(string text)
    {
        var result = new StringBuilder(text.Length);
        var start = true;
        foreach (var character in text)
        {
            result.Append(start ? char.ToUpper(character, System.Globalization.CultureInfo.CurrentCulture) : char.ToLower(character, System.Globalization.CultureInfo.CurrentCulture));
            start = !char.IsLetterOrDigit(character) && character != '\'' && character != '’';
        }

        return result.ToString();
    }

    private static string Count(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var lines = text.Length == 0 ? 0 : Lines(text).Length;
        var solid = text.Count(character => !char.IsWhiteSpace(character));
        return $"Знаков: {text.Length} · без пробелов: {solid} · слов: {words} · строк: {lines}";
    }

    private static string Reverse(string text)
    {
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        var parts = new List<string>();
        while (elements.MoveNext())
            parts.Add(elements.GetTextElement());
        parts.Reverse();
        return string.Concat(parts);
    }

    private static string Json(string text, bool indented)
    {
        using var document = JsonDocument.Parse(text, JsonReadOptions);
        return JsonSerializer.Serialize(document.RootElement, indented ? PrettyJsonOptions : CompactJsonOptions);
    }

    private static readonly Dictionary<char, string> Latin = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "yo", ['ж'] = "zh", ['з'] = "z", ['и'] = "i",
        ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t",
        ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "",
        ['э'] = "e", ['ю'] = "yu", ['я'] = "ya"
    };

    /// <summary>Кириллица латиницей: «Привет, мир» → «Privet, mir».</summary>
    public static string Translit(string text)
    {
        var result = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (!Latin.TryGetValue(char.ToLowerInvariant(character), out var latin))
            {
                result.Append(character);
                continue;
            }

            if (!char.IsUpper(character) || latin.Length == 0)
            {
                result.Append(latin);
                continue;
            }

            // «Щука» → «Shchuka», но «ЩУКА» → «SHCHUKA».
            var shout = i + 1 < text.Length ? char.IsUpper(text[i + 1]) : i > 0 && char.IsUpper(text[i - 1]);
            result.Append(shout ? latin.ToUpperInvariant() : char.ToUpperInvariant(latin[0]) + latin[1..]);
        }

        return result.ToString();
    }
}

/// <summary>
/// Текст, набранный не в той раскладке: «ghbdtn» → «привет», «руддщ» → «hello».
/// Направление выбирается по тому, каких букв в тексте больше.
/// </summary>
public static class LayoutSwitch
{
    private const string English = "`qwertyuiop[]asdfghjkl;'zxcvbnm,./~QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>?@#$^&";
    private const string Russian = "ёйцукенгшщзхъфывапролджэячсмитьбю.ЁЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮ,\"№;:?";

    public static string Swap(string text)
    {
        var latin = text.Count(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z');
        var cyrillic = text.Count(character => character is >= 'а' and <= 'я' or >= 'А' and <= 'Я' or 'ё' or 'Ё');
        return Swap(text, toRussian: latin >= cyrillic);
    }

    public static string Swap(string text, bool toRussian)
    {
        var from = toRussian ? English : Russian;
        var to = toRussian ? Russian : English;
        var result = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            var index = from.IndexOf(character);
            result.Append(index >= 0 ? to[index] : character);
        }

        return result.ToString();
    }
}

/// <summary>Ссылка, которую открывает командная строка: поиск на сайте или сам адрес.</summary>
public sealed record WebLink(string Title, string Subtitle, string Url);

/// <summary>
/// Поиск на конкретном сайте по короткому слову («yt lofi», «вики остров», «карты кафе»)
/// и открытие адреса, набранного целиком («github.com/dotnet»).
/// </summary>
public static partial class WebShortcuts
{
    private static readonly (string[] Keys, string Name, string Url)[] Sites =
    [
        (["g", "гугл", "google"], "Google", "https://www.google.com/search?q="),
        (["ya", "яндекс", "yandex"], "Яндекс", "https://yandex.ru/search/?text="),
        (["yt", "ют", "ютуб", "youtube"], "YouTube", "https://www.youtube.com/results?search_query="),
        (["wiki", "вики", "википедия"], "Википедия", "https://ru.wikipedia.org/w/index.php?search="),
        (["maps", "карты", "карта"], "Яндекс Карты", "https://yandex.ru/maps/?text="),
        (["img", "картинки", "фото"], "Картинки Google", "https://www.google.com/search?tbm=isch&q="),
        (["gh", "github", "гитхаб"], "GitHub", "https://github.com/search?q="),
        (["stackoverflow"], "Stack Overflow", "https://stackoverflow.com/search?q="),
        (["nuget"], "NuGet", "https://www.nuget.org/packages?q="),
        (["npm"], "npm", "https://www.npmjs.com/search?q=")
    ];

    private static readonly HashSet<string> FileEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "png", "jpg", "jpeg", "gif", "svg", "webp",
        "zip", "rar", "7z", "exe", "msi", "dll",
        "cs", "csproj", "sln", "slnx", "py", "js", "jsx", "ts", "tsx", "rs", "go", "sql",
        "json", "xml", "yaml", "yml", "toml", "html", "css", "log", "ini", "cfg", "env",
        "mp3", "mp4", "mkv", "avi", "wav", "csv", "bat", "ps", "ps1", "sh", "psd"
    };

    public static WebLink? Find(string input)
    {
        var text = input.Trim();
        if (text.Length < 3)
            return null;

        var space = text.IndexOf(' ');
        if (space > 0 && space < text.Length - 1)
        {
            var head = text[..space];
            var query = text[(space + 1)..].Trim();
            foreach (var (keys, name, url) in Sites)
            {
                if (keys.Any(key => key.Equals(head, StringComparison.OrdinalIgnoreCase)))
                    return new WebLink($"{name}: «{(query.Length > 40 ? query[..40] + "…" : query)}»", "Поиск на сайте — откроется браузер", url + Uri.EscapeDataString(query));
            }

            return null;
        }

        if (space >= 0)
            return null;

        var isLocal = LocalhostAddress().IsMatch(text) || IsValidIpv4Address(text);
        if (!isLocal && !Address().IsMatch(text))
            return null;

        // «отчёт.pdf», «readme.md» и «Island.slnx» — имена файлов, а не сайты.
        var hasScheme = text.Contains("://", StringComparison.Ordinal);
        var plain = !hasScheme && !text.Contains('/') && !isLocal;
        var dot = text.LastIndexOf('.');
        if (plain && dot >= 0 && FileEndings.Contains(text[(dot + 1)..]))
            return null;

        var address = hasScheme ? text : (isLocal ? "http://" : "https://") + text;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? new WebLink("Открыть " + uri.Host, uri.AbsoluteUri, uri.AbsoluteUri)
            : null;
    }

    private static bool IsValidIpv4Address(string text)
    {
        var match = Ipv4Address().Match(text);
        if (!match.Success)
            return false;

        for (var i = 1; i <= 4; i++)
        {
            if (!int.TryParse(match.Groups[i].Value, out var octet) || octet > 255)
                return false;
        }

        return true;
    }

    [GeneratedRegex(@"^(?:https?://)?(?:[a-zа-яё0-9-]+\.)+[a-zа-яё]{2,12}(?::\d{1,5})?(?:[/?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex(@"^(?:https?://)?localhost(?::\d{1,5})(?:[/?#]\S*)?$|^https?://localhost(?:[/?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LocalhostAddress();

    [GeneratedRegex(@"^(?:https?://)?(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?::\d{1,5})?(?:[/?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Ipv4Address();
}

/// <summary>«Чистый текст»: то, что остаётся от скопированного фрагмента без оформления и мусора.</summary>
public static partial class PlainText
{
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                // Невидимые символы, которые тащатся из веб-страниц и мессенджеров.
                case '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF' or '\u00AD':
                    break;
                case '\u00A0' or '\u2007' or '\u202F' or '\u2009':
                    builder.Append(' ');
                    break;
                case '\t':
                    builder.Append("    ");
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        var lines = builder.ToString().ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd());
        var joined = string.Join("\n", lines);
        joined = BlankRuns().Replace(joined, "\n\n");
        return joined.Trim('\n').Replace("\n", Environment.NewLine);
    }

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRuns();
}
