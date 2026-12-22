using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>Открытое окно на рабочем столе.</summary>
public sealed record OpenWindow(IntPtr Handle, string Title, string Process);

/// <summary>Список открытых окон для командной строки, автозахвата окон и переключения на выбранное.</summary>
public static class OpenWindows
{
    private const int GwOwner = 4;
    private const int Restore = 9;

    private static readonly HashSet<string> SnapExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "XamlExplorerHostIslandWindow", "EdgeUiInputTopWndClass", "NativeHWNDHost"
    };

    /// <summary>Окна, которые видны в Alt+Tab: с заголовком, без владельца, не служебные и не спрятанные системой.</summary>
    public static IReadOnlyList<OpenWindow> List()
    {
        var windows = new List<OpenWindow>();
        var own = (uint)Environment.ProcessId;
        var names = new Dictionary<uint, string>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle))
                return true;
            if (GetWindow(handle, GwOwner) != IntPtr.Zero)
                return true;
            if ((NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle).ToInt64() & NativeMethods.WsExToolWindow) != 0)
                return true;
            if (NativeMethods.DwmGetWindowAttribute(handle, NativeMethods.DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var length = GetWindowTextLength(handle);
            if (length == 0)
                return true;

            NativeMethods.GetWindowThreadProcessId(handle, out var processId);
            if (processId == own)
                return true;

            var title = new StringBuilder(length + 1);
            GetWindowText(handle, title, title.Capacity);
            var titleText = title.ToString();
            if (titleText.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!names.TryGetValue(processId, out var name))
                names[processId] = name = ProcessName(processId);
            windows.Add(new OpenWindow(handle, titleText, name));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    public static IReadOnlyList<OpenWindow> Search(string query, int limit) => Search(List(), query, limit);

    /// <summary>Поиск по уже снятому списку — чтобы не перебирать окна на каждую букву запроса.</summary>
    public static IReadOnlyList<OpenWindow> Search(IReadOnlyList<OpenWindow> windows, string query, int limit)
    {
        return windows
            .Where(window => window.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || window.Process.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// Верхнее видимое окно под физической точкой экрана (в координатах DWMWA_EXTENDED_FRAME_BOUNDS)
    /// для автоподсветки окон в оверлее снимков экрана. Свои окна и <paramref name="excludeHwnd"/> пропускаются.
    /// </summary>
    public static (int Left, int Top, int Width, int Height)? WindowAtPoint(int physX, int physY, IntPtr excludeHwnd = default)
    {
        var own = (uint)Environment.ProcessId;
        (int Left, int Top, int Width, int Height)? match = null;

        EnumWindows((handle, _) =>
        {
            if (handle == excludeHwnd || !IsWindowVisible(handle) || IsIconic(handle))
                return true;

            NativeMethods.GetWindowThreadProcessId(handle, out var processId);
            if (processId == own)
                return true;

            var exStyle = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle).ToInt64();
            if ((exStyle & (NativeMethods.WsExToolWindow | NativeMethods.WsExTransparent)) != 0)
                return true;

            if (NativeMethods.DwmGetWindowAttribute(handle, NativeMethods.DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var className = NativeMethods.GetWindowClassName(handle);
            if (SnapExcludedClasses.Contains(className))
                return true;

            if (!WindowChrome.GetExtendedFrameBounds(handle, out var rect))
                return true;

            if (rect.Width < 16 || rect.Height < 16)
                return true;

            if (physX >= rect.Left && physX < rect.Right && physY >= rect.Top && physY < rect.Bottom)
            {
                match = (rect.Left, rect.Top, rect.Width, rect.Height);
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return match;
    }

    /// <summary>Выводит окно на передний план, свёрнутое — разворачивает.</summary>
    public static bool Activate(IntPtr handle)
    {
        if (!IsWindow(handle))
            return false;
        if (IsIconic(handle))
            ShowWindow(handle, Restore);
        return NativeMethods.SetForegroundWindow(handle);
    }

    private static string ProcessName(uint id)
    {
        var path = NativeMethods.QueryProcessPath(id);
        return path is not null ? Path.GetFileNameWithoutExtension(path) : "";
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(NativeMethods.EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int capacity);
}

/// <summary>Запущенная программа: все её процессы вместе.</summary>
public sealed record RunningApp(string Name, int Count, long Bytes);

/// <summary>Поиск запущенных программ и их завершение («завершить chrome»).</summary>
public static class ProcessControl
{
    // Без этих процессов Windows не работает или сразу завершает сеанс.
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm", "fontdrvhost",
        "explorer", "sihost", "ctfmon", "taskhostw", "runtimebroker", "searchhost", "searchapp", "startmenuexperiencehost",
        "shellexperiencehost", "shellhost", "applicationframehost", "textinputhost", "wmiprvse",
        "securityhealthservice", "msmpeng", "audiodg", "conhost", "dllhost", "memory compression"
    };

    /// <summary>Программы текущего пользователя, в имени которых есть запрос. Работает через быстрый OpenProcess без тяжёлого снимка Process.GetProcesses().</summary>
    public static IReadOnlyList<RunningApp> Find(string query, int limit = 3)
    {
        var text = query.Trim();
        if (text.Length == 0)
            return [];

        var session = (uint)SessionId();
        var own = (uint)Environment.ProcessId;
        var pids = EnumProcessIds();
        var found = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);

        foreach (var pid in pids)
        {
            if (pid == 0 || pid == own)
                continue;
            if (!ProcessIdToSessionId(pid, out var pidSession) || pidSession != session)
                continue;

            var handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
                continue;

            try
            {
                var name = QueryProcessName(handle);
                if (name.Length == 0 || Protected.Contains(name))
                    continue;
                if (!name.Contains(text, StringComparison.OrdinalIgnoreCase))
                    continue;

                var mem = new ProcessMemoryCounters { Cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
                var workingSet = K32GetProcessMemoryInfo(handle, out mem, mem.Cb) ? (long)mem.WorkingSetSize : 0L;
                found.TryGetValue(name, out var total);
                found[name] = (total.Count + 1, total.Bytes + workingSet);
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        return found
            .OrderByDescending(pair => pair.Key.Equals(text, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(pair => pair.Value.Bytes)
            .Take(limit)
            .Select(pair => new RunningApp(pair.Key, pair.Value.Count, pair.Value.Bytes))
            .ToList();
    }

    /// <summary>Завершает все процессы программы в сеансе пользователя: сначала просит закрыться мягко, затем Kill(). Возвращает, сколько завершено.</summary>
    public static int Kill(string name)
    {
        if (Protected.Contains(name))
            return 0;

        var session = SessionId();
        var own = Environment.ProcessId;
        var targets = new List<Process>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (process.Id == own || process.SessionId != session)
                {
                    process.Dispose();
                    continue;
                }

                targets.Add(process);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                process.Dispose();
            }
        }

        if (targets.Count == 0)
            return 0;

        var closed = 0;
        try
        {
            var asked = false;
            foreach (var process in targets)
            {
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero && process.CloseMainWindow())
                        asked = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                }
            }

            if (asked)
            {
                var deadline = Environment.TickCount64 + 600;
                foreach (var process in targets)
                {
                    var remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
                    if (remaining == 0)
                        break;
                    try
                    {
                        process.WaitForExit(remaining);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                    {
                    }
                }
            }

            foreach (var process in targets)
            {
                try
                {
                    if (process.HasExited)
                    {
                        closed++;
                        continue;
                    }

                    process.Kill();
                    closed++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                }
            }
        }
        finally
        {
            foreach (var process in targets)
                process.Dispose();
        }

        return closed;
    }

    private static uint[] EnumProcessIds()
    {
        var capacity = 1024;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = new uint[capacity];
            if (!K32EnumProcesses(buffer, (uint)(buffer.Length * sizeof(uint)), out var returned))
                return [];

            var count = (int)(returned / sizeof(uint));
            if (count < buffer.Length)
                return buffer[..count];

            capacity *= 2;
        }

        return [];
    }

    private static unsafe string QueryProcessName(IntPtr handle)
    {
        char* buffer = stackalloc char[1024];
        uint size = 1024;
        if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size) || size == 0)
            return "";

        var span = new ReadOnlySpan<char>(buffer, (int)size);
        var slash = span.LastIndexOf('\\');
        var file = slash >= 0 ? span[(slash + 1)..] : span;
        var dot = file.LastIndexOf('.');
        var stem = dot > 0 ? file[..dot] : file;
        return new string(stem);
    }

    private static int SessionId()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EnumProcesses([Out] uint[] processIds, uint arraySizeBytes, out uint bytesReturned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe bool QueryFullProcessImageNameW(IntPtr process, uint flags, char* exeName, ref uint size);
}

/// <summary>Сетевые адреса компьютера и время без ввода.</summary>
public static class LocalMachine
{
    /// <summary>IPv4-адреса работающих сетевых подключений: «192.168.1.5 — Wi-Fi».</summary>
    public static IReadOnlyList<(string Address, string Adapter)> Addresses()
    {
        var result = new List<(string, string)>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                // Адаптер без шлюза — виртуальный (Hyper-V, WSL): в сеть через него не ходят.
                var properties = adapter.GetIPProperties();
                if (properties.GatewayAddresses.Count == 0)
                    continue;

                foreach (var address in properties.UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                        result.Add((address.Address.ToString(), adapter.Name));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        return result;
    }

    /// <summary>Сколько времени пользователь не трогал клавиатуру и мышь.</summary>
    public static TimeSpan IdleTime()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;

        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput info);
}
