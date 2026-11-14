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

/// <summary>Имя процесса активного окна — чтобы прятать остров, пока открыта выбранная программа.</summary>
public static class ForegroundApp
{
    private static IntPtr _window;
    private static string _name = "";

    /// <summary>Имя процесса без «.exe» либо пустая строка (рабочий стол, сам остров, нет окна).</summary>
    public static string ProcessName(IntPtr ourWindow)
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == ourWindow)
            return "";
        if (hwnd == _window)
            return _name;

        var name = "";
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != 0 && pid != (uint)Environment.ProcessId)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                name = process.ProcessName;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
            }
        }

        _window = hwnd;
        _name = name;
        return name;
    }

    /// <summary>Запущенные программы с окнами — для выбора в настройках.</summary>
    public static IReadOnlyList<(string Process, string Title)> WithWindows()
    {
        var list = new List<(string, string)>();
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero && process.MainWindowTitle.Length > 0 && process.Id != Environment.ProcessId)
                        list.Add((process.ProcessName, process.MainWindowTitle));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
        }

        return list
            .GroupBy(item => item.Item1, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Item1, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
