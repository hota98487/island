using System.Runtime.InteropServices;

namespace Island.Platform.Native;

internal static class NativeMethods
{
    public const int GwlExStyle = -20;
    public const int WsExNoActivate = 0x08000000;
    public const int WsExToolWindow = 0x00000080;
    public const int WsExTransparent = 0x00000020;

    public const int WmNull = 0x0000;

    public const uint SwpNoMove = 0x0002;
    public const uint SwpNoSize = 0x0001;
    public const uint SwpNoActivate = 0x0010;
    public const uint SwpFrameChanged = 0x0020;

    public const uint MonitorDefaultToNearest = 2;
    public const uint MonitorDefaultToPrimary = 1;

    public const int DwmwaExtendedFrameBounds = 9;
    public const int DwmwaExcludedFromPeek = 12;
    public const int DwmwaCloaked = 14;
    public const int DwmwaUseImmersiveDarkModeLegacy = 19;
    public const int DwmwaUseImmersiveDarkMode = 20;
    public const int DwmwaWindowCornerPreference = 33;
    public const int DwmwaSystemBackdropType = 38;

    public const uint NimAdd = 0x00000000;
    public const uint NimModify = 0x00000001;
    public const uint NimDelete = 0x00000002;
    public const uint NifMessage = 0x00000001;
    public const uint NifIcon = 0x00000002;
    public const uint NifTip = 0x00000004;

    public const uint MfString = 0x00000000;
    public const uint MfGrayed = 0x00000001;
    public const uint MfSeparator = 0x00000800;
    public const uint TpmReturnCmd = 0x0100;
    public const uint TpmNonotify = 0x0080;
    public const uint TpmRightButton = 0x0002;

    public const uint WmRButtonUp = 0x0205;
    public const uint WmLButtonUp = 0x0202;

    public const int SmCxSmIcon = 49;
    public const uint ProcessQueryLimitedInformation = 0x1000;

    public static readonly IntPtr HwndTopmost = new(-1);
    public static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    private static int _packagedState = -1;

    [StructLayout(LayoutKind.Sequential)]
    public struct PixelPoint
    {
        public int X;
        public int Y;

        public PixelPoint(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public int Size;
        public IntPtr Hwnd;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? InfoTitle;
        public uint InfoFlags;
        public Guid GuidItem;
        public IntPtr BalloonIcon;
    }

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    /// <summary>Возвращает путь к известной папке Windows (например, FOLDERID_Downloads — учитывает перенос папки пользователем).</summary>
    public static string? GetKnownFolderPath(Guid folderId)
    {
        if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out var ptr) != 0 || ptr == IntPtr.Zero)
            return null;

        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    /// <summary>Путь к папке «Загрузки» через Known Folder API, с запасным вариантом через профиль.</summary>
    public static string GetDownloadsPath()
    {
        var known = GetKnownFolderPath(FolderIdDownloads);
        return !string.IsNullOrWhiteSpace(known)
            ? known
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>Полный путь к исполняемому файлу процесса по PID (быстро и работает для процессов с повышенными правами).</summary>
    public static unsafe string? QueryProcessPath(uint pid)
    {
        if (pid == 0)
            return null;

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            char* buffer = stackalloc char[1024];
            uint size = 1024;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0
                ? new string(buffer, 0, (int)size)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Истина, если процесс запущен с MSIX / AppX package identity.</summary>
    public static bool IsPackagedProcess()
    {
        var cached = Volatile.Read(ref _packagedState);
        if (cached >= 0)
            return cached == 1;

        var packaged = false;
        try
        {
            uint length = 0;
            var rc = GetCurrentPackageFullName(ref length, IntPtr.Zero);
            // ERROR_SUCCESS (0) или ERROR_INSUFFICIENT_BUFFER (122) означают наличие пакета; APPMODEL_ERROR_NO_PACKAGE (15700) — обычный exe.
            packaged = rc is 0 or 122;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            packaged = false;
        }

        Volatile.Write(ref _packagedState, packaged ? 1 : 0);
        return packaged;
    }

    /// <summary>Имя класса окна без лишних аллокаций StringBuilder.</summary>
    public static unsafe string GetWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";

        char* buffer = stackalloc char[128];
        var len = GetClassNameW(hwnd, buffer, 128);
        return len > 0 ? new string(buffer, 0, len) : "";
    }

    /// <summary>
    /// Имя класса окна сразу в виде среза: для сравнений, где строку заводить незачем
    /// (опросы, которые повторяются много раз в секунду).
    /// </summary>
    public static unsafe ReadOnlySpan<char> GetWindowClassSpan(IntPtr hwnd, Span<char> buffer)
    {
        if (hwnd == IntPtr.Zero)
            return default;

        fixed (char* target = buffer)
        {
            var len = GetClassNameW(hwnd, target, buffer.Length);
            return len > 0 ? new ReadOnlySpan<char>(target, len) : default;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr newValue);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out PixelPoint point);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(PixelPoint point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    public static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int attribute, out NativeRect rect, int size);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, int modifiers, int vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll")]
    public static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("kernel32.dll")]
    public static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool AppendMenu(IntPtr menu, uint flags, uint id, string? text);

    [DllImport("user32.dll")]
    public static extern uint TrackPopupMenu(
        IntPtr menu,
        uint flags,
        int x,
        int y,
        int reserved,
        IntPtr hwnd,
        IntPtr rect);

    [DllImport("user32.dll")]
    public static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe bool QueryFullProcessImageNameW(IntPtr process, uint flags, char* exeName, ref uint size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetClassNameW(IntPtr hwnd, char* buffer, int capacity);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags, IntPtr token, out IntPtr path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);
}
