using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.App.Controls;
using Island.App.Host;
using Island.Platform.Shell;
using Island.Platform.Update;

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

            // Масштаб монитора мог смениться без смены разрешения — без этого Place() считал бы по старому.
            var fresh = Island.Platform.Capture.ScreenCapture.Monitors().FirstOrDefault(monitor => monitor.Handle == _home.Handle);
            if (fresh.Handle != IntPtr.Zero)
                _home = fresh;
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
            UnregisterAllHotkeys();
            RemoveClipboardFormatListener(Hwnd);
        }

        _tray?.Dispose();
        _tray = null;
    }

    // ── Горячие клавиши ──────────────────────────────────────────────────────

    private const int HotkeyBase = 100;

    /// <summary>Зарегистрированные сочетания: номер в Windows → действие.</summary>
    private readonly Dictionary<int, string> _hotkeys = [];
    private string _hotkeySignature = "";
    private bool _hotkeysSuspended;

    /// <summary>
    /// Пока в настройках назначают новое сочетание, глобальные клавиши снимаются —
    /// иначе Windows отдала бы нажатие острову, а не полю записи.
    /// </summary>
    internal void SetHotkeysSuspended(bool suspended)
    {
        _hotkeysSuspended = suspended;
        ApplyHotkeys();
    }

    /// <summary>Регистрирует сочетания из настроек. Повторно — только если что-то изменилось.</summary>
    private void ApplyHotkeys()
    {
        if (Hwnd == IntPtr.Zero || Offscreen)
            return;

        var bindings = Options.Hotkeys
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value) && Hotkeys.Find(pair.Key) is { } action && (Options.QuickHotkeys || action.AlwaysOn))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToList();
        var signature = _hotkeysSuspended ? "suspended" : string.Join(";", bindings.Select(pair => pair.Key + "=" + pair.Value));
        if (signature == _hotkeySignature)
            return;

        _hotkeySignature = signature;
        UnregisterAllHotkeys();
        if (_hotkeysSuspended)
            return;

        var busy = new List<string>();
        var id = HotkeyBase;
        foreach (var (actionId, combo) in bindings)
        {
            var action = Hotkeys.Find(actionId)!;
            if (!Hotkeys.TryParse(combo, out var modifiers, out var key))
                continue;

            if (WindowChrome.TryRegisterHotkey(Hwnd, id, modifiers, key, action.Repeat))
                _hotkeys[id++] = actionId;
            else
                busy.Add(Hotkeys.Format(combo));
        }

        if (busy.Count > 0)
            _services.Notify(new ToastInfo("Заняты другой программой: " + string.Join(", ", busy) + ". Нажмите, чтобы назначить другие", Icons.Warning, "warn", 6, () => Actions.OpenSettings("hotkeys"), Ambient: true));
    }

    private void UnregisterAllHotkeys()
    {
        foreach (var id in _hotkeys.Keys)
            WindowChrome.UnregisterHotkey(Hwnd, id);
        _hotkeys.Clear();
    }

    private void RunHotkey(string action)
    {
        switch (action)
        {
            case "command":
                Actions.Run("command");
                break;
            case "toggle":
                HandleCommand("toggle");
                break;
            case "quit":
                RequestExit();
                break;
            case "focus":
                Actions.ToggleFocus();
                break;
            case "volume-up":
                Actions.AdjustVolume(0.02);
                break;
            case "volume-down":
                Actions.AdjustVolume(-0.02);
                break;
            case "brightness-up":
                Actions.AdjustBrightness(10);
                break;
            case "brightness-down":
                Actions.AdjustBrightness(-10);
                break;
            case "audio":
                Actions.NextAudioDevice();
                break;
            case "translate":
                _ = Actions.TranslateSelectionAsync();
                break;
            case "voice":
                _ = Actions.VoiceNoteAsync();
                break;
            case "play-pause":
                _ = _services.PlayPauseAsync();
                break;
            case "next-track":
                _ = _services.NextAsync();
                break;
            case "previous-track":
                _ = _services.PreviousAsync();
                break;
            case "pomodoro-toggle":
                Actions.TogglePomodoro();
                break;
            default:
                if (action.StartsWith("page:", StringComparison.Ordinal))
                {
                    var page = action[5..];
                    if (_state.Mode == Core.State.IslandMode.Expanded && _panel?.CurrentPage == page)
                        Collapse();
                    else
                        OpenPinned(page);
                }
                else
                {
                    Actions.Run(action);
                }

                break;
        }
    }

    private IReadOnlyList<TrayItem> BuildTrayMenu()
    {
        return
        [
            new TrayItem($"Island {UpdateService.CurrentVersion.ToString(3)}"),
            new TrayItem(""),
            new TrayItem("Открыть остров", () => OpenPinned("home")),
            new TrayItem("Закрепить раскрытым", TogglePin, Checked: IsPinned),
            new TrayItem("Не беспокоить", Actions.ToggleFocus, Checked: Options.FocusMode),
            new TrayItem(TrayLabel(Actions.AwakeStatus() ?? "Не спать", "awake"), Actions.ToggleAwake, Checked: _services.Awake.IsOn),
            new TrayItem(TrayLabel("Командная строка", "command"), () => Actions.Run("command")),
            new TrayItem(TrayLabel(_services.Pomodoro.IsRunning ? "Помодоро: пауза" : "Помодоро: старт", "pomodoro-toggle"), Actions.TogglePomodoro),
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
            new TrayItem(TrayLabel("Выход", "quit"), RequestExit)
        ];
    }

    /// <summary>Пункт меню трея с назначенным сочетанием справа.</summary>
    private string TrayLabel(string title, string action)
    {
        return Options.Hotkeys.TryGetValue(action, out var combo) && !string.IsNullOrWhiteSpace(combo)
            ? title + "\t" + Hotkeys.Format(combo)
            : title;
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

            case WindowChrome.HotkeyMessage when _hotkeys.TryGetValue(wParam.ToInt32(), out var action):
                handled = true;
                RunHotkey(action);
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
