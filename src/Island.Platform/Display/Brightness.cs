using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Display;

/// <summary>
/// Яркость экрана. У ноутбуков она меняется через WMI (встроенная панель), у внешних
/// мониторов — по DDC/CI, если монитор его поддерживает. Вызовы небыстрые (десятки
/// миллисекунд), поэтому звать их стоит из фонового потока.
/// </summary>
public static class Brightness
{
    private static bool _wmiMissing;

    /// <summary>Текущая яркость 0..100 либо null, если ею нельзя управлять.</summary>
    public static int? Get()
    {
        return GetWmi() ?? GetDdc();
    }

    public static bool Set(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        return SetWmi(percent) || SetDdc(percent);
    }

    // ── Встроенная панель (WMI) ──────────────────────────────────────────────

    private static int? GetWmi()
    {
        if (_wmiMissing)
            return null;

        try
        {
            dynamic services = Marshal.BindToMoniker(@"winmgmts:\\.\root\WMI");
            foreach (dynamic item in services.ExecQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                return Convert.ToInt32(item.CurrentBrightness);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or NotSupportedException)
        {
            // «Не поддерживается» — у настольного компьютера встроенной панели нет.
            _wmiMissing = true;
        }

        return null;
    }

    private static bool SetWmi(int percent)
    {
        if (_wmiMissing)
            return false;

        try
        {
            dynamic services = Marshal.BindToMoniker(@"winmgmts:\\.\root\WMI");
            var done = false;
            foreach (dynamic item in services.ExecQuery("SELECT * FROM WmiMonitorBrightnessMethods"))
            {
                item.WmiSetBrightness(1, percent);
                done = true;
            }

            return done;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or NotSupportedException)
        {
            _wmiMissing = true;
            return false;
        }
    }

    // ── Внешний монитор (DDC/CI) ─────────────────────────────────────────────

    private static int? GetDdc()
    {
        int? result = null;
        WithPhysicalMonitors(handle =>
        {
            if (result is null && GetMonitorBrightness(handle, out var min, out var current, out var max) && max > min)
                result = (int)Math.Round((current - min) * 100.0 / (max - min));
        });
        return result;
    }

    private static bool SetDdc(int percent)
    {
        var done = false;
        WithPhysicalMonitors(handle =>
        {
            if (GetMonitorBrightness(handle, out var min, out _, out var max) && max > min)
                done |= SetMonitorBrightness(handle, (uint)Math.Round(min + (max - min) * percent / 100.0));
        });
        return done;
    }

    /// <summary>Перебирает физические мониторы того экрана, на котором сейчас курсор.</summary>
    private static void WithPhysicalMonitors(Action<IntPtr> action)
    {
        NativeMethods.GetCursorPos(out var point);
        var screen = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(screen, out var count) || count == 0)
            return;

        var monitors = new PhysicalMonitor[count];
        if (!GetPhysicalMonitorsFromHMONITOR(screen, count, monitors))
            return;

        try
        {
            foreach (var monitor in monitors)
                action(monitor.Handle);
        }
        finally
        {
            DestroyPhysicalMonitors(count, monitors);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [DllImport("dxva2.dll")]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitor[] monitors);

    [DllImport("dxva2.dll")]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum);

    [DllImport("dxva2.dll")]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);

    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)]
    private static extern bool DestroyPhysicalMonitors(uint count, [In] PhysicalMonitor[] monitors);
}
