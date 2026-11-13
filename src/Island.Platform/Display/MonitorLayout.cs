using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Display;

public static class MonitorLayout
{
    public static MonitorDip Primary()
    {
        var handle = NativeMethods.MonitorFromPoint(new NativeMethods.PixelPoint(0, 0), NativeMethods.MonitorDefaultToPrimary);
        return Describe(handle);
    }

    public static MonitorDip FromPoint(int physicalX, int physicalY)
    {
        var handle = NativeMethods.MonitorFromPoint(
            new NativeMethods.PixelPoint(physicalX, physicalY),
            NativeMethods.MonitorDefaultToNearest);
        return Describe(handle);
    }

    public static (int X, int Y) CursorPhysical()
    {
        NativeMethods.GetCursorPos(out var point);
        return (point.X, point.Y);
    }

    private static MonitorDip Describe(IntPtr handle)
    {
        var info = new NativeMethods.MonitorInfo
        {
            Size = Marshal.SizeOf<NativeMethods.MonitorInfo>()
        };

        if (!NativeMethods.GetMonitorInfo(handle, ref info))
        {
            return new MonitorDip(handle, 0, 0, 1920, 1080, 0, 0, 1920, 1040, 96);
        }

        var dpi = 96u;
        if (NativeMethods.GetDpiForMonitor(handle, 0, out var dpiX, out _) == 0 && dpiX >= 96)
            dpi = dpiX;

        static double Dip(int px, uint dpi) => px * 96.0 / dpi;

        var left = Dip(info.Monitor.Left, dpi);
        var top = Dip(info.Monitor.Top, dpi);
        var workLeft = Dip(info.Work.Left, dpi);
        var workTop = Dip(info.Work.Top, dpi);

        return new MonitorDip(
            handle,
            left,
            top,
            Dip(info.Monitor.Right, dpi) - left,
            Dip(info.Monitor.Bottom, dpi) - top,
            workLeft,
            workTop,
            Dip(info.Work.Right, dpi) - workLeft,
            Dip(info.Work.Bottom, dpi) - workTop,
            dpi);
    }
}
