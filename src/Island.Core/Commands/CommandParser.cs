using System.Globalization;
using System.Text.RegularExpressions;

namespace Island.Core.Commands;

public enum ParsedKind
{
    Empty,
    Calculate,
    Timer,
    Reminder,
    Query
}

/// <summary>
/// Разобранная строка командной панели. <see cref="Delay"/> заполнен у таймера,
/// <see cref="Due"/> — у напоминания на конкретное время, <see cref="Text"/> — подпись,
/// результат вычисления или поисковый запрос.
/// </summary>
public readonly record struct ParsedCommand(ParsedKind Kind, double Number, TimeSpan Delay, DateTime Due, string Text);

/// <summary>
/// Понимает «таймер 5 мин чай», «напомни в 18:30 позвонить», «напомни через 2 часа»,
/// арифметику вроде «(12+3)*4», «200 + 15%», «sqrt(2)^2» и обычный поисковый запрос.
/// </summary>
public static partial class CommandParser
{
    private static readonly string[] TimerHeads = ["таймер", "timer", "т"];
    private static readonly string[] ReminderHeads = ["напомни", "напомнить", "напоминание", "remind", "reminder", "будильник", "alarm"];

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

            if (TryClock(parts, index, now, out var due, out next))
                return new ParsedCommand(ParsedKind.Reminder, 0, due - now, due, Label(parts, next, "Напоминание"));

            if (TryDuration(parts, index, out delay, out next))
                return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, Label(parts, next, "Напоминание"));
        }

        // «5 мин» без слова «таймер» — тоже таймер.
        if (char.IsDigit(text[0]) && TryDuration(parts, 0, out delay, out next) && next == parts.Length && HasUnit(parts))
            return new ParsedCommand(ParsedKind.Timer, 0, delay, now + delay, "Таймер");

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

    private static bool TryDuration(string[] parts, int start, out TimeSpan delay, out int next)
    {
        delay = TimeSpan.Zero;
        next = start;
        var found = false;
        while (next < parts.Length)
        {
            var token = parts[next].ToLowerInvariant();

            // «1:30» — минуты и секунды.
            var clock = ShortClock().Match(token);
            if (clock.Success && !found)
            {
                delay = TimeSpan.FromMinutes(int.Parse(clock.Groups[1].Value)) + TimeSpan.FromSeconds(int.Parse(clock.Groups[2].Value));
                next++;
                return delay > TimeSpan.Zero;
            }

            var glued = NumberUnit().Match(token);
            if (!glued.Success)
                break;

            if (!double.TryParse(glued.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
                break;

            var unit = glued.Groups[2].Value;
            var consumed = 1;
            if (unit.Length == 0 && next + 1 < parts.Length && UnitSeconds(parts[next + 1].ToLowerInvariant()) > 0)
            {
                unit = parts[next + 1].ToLowerInvariant();
                consumed = 2;
            }

            var seconds = unit.Length == 0 ? 60 : UnitSeconds(unit);
            if (seconds <= 0)
                break;

            delay += TimeSpan.FromSeconds(amount * seconds);
            next += consumed;
            found = true;
        }

        return found && delay > TimeSpan.Zero && delay < TimeSpan.FromDays(30);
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

        var hour = int.Parse(match.Groups[1].Value);
        var minute = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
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

    private static readonly string[] Functions = ["sqrt", "sin", "cos", "tan", "ln", "log", "abs", "round", "floor", "ceil", "exp"];

    private static bool LooksLikeMath(string text)
    {
        var hasDigit = false;
        var hasOperator = false;
        var word = "";
        foreach (var character in text + " ")
        {
            if (char.IsLetter(character))
            {
                word += char.ToLowerInvariant(character);
                continue;
            }

            if (word.Length > 0)
            {
                if (Functions.Contains(word))
                    hasOperator = true;
                else if (word is not ("pi" or "e" or "x" or "х"))
                    return false;
                if (word is "x" or "х")
                    hasOperator = true;
                word = "";
            }

            if (char.IsDigit(character))
                hasDigit = true;
            else if (character is '+' or '-' or '*' or '/' or '^' or '%' or '×' or '÷' or '(')
                hasOperator = true;
            else if (character is not ('.' or ',' or ' ' or ')'))
                return false;
        }

        return hasDigit && hasOperator;
    }

    public static bool TryMath(string text, out double value)
    {
        try
        {
            var expression = text.Replace(',', '.').Replace('×', '*').Replace('÷', '/').Replace('х', '*').Replace('x', '*').ToLowerInvariant();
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
        public bool Percent = false;

        public readonly bool End => Index >= Text.Length;

        public readonly char Peek => Index < Text.Length ? Text[Index] : '\0';

        public void Skip()
        {
            while (Index < Text.Length && Text[Index] == ' ')
                Index++;
        }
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
        var value = ParsePower(ref cursor);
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
            var right = ParsePower(ref cursor);
            value = op == '*' ? value * right : value / right;
        }
    }

    private static double ParsePower(ref Cursor cursor)
    {
        var value = ParseUnary(ref cursor);
        cursor.Skip();
        if (cursor.Peek != '^')
            return value;

        cursor.Index++;
        cursor.Percent = false;
        return Math.Pow(value, ParsePower(ref cursor));
    }

    private static double ParseUnary(ref Cursor cursor)
    {
        cursor.Skip();
        cursor.Percent = false;
        if (cursor.Peek == '-')
        {
            cursor.Index++;
            return -ParseUnary(ref cursor);
        }

        if (cursor.Peek == '+')
        {
            cursor.Index++;
            return ParseUnary(ref cursor);
        }

        double value;
        if (cursor.Peek == '(')
        {
            cursor.Index++;
            value = ParseAdd(ref cursor);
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
        var argument = ParseAdd(ref cursor);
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
