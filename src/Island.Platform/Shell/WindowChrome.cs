using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>Прямоугольник окна в физических пикселях экрана (Win32 RECT).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public readonly int Width => Right - Left;

    public readonly int Height => Bottom - Top;
}

/// <summary>
/// Стили оверлея: не активируется по щелчку, не попадает в Alt+Tab, может пропускать клики сквозь себя.
/// Здесь же горячие клавиши, скрытие от записи экрана и атрибуты DWM (тёмный заголовок, скругления, фон).
/// </summary>
public static class WindowChrome
{
    public const int MouseActivateMessage = 0x0021;
    public const int MouseActivateDoNot = 3;
    public const int HotkeyMessage = 0x0312;
    public const int ClipboardUpdateMessage = 0x031D;
    public const int CopyDataMessage = 0x004A;

    public const int ModControl = 0x0002;
    public const int ModAlt = 0x0001;
    public const int ModShift = 0x0004;
    private const int ModNoRepeat = 0x4000;

    public static void ApplyOverlay(IntPtr hwnd)
    {
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        style |= NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, new IntPtr(style));

        var excludeFromPeek = 1;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaExcludedFromPeek, ref excludeFromPeek, sizeof(int));
        FrameChanged(hwnd);
    }

    public static void SetClickThrough(IntPtr hwnd, bool enabled)
    {
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        var updated = enabled
            ? style | NativeMethods.WsExTransparent
            : style & ~NativeMethods.WsExTransparent;

        if (updated == style)
            return;

        // WS_EX_TRANSPARENT действует на hit-testing сразу — SWP_FRAMECHANGED тут не нужен и только дёргает DWM.
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, new IntPtr(updated));
    }

    /// <summary>Скрывает окно от снимков и записи экрана (Windows 10 2004 и новее).</summary>
    public static void SetExcludedFromCapture(IntPtr hwnd, bool excluded)
    {
        SetWindowDisplayAffinity(hwnd, excluded ? 0x11u : 0u);
    }

    /// <summary>Ставит окно в точку экрана в физических пикселях, не меняя размера и порядка.</summary>
    public static void MoveTo(IntPtr hwnd, int x, int y)
    {
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | 0x0004);
    }

    /// <summary>Ставит окно в прямоугольник экрана в физических пикселях поверх остальных.</summary>
    public static void Place(IntPtr hwnd, int x, int y, int width, int height)
    {
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HwndTopmost, x, y, width, height, NativeMethods.SwpNoActivate);
    }

    public static (int Left, int Top, int Right, int Bottom) Bounds(IntPtr hwnd)
    {
        return NativeMethods.GetWindowRect(hwnd, out var rect) ? (rect.Left, rect.Top, rect.Right, rect.Bottom) : (0, 0, 0, 0);
    }

    /// <summary>Видимые границы окна без невидимой тени рамки (DWMWA_EXTENDED_FRAME_BOUNDS, с откатом на GetWindowRect).</summary>
    public static bool GetExtendedFrameBounds(IntPtr hwnd, out RECT rect)
    {
        if (NativeMethods.DwmGetWindowAttributeRect(hwnd, NativeMethods.DwmwaExtendedFrameBounds, out var native, Marshal.SizeOf<NativeMethods.NativeRect>()) == 0
            || NativeMethods.GetWindowRect(hwnd, out native))
        {
            rect = new RECT { Left = native.Left, Top = native.Top, Right = native.Right, Bottom = native.Bottom };
            return true;
        }

        rect = default;
        return false;
    }

    /// <summary>Включает или выключает тёмный системный заголовок окна (Windows 10 1809+ / Windows 11).</summary>
    public static void SetImmersiveDarkMode(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero)
            return;

        var value = dark ? 1 : 0;
        if (NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaUseImmersiveDarkModeLegacy, ref value, sizeof(int));
    }

    /// <summary>Задаёт стиль скругления углов окна на Windows 11 (DWMWA_WINDOW_CORNER_PREFERENCE: 0..3).</summary>
    public static void SetCornerPreference(IntPtr hwnd, int pref)
    {
        if (hwnd == IntPtr.Zero || Environment.OSVersion.Version.Build < 22000)
            return;

        var value = pref;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaWindowCornerPreference, ref value, sizeof(int));
    }

    /// <summary>Задаёт системный материал фона окна на Windows 11 22H2+ (DWMWA_SYSTEMBACKDROP_TYPE: 0..4).</summary>
    public static void SetSystemBackdrop(IntPtr hwnd, int backdropType)
    {
        if (hwnd == IntPtr.Zero || Environment.OSVersion.Version.Build < 22621)
            return;

        var value = backdropType;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaSystemBackdropType, ref value, sizeof(int));
    }

    /// <summary>Возвращает окно наверх стопки «поверх всех»: панель задач и другие оверлеи могут его перекрыть.</summary>
    public static void BringToTop(IntPtr hwnd) => FrameChanged(hwnd);

    /// <summary>Глобальная горячая клавиша. Ложь — сочетание уже занято другой программой.</summary>
    /// <param name="repeat">Истина — удержание клавиши повторяет действие (громкость, яркость).</param>
    public static bool TryRegisterHotkey(IntPtr hwnd, int id, int modifiers, int key, bool repeat = false)
    {
        return NativeMethods.RegisterHotKey(hwnd, id, repeat ? modifiers : modifiers | ModNoRepeat, key);
    }

    public static void UnregisterHotkey(IntPtr hwnd, int id) => NativeMethods.UnregisterHotKey(hwnd, id);

    // ── Стекло ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Размытие того, что лежит под окном (акрил). Система размывает весь прямоугольник окна,
    /// поэтому вместе с ним окну задаётся область по форме острова — <see cref="SetShape"/>.
    /// </summary>
    /// <param name="tint">Оттенок стекла в формате AARRGGBB.</param>
    public static unsafe void SetBlurBehind(IntPtr hwnd, bool enabled, uint tint = 0x66000000)
    {
        // Акрил есть с Windows 10 1803; на более старых сборках остаётся простое размытие.
        var acrylic = Environment.OSVersion.Version.Build >= 17134;
        var a = tint >> 24 & 0xFF;
        var r = tint >> 16 & 0xFF;
        var g = tint >> 8 & 0xFF;
        var b = tint & 0xFF;
        var policy = new AccentPolicy
        {
            State = !enabled ? 0 : acrylic ? 4 : 3,
            Flags = 0,
            Gradient = a << 24 | b << 16 | g << 8 | r, // система ждёт AABBGGRR
            Animation = 0
        };

        var data = new CompositionAttributeData
        {
            Attribute = 19,
            Data = (IntPtr)(&policy),
            Size = sizeof(AccentPolicy)
        };
        SetWindowCompositionAttribute(hwnd, ref data);
    }

    /// <summary>Обрезает окно по многоугольнику (физические пиксели от левого верхнего угла окна).</summary>
    public static void SetShape(IntPtr hwnd, ReadOnlySpan<int> xy)
    {
        if (xy.Length < 6)
            return;

        var region = CreatePolygonRgn(ref MemoryMarshal.GetReference(xy), xy.Length / 2, 2);
        if (region == IntPtr.Zero)
            return;

        // После успешного вызова областью владеет система; при неудаче освобождаем сами.
        if (SetWindowRgn(hwnd, region, true) == 0)
            DeleteObject(region);
    }

    public static void ClearShape(IntPtr hwnd) => SetWindowRgn(hwnd, IntPtr.Zero, true);

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int State;
        public int Flags;
        public uint Gradient;
        public int Animation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int Size;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref CompositionAttributeData data);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreatePolygonRgn(ref int points, int count, int fillMode);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    private static void FrameChanged(IntPtr hwnd)
    {
        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HwndTopmost,
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
