using System.Collections.Concurrent;
using System.Globalization;
using Island.Core.Status;
using Island.Platform.Native;

namespace Island.Platform.Status;

/// <summary>Часы, батарея, раскладка активного окна и Caps Lock.</summary>
public static class SystemStatusReader
{
    private const int VkCapital = 0x14;
    private const byte NoBattery = 128;

    private static readonly ConcurrentDictionary<int, string> LanguageCodes = new();

    // Поиск потока с раскладкой у UWP-приложений перебирает дочерние окна. Он идёт под замком,
    // а состояние перебора лежит в полях: так обратный вызов EnumChildWindows обходится
    // без замыкания и без аллокаций на каждый опрос.
    private static readonly Lock LayoutGate = new();
    private static readonly NativeMethods.EnumWindowsProc CoreWindowCallback = FindCoreWindowCallback;
    private static readonly char[] ClassBuffer = new char[128];
    private static uint _coreThread;
    private static uint _fallbackThread;
    private static uint _hostPid;

    public static SystemSnapshot Capture()
    {
        var now = DateTime.Now;
        var (hasBattery, percent, charging) = ReadBattery();
        return new SystemSnapshot(now, hasBattery, percent, charging, ReadLayout(), ReadCapsLock());
    }

    /// <summary>Работает ли компьютер от батареи и включена ли экономия заряда Windows.</summary>
    public static (bool OnBattery, bool WindowsSaver) Power()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var status))
            return (false, false);

        var hasBattery = (status.BatteryFlag & NoBattery) == 0 && status.BatteryLifePercent <= 100;
        return (hasBattery && status.ACLineStatus == 0, status.SystemStatusFlag == 1);
    }

    /// <summary>Только батарея — для фонового слежения, без чтения раскладки и Caps Lock.</summary>
    public static (bool HasBattery, int Percent, bool Charging) Battery() => ReadBattery();

    private static (bool HasBattery, int Percent, bool Charging) ReadBattery()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var status))
            return (false, 0, false);

        var hasBattery = (status.BatteryFlag & NoBattery) == 0 && status.BatteryLifePercent <= 100;
        var percent = status.BatteryLifePercent > 100 ? 100 : status.BatteryLifePercent;
        var charging = hasBattery && status.ACLineStatus == 1;
        return (hasBattery, percent, charging);
    }

    private static string ReadLayout()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return "—";

        var threadId = NativeMethods.GetWindowThreadProcessId(foreground, out var hostPid);
        // У UWP-приложений (ApplicationFrameWindow) активная раскладка принадлежит дочернему CoreWindow.
        var uwpThread = FindCoreWindowThread(foreground, hostPid);
        if (uwpThread != 0)
            threadId = uwpThread;

        var layout = NativeMethods.GetKeyboardLayout(threadId);
        var languageId = (ushort)(layout.ToInt64() & 0xFFFF);
        if (languageId == 0)
            return "—";

        return LanguageCodes.GetOrAdd(languageId, ResolveLanguageCode);
    }

    private static uint FindCoreWindowThread(IntPtr hwnd, uint hostPid)
    {
        if (hostPid == 0)
            return 0;

        lock (LayoutGate)
        {
            if (!NativeMethods.GetWindowClassSpan(hwnd, ClassBuffer).SequenceEqual("ApplicationFrameWindow"))
                return 0;

            _coreThread = 0;
            _fallbackThread = 0;
            _hostPid = hostPid;
            NativeMethods.EnumChildWindows(hwnd, CoreWindowCallback, IntPtr.Zero);
            return _coreThread != 0 ? _coreThread : _fallbackThread;
        }
    }

    private static bool FindCoreWindowCallback(IntPtr child, IntPtr _)
    {
        var childThread = NativeMethods.GetWindowThreadProcessId(child, out var childPid);
        if (childPid == 0 || childPid == _hostPid)
            return true;

        if (NativeMethods.GetWindowClassSpan(child, ClassBuffer).SequenceEqual("Windows.UI.Core.CoreWindow"))
        {
            _coreThread = childThread;
            return false;
        }

        if (_fallbackThread == 0)
            _fallbackThread = childThread;

        return true;
    }

    private static string ResolveLanguageCode(int languageId)
    {
        try
        {
            var name = CultureInfo.GetCultureInfo(languageId).TwoLetterISOLanguageName;
            return string.IsNullOrWhiteSpace(name) ? "—" : name.ToUpperInvariant();
        }
        catch (CultureNotFoundException)
        {
            return languageId.ToString("X4", CultureInfo.InvariantCulture);
        }
    }

    private static bool ReadCapsLock()
    {
        return (NativeMethods.GetKeyState(VkCapital) & 1) != 0;
    }
}
