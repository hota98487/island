using System.Diagnostics;
using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>Отправляет Ctrl+V и Ctrl+C в активное окно атомарным вызовом SendInput.</summary>
public static class TextPaster
{
    private const uint InputKeyboard = 1;
    private const uint KeyeventfKeyUp = 0x0002;
    private const ushort VkControl = 0x11;
    private const ushort VkC = 0x43;
    private const ushort VkV = 0x56;

    // Ctrl, Alt, Shift, обе клавиши Win.
    private static readonly int[] Modifiers = [0x11, 0x12, 0x10, 0x5B, 0x5C];

    /// <summary>
    /// Копирует выделенное в активном окне. Вызывается из обработчика горячей клавиши, когда
    /// пользователь ещё держит её модификаторы, — поэтому сначала ждём, пока он их отпустит:
    /// иначе окно получило бы не Ctrl+C, а Ctrl+Alt+C.
    /// </summary>
    public static async Task SendCopyAsync()
    {
        for (var i = 0; i < 40 && AnyModifierDown(); i++)
            await Task.Delay(20);

        SendCtrlChord(VkC);
    }

    private static bool AnyModifierDown()
    {
        foreach (var key in Modifiers)
        {
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
                return true;
        }

        return false;
    }

    /// <summary>Счётчик изменений буфера обмена: вырос — в буфер что-то положили.</summary>
    public static uint ClipboardSequence => GetClipboardSequenceNumber();

    public static void SendPaste() => SendCtrlChord(VkV);

    /// <summary>
    /// Вставка с небольшой задержкой: окну-получателю нужно время стать активным,
    /// а буферу — принять новое содержимое.
    /// </summary>
    public static async void SendPasteSoon(int delayMilliseconds = 90)
    {
        try
        {
            if (delayMilliseconds > 0)
                await Task.Delay(delayMilliseconds);
            SendPaste();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private static unsafe void SendCtrlChord(ushort key)
    {
        Input* inputs = stackalloc Input[4];
        inputs[0] = KeyInput(VkControl, 0);
        inputs[1] = KeyInput(key, 0);
        inputs[2] = KeyInput(key, KeyeventfKeyUp);
        inputs[3] = KeyInput(VkControl, KeyeventfKeyUp);
        SendInput(4, inputs, sizeof(Input));
    }

    private static Input KeyInput(ushort vk, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion
        {
            Keyboard = new KeybdInput { Vk = vk, Flags = flags }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern unsafe uint SendInput(uint count, Input* inputs, int size);
}

/// <summary>
/// Помнит окно, с которым пользователь работал до того, как остров забрал ввод
/// (поиск по буферу, чат), чтобы вернуть ему фокус и вставить текст.
/// </summary>
public static class ForegroundTracker
{
    public static IntPtr Current() => NativeMethods.GetForegroundWindow();

    public static bool Activate(IntPtr window)
    {
        return window != IntPtr.Zero && IsWindow(window) && NativeMethods.SetForegroundWindow(window);
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);
}
