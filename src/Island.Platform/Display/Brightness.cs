using System.Collections;
using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Display;

/// <summary>
/// Яркость экрана. У ноутбуков для встроенной панели используется WMI, для внешних
/// мониторов — DDC/CI (если монитор его поддерживает). Вызовы небыстрые (десятки
/// миллисекунд), поэтому звать их стоит из фонового потока.
/// </summary>
public static class Brightness
{
    private const long WmiCooldownMs = 30_000;
    private const int MaxCachedMonitors = 16;
    private const uint QdcOnlyActivePaths = 2;
    private const uint DisplayConfigDeviceInfoGetSourceName = 1;

    private static readonly object DdcGate = new();
    private static readonly Dictionary<IntPtr, (uint Min, uint Max)> DdcRanges = [];
    private static long _wmiRetryAfter;

    /// <summary>Текущая яркость 0..100 либо null, если ею нельзя управлять.</summary>
    public static int? Get()
    {
        var screen = CursorMonitor();
        var internalPanel = IsInternalMonitor(screen);
        if (internalPanel == false)
            return GetDdc(screen);

        return GetWmi() ?? GetDdc(screen);
    }

    public static bool Set(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        var screen = CursorMonitor();
        var internalPanel = IsInternalMonitor(screen);
        if (internalPanel == false)
            return SetDdc(screen, percent);

        return SetWmi(percent) || SetDdc(screen, percent);
    }

    // ── Встроенная панель (WMI) ──────────────────────────────────────────────

    private static int? GetWmi()
    {
        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref _wmiRetryAfter))
            return null;

        object? services = null;
        object? results = null;
        try
        {
            services = Marshal.BindToMoniker(@"winmgmts:\\.\root\WMI");
            results = ((dynamic)services).ExecQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness");
            int? value = null;
            foreach (var item in (IEnumerable)results)
            {
                try
                {
                    value ??= Convert.ToInt32(((dynamic)item).CurrentBrightness);
                }
                finally
                {
                    ReleaseCom(item);
                }
            }

            if (value is not null)
            {
                Volatile.Write(ref _wmiRetryAfter, 0);
                return value;
            }

            Volatile.Write(ref _wmiRetryAfter, now + WmiCooldownMs);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or NotSupportedException)
        {
            // «Не поддерживается» — повторим не раньше чем через 30 с (например, после подключения дисплея).
            Volatile.Write(ref _wmiRetryAfter, now + WmiCooldownMs);
        }
        finally
        {
            ReleaseCom(results);
            ReleaseCom(services);
        }

        return null;
    }

    private static bool SetWmi(int percent)
    {
        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref _wmiRetryAfter))
            return false;

        object? services = null;
        object? results = null;
        try
        {
            services = Marshal.BindToMoniker(@"winmgmts:\\.\root\WMI");
            results = ((dynamic)services).ExecQuery("SELECT * FROM WmiMonitorBrightnessMethods");
            var done = false;
            foreach (var item in (IEnumerable)results)
            {
                try
                {
                    ((dynamic)item).WmiSetBrightness(1, percent);
                    done = true;
                }
                finally
                {
                    ReleaseCom(item);
                }
            }

            Volatile.Write(ref _wmiRetryAfter, done ? 0 : now + WmiCooldownMs);
            return done;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or NotSupportedException)
        {
            Volatile.Write(ref _wmiRetryAfter, now + WmiCooldownMs);
            return false;
        }
        finally
        {
            ReleaseCom(results);
            ReleaseCom(services);
        }
    }

    // ── Внешний монитор (DDC/CI) ─────────────────────────────────────────────

    private static int? GetDdc(IntPtr screen)
    {
        if (screen == IntPtr.Zero)
            return null;

        lock (DdcGate)
        {
            int? result = null;
            WithPhysicalMonitors(screen, handle =>
            {
                if (result is null && GetMonitorBrightness(handle, out var min, out var current, out var max) && max > min)
                {
                    CacheRangeLocked(screen, min, max);
                    result = (int)Math.Round((current - min) * 100.0 / (max - min));
                }
            });
            return result;
        }
    }

    private static bool SetDdc(IntPtr screen, int percent)
    {
        if (screen == IntPtr.Zero)
            return false;

        lock (DdcGate)
        {
            var done = false;
            WithPhysicalMonitors(screen, handle =>
            {
                // Если диапазон (min, max) уже закэширован для этого HMONITOR — экономим половину I2C-запросов.
                if (DdcRanges.TryGetValue(screen, out var cached) && cached.Max > cached.Min)
                {
                    var target = (uint)Math.Round(cached.Min + (cached.Max - cached.Min) * percent / 100.0);
                    if (SetMonitorBrightness(handle, target))
                    {
                        done = true;
                        return;
                    }

                    DdcRanges.Remove(screen);
                }

                if (GetMonitorBrightness(handle, out var min, out _, out var max) && max > min)
                {
                    CacheRangeLocked(screen, min, max);
                    done |= SetMonitorBrightness(handle, (uint)Math.Round(min + (max - min) * percent / 100.0));
                }
            });
            return done;
        }
    }

    private static void CacheRangeLocked(IntPtr screen, uint min, uint max)
    {
        if (DdcRanges.Count >= MaxCachedMonitors && !DdcRanges.ContainsKey(screen))
            DdcRanges.Clear();
        DdcRanges[screen] = (min, max);
    }

    /// <summary>Перебирает физические мониторы указанного экрана.</summary>
    private static void WithPhysicalMonitors(IntPtr screen, Action<IntPtr> action)
    {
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

    private static IntPtr CursorMonitor()
    {
        NativeMethods.GetCursorPos(out var point);
        return NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
    }

    /// <summary>
    /// Определяет по DisplayConfig, является ли монитор под курсором встроенной матрицей ноутбука
    /// (eDP / LVDS / Internal) или внешним дисплеем (HDMI / DisplayPort / DVI / VGA).
    /// </summary>
    private static bool? IsInternalMonitor(IntPtr screen)
    {
        if (screen == IntPtr.Zero)
            return null;

        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfoEx(screen, ref info) || string.IsNullOrEmpty(info.DeviceName))
            return null;

        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0 || pathCount == 0)
                return null;

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return null;

            for (var i = 0; i < pathCount; i++)
            {
                var sourceName = new DisplayConfigSourceDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = DisplayConfigDeviceInfoGetSourceName,
                        Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                        AdapterId = paths[i].SourceInfo.AdapterId,
                        Id = paths[i].SourceInfo.Id
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref sourceName) != 0)
                    continue;

                if (string.Equals(sourceName.ViewGdiDeviceName, info.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    // 6 = LVDS, 11 = DisplayPort Embedded (eDP), 13 = UDI Embedded, 0x80000000 = Internal.
                    var tech = paths[i].TargetInfo.OutputTechnology;
                    return tech is 6u or 11u or 13u or 0x80000000u;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return null;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeMethods.NativeRect Monitor;
        public NativeMethods.NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public ulong Data0;
        public ulong Data1;
        public ulong Data2;
        public ulong Data3;
        public ulong Data4;
        public ulong Data5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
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

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoEx(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);
}
