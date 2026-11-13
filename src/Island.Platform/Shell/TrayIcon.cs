using System.Drawing;
using System.Drawing.Drawing2D;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>Пункт меню трея. Пустой текст — разделитель.</summary>
public sealed record TrayItem(string Text, Action? Run = null, bool Checked = false);

/// <summary>
/// Значок в трее — постоянный способ добраться до острова, у которого нет кнопки на панели задач.
/// Левый щелчок раскрывает панель, правый открывает меню.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    public const int CallbackMessage = 0x8000 + 24;
    private const uint IconId = 1;
    private const uint MfChecked = 0x00000008;

    private readonly IntPtr _hwnd;
    private readonly IntPtr _icon;
    private readonly bool _added;
    private bool _disposed;

    public TrayIcon(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _icon = CreateIcon();

        var data = CreateData();
        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NimAdd, ref data);
    }

    /// <summary>Левый щелчок по значку.</summary>
    public event Action? Clicked;

    /// <summary>Меню строится заново при каждом открытии — так в нём всегда актуальные отметки.</summary>
    public Func<IReadOnlyList<TrayItem>>? Menu { get; set; }

    public void Handle(IntPtr lParam)
    {
        var message = lParam.ToInt32() & 0xFFFF;
        if (message == NativeMethods.WmLButtonUp)
        {
            Clicked?.Invoke();
            return;
        }

        if (message == NativeMethods.WmRButtonUp)
            ShowMenu();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_added)
        {
            var data = CreateData();
            NativeMethods.Shell_NotifyIcon(NativeMethods.NimDelete, ref data);
        }

        if (_icon != IntPtr.Zero)
            NativeMethods.DestroyIcon(_icon);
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
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
            Hwnd = _hwnd,
            Id = IconId,
            Flags = NativeMethods.NifMessage | NativeMethods.NifIcon | NativeMethods.NifTip,
            CallbackMessage = CallbackMessage,
            Icon = _icon,
            Tip = "Island"
        };
    }

    private static IntPtr CreateIcon()
    {
        using var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var path = Capsule(new RectangleF(2.5f, 10.5f, 27f, 11f), 5.5f);
            using var fill = new SolidBrush(Color.FromArgb(255, 18, 18, 20));
            using var pen = new Pen(Color.FromArgb(210, 255, 255, 255), 1.2f);
            graphics.FillPath(fill, path);
            graphics.DrawPath(pen, path);
        }

        return bitmap.GetHicon();
    }

    private static GraphicsPath Capsule(RectangleF bounds, float radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
