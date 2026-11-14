using System.Windows.Input;

namespace Island.App.Host;

/// <summary>Действие, на которое можно назначить глобальное сочетание клавиш.</summary>
/// <param name="Repeat">Удержание повторяет действие (громкость, яркость).</param>
/// <param name="AlwaysOn">Работает, даже если быстрые клавиши выключены в настройках.</param>
internal sealed record HotkeyAction(string Id, string Title, string Group, bool Repeat = false, bool AlwaysOn = false);

/// <summary>
/// Горячие клавиши: какие действия бывают, как сочетание записывается в настройках
/// («Ctrl+Alt+Up») и как показывается человеку («Ctrl+Alt+↑»).
/// </summary>
internal static class Hotkeys
{
    public const int ModAlt = 0x0001;
    public const int ModControl = 0x0002;
    public const int ModShift = 0x0004;
    public const int ModWin = 0x0008;

    public static readonly IReadOnlyList<HotkeyAction> Actions =
    [
        new("command", "Командная строка", "Остров", AlwaysOn: true),
        new("toggle", "Открыть или свернуть остров", "Остров"),
        new("focus", "Не беспокоить", "Остров"),
        new("quit", "Выйти из Island", "Остров", AlwaysOn: true),

        new("volume-up", "Громче", "Звук и экран", Repeat: true),
        new("volume-down", "Тише", "Звук и экран", Repeat: true),
        new("mute", "Выключить или включить звук", "Звук и экран"),
        new("audio", "Следующее устройство вывода", "Звук и экран"),
        new("brightness-up", "Ярче", "Звук и экран", Repeat: true),
        new("brightness-down", "Темнее", "Звук и экран", Repeat: true),
        new("play-pause", "Музыка: пауза и продолжение", "Звук и экран"),
        new("next-track", "Музыка: следующий трек", "Звук и экран"),
        new("previous-track", "Музыка: предыдущий трек", "Звук и экран"),

        new("translate", "Перевести выделенный текст", "Инструменты"),
        new("voice", "Голосовая заметка или напоминание", "Инструменты"),
        new("region", "Снимок области", "Инструменты"),
        new("screen", "Снимок всего экрана", "Инструменты"),
        new("ocr", "Текст с экрана", "Инструменты"),
        new("picker", "Пипетка", "Инструменты"),
        new("qr", "Найти QR-код на экране", "Инструменты"),
        new("plain", "Чистый текст в буфере", "Инструменты"),
        new("record", "Запись экрана", "Инструменты"),
        new("pomodoro-toggle", "Помодоро: старт и пауза", "Инструменты"),
        new("theme", "Тёмная или светлая тема Windows", "Инструменты"),

        new("page:clipboard", "Буфер обмена", "Разделы"),
        new("page:snippets", "Шаблоны текста", "Разделы"),
        new("page:chat", "Чат", "Разделы"),
        new("page:notes", "Заметки", "Разделы"),
        new("page:timers", "Таймеры", "Разделы"),
        new("page:pomodoro", "Помодоро", "Разделы"),
        new("page:mixer", "Микшер громкости", "Разделы"),
        new("page:recent", "Недавние файлы", "Разделы"),
        new("page:calendar", "Календарь", "Разделы"),
        new("page:shelf", "Полка", "Разделы"),
        new("page:control", "Центр управления", "Разделы"),
        new("page:shots", "История снимков", "Разделы")
    ];

    public static HotkeyAction? Find(string id) => Actions.FirstOrDefault(action => action.Id == id);

    /// <summary>Разбирает «Ctrl+Alt+Up» в модификаторы RegisterHotKey и виртуальный код клавиши.</summary>
    public static bool TryParse(string? combo, out int modifiers, out int virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(combo))
            return false;

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        foreach (var part in parts[..^1])
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModControl;
                    break;
                case "alt":
                    modifiers |= ModAlt;
                    break;
                case "shift":
                    modifiers |= ModShift;
                    break;
                case "win":
                case "windows":
                    modifiers |= ModWin;
                    break;
                default:
                    return false;
            }
        }

        if (!Enum.TryParse<Key>(parts[^1], ignoreCase: true, out var key) || key == Key.None)
            return false;

        virtualKey = KeyInterop.VirtualKeyFromKey(key);
        return virtualKey != 0;
    }

    /// <summary>Сочетание из нажатия клавиш в окне настроек. null — так назначать нельзя (только модификатор или одна буква).</summary>
    public static string? FromKeys(Key key, ModifierKeys modifiers)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
            return null;

        var function = key is >= Key.F1 and <= Key.F24;
        var media = key is Key.MediaPlayPause or Key.MediaNextTrack or Key.MediaPreviousTrack or Key.MediaStop
            or Key.VolumeUp or Key.VolumeDown or Key.VolumeMute or Key.LaunchApplication1 or Key.LaunchApplication2;

        // Одиночная буква или Shift+буква отняли бы у всех программ обычный ввод.
        var strong = modifiers.HasFlag(ModifierKeys.Control) || modifiers.HasFlag(ModifierKeys.Alt) || modifiers.HasFlag(ModifierKeys.Windows);
        if (!strong && !function && !media)
            return null;

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control))
            parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt))
            parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift))
            parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows))
            parts.Add("Win");
        parts.Add(KeyName(key));
        return string.Join("+", parts);
    }

    /// <summary>Как показать сочетание человеку: «Ctrl+Alt+↑», «Alt+Пробел».</summary>
    public static string Format(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo))
            return "";

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return "";

        var key = parts[^1];
        if (Enum.TryParse<Key>(key, ignoreCase: true, out var parsed))
            key = DisplayName(parsed);
        return string.Join("+", parts[..^1].Append(key));
    }

    /// <summary>Каноническое имя клавиши для настроек — то, что потом понимает <see cref="TryParse"/>.</summary>
    private static string KeyName(Key key) => key switch
    {
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Enter => "Enter",
        Key.Back => "Back",
        Key.Escape => "Escape",
        Key.CapsLock => "CapsLock",
        _ => key.ToString()
    };

    private static string DisplayName(Key key) => key switch
    {
        Key.Up => "↑",
        Key.Down => "↓",
        Key.Left => "←",
        Key.Right => "→",
        Key.Space => "Пробел",
        Key.PageUp => "PgUp",
        Key.PageDown => "PgDn",
        Key.Enter => "Enter",
        Key.Escape => "Esc",
        Key.Back => "Backspace",
        Key.Delete => "Del",
        Key.Insert => "Ins",
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (char)('0' + (key - Key.NumPad0)),
        Key.OemPlus => "=",
        Key.OemMinus => "-",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemTilde => "`",
        Key.MediaPlayPause => "Play/Pause",
        Key.MediaNextTrack => "Next",
        Key.MediaPreviousTrack => "Prev",
        _ => key.ToString()
    };
}
