using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>
/// Стили оверлея: не активируется по щелчку, не попадает в Alt+Tab, может пропускать клики сквозь себя.
/// Здесь же горячие клавиши и скрытие окна от записи экрана.
/// </summary>
public static class WindowChrome
{
    public const int MouseActivateMessage = 0x0021;
    public const int MouseActivateDoNot = 3;
    public const int HotkeyMessage = 0x0312;
    public const int ClipboardUpdateMessage = 0x031D;
    public const int CopyDataMessage = 0x004A;
    public const int ExitHotkeyId = 1;
    public const int CommandHotkeyId = 2;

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

        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, new IntPtr(updated));
        FrameChanged(hwnd);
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
        return GetWindowRect(hwnd, out var rect) ? (rect.Left, rect.Top, rect.Right, rect.Bottom) : (0, 0, 0, 0);
    }

    /// <summary>Возвращает окно наверх стопки «поверх всех»: панель задач и другие оверлеи могут его перекрыть.</summary>
    public static void BringToTop(IntPtr hwnd) => FrameChanged(hwnd);

    public static bool TryRegisterExitHotkey(IntPtr hwnd)
    {
        // Редкая связка, чтобы не отбирать обычные сочетания у других программ.
        return NativeMethods.RegisterHotKey(
            hwnd,
            ExitHotkeyId,
            NativeMethods.ModControl | NativeMethods.ModAlt | NativeMethods.ModShift,
            NativeMethods.VkQ);
    }

    /// <summary>Alt+Пробел для командной панели. Ложь — сочетание уже занято другой программой.</summary>
    public static bool TryRegisterCommandHotkey(IntPtr hwnd)
    {
        return NativeMethods.RegisterHotKey(hwnd, CommandHotkeyId, NativeMethods.ModAlt | 0x4000, 0x20);
    }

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
    public static void SetBlurBehind(IntPtr hwnd, bool enabled, uint tint = 0x66000000)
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

        var size = Marshal.SizeOf<AccentPolicy>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, pointer, false);
            var data = new CompositionAttributeData { Attribute = 19, Data = pointer, Size = size };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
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

    public static void UnregisterHotkeys(IntPtr hwnd)
    {
        NativeMethods.UnregisterHotKey(hwnd, ExitHotkeyId);
        NativeMethods.UnregisterHotKey(hwnd, CommandHotkeyId);
    }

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

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeMethods.NativeRect rect);
}
