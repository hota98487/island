using Island.Platform.Native;

namespace Island.Platform.Display;

public static class MonitorLayout
{
    public static (int X, int Y) CursorPhysical()
    {
        NativeMethods.GetCursorPos(out var point);
        return (point.X, point.Y);
    }
}
