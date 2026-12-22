using System.Globalization;
using System.Text.RegularExpressions;

namespace Island.Core.Commands;

public enum ParsedKind
{
    Empty,
    Calculate,
    Timer,
    Reminder,
    Query,

    /// <summary>Пересчёт величины или валюты: «5 км в мили», «100 usd в rub».</summary>
    Convert,

    /// <summary>Случайный пароль («пароль 20») или идентификатор («uuid»).</summary>
    Generate,

    /// <summary>«Не спать 2 часа»: компьютер не засыпает. Без срока — пока не выключат.</summary>
    Awake
}

/// <summary>
/// Разобранная строка командной панели. <see cref="Delay"/> заполнен у таймера,
/// <see cref="Due"/> — у напоминания на конкретное время, <see cref="Text"/> — подпись,
/// результат вычисления или поисковый запрос. У пересчёта заполнен <see cref="Conversion"/>,
/// у генератора <see cref="Text"/> — «password» или «uuid», а <see cref="Number"/> — длина пароля.
/// </summary>
public readonly record struct ParsedCommand(ParsedKind Kind, double Number, TimeSpan Delay, DateTime Due, string Text, ConversionRequest? Conversion = null);

/// <summary>
/// Понимает «таймер 5 мин чай», «напомни в 18:30 позвонить», «напомни через 2 часа»,
/// арифметику вроде «(12+3)*4», «200 + 15%», «sqrt(2)^2», пересчёт «5 км в мили» и «100 usd в rub»,
/// «пароль 20», «uuid», «не спать 2 часа» и обычный поисковый запрос.
/// </summary>
public static partial class CommandParser
{
    private static readonly string[] TimerHeads = ["таймер", "timer", "т"];
    private static readonly string[] ReminderHeads = ["напомни", "напомнить", "напоминание", "remind", "reminder", "будильник", "alarm"];
    private static readonly string[] PasswordHeads = ["пароль", "password", "passwd", "pass"];
    private static readonly string[] UuidHeads = ["uuid", "guid", "гуид"];
    private static readonly string[] AwakeHeads = ["awake", "caffeine", "кофеин", "неспать"];

    public const int DefaultPasswordLength = 16;

    /// <summary>Максимальная длительность таймера (365 дней в секундах) — защита от переполнения TimeSpan.</summary>
    private const double MaxDurationSeconds = 365d * 86400;

    /// <summary>Предел вложенности скобок, функций и степеней в калькуляторе.</summary>
    private const int MaxDepth = 64;

    public static ParsedCommand Parse(string input) => Parse(input, DateTime.Now);

    public static ParsedCommand Parse(string input, DateTime now)
    {
        var text = input.Trim();
        if (text.Length == 0)
            return new ParsedCommand(ParsedKind.Empty, 0, TimeSpan.Zero, default, "");

        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var head = parts[0].ToLowerInvariant();

        if (TimerHeads.Contains(head) && parts.Length > 1 && TryDuration(parts, 1, out var delay, out var next))
            return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, Label(parts, next, "Таймер"));

        if (ReminderHeads.Contains(head) && parts.Length > 1)
        {
            var index = 1;
            if (Is(parts[index], "через", "in") && TryDuration(parts, index + 1, out delay, out next))
                return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, Label(parts, next, "Напоминание"));

            // «напомни 5 минут чай» и «remind 2 hours test» — длительность с явной единицей важнее часов «в 5».
            if (TryDuration(parts, index, out delay, out next, requireUnit: true))
                return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, Label(parts, next, "Напоминание"));

            if (TryClock(parts, index, now, out var due, out next))
                return new ParsedCommand(ParsedKind.Reminder, 0, due - now, due, Label(parts, next, "Напоминание"));

            if (TryDuration(parts, index, out delay, out next))
                return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, Label(parts, next, "Напоминание"));
        }

        // «5 мин» без слова «таймер» — тоже таймер.
        if (char.IsDigit(text[0]) && TryDuration(parts, 0, out delay, out next) && next == parts.Length && HasUnit(parts))
            return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, "Таймер");

        if (UnitConverter.TryParse(text, out var conversion))
        {
            var result = conversion.Result;
            return new ParsedCommand(ParsedKind.Convert, result, TimeSpan.Zero, default, conversion.IsCurrency ? "" : conversion.Target(result), conversion);
        }

        // «пароль» и «пароль 24» — случайный пароль, «uuid» — идентификатор.
        if (PasswordHeads.Contains(head) && parts.Length <= 2)
        {
            var length = DefaultPasswordLength;
            if (parts.Length == 1 || int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out length))
                return new ParsedCommand(ParsedKind.Generate, Math.Clamp(length, Generators.MinPassword, Generators.MaxPassword), TimeSpan.Zero, default, "password");
        }

        if (UuidHeads.Contains(head) && parts.Length == 1)
            return new ParsedCommand(ParsedKind.Generate, 0, TimeSpan.Zero, default, "uuid");

        // «не спать», «не спать 2 часа», «awake 30m».
        var awakeFrom = AwakeHeads.Contains(head) ? 1 : head == "не" && parts.Length > 1 && Is(parts[1], "спать", "засыпать", "спи") ? 2 : 0;
        if (awakeFrom > 0)
        {
            if (awakeFrom == parts.Length)
                return new ParsedCommand(ParsedKind.Awake, 0, TimeSpan.Zero, default, "");
            if (TryDuration(parts, awakeFrom, out delay, out next) && next == parts.Length)
                return new ParsedCommand(ParsedKind.Awake, 0, delay, now + delay, "");
        }

        if (LooksLikeMath(text) && TryMath(text, out var value) && double.IsFinite(value))
            return new ParsedCommand(ParsedKind.Calculate, value, TimeSpan.Zero, default, Format(value));

        return new ParsedCommand(ParsedKind.Query, 0, TimeSpan.Zero, default, text);
    }

    public static string Format(double value)
    {
        var rounded = Math.Round(value, 10);
        return rounded.ToString("0.##########", CultureInfo.CurrentCulture);
    }

    // ── Время ────────────────────────────────────────────────────────────────

    private static bool TryDuration(string[] parts, int start, out TimeSpan delay, out int next, bool requireUnit = false)
    {
        delay = TimeSpan.Zero;
        next = start;
        var found = false;
        var totalSeconds = 0d;
        while (next < parts.Length)
        {
            var token = parts[next].ToLowerInvariant();

            // «1:30» — минуты и секунды (только если не требуется явная единица: «напомни 18:30» — это время на часах).
            if (!requireUnit && !found)
            {
                var clock = ShortClock().Match(token);
                if (clock.Success
                    && int.TryParse(clock.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mins)
                    && int.TryParse(clock.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var secs))
                {
                    var shortSeconds = mins * 60d + secs;
                    if (shortSeconds <= 0 || shortSeconds > MaxDurationSeconds)
                        return false;
                    delay = TimeSpan.FromSeconds(shortSeconds);
                    next++;
                    return true;
                }
            }

            var glued = NumberUnit().Match(token);
            if (!glued.Success)
                break;

            if (!double.TryParse(glued.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
                || !double.IsFinite(amount)
                || amount < 0)
                break;

            var unit = glued.Groups[2].Value;
            var consumed = 1;
            if (unit.Length == 0 && next + 1 < parts.Length && UnitSeconds(parts[next + 1].ToLowerInvariant()) > 0)
            {
                unit = parts[next + 1].ToLowerInvariant();
                consumed = 2;
            }

            if (unit.Length == 0 && requireUnit)
                break;

            var seconds = unit.Length == 0 ? 60 : UnitSeconds(unit);
            if (seconds <= 0)
                break;

            var added = amount * seconds;
            if (!double.IsFinite(added) || totalSeconds + added > MaxDurationSeconds)
                return false;

            totalSeconds += added;
            next += consumed;
            found = true;
        }

        if (!found || totalSeconds <= 0 || totalSeconds > MaxDurationSeconds)
            return false;

        delay = TimeSpan.FromSeconds(totalSeconds);
        return true;
    }

    private static bool TryClock(string[] parts, int start, DateTime now, out DateTime due, out int next)
    {
        due = default;
        next = start;
        var dayShift = 0;
        if (next < parts.Length && Is(parts[next], "завтра", "tomorrow"))
        {
            dayShift = 1;
            next++;
        }
        else if (next < parts.Length && Is(parts[next], "послезавтра"))
        {
            dayShift = 2;
            next++;
        }
        else if (next < parts.Length && Is(parts[next], "сегодня", "today"))
        {
            next++;
        }

        if (next < parts.Length && Is(parts[next], "в", "at", "на"))
            next++;
        if (next >= parts.Length)
            return false;

        var match = Clock().Match(parts[next]);
        if (!match.Success)
            return false;

        var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        if (hour > 23 || minute > 59)
            return false;

        next++;
        due = now.Date.AddDays(dayShift).AddHours(hour).AddMinutes(minute);
        if (dayShift == 0 && due <= now)
            due = due.AddDays(1);
        return true;
    }

    private static double UnitSeconds(string unit) => unit.TrimEnd('.') switch
    {
        "с" or "сек" or "секунд" or "секунда" or "секунды" or "секунду" or "s" or "sec" or "secs" or "second" or "seconds" => 1,
        "м" or "мин" or "минут" or "минута" or "минуты" or "минуту" or "m" or "min" or "mins" or "minute" or "minutes" => 60,
        "ч" or "час" or "часа" or "часов" or "h" or "hr" or "hour" or "hours" => 3600,
        "д" or "дн" or "день" or "дня" or "дней" or "d" or "day" or "days" => 86400,
        _ => 0
    };

    private static bool HasUnit(string[] parts)
    {
        return parts.Any(part => NumberUnit().Match(part.ToLowerInvariant()) is { Success: true } match && match.Groups[2].Value.Length > 0)
               || parts.Any(part => UnitSeconds(part.ToLowerInvariant()) > 0);
    }

    private static string Label(string[] parts, int from, string fallback)
    {
        var label = from < parts.Length ? string.Join(' ', parts[from..]).Trim() : "";
        return label.Length == 0 ? fallback : char.ToUpper(label[0], CultureInfo.CurrentCulture) + label[1..];
    }

    private static bool Is(string token, params string[] words)
    {
        return words.Any(word => token.Equals(word, StringComparison.OrdinalIgnoreCase));
    }

    // ── Арифметика ───────────────────────────────────────────────────────────

    private static bool IsFunction(ReadOnlySpan<char> word) =>
        word.Equals("sqrt", StringComparison.OrdinalIgnoreCase)
        || word.Equals("sin", StringComparison.OrdinalIgnoreCase)
        || word.Equals("cos", StringComparison.OrdinalIgnoreCase)
        || word.Equals("tan", StringComparison.OrdinalIgnoreCase)
        || word.Equals("ln", StringComparison.OrdinalIgnoreCase)
        || word.Equals("log", StringComparison.OrdinalIgnoreCase)
        || word.Equals("abs", StringComparison.OrdinalIgnoreCase)
        || word.Equals("round", StringComparison.OrdinalIgnoreCase)
        || word.Equals("floor", StringComparison.OrdinalIgnoreCase)
        || word.Equals("ceil", StringComparison.OrdinalIgnoreCase)
        || word.Equals("exp", StringComparison.OrdinalIgnoreCase);

    private static bool IsConstant(ReadOnlySpan<char> word) =>
        word.Equals("pi", StringComparison.OrdinalIgnoreCase)
        || word.Equals("e", StringComparison.OrdinalIgnoreCase);

    private static bool IsMultiplyWord(ReadOnlySpan<char> word) =>
        word.Equals("x", StringComparison.OrdinalIgnoreCase)
        || word.Equals("х", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeMath(string text)
    {
        var span = text.AsSpan();
        var hasOperand = false;
        var hasOperator = false;
        var wordStart = -1;

        for (var i = 0; i <= span.Length; i++)
        {
            var character = i < span.Length ? span[i] : ' ';
            if (char.IsLetter(character))
            {
                if (wordStart < 0)
                    wordStart = i;
                continue;
            }

            if (wordStart >= 0)
            {
                var word = span[wordStart..i];
                wordStart = -1;
                if (IsFunction(word))
                    hasOperator = true;
                else if (IsConstant(word))
                    hasOperand = true;
                else if (IsMultiplyWord(word))
                    hasOperator = true;
                else
                    return false;
            }

            if (i == span.Length)
                break;

            if (char.IsDigit(character))
                hasOperand = true;
            else if (character is '+' or '-' or '*' or '/' or '^' or '%' or '×' or '÷' or '(')
                hasOperator = true;
            else if (character is not ('.' or ',' or ' ' or ')'))
                return false;
        }

        return hasOperand && hasOperator;
    }

    public static bool TryMath(string text, out double value)
    {
        try
        {
            var expression = text.ToLowerInvariant().Replace(',', '.').Replace('×', '*').Replace('÷', '/').Replace('х', '*').Replace('x', '*');
            // «exp» содержит «x» — возвращаем на место после замены знака умножения.
            expression = expression.Replace("e*p", "exp");
            var cursor = new Cursor(expression);
            value = ParseAdd(ref cursor);
            cursor.Skip();
            return cursor.End;
        }
        catch (FormatException)
        {
            value = 0;
            return false;
        }
    }

    private ref struct Cursor(string text)
    {
        public readonly string Text = text;
        public int Index = 0;
        public int Depth = 0;
        public bool Percent = false;

        public readonly bool End => Index >= Text.Length;

        public readonly char Peek => Index < Text.Length ? Text[Index] : '\0';

        public void Skip()
        {
            while (Index < Text.Length && Text[Index] == ' ')
                Index++;
        }

        public void Enter()
        {
            if (++Depth > MaxDepth)
                throw new FormatException();
        }

        public void Leave() => Depth--;
    }

    private static double ParseAdd(ref Cursor cursor)
    {
        var value = ParseMul(ref cursor);
        while (true)
        {
            cursor.Skip();
            var op = cursor.Peek;
            if (op is not ('+' or '-'))
                return value;

            cursor.Index++;
            var right = ParseMul(ref cursor);
            // «200 + 15%» — прибавляем 15% от левой части, как на обычном калькуляторе.
            if (cursor.Percent)
                right = value * right;
            cursor.Percent = false;
            value = op == '+' ? value + right : value - right;
        }
    }

    private static double ParseMul(ref Cursor cursor)
    {
        var value = ParseUnary(ref cursor);
        var single = true;
        while (true)
        {
            cursor.Skip();
            var op = cursor.Peek;
            if (op is not ('*' or '/'))
            {
                if (!single)
                    cursor.Percent = false;
                return value;
            }

            cursor.Index++;
            single = false;
            var right = ParseUnary(ref cursor);
            value = op == '*' ? value * right : value / right;
        }
    }

    private static double ParseUnary(ref Cursor cursor)
    {
        cursor.Skip();
        cursor.Percent = false;
        if (cursor.Peek == '-')
        {
            cursor.Index++;
            cursor.Enter();
            var negated = -ParseUnary(ref cursor);
            cursor.Leave();
            return negated;
        }

        if (cursor.Peek == '+')
        {
            cursor.Index++;
            cursor.Enter();
            var positive = ParseUnary(ref cursor);
            cursor.Leave();
            return positive;
        }

        return ParsePower(ref cursor);
    }

    private static double ParsePower(ref Cursor cursor)
    {
        var value = ParsePrimary(ref cursor);
        cursor.Skip();
        if (cursor.Peek != '^')
            return value;

        cursor.Index++;
        cursor.Percent = false;
        cursor.Enter();
        var exponent = ParseUnary(ref cursor);
        cursor.Leave();
        return Math.Pow(value, exponent);
    }

    private static double ParsePrimary(ref Cursor cursor)
    {
        cursor.Skip();
        cursor.Percent = false;
        double value;
        if (cursor.Peek == '(')
        {
            cursor.Index++;
            cursor.Enter();
            value = ParseAdd(ref cursor);
            cursor.Leave();
            cursor.Skip();
            if (cursor.Peek != ')')
                throw new FormatException();
            cursor.Index++;
            cursor.Percent = false;
        }
        else if (char.IsLetter(cursor.Peek))
        {
            var start = cursor.Index;
            while (char.IsLetter(cursor.Peek))
                cursor.Index++;
            var name = cursor.Text[start..cursor.Index];
            value = name switch
            {
                "pi" => Math.PI,
                "e" => Math.E,
                _ => Call(name, ref cursor)
            };
        }
        else
        {
            var start = cursor.Index;
            while (char.IsDigit(cursor.Peek) || cursor.Peek == '.')
                cursor.Index++;
            if (start == cursor.Index)
                throw new FormatException();
            value = double.Parse(cursor.Text[start..cursor.Index], CultureInfo.InvariantCulture);
        }

        cursor.Skip();
        if (cursor.Peek == '%')
        {
            cursor.Index++;
            cursor.Percent = true;
            value /= 100;
        }

        return value;
    }

    private static double Call(string name, ref Cursor cursor)
    {
        cursor.Skip();
        if (cursor.Peek != '(')
            throw new FormatException();
        cursor.Index++;
        cursor.Enter();
        var argument = ParseAdd(ref cursor);
        cursor.Leave();
        cursor.Skip();
        if (cursor.Peek != ')')
            throw new FormatException();
        cursor.Index++;
        cursor.Percent = false;
        return name switch
        {
            "sqrt" => Math.Sqrt(argument),
            "sin" => Math.Sin(argument),
            "cos" => Math.Cos(argument),
            "tan" => Math.Tan(argument),
            "ln" => Math.Log(argument),
            "log" => Math.Log10(argument),
            "abs" => Math.Abs(argument),
            "round" => Math.Round(argument),
            "floor" => Math.Floor(argument),
            "ceil" => Math.Ceiling(argument),
            "exp" => Math.Exp(argument),
            _ => throw new FormatException()
        };
    }

    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)([a-zа-я]*)\.?$")]
    private static partial Regex NumberUnit();

    [GeneratedRegex(@"^(\d{1,3}):(\d{2})$")]
    private static partial Regex ShortClock();

    [GeneratedRegex(@"^(\d{1,2})(?:[:.](\d{2}))?$")]
    private static partial Regex Clock();
}
