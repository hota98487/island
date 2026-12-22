using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Island.Platform.Native;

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
        if (Width <= 0 || Height <= 0 || Pixels.Length < Width * Height * 4)
            return new CapturedImage(Left, Top, 0, 0, []);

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
        if (Width <= 0 || Height <= 0 || Pixels.Length < Width * Height * 4)
            return (0, 0, 0);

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
    private static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] IhdrType = [(byte)'I', (byte)'H', (byte)'D', (byte)'R'];
    private static readonly byte[] IdatType = [(byte)'I', (byte)'D', (byte)'A', (byte)'T'];
    private static readonly byte[] IendType = [(byte)'I', (byte)'E', (byte)'N', (byte)'D'];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static IReadOnlyList<ScreenMonitor> Monitors()
    {
        var list = new List<ScreenMonitor>();
        Gdi.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref NativeMethods.NativeRect _, IntPtr _) =>
        {
            if (TryDescribeMonitor(handle, out var monitor))
                list.Add(monitor);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Монитор под курсором через прямой вызов MonitorFromPoint — без перечисления всех мониторов.</summary>
    public static ScreenMonitor MonitorAtCursor()
    {
        NativeMethods.GetCursorPos(out var point);
        var handle = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
        if (handle != IntPtr.Zero && TryDescribeMonitor(handle, out var monitor))
            return monitor;

        handle = NativeMethods.MonitorFromPoint(new NativeMethods.PixelPoint(0, 0), NativeMethods.MonitorDefaultToPrimary);
        if (handle != IntPtr.Zero && TryDescribeMonitor(handle, out monitor))
            return monitor;

        return new ScreenMonitor(IntPtr.Zero, 0, 0, 1920, 1080, 96, true);
    }

    public static CapturedImage Capture(ScreenMonitor monitor) => Capture(monitor.Left, monitor.Top, monitor.Width, monitor.Height);

    public static CapturedImage Capture(int left, int top, int width, int height, bool cursor = false)
    {
        if (width <= 0 || height <= 0)
            return new CapturedImage(left, top, 0, 0, []);

        using var grabber = new ScreenGrabber(left, top, width, height);
        grabber.Grab(cursor);
        var pixels = new byte[grabber.ByteCount];
        grabber.CopyTo(pixels);

        // BitBlt не заполняет альфа-канал — выставляем 0xFF по 4 байта за шаг.
        unsafe
        {
            fixed (byte* ptr = pixels)
            {
                var p = (uint*)ptr;
                var count = pixels.Length >> 2;
                for (var i = 0; i < count; i++)
                    p[i] |= 0xFF000000u;
            }
        }

        return new CapturedImage(left, top, width, height, pixels);
    }

    /// <summary>Кодирует BGRA32-снимок в PNG напрямую через встроенный ZLibStream (без GDI+ и WinForms).</summary>
    public static byte[] EncodePng(CapturedImage image)
    {
        var width = image.Width;
        var height = image.Height;
        if (width <= 0 || height <= 0 || image.Pixels.Length < width * height * 4)
            return [];

        using var compressed = new MemoryStream(Math.Max(1024, width * height / 2));
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rowLen = 1 + width * 4;
            var row = ArrayPool<byte>.Shared.Rent(rowLen);
            try
            {
                row[0] = 1; // Фильтр Sub (тип 1) — компактнее и быстрее на снимках интерфейса.
                var src = image.Pixels;
                var srcStride = width * 4;
                for (var y = 0; y < height; y++)
                {
                    var srcRow = y * srcStride;
                    byte pr = 0, pg = 0, pb = 0, pa = 0;
                    var dst = 1;
                    for (var x = 0; x < width; x++)
                    {
                        var i = srcRow + x * 4;
                        var b = src[i];
                        var g = src[i + 1];
                        var r = src[i + 2];
                        var a = src[i + 3];
                        row[dst++] = unchecked((byte)(r - pr));
                        row[dst++] = unchecked((byte)(g - pg));
                        row[dst++] = unchecked((byte)(b - pb));
                        row[dst++] = unchecked((byte)(a - pa));
                        pr = r;
                        pg = g;
                        pb = b;
                        pa = a;
                    }

                    zlib.Write(row, 0, rowLen);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(row);
            }
        }

        var idatLen = (int)compressed.Length;
        using var output = new MemoryStream(8 + 25 + 12 + idatLen + 12);
        output.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // 8 бит на канал
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(output, IhdrType, ihdr);
        WriteChunk(output, IdatType, compressed.GetBuffer().AsSpan(0, idatLen));
        WriteChunk(output, IendType, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    /// <summary>Увеличивает картинку с билинейным сглаживанием на чистом C# — мелкий текст распознаётся заметно лучше.</summary>
    public static unsafe CapturedImage Upscale(CapturedImage image, int factor)
    {
        var srcW = image.Width;
        var srcH = image.Height;
        if (factor <= 1 || srcW <= 0 || srcH <= 0 || image.Pixels.Length < srcW * srcH * 4)
            return image;

        var dstW = srcW * factor;
        var dstH = srcH * factor;
        var pixels = new byte[dstW * dstH * 4];
        var srcStride = srcW * 4;
        var dstStride = dstW * 4;

        var x0 = ArrayPool<int>.Shared.Rent(dstW);
        var x1 = ArrayPool<int>.Shared.Rent(dstW);
        var wx = ArrayPool<int>.Shared.Rent(dstW);
        try
        {
            for (var x = 0; x < dstW; x++)
            {
                var fx = Math.Clamp((x + 0.5) / factor - 0.5, 0.0, srcW - 1);
                var ix0 = (int)fx;
                var ix1 = Math.Min(ix0 + 1, srcW - 1);
                x0[x] = ix0 * 4;
                x1[x] = ix1 * 4;
                wx[x] = (int)Math.Round((fx - ix0) * 256.0);
            }

            fixed (byte* srcPtr = image.Pixels, dstPtr = pixels)
            {
                for (var y = 0; y < dstH; y++)
                {
                    var fy = Math.Clamp((y + 0.5) / factor - 0.5, 0.0, srcH - 1);
                    var iy0 = (int)fy;
                    var iy1 = Math.Min(iy0 + 1, srcH - 1);
                    var wy = (int)Math.Round((fy - iy0) * 256.0);
                    var invWy = 256 - wy;

                    var row0 = srcPtr + iy0 * srcStride;
                    var row1 = srcPtr + iy1 * srcStride;
                    var dstRow = dstPtr + y * dstStride;

                    for (var x = 0; x < dstW; x++)
                    {
                        var w1 = wx[x];
                        var w0 = 256 - w1;
                        var w00 = w0 * invWy;
                        var w10 = w1 * invWy;
                        var w01 = w0 * wy;
                        var w11 = w1 * wy;

                        var ox0 = x0[x];
                        var ox1 = x1[x];
                        var p00 = row0 + ox0;
                        var p10 = row0 + ox1;
                        var p01 = row1 + ox0;
                        var p11 = row1 + ox1;
                        var d = dstRow + x * 4;

                        d[0] = (byte)((p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11 + 32768) >> 16);
                        d[1] = (byte)((p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11 + 32768) >> 16);
                        d[2] = (byte)((p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11 + 32768) >> 16);
                        d[3] = (byte)((p00[3] * w00 + p10[3] * w10 + p01[3] * w01 + p11[3] * w11 + 32768) >> 16);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(x0);
            ArrayPool<int>.Shared.Return(x1);
            ArrayPool<int>.Shared.Return(wx);
        }

        return new CapturedImage(image.Left, image.Top, dstW, dstH, pixels);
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
        var now = DateTime.Now;
        var path = Path.Combine(folder, $"{prefix} {now:yyyy-MM-dd HH-mm-ss}.{extension}");
        if (!File.Exists(path))
            return path;

        var msPath = Path.Combine(folder, $"{prefix} {now:yyyy-MM-dd HH-mm-ss-fff}.{extension}");
        if (!File.Exists(msPath))
            return msPath;

        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(folder, $"{prefix} {now:yyyy-MM-dd HH-mm-ss-fff} ({i}).{extension}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(folder, $"{prefix} {now:yyyy-MM-dd HH-mm-ss}-{Guid.NewGuid().ToString("N")[..6]}.{extension}");
    }

    private static bool TryDescribeMonitor(IntPtr handle, out ScreenMonitor monitor)
    {
        var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (!NativeMethods.GetMonitorInfo(handle, ref info))
        {
            monitor = default;
            return false;
        }

        var dpi = NativeMethods.GetDpiForMonitor(handle, 0, out var dpiX, out _) == 0 && dpiX >= 96 ? dpiX : 96u;
        monitor = new ScreenMonitor(
            handle,
            info.Monitor.Left,
            info.Monitor.Top,
            info.Monitor.Right - info.Monitor.Left,
            info.Monitor.Bottom - info.Monitor.Top,
            dpi,
            (info.Flags & 1) != 0);
        return true;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        output.Write(header);
        output.Write(type);
        if (!data.IsEmpty)
            output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(header, Crc32(type, data));
        output.Write(header);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}

/// <summary>
/// Многоразовый захват одной области экрана через GDI. Контексты и растр создаются один раз,
/// поэтому запись экрана не выделяет память на каждый кадр.
/// </summary>
internal sealed class ScreenGrabber : IDisposable
{
    private const int MaxCachedHotspots = 64;

    private readonly int _left;
    private readonly int _top;
    private readonly int _width;
    private readonly int _height;
    private readonly Dictionary<IntPtr, (int X, int Y)> _hotspots = [];
    private IntPtr _screen;
    private IntPtr _memory;
    private IntPtr _bitmap;
    private IntPtr _previous;
    private IntPtr _bits;
    private bool _disposed;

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
        if (_screen == IntPtr.Zero)
            throw new InvalidOperationException("Не удалось получить контекст экрана для захвата.");

        _memory = Gdi.CreateCompatibleDC(_screen);
        if (_memory == IntPtr.Zero)
        {
            Gdi.ReleaseDC(IntPtr.Zero, _screen);
            _screen = IntPtr.Zero;
            throw new InvalidOperationException("Не удалось создать контекст памяти для захвата экрана.");
        }

        var info = new Gdi.BitmapInfoHeader
        {
            Size = Marshal.SizeOf<Gdi.BitmapInfoHeader>(),
            Width = width,
            Height = bottomUp ? height : -height, // отрицательная высота — строки сверху вниз
            Planes = 1,
            BitCount = 32
        };
        _bitmap = Gdi.CreateDIBSection(_screen, ref info, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            if (_bitmap != IntPtr.Zero)
            {
                Gdi.DeleteObject(_bitmap);
                _bitmap = IntPtr.Zero;
            }

            Gdi.DeleteDC(_memory);
            Gdi.ReleaseDC(IntPtr.Zero, _screen);
            _memory = IntPtr.Zero;
            _screen = IntPtr.Zero;
            throw new InvalidOperationException("Не удалось создать растр для захвата экрана.");
        }

        _previous = Gdi.SelectObject(_memory, _bitmap);
    }

    public int ByteCount => _width * _height * 4;

    public void Grab(bool drawCursor)
    {
        if (_disposed)
            return;

        Gdi.BitBlt(_memory, 0, 0, _width, _height, _screen, _left, _top, 0x00CC0020 | 0x40000000);
        if (drawCursor)
            DrawCursor();
    }

    public void CopyTo(byte[] destination)
    {
        if (_disposed || _bits == IntPtr.Zero)
            return;

        Marshal.Copy(_bits, destination, 0, Math.Min(destination.Length, ByteCount));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_memory != IntPtr.Zero && _previous != IntPtr.Zero)
        {
            Gdi.SelectObject(_memory, _previous);
            _previous = IntPtr.Zero;
        }

        if (_bitmap != IntPtr.Zero)
        {
            Gdi.DeleteObject(_bitmap);
            _bitmap = IntPtr.Zero;
        }

        if (_memory != IntPtr.Zero)
        {
            Gdi.DeleteDC(_memory);
            _memory = IntPtr.Zero;
        }

        if (_screen != IntPtr.Zero)
        {
            Gdi.ReleaseDC(IntPtr.Zero, _screen);
            _screen = IntPtr.Zero;
        }

        _bits = IntPtr.Zero;
        _hotspots.Clear();
    }

    private void DrawCursor()
    {
        var cursor = new Gdi.CursorInfo { Size = Marshal.SizeOf<Gdi.CursorInfo>() };
        if (!Gdi.GetCursorInfo(ref cursor) || (cursor.Flags & 1) == 0 || cursor.Cursor == IntPtr.Zero)
            return;

        // Кэшируем точку острия по HCURSOR — убирает 60–120 аллокаций HBITMAP в секунду при записи.
        if (!_hotspots.TryGetValue(cursor.Cursor, out var hot))
        {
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

            if (_hotspots.Count >= MaxCachedHotspots)
                _hotspots.Clear();
            hot = (hotX, hotY);
            _hotspots[cursor.Cursor] = hot;
        }

        Gdi.DrawIconEx(_memory, cursor.Position.X - _left - hot.X, cursor.Position.Y - _top - hot.Y, cursor.Cursor, 0, 0, 0, IntPtr.Zero, 3);
    }
}

internal static class Gdi
{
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
        public NativeMethods.PixelPoint Position;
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

    public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref NativeMethods.NativeRect rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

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
