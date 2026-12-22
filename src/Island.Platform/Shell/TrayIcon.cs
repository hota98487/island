using System.Runtime.InteropServices;
using Island.Platform.Native;
using Microsoft.Win32;

namespace Island.Platform.Shell;

/// <summary>Пункт меню трея. Пустой текст — разделитель.</summary>
public sealed record TrayItem(string Text, Action? Run = null, bool Checked = false);

/// <summary>
/// Значок в трее — постоянный способ добраться до острова, у которого нет кнопки на панели задач.
/// Левый щелчок раскрывает панель, правый открывает меню. Автоматически восстанавливается при
/// перезапуске explorer.exe (сообщение TaskbarCreated) и подстраивается под DPI и тему панели задач.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    public const int CallbackMessage = 0x8000 + 24;

    private const uint IconId = 1;
    private const uint MfChecked = 0x00000008;
    private const uint WmSettingChange = 0x001A;
    private const uint WmDpiChanged = 0x02E0;
    private const uint WmNcDestroy = 0x0082;
    private const nuint SubclassId = 0x49534C44;

    /// <summary>Системный код сообщения «TaskbarCreated», рассылаемого после перезапуска explorer.exe.</summary>
    public static uint TaskbarCreatedMessage { get; } = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

    private readonly IntPtr _hwnd;
    private readonly SubclassProc _subclassProc;
    private IntPtr _icon;
    private bool _added;
    private bool _subclassed;
    private bool _lightTaskbar;
    private int _iconSize;
    private bool _disposed;

    public TrayIcon(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _subclassProc = OnSubclassMessage;
        _lightTaskbar = IsLightTaskbar();
        _iconSize = ResolveIconSize();
        _icon = CreateIcon(_iconSize, _lightTaskbar);

        var data = CreateData();
        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NimAdd, ref data);

        if (_hwnd != IntPtr.Zero)
            _subclassed = SetWindowSubclass(_hwnd, _subclassProc, SubclassId, IntPtr.Zero);
    }

    /// <summary>Левый щелчок по значку.</summary>
    public event Action? Clicked;

    /// <summary>Меню строится заново при каждом открытии — так в нём всегда актуальные отметки.</summary>
    public Func<IReadOnlyList<TrayItem>>? Menu { get; set; }

    public void Handle(IntPtr lParam)
    {
        var message = (uint)(lParam.ToInt64() & 0xFFFF);
        if (message == NativeMethods.WmLButtonUp)
        {
            Clicked?.Invoke();
            return;
        }

        if (message == NativeMethods.WmRButtonUp)
            ShowMenu();
    }

    /// <summary>Повторно регистрирует значок в трее (например, после перезапуска explorer.exe).</summary>
    public void ReAdd()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;

        RebuildIcon(force: true);
        var data = CreateData();
        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NimAdd, ref data);
    }

    /// <summary>Перерисовывает значок, если изменился DPI или светлая/тёмная тема панели задач.</summary>
    public void RefreshIcon()
    {
        if (_disposed || !_added)
            return;

        if (!RebuildIcon(force: false))
            return;

        var data = CreateData();
        NativeMethods.Shell_NotifyIcon(NativeMethods.NimModify, ref data);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DetachSubclass();

        if (_added)
        {
            var data = CreateData();
            NativeMethods.Shell_NotifyIcon(NativeMethods.NimDelete, ref data);
            _added = false;
        }

        if (_icon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    private IntPtr OnSubclassMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, nuint subclassId, IntPtr refData)
    {
        if (!_disposed)
        {
            if (TaskbarCreatedMessage != 0 && msg == TaskbarCreatedMessage)
                ReAdd();
            else if (msg is WmSettingChange or WmDpiChanged)
                RefreshIcon();
            else if (msg == WmNcDestroy)
                DetachSubclass();
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private void DetachSubclass()
    {
        if (!_subclassed || _hwnd == IntPtr.Zero)
            return;

        _subclassed = false;
        RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
    }

    private bool RebuildIcon(bool force)
    {
        var light = IsLightTaskbar();
        var size = ResolveIconSize();
        if (!force && light == _lightTaskbar && size == _iconSize && _icon != IntPtr.Zero)
            return false;

        var replacement = CreateIcon(size, light);
        if (replacement == IntPtr.Zero)
            return false;

        var previous = _icon;
        _icon = replacement;
        _lightTaskbar = light;
        _iconSize = size;
        if (previous != IntPtr.Zero)
            NativeMethods.DestroyIcon(previous);
        return true;
    }

    private void ShowMenu()
    {
        var items = Menu?.Invoke();
        if (items is null || items.Count == 0)
            return;

        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Text.Length == 0)
                {
                    NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
                    continue;
                }

                var flags = NativeMethods.MfString;
                if (item.Run is null)
                    flags |= NativeMethods.MfGrayed;
                if (item.Checked)
                    flags |= MfChecked;
                NativeMethods.AppendMenu(menu, flags, (uint)(i + 1), item.Text);
            }

            NativeMethods.GetCursorPos(out var point);
            NativeMethods.SetForegroundWindow(_hwnd);
            var command = NativeMethods.TrackPopupMenu(
                menu,
                NativeMethods.TpmReturnCmd | NativeMethods.TpmNonotify | NativeMethods.TpmRightButton,
                point.X,
                point.Y,
                0,
                _hwnd,
                IntPtr.Zero);

            // Без WM_NULL меню трея иногда остаётся «прилипшим».
            NativeMethods.PostMessage(_hwnd, NativeMethods.WmNull, IntPtr.Zero, IntPtr.Zero);

            if (command > 0 && command <= items.Count)
                items[(int)command - 1].Run?.Invoke();
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    private NativeMethods.NotifyIconData CreateData()
    {
        return new NativeMethods.NotifyIconData
        {
            Size = Marshal.SizeOf<NativeMethods.NotifyIconData>(),
            Hwnd = _hwnd,
            Id = IconId,
            Flags = NativeMethods.NifMessage | NativeMethods.NifIcon | NativeMethods.NifTip,
            CallbackMessage = CallbackMessage,
            Icon = _icon,
            Tip = "Island"
        };
    }

    private static int ResolveIconSize()
    {
        var metric = NativeMethods.GetSystemMetrics(NativeMethods.SmCxSmIcon);
        return metric > 0 ? Math.Clamp(metric, 16, 64) : 32;
    }

    private static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Рисует сглаженную пилюлю с глазками в памяти (4×4 суперсэмплинг по SDF, BGRA32)
    /// и собирает нативный HICON через CreateDIBSection + CreateIconIndirect — без System.Drawing.
    /// </summary>
    private static IntPtr CreateIcon(int size, bool lightTaskbar)
    {
        var pixels = new byte[size * size * 4];
        var cx = size * 0.5;
        var cy = size * 0.5;
        var pillW = size * 0.88;
        var pillH = size * 0.44;
        var radius = pillH * 0.5;
        var halfSeg = Math.Max(0, (pillW - pillH) * 0.5);
        var borderHalf = Math.Max(0.55, size * 0.036);
        var eyeOffset = pillW * 0.16;
        var eyeRadius = Math.Max(1.0, pillH * 0.17);

        // На тёмной панели задач — светлый чёткий ободок; на светлой — тёмная капсула с мягким контуром.
        var (fillR, fillG, fillB) = lightTaskbar ? (24.0, 24.0, 30.0) : (16.0, 16.0, 20.0);
        var (rimR, rimG, rimB) = lightTaskbar ? (12.0, 12.0, 16.0) : (242.0, 244.0, 250.0);
        const double eyeR = 255.0, eyeG = 255.0, eyeB = 255.0;

        for (var py = 0; py < size; py++)
        {
            for (var px = 0; px < size; px++)
            {
                double sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                for (var sy = 0; sy < 4; sy++)
                {
                    var y = py + (sy + 0.5) * 0.25;
                    var dy = y - cy;
                    for (var sx = 0; sx < 4; sx++)
                    {
                        var x = px + (sx + 0.5) * 0.25;
                        var dx = Math.Max(0.0, Math.Abs(x - cx) - halfSeg);
                        var dist = Math.Sqrt(dx * dx + dy * dy) - radius;
                        if (dist > borderHalf)
                            continue;

                        double sr, sg, sb;
                        if (dist >= -borderHalf)
                        {
                            sr = rimR;
                            sg = rimG;
                            sb = rimB;
                        }
                        else
                        {
                            var lx = x - (cx - eyeOffset);
                            var rx = x - (cx + eyeOffset);
                            var inEye = lx * lx + dy * dy <= eyeRadius * eyeRadius
                                        || rx * rx + dy * dy <= eyeRadius * eyeRadius;
                            if (inEye)
                            {
                                sr = eyeR;
                                sg = eyeG;
                                sb = eyeB;
                            }
                            else
                            {
                                sr = fillR;
                                sg = fillG;
                                sb = fillB;
                            }
                        }

                        sumR += sr;
                        sumG += sg;
                        sumB += sb;
                        sumA += 1.0;
                    }
                }

                if (sumA <= 0)
                    continue;

                var offset = (py * size + px) * 4;
                pixels[offset] = (byte)Math.Clamp((int)Math.Round(sumB / sumA), 0, 255);
                pixels[offset + 1] = (byte)Math.Clamp((int)Math.Round(sumG / sumA), 0, 255);
                pixels[offset + 2] = (byte)Math.Clamp((int)Math.Round(sumR / sumA), 0, 255);
                pixels[offset + 3] = (byte)Math.Clamp((int)Math.Round(sumA * (255.0 / 16.0)), 0, 255);
            }
        }

        var header = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = size,
            Height = -size, // строки сверху вниз
            Planes = 1,
            BitCount = 32
        };

        var screenDc = GetDC(IntPtr.Zero);
        var colorBitmap = IntPtr.Zero;
        var maskBitmap = IntPtr.Zero;
        try
        {
            colorBitmap = CreateDIBSection(screenDc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (colorBitmap == IntPtr.Zero || bits == IntPtr.Zero)
                return IntPtr.Zero;

            Marshal.Copy(pixels, 0, bits, pixels.Length);

            // Монохромная маска из нулей (выравнивание строк по 16 бит): прозрачность задаётся альфа-каналом DIB.
            var maskStride = ((size + 15) / 16) * 2;
            var maskBits = new byte[maskStride * size];
            maskBitmap = CreateBitmap(size, size, 1, 1, maskBits);
            if (maskBitmap == IntPtr.Zero)
                return IntPtr.Zero;

            var info = new IconInfo
            {
                IsIcon = true,
                HotspotX = 0,
                HotspotY = 0,
                Mask = maskBitmap,
                Color = colorBitmap
            };
            return CreateIconIndirect(ref info);
        }
        finally
        {
            if (maskBitmap != IntPtr.Zero)
                DeleteObject(maskBitmap);
            if (colorBitmap != IntPtr.Zero)
                DeleteObject(colorBitmap);
            if (screenDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, nuint subclassId, IntPtr refData);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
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
    private struct IconInfo
    {
        public bool IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint subclassId, IntPtr refData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint subclassId);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitCount, byte[] bits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);
}
