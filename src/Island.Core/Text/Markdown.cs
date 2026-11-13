using System.Text;
using System.Text.RegularExpressions;

namespace Island.Core.Text;

public enum MdBlockKind
{
    Paragraph,
    Heading,
    Code,
    ListItem,
    Quote,
    Rule,
    Table
}

/// <summary>Кусок строки с одним набором начертаний.</summary>
public readonly record struct MdInline(string Text, bool Bold = false, bool Italic = false, bool Code = false, bool Strike = false, string? Link = null);

/// <summary>Блок ответа модели: абзац, заголовок, код, пункт списка, цитата, линия или таблица.</summary>
public sealed record MdBlock(MdBlockKind Kind)
{
    public IReadOnlyList<MdInline> Inlines { get; init; } = [];

    /// <summary>Уровень заголовка либо глубина вложенности пункта списка.</summary>
    public int Level { get; init; }

    /// <summary>Маркер пункта: «•» или «3.».</summary>
    public string Marker { get; init; } = "";

    /// <summary>Текст блока кода как есть.</summary>
    public string Code { get; init; } = "";

    public string Language { get; init; } = "";

    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = [];
}

/// <summary>
/// Небольшой разбор Markdown под ответы чата. Он терпим к незакрытым блокам,
/// потому что текст приходит потоком и перечитывается на каждом обновлении.
/// </summary>
public static partial class Markdown
{
    public static IReadOnlyList<MdBlock> Parse(string? text)
    {
        var blocks = new List<MdBlock>();
        if (string.IsNullOrEmpty(text))
            return blocks;

        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var paragraph = new StringBuilder();

        void Flush()
        {
            if (paragraph.Length == 0)
                return;
            blocks.Add(new MdBlock(MdBlockKind.Paragraph) { Inlines = ParseInline(paragraph.ToString().Trim()) });
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                var language = trimmed[3..].Trim();
                var code = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Append(lines[i]).Append('\n');
                    i++;
                }

                blocks.Add(new MdBlock(MdBlockKind.Code) { Code = code.ToString().TrimEnd('\n'), Language = language });
                continue;
            }

            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }

            var heading = Heading().Match(trimmed);
            if (heading.Success)
            {
                Flush();
                blocks.Add(new MdBlock(MdBlockKind.Heading) { Level = heading.Groups[1].Length, Inlines = ParseInline(heading.Groups[2].Value.Trim()) });
                continue;
            }

            if (Rule().IsMatch(trimmed))
            {
                Flush();
                blocks.Add(new MdBlock(MdBlockKind.Rule));
                continue;
            }

            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableDivider().IsMatch(lines[i + 1].Trim()))
            {
                Flush();
                var rows = new List<IReadOnlyList<string>> { Cells(trimmed) };
                i += 2;
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    rows.Add(Cells(lines[i].Trim()));
                    i++;
                }

                i--;
                blocks.Add(new MdBlock(MdBlockKind.Table) { Rows = rows });
                continue;
            }

            var item = ListItem().Match(line);
            if (item.Success)
            {
                Flush();
                var marker = item.Groups[2].Value;
                blocks.Add(new MdBlock(MdBlockKind.ListItem)
                {
                    Level = item.Groups[1].Length / 2,
                    Marker = marker is "-" or "*" or "+" ? "•" : marker,
                    Inlines = ParseInline(item.Groups[3].Value.Trim())
                });
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                Flush();
                blocks.Add(new MdBlock(MdBlockKind.Quote) { Inlines = ParseInline(trimmed.TrimStart('>', ' ')) });
                continue;
            }

            if (paragraph.Length > 0)
                paragraph.Append('\n');
            paragraph.Append(trimmed);
        }

        Flush();
        return blocks;
    }

    /// <summary>Разбирает **жирный**, *курсив*, `код`, ~~зачёркнутый~~, [ссылки](url) и голые адреса.</summary>
    public static IReadOnlyList<MdInline> ParseInline(string text)
    {
        var result = new List<MdInline>();
        var buffer = new StringBuilder();
        var bold = false;
        var italic = false;
        var strike = false;

        void Flush()
        {
            if (buffer.Length == 0)
                return;
            result.Add(new MdInline(buffer.ToString(), bold, italic, false, strike));
            buffer.Clear();
        }

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '\\' && i + 1 < text.Length && "*_`~[]()#>-".Contains(text[i + 1]))
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    result.Add(new MdInline(text[(i + 1)..end], bold, italic, Code: true, strike));
                    i = end + 1;
                    continue;
                }
            }

            if (c == '[')
            {
                var link = Link().Match(text, i);
                if (link.Success && link.Index == i)
                {
                    Flush();
                    result.Add(new MdInline(link.Groups[1].Value, bold, italic, false, strike, link.Groups[2].Value));
                    i += link.Length;
                    continue;
                }
            }

            if (c == 'h' && (text.AsSpan(i).StartsWith("http://") || text.AsSpan(i).StartsWith("https://")))
            {
                var url = Url().Match(text, i);
                if (url.Success && url.Index == i)
                {
                    Flush();
                    var value = url.Value.TrimEnd('.', ',', ')', ';', ':', '!', '?');
                    result.Add(new MdInline(value, bold, italic, false, strike, value));
                    i += value.Length;
                    continue;
                }
            }

            if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                Flush();
                bold = !bold;
                i += 2;
                continue;
            }

            if (c == '_' && i + 1 < text.Length && text[i + 1] == '_')
            {
                Flush();
                bold = !bold;
                i += 2;
                continue;
            }

            if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                Flush();
                strike = !strike;
                i += 2;
                continue;
            }

            // Одиночная звёздочка — курсив, только если она примыкает к слову: «2 * 3» остаётся текстом.
            if (c == '*' || (c == '_' && IsBoundary(text, i)))
            {
                var opens = !italic && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]);
                var closes = italic && i > 0 && !char.IsWhiteSpace(text[i - 1]);
                if (opens || closes)
                {
                    Flush();
                    italic = !italic;
                    i++;
                    continue;
                }
            }

            buffer.Append(c);
            i++;
        }

        Flush();
        return result;
    }

    /// <summary>Текст без разметки — для заголовка чата и поиска.</summary>
    public static string Plain(string? text)
    {
        var builder = new StringBuilder();
        foreach (var block in Parse(text))
        {
            if (block.Kind == MdBlockKind.Code)
                builder.Append(block.Code);
            else
                builder.Append(string.Concat(block.Inlines.Select(inline => inline.Text)));
            builder.Append(' ');
        }

        return builder.ToString().Trim();
    }

    private static bool IsBoundary(string text, int index)
    {
        var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
        var after = index == text.Length - 1 || !char.IsLetterOrDigit(text[index + 1]);
        return before || after;
    }

    private static IReadOnlyList<string> Cells(string row)
    {
        return row.Trim('|').Split('|').Select(cell => cell.Trim()).ToList();
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(\*{3,}|-{3,}|_{3,})$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?$")]
    private static partial Regex TableDivider();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"https?://[^\s<>\]]+")]
    private static partial Regex Url();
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
                case '​' or '‌' or '‍' or '⁠' or '﻿' or '­':
                    break;
                case ' ' or ' ' or ' ' or ' ':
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
