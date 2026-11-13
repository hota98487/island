using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Island.SelfTest;

/// <summary>
/// Проверка живого острова мышью и клавиатурой: наведение, щелчки, ввод текста, сворачивание.
/// Запускается только явно («-- ui»), потому что на несколько секунд берёт на себя курсор.
/// Меры предосторожности: проверка не начнётся, если пользователь только что работал за компьютером;
/// щелчок выполняется, только когда под курсором действительно окно острова; в конце курсор
/// возвращается на прежнее место.
/// </summary>
internal static class UiProbe
{
    private static string _exe = "";
    private static string _statePath = "";

    public static void Run(Action<string, bool> check, Action<string> note)
    {
        _exe = Environment.GetEnvironmentVariable("ISLAND_EXE") ?? FindExe();
        _statePath = Path.Combine(Path.GetTempPath(), $"island-state-{Guid.NewGuid():N}.json");
        if (!File.Exists(_exe))
        {
            check("Island.exe не найден: " + _exe, false);
            return;
        }

        var state = State();
        if (state is null)
        {
            check("Остров не запущен или не отвечает на команды", false);
            return;
        }

        var idle = IdleSeconds();
        if (idle < 6 && Environment.GetEnvironmentVariable("ISLAND_UI_FORCE") != "1")
        {
            note($"Пропущено: за компьютером работают (простой {idle:0} с). Проверка берёт курсор, поэтому ждёт паузы.");
            return;
        }

        var hwnd = new IntPtr(state.Value.GetProperty("hwnd").GetInt64());
        var left = state.Value.GetProperty("left").GetInt32();
        var right = state.Value.GetProperty("right").GetInt32();
        var top = state.Value.GetProperty("top").GetInt32();
        var scale = state.Value.GetProperty("scale").GetDouble();
        var centerX = (left + right) / 2;
        var pillY = top + (int)((20 + 19) * scale);

        GetCursorPos(out var original);
        try
        {
            // 1. Наведение на пилюлю раскрывает панель и не забирает фокус.
            var foreground = GetForegroundWindow();
            SetCursorPos(centerX, pillY);
            Thread.Sleep(1300);
            state = State();
            var expanded = state?.GetProperty("mode").GetString() == "Expanded" && state.Value.GetProperty("open").GetDouble() > 0.97;
            check("Наведение на пилюлю раскрывает панель", expanded);
            if (!expanded)
                return;

            check("Раскрытая панель принимает клики, остальной экран — нет", state!.Value.GetProperty("capturing").GetBoolean() && WindowAt(centerX, pillY) == hwnd && WindowAt(left + 6, top + (int)(400 * scale)) != hwnd);
            check("Раскрытие не забрало фокус у активного окна", !state.Value.GetProperty("active").GetBoolean() && GetForegroundWindow() == foreground);

            // 2. Щелчок по вкладке «Чат».
            if (!ClickPoint(state.Value, "chat", hwnd))
            {
                check("Вкладка «Чат» не найдена под курсором", false);
                return;
            }

            Thread.Sleep(1000);
            state = State();
            check("Щелчок по вкладке «Чат» переключает страницу", state?.GetProperty("page").GetString() == "chat");
            check("Щелчок по кнопке не забирает фокус", state is not null && !state.Value.GetProperty("active").GetBoolean() && GetForegroundWindow() == foreground);

            // 3. Поле ввода: окно получает фокус, текст печатается.
            if (state is not null && ClickPoint(state.Value, "input", hwnd))
            {
                Thread.Sleep(600);
                state = State();
                check("Щелчок по полю ввода даёт острову клавиатуру", state?.GetProperty("active").GetBoolean() == true && state.Value.GetProperty("focus").GetString() == "TextBox");

                Type("island 123 проверка");
                Thread.Sleep(450);
                state = State();
                check($"Текст печатается в поле: «{state?.GetProperty("focusText").GetString()}»", state?.GetProperty("focusText").GetString() == "island 123 проверка");

                // Убираем за собой: выделить всё и стереть, затем Esc возвращает фокус прежнему окну.
                Key(0x11, down: true);
                Key(0x41, down: true);
                Key(0x41, down: false);
                Key(0x11, down: false);
                Key(0x08, down: true);
                Key(0x08, down: false);
                Thread.Sleep(150);
                Key(0x1B, down: true);
                Key(0x1B, down: false);
                Thread.Sleep(500);
                state = State();
                check("Esc возвращает фокус прежнему окну", state is not null && !state.Value.GetProperty("active").GetBoolean() && GetForegroundWindow() == foreground);
            }
            else
            {
                check("Поле ввода чата не найдено под курсором", false);
            }

            // 4. Обратно на «Главную».
            if (state is not null && ClickPoint(state.Value, "home", hwnd))
            {
                Thread.Sleep(900);
                state = State();
                check("Вкладка «Главная» возвращает плеер", state?.GetProperty("page").GetString() == "home");
            }

            // 5. Курсор ушёл — панель сворачивается и снова пропускает клики.
            SetCursorPos(centerX, top + (int)(760 * scale));
            Thread.Sleep(1500);
            state = State();
            check("Курсор ушёл — панель свернулась", state?.GetProperty("mode").GetString() == "Collapsed" && state.Value.GetProperty("open").GetDouble() < 0.03);
            check("Свёрнутый остров пропускает клики мимо себя", state is not null && !state.Value.GetProperty("capturing").GetBoolean() && WindowAt(centerX, top + (int)(200 * scale)) != hwnd);

            // 6. Курсор упирается в верхний край экрана над пилюлей — панель тоже раскрывается.
            SetCursorPos(centerX, 0);
            Thread.Sleep(1200);
            state = State();
            check("Курсор у верхнего края раскрывает панель", state?.GetProperty("mode").GetString() == "Expanded");
            SetCursorPos(centerX, top + (int)(760 * scale));
            Thread.Sleep(1300);
        }
        finally
        {
            SetCursorPos(original.X, original.Y);
            try
            {
                File.Delete(_statePath);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Просит остров записать состояние и читает его.</summary>
    private static JsonElement? State()
    {
        try
        {
            File.Delete(_statePath);
            using var process = Process.Start(new ProcessStartInfo(_exe, $"--cmd state {_statePath}") { UseShellExecute = false, CreateNoWindow = true });
            process?.WaitForExit(4000);
            for (var i = 0; i < 40 && !File.Exists(_statePath); i++)
                Thread.Sleep(50);
            Thread.Sleep(40);
            if (!File.Exists(_statePath))
                return null;

            using var document = JsonDocument.Parse(File.ReadAllText(_statePath));
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static bool ClickPoint(JsonElement state, string name, IntPtr island)
    {
        if (!state.GetProperty("points").TryGetProperty(name, out var point))
            return false;

        var x = point[0].GetInt32();
        var y = point[1].GetInt32();
        SetCursorPos(x, y);
        Thread.Sleep(220);

        // Щёлкаем, только если под курсором именно остров, а не чужое окно.
        if (WindowAt(x, y) != island)
            return false;

        Mouse(0x0002);
        Thread.Sleep(40);
        Mouse(0x0004);
        return true;
    }

    private static IntPtr WindowAt(int x, int y) => GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 2);

    private static void Type(string text)
    {
        foreach (var character in text)
        {
            Send(new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Scan = character, Flags = 0x0004 } } });
            Send(new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Scan = character, Flags = 0x0004 | 0x0002 } } });
            Thread.Sleep(12);
        }
    }

    private static void Key(ushort virtualKey, bool down)
    {
        Send(new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = virtualKey, Flags = down ? 0u : 0x0002u } } });
        Thread.Sleep(15);
    }

    private static void Mouse(uint flags)
    {
        Send(new Input { Type = 0, Data = new InputUnion { Mouse = new MouseInput { Flags = flags } } });
    }

    private static void Send(Input input) => SendInput(1, [input], Marshal.SizeOf<Input>());

    private static double IdleSeconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? (Environment.TickCount - (int)info.Time) / 1000.0 : 999;
    }

    private static string FindExe()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        return Path.Combine(root, "src", "Island.App", "bin", "Release", "net10.0-windows10.0.19041.0", "Island.exe");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
