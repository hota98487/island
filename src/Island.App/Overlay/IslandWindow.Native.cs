using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.App.Controls;
using Island.App.Host;
using Island.Platform.Shell;

namespace Island.App.Overlay;

public partial class IslandWindow
{
    private const int DisplayChangeMessage = 0x007E;

    private TrayIcon? _tray;

    internal IntPtr Hwnd { get; private set; }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        Hwnd = new WindowInteropHelper(this).Handle;
        WindowChrome.ApplyOverlay(Hwnd);
        WindowChrome.SetClickThrough(Hwnd, true);
        HwndSource.FromHwnd(Hwnd)?.AddHook(WndProc);

        // Проверочный экземпляр живёт за экраном и не трогает общие ресурсы: трей, клавиши, буфер.
        if (!Offscreen)
        {
            _tray = new TrayIcon(Hwnd) { Menu = BuildTrayMenu };
            _tray.Clicked += () => HandleCommand("toggle");
            WindowChrome.TryRegisterExitHotkey(Hwnd);
            if (!WindowChrome.TryRegisterCommandHotkey(Hwnd))
                _services.Notify("Alt+Пробел занят другой программой", Icons.Warning, "warn");
            AddClipboardFormatListener(Hwnd);
            _services.Media.Aimp.Receiver = Hwnd;
        }

        ApplyGlass();
        ApplyHotkeys();

        _dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        DpiChanged += (_, args) =>
        {
            _dpiScale = args.NewDpi.DpiScaleY;
            _panelCache = null;
            _drawnWidth = double.NaN;
            Place();
        };

        Place();
        SetLoop(Loop.Ambient);
        Frame();
    }

    private void ReleaseNative()
    {
        if (Hwnd != IntPtr.Zero && !Offscreen)
        {
            foreach (var hotkey in QuickHotkeys)
                WindowChrome.UnregisterHotkey(Hwnd, hotkey.Id);
            WindowChrome.UnregisterHotkeys(Hwnd);
            RemoveClipboardFormatListener(Hwnd);
        }

        _tray?.Dispose();
        _tray = null;
    }

    // ── Горячие клавиши быстрых действий ─────────────────────────────────────

    private const int VolumeUpKey = 10;
    private const int VolumeDownKey = 11;
    private const int BrightnessUpKey = 12;
    private const int BrightnessDownKey = 13;
    private const int AudioDeviceKey = 14;
    private const int TranslateKey = 15;
    private const int VoiceKey = 16;

    /// <summary>Все сочетания — Ctrl+Alt+клавиша. Громкость и яркость повторяются при удержании.</summary>
    private static readonly (int Id, int Key, bool Repeat, string Name)[] QuickHotkeys =
    [
        (VolumeUpKey, 0x26, true, "Ctrl+Alt+↑"),
        (VolumeDownKey, 0x28, true, "Ctrl+Alt+↓"),
        (BrightnessUpKey, 0x21, true, "Ctrl+Alt+PgUp"),
        (BrightnessDownKey, 0x22, true, "Ctrl+Alt+PgDn"),
        (AudioDeviceKey, 0x41, false, "Ctrl+Alt+A"),
        (TranslateKey, 0x54, false, "Ctrl+Alt+T"),
        (VoiceKey, 0x4D, false, "Ctrl+Alt+M")
    ];

    private bool _hotkeysOn;

    /// <summary>Включает или выключает сочетания вслед за настройкой.</summary>
    private void ApplyHotkeys()
    {
        if (Hwnd == IntPtr.Zero || Offscreen || Options.QuickHotkeys == _hotkeysOn)
            return;

        _hotkeysOn = Options.QuickHotkeys;
        if (!_hotkeysOn)
        {
            foreach (var hotkey in QuickHotkeys)
                WindowChrome.UnregisterHotkey(Hwnd, hotkey.Id);
            return;
        }

        var busy = new List<string>();
        foreach (var hotkey in QuickHotkeys)
        {
            if (!WindowChrome.TryRegisterHotkey(Hwnd, hotkey.Id, WindowChrome.ModControl | WindowChrome.ModAlt, hotkey.Key, hotkey.Repeat))
                busy.Add(hotkey.Name);
        }

        if (busy.Count > 0)
            _services.Notify(new ToastInfo("Заняты другой программой: " + string.Join(", ", busy), Icons.Warning, "warn", 5, Ambient: true));
    }

    private void RunQuickHotkey(int id)
    {
        switch (id)
        {
            case VolumeUpKey:
                Actions.AdjustVolume(0.02);
                break;
            case VolumeDownKey:
                Actions.AdjustVolume(-0.02);
                break;
            case BrightnessUpKey:
                Actions.AdjustBrightness(10);
                break;
            case BrightnessDownKey:
                Actions.AdjustBrightness(-10);
                break;
            case AudioDeviceKey:
                Actions.NextAudioDevice();
                break;
            case TranslateKey:
                _ = Actions.TranslateSelectionAsync();
                break;
            case VoiceKey:
                _ = Actions.VoiceNoteAsync();
                break;
        }
    }

    private IReadOnlyList<TrayItem> BuildTrayMenu()
    {
        var license = _services.License.Status.Describe();
        return
        [
            new TrayItem("Island · " + license),
            new TrayItem(""),
            new TrayItem("Открыть остров", () => OpenPinned("home")),
            new TrayItem("Закрепить раскрытым", TogglePin, Checked: IsPinned),
            new TrayItem("Не беспокоить", Actions.ToggleFocus, Checked: Options.FocusMode),
            new TrayItem("Командная строка\tAlt+Пробел", () => Actions.Run("command")),
            new TrayItem(""),
            new TrayItem("Снимок области", () => Actions.Run("region")),
            new TrayItem("Текст с экрана", () => Actions.Run("ocr")),
            new TrayItem(_services.Recorder.IsRecording ? "Остановить запись" : "Запись экрана", () => Actions.Run("record")),
            new TrayItem(""),
            new TrayItem("Настройки…", Actions.OpenSettings),
            new TrayItem(_services.UpdateReady ? "Перезапустить и обновить" : "Проверить обновления", () =>
            {
                if (_services.UpdateReady)
                    _services.ApplyUpdate();
                else
                    _ = CheckUpdatesFromTray();
            }),
            new TrayItem(""),
            new TrayItem("Выход\tCtrl+Alt+Shift+Q", RequestExit)
        ];
    }

    private async Task CheckUpdatesFromTray()
    {
        // Без источника проверять нечего: ведём туда, где его задают, а не просто сообщаем об этом.
        if (string.IsNullOrWhiteSpace(Options.UpdateFeed))
        {
            _services.Notify(new ToastInfo("Источник обновлений не задан — нажмите, чтобы указать", Icons.Update, "warn", 6, () => Actions.OpenSettings("updates")));
            return;
        }

        var text = await _services.CheckUpdateAsync(announce: true);
        _services.Notify(new ToastInfo(text, Icons.Update, "info", 4));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WindowChrome.MouseActivateMessage:
                // Щелчок по острову не должен уводить фокус из текущего приложения.
                // В поле ввода окно активируется отдельно, из BeginTextInput.
                handled = true;
                return new IntPtr(WindowChrome.MouseActivateDoNot);

            case TrayIcon.CallbackMessage:
                _tray?.Handle(lParam);
                handled = true;
                return IntPtr.Zero;

            case WindowChrome.HotkeyMessage when wParam.ToInt32() == WindowChrome.ExitHotkeyId:
                handled = true;
                RequestExit();
                return IntPtr.Zero;

            case WindowChrome.HotkeyMessage when wParam.ToInt32() == WindowChrome.CommandHotkeyId:
                handled = true;
                Actions.Run("command");
                return IntPtr.Zero;

            case WindowChrome.HotkeyMessage when wParam.ToInt32() is >= VolumeUpKey and <= VoiceKey:
                handled = true;
                RunQuickHotkey(wParam.ToInt32());
                return IntPtr.Zero;

            case WindowChrome.ClipboardUpdateMessage:
                _services.CaptureClipboard();
                handled = true;
                return IntPtr.Zero;

            case WindowChrome.CopyDataMessage:
                if (_services.Media.Aimp.HandleCopyData(lParam))
                {
                    handled = true;
                    return new IntPtr(1);
                }

                break;

            case DisplayChangeMessage:
                _home = Platform.Capture.ScreenCapture.Monitors().FirstOrDefault(monitor => monitor.Handle == _home.Handle, Platform.Capture.ScreenCapture.MonitorAtCursor());
                Place();
                break;
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}

/// <summary>
/// Снимок интерфейса острова в PNG. Рисуется само дерево элементов, а не экран,
/// поэтому в файл не попадает ничего, кроме острова, и окно может стоять где угодно.
/// </summary>
internal static class Snapshot
{
    private const double Scale = 2;

    /// <summary>Снимок содержимого любого окна приложения (настройки, командная строка, редактор).</summary>
    public static void SaveWindow(Window? window, string path)
    {
        if (window?.Content is not FrameworkElement root || string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            window.UpdateLayout();
            var width = root.ActualWidth;
            var height = root.ActualHeight;
            if (width < 1 || height < 1)
                return;

            var backdrop = new LinearGradientBrush(Color.FromRgb(0x4A, 0x62, 0x86), Color.FromRgb(0xB9, 0x8B, 0x7A), 30);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(window.AllowsTransparency ? backdrop : window.Background, null, new Rect(0, 0, width, height));
                context.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(0, 0, width, height));
            }

            var bitmap = new RenderTargetBitmap((int)(width * Scale), (int)(height * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllBytes(path, Ui.EncodePng(bitmap));
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    public static void Save(Window window, FrameworkElement root, string path, double bodyHeight)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            window.UpdateLayout();
            var height = Math.Min(root.Height, IslandWindow.BodyTop + bodyHeight + 70);

            // Подложка, похожая на обои: на прозрачном фоне тень и кромку не оценить.
            var backdrop = new LinearGradientBrush(Color.FromRgb(0x4A, 0x62, 0x86), Color.FromRgb(0xB9, 0x8B, 0x7A), 30);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(backdrop, null, new Rect(0, 0, root.Width, height));
                context.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, root.Width, height) }, null, new Rect(0, 0, root.Width, height));
            }

            var bitmap = new RenderTargetBitmap((int)(root.Width * Scale), (int)(height * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllBytes(path, Ui.EncodePng(bitmap));
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }
}
