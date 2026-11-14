using System.Globalization;
using Island.Core.Status;
using Island.Platform.Native;

namespace Island.Platform.Status;

/// <summary>Часы, батарея, раскладка активного окна и Caps Lock.</summary>
public static class SystemStatusReader
{
    private const int VkCapital = 0x14;
    private const byte NoBattery = 128;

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
        var threadId = foreground == IntPtr.Zero
            ? 0
            : NativeMethods.GetWindowThreadProcessId(foreground, out _);

        var layout = NativeMethods.GetKeyboardLayout(threadId);
        var languageId = (ushort)(layout.ToInt64() & 0xFFFF);
        if (languageId == 0)
            return "—";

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
