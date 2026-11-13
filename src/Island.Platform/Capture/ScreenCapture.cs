using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Island.Platform.Capture;

/// <summary>Снимок части экрана: пиксели BGRA сверху вниз, без выравнивания строк.</summary>
public sealed class CapturedImage
{
    public CapturedImage(int left, int top, int width, int height, byte[] pixels)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    /// <summary>Положение на экране в физических пикселях.</summary>
    public int Left { get; }

    public int Top { get; }

    public int Width { get; }

    public int Height { get; }

    public byte[] Pixels { get; }

    public int Stride => Width * 4;

    public CapturedImage Crop(int x, int y, int width, int height)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        width = Math.Clamp(width, 1, Width - x);
        height = Math.Clamp(height, 1, Height - y);
        var result = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(Pixels, ((y + row) * Width + x) * 4, result, row * width * 4, width * 4);
        return new CapturedImage(Left + x, Top + y, width, height, result);
    }

    public (byte R, byte G, byte B) ColorAt(int x, int y)
    {
        var offset = (Math.Clamp(y, 0, Height - 1) * Width + Math.Clamp(x, 0, Width - 1)) * 4;
        return (Pixels[offset + 2], Pixels[offset + 1], Pixels[offset]);
    }
}

/// <summary>Монитор в физических пикселях.</summary>
public readonly record struct ScreenMonitor(IntPtr Handle, int Left, int Top, int Width, int Height, uint Dpi, bool Primary)
{
    public double Scale => Dpi / 96.0;

    public bool Contains(int x, int y) => x >= Left && x < Left + Width && y >= Top && y < Top + Height;
}

public static class ScreenCapture
{
    public static IReadOnlyList<ScreenMonitor> Monitors()
    {
        var list = new List<ScreenMonitor>();
        Gdi.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref Gdi.Rect _, IntPtr _) =>
        {
            var info = new Gdi.MonitorInfo { Size = Marshal.SizeOf<Gdi.MonitorInfo>() };
            if (Gdi.GetMonitorInfo(handle, ref info))
            {
                var dpi = Gdi.GetDpiForMonitor(handle, 0, out var dpiX, out _) == 0 && dpiX >= 96 ? dpiX : 96u;
                list.Add(new ScreenMonitor(
                    handle,
                    info.Monitor.Left,
                    info.Monitor.Top,
                    info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top,
                    dpi,
                    (info.Flags & 1) != 0));
            }

            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static ScreenMonitor MonitorAtCursor()
    {
        Gdi.GetCursorPos(out var point);
        var monitors = Monitors();
        foreach (var monitor in monitors)
        {
            if (monitor.Contains(point.X, point.Y))
                return monitor;
        }

        return monitors.FirstOrDefault(monitor => monitor.Primary, monitors.Count > 0 ? monitors[0] : new ScreenMonitor(IntPtr.Zero, 0, 0, 1920, 1080, 96, true));
    }

    public static CapturedImage Capture(ScreenMonitor monitor) => Capture(monitor.Left, monitor.Top, monitor.Width, monitor.Height);

    public static CapturedImage Capture(int left, int top, int width, int height, bool cursor = false)
    {
        using var grabber = new ScreenGrabber(left, top, width, height);
        grabber.Grab(cursor);
        var pixels = new byte[grabber.ByteCount];
        grabber.CopyTo(pixels);

        // BitBlt не заполняет альфа-канал — без этого PNG получился бы прозрачным.
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        return new CapturedImage(left, top, width, height, pixels);
    }

    public static byte[] EncodePng(CapturedImage image)
    {
        var handle = GCHandle.Alloc(image.Pixels, GCHandleType.Pinned);
        try
        {
            using var bitmap = new Bitmap(image.Width, image.Height, image.Stride, PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>Увеличивает картинку с бикубическим сглаживанием — мелкий текст распознаётся заметно лучше.</summary>
    public static CapturedImage Upscale(CapturedImage image, int factor)
    {
        var width = image.Width * factor;
        var height = image.Height * factor;
        var handle = GCHandle.Alloc(image.Pixels, GCHandleType.Pinned);
        try
        {
            using var source = new Bitmap(image.Width, image.Height, image.Stride, PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var target = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(target))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            }

            var data = target.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var pixels = new byte[width * height * 4];
                for (var row = 0; row < height; row++)
                    Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * width * 4, width * 4);
                return new CapturedImage(image.Left, image.Top, width, height, pixels);
            }
            finally
            {
                target.UnlockBits(data);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>Папка для снимков и записей: заданная в настройках либо «Изображения\Island».</summary>
    public static string OutputFolder(string? custom)
    {
        var folder = string.IsNullOrWhiteSpace(custom)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Island")
            : custom;
        Directory.CreateDirectory(folder);
        return folder;
    }

    public static string NewFileName(string folder, string prefix, string extension)
    {
        return Path.Combine(folder, $"{prefix} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.{extension}");
    }
}

/// <summary>
/// Многоразовый захват одной области экрана через GDI. Контексты и растр создаются один раз,
/// поэтому запись экрана не выделяет память на каждый кадр.
/// </summary>
internal sealed class ScreenGrabber : IDisposable
{
    private readonly int _left;
    private readonly int _top;
    private readonly int _width;
    private readonly int _height;
    private readonly IntPtr _screen;
    private readonly IntPtr _memory;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _previous;
    private readonly IntPtr _bits;

    /// <param name="bottomUp">
    /// Истина — строки снизу вверх. Так ждёт несжатое видео системный кодировщик:
    /// кадр «сверху вниз» в записи оказался бы перевёрнутым.
    /// </param>
    public ScreenGrabber(int left, int top, int width, int height, bool bottomUp = false)
    {
        _left = left;
        _top = top;
        _width = width;
        _height = height;
        _screen = Gdi.GetDC(IntPtr.Zero);
        _memory = Gdi.CreateCompatibleDC(_screen);
        var info = new Gdi.BitmapInfoHeader
        {
            Size = Marshal.SizeOf<Gdi.BitmapInfoHeader>(),
            Width = width,
            Height = bottomUp ? height : -height, // отрицательная высота — строки сверху вниз
            Planes = 1,
            BitCount = 32
        };
        _bitmap = Gdi.CreateDIBSection(_screen, ref info, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
            throw new InvalidOperationException("Не удалось создать растр для захвата экрана.");
        _previous = Gdi.SelectObject(_memory, _bitmap);
    }

    public int ByteCount => _width * _height * 4;

    public void Grab(bool drawCursor)
    {
        Gdi.BitBlt(_memory, 0, 0, _width, _height, _screen, _left, _top, 0x00CC0020 | 0x40000000);
        if (drawCursor)
            DrawCursor();
    }

    public void CopyTo(byte[] destination) => Marshal.Copy(_bits, destination, 0, Math.Min(destination.Length, ByteCount));

    public void Dispose()
    {
        Gdi.SelectObject(_memory, _previous);
        Gdi.DeleteObject(_bitmap);
        Gdi.DeleteDC(_memory);
        Gdi.ReleaseDC(IntPtr.Zero, _screen);
    }

    private void DrawCursor()
    {
        var cursor = new Gdi.CursorInfo { Size = Marshal.SizeOf<Gdi.CursorInfo>() };
        if (!Gdi.GetCursorInfo(ref cursor) || (cursor.Flags & 1) == 0 || cursor.Cursor == IntPtr.Zero)
            return;

        var hotX = 0;
        var hotY = 0;
        if (Gdi.GetIconInfo(cursor.Cursor, out var icon))
        {
            hotX = icon.HotspotX;
            hotY = icon.HotspotY;
            if (icon.Mask != IntPtr.Zero)
                Gdi.DeleteObject(icon.Mask);
            if (icon.Color != IntPtr.Zero)
                Gdi.DeleteObject(icon.Color);
        }

        Gdi.DrawIconEx(_memory, cursor.Position.X - _left - hotX, cursor.Position.Y - _top - hotY, cursor.Cursor, 0, 0, 0, IntPtr.Zero, 3);
    }
}

internal static class Gdi
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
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
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public Point Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IconInfo
    {
        public bool IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr dc, IntPtr value);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr value);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr dc);

    [DllImport("user32.dll")]
    public static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    public static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

    [DllImport("user32.dll")]
    public static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, int step, IntPtr brush, int flags);
}
