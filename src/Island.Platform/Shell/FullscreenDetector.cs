using System.Runtime.InteropServices;
using System.Text;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>
/// Понимает, что на мониторе полноэкранное приложение: игра, видео, презентация.
/// Развёрнутое на весь экран обычное окно и рабочий стол полноэкранными не считаются —
/// иначе при скрытой панели задач остров пропадал бы под каждым развёрнутым окном.
/// </summary>
public static class FullscreenDetector
{
    private static readonly string[] ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "XamlExplorerHostIslandWindow", "Windows.UI.Core.CoreWindow"];

    /// <param name="ourWindow">Окно острова: оно само полноэкранным не считается.</param>
    /// <param name="monitor">Монитор, на котором стоит остров. Чужой монитор не учитывается.</param>
    public static bool IsFullscreen(IntPtr ourWindow, IntPtr monitor)
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == ourWindow || !IsWindowVisible(hwnd))
            return false;

        var windowMonitor = MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && windowMonitor != monitor)
            return false;

        var name = new StringBuilder(128);
        GetClassName(hwnd, name, name.Capacity);
        var className = name.ToString();
        if (ShellClasses.Contains(className, StringComparer.OrdinalIgnoreCase))
            return false;

        if (!GetWindowRect(hwnd, out var window))
            return false;

        var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (!NativeMethods.GetMonitorInfo(windowMonitor, ref info))
            return false;

        var covers = window.Left <= info.Monitor.Left
                     && window.Top <= info.Monitor.Top
                     && window.Right >= info.Monitor.Right
                     && window.Bottom >= info.Monitor.Bottom;
        if (!covers)
            return false;

        // Развёрнутое окно выступает за край монитора рамкой и сохраняет заголовок.
        // Полноэкранное — ровно по размеру монитора и без заголовка.
        var style = GetWindowLongPtr(hwnd, -16).ToInt64();
        var hasCaption = (style & 0x00C00000) == 0x00C00000;
        var maximized = (style & 0x01000000) != 0;
        var exact = window.Left == info.Monitor.Left
                    && window.Top == info.Monitor.Top
                    && window.Right == info.Monitor.Right
                    && window.Bottom == info.Monitor.Bottom;
        if (exact && !hasCaption && !maximized)
            return true;

        // Игры в эксклюзивном режиме и презентации: спрашиваем саму оболочку.
        return SHQueryUserNotificationState(out var state) == 0 && state is 3 or 4;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeMethods.NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int capacity);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
