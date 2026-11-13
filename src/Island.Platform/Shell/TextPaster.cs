using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>Отправляет Ctrl+V и Ctrl+C в активное окно.</summary>
public static class TextPaster
{
    /// <summary>
    /// Копирует выделенное в активном окне. Вызывается из обработчика горячей клавиши, когда
    /// пользователь ещё держит её модификаторы, — поэтому сначала ждём, пока он их отпустит:
    /// иначе окно получило бы не Ctrl+C, а Ctrl+Alt+C.
    /// </summary>
    public static async Task SendCopyAsync()
    {
        for (var i = 0; i < 40 && AnyModifierDown(); i++)
            await Task.Delay(20);

        keybd_event(0x11, 0, 0, UIntPtr.Zero);
        keybd_event(0x43, 0, 0, UIntPtr.Zero);
        keybd_event(0x43, 0, 2, UIntPtr.Zero);
        keybd_event(0x11, 0, 2, UIntPtr.Zero);
    }

    private static bool AnyModifierDown()
    {
        // Ctrl, Alt, Shift, обе клавиши Win.
        foreach (var key in new[] { 0x11, 0x12, 0x10, 0x5B, 0x5C })
        {
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
                return true;
        }

        return false;
    }

    /// <summary>Счётчик изменений буфера обмена: вырос — в буфер что-то положили.</summary>
    public static uint ClipboardSequence => GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public static void SendPaste()
    {
        keybd_event(0x11, 0, 0, UIntPtr.Zero);
        keybd_event(0x56, 0, 0, UIntPtr.Zero);
        keybd_event(0x56, 0, 2, UIntPtr.Zero);
        keybd_event(0x11, 0, 2, UIntPtr.Zero);
    }

    /// <summary>
    /// Вставка с небольшой задержкой: окну-получателю нужно время стать активным,
    /// а буферу — принять новое содержимое.
    /// </summary>
    public static async void SendPasteSoon(int delayMilliseconds = 90)
    {
        await Task.Delay(delayMilliseconds);
        SendPaste();
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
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
