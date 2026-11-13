namespace Island.Platform.Display;

/// <summary>
/// Монитор в логических пикселях WPF (96 DPI).
/// Физические пиксели уже пересчитаны через DPI этого монитора.
/// </summary>
public readonly record struct MonitorDip(
    IntPtr Handle,
    double Left,
    double Top,
    double Width,
    double Height,
    double WorkLeft,
    double WorkTop,
    double WorkWidth,
    double WorkHeight,
    uint Dpi);
