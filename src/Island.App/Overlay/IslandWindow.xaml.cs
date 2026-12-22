using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Host;
using Island.Core.Geometry;
using Island.Core.Motion;
using Island.Core.Settings;
using Island.Core.State;
using Island.Platform.Capture;
using Island.Platform.Display;
using Island.Platform.Shell;

namespace Island.App.Overlay;

/// <summary>
/// Прозрачное окно у верхней кромки экрана. Оно крупнее самого острова, а клики вне силуэта
/// пропускает в окна под собой. Здесь живёт цикл кадров: курсор → состояние → пружины →
/// жидкая кромка → перерисовка контура.
/// </summary>
public partial class IslandWindow : Window
{
    public const double HostWidth = 940;
    public const double HostHeight = 920;

    /// <summary>Отступ тела от верха окна: запас под перелёт пружины и тягу кромки вверх.</summary>
    public const double BodyTop = 20;

    /// <summary>Высота окна, пока остров свёрнут: пилюля, тень и запас под вытягивание кромки.</summary>
    private const double SmallHeight = 136;

    /// <summary>Высота окна для невысоких страниц («Главная», буфер, погода).</summary>
    private const double MediumHeight = 490;

    /// <summary>Отступ панели от края окна: панель уже окна на запас под тень и перелёт.</summary>
    private const double PanelInset = (HostWidth - IslandMotion.PanelWidth) / 2;

    private enum Loop
    {
        /// <summary>Ничего не движется: редкий опрос курсора.</summary>
        Idle,

        /// <summary>Медленное движение (фоновая волна, персонаж): около 30 кадров в секунду.</summary>
        Ambient,

        /// <summary>Пружины и рябь: каждый кадр монитора.</summary>
        Fast
    }

    private readonly IslandServices _services;
    private readonly IslandStateController _state;
    private readonly IslandMotion _motion = new();
    private readonly LiquidEdge _edge = new();
    private readonly Vec2[] _points = new Vec2[IslandOutline.PointCount];
    private readonly Point[] _polyline = new Point[IslandOutline.PointCount - 1];
    private readonly RectangleGeometry _clip = new();
    private readonly RectangleGeometry _shadow = new();
    private readonly double[] _wave = new double[LiquidEdge.Nodes];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SolidColorBrush _fill = new(Colors.Black);
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render);
    private readonly Queue<ToastInfo> _toasts = new();
    private readonly CompactView _compact;
    private PanelView? _panel;

    private Loop _loop = Loop.Idle;
    private bool _renderingHooked;
    private double _lastFrame;
    private double _lastSlowCheck = -10;
    private double _level;
    private bool _capturing;
    private bool _hiddenByFullscreen;
    private int _suspended;
    private bool _panelVisible;
    private bool _wasInside;
    private bool _forceHover;
    private double _dragOverUntil;
    private ScreenMonitor _home;
    private Color _pillColor = Colors.Black;
    private Color _panelColor = Color.FromRgb(0x1C, 0x1C, 0x1E);
    private double _fillOpacity = 1;
    private ToastInfo? _toast;
    private double _toastUntil;
    private double _drawnWidth = double.NaN;
    private double _drawnHeight = double.NaN;
    private double _drawnRadius = double.NaN;
    private bool _drawnLive;
    private bool _light;
    private TimeSpan _lastRenderingTime;
    private double _lastActive;
    private bool _staticPanel;
    private double _dpiScale = 1;
    private double _hostHeight = SmallHeight;

    // Диагностика для команды state: число кадров, из них с перерисовкой контура, и затраченное время.
    private int _frames;
    private int _drawn;
    private bool _drewThisFrame;
    private long _frameTicks;
    private double _statsSince;
    private IntPtr _previousForeground;
    private BitmapCache? _panelCache;
    private Point _lastCursor;
    private double _lastBeatSample;
    private readonly BeatDetector _beat = new();

    /// <summary>Когда можно снова спросить уровень звука без музыки: в тишине не чаще 2,5 раз в секунду.</summary>
    private double _nextPeakProbe;
    private bool _glass;
    private double _pillScale = 1;
    private bool _gesture;
    private bool _gestureOnPill;
    private bool _gestureOverPill;
    private Point _gestureStart;

    public IslandWindow(IslandServices services, bool offscreen = false)
    {
        _services = services;
        _state = services.State;
        Offscreen = offscreen;

        InitializeComponent();
        Width = HostWidth;
        Height = SmallHeight;
        Body.Fill = _fill;
        ShadowPath.Data = _shadow;
        Face.Clip = _clip;

        Actions = new IslandActions(services, this);
        _compact = new CompactView(services);
        CompactHost.Children.Add(_compact);
        _compact.SetPowerSaving(services.PowerSaving);

        CompactHost.MouseLeftButtonDown += OnPillClick;
        PreviewMouseLeftButtonDown += OnGestureDown;
        PreviewMouseLeftButtonUp += OnGestureUp;
        LostMouseCapture += (_, _) => EndGesture();
        PreviewMouseWheel += OnWheel;
        PreviewKeyDown += OnPreviewKey;
        Deactivated += (_, _) => EndTextInput(restoreFocus: false);
        DragEnter += OnDragOver;
        DragOver += OnDragOver;
        Drop += OnDrop;

        services.Notified += OnNotified;
        services.PomodoroClicked = () => OpenPinned("pomodoro");
        services.ThemeChanged += ApplySettings;
        services.Settings.Changed += ApplySettings;
        _timer.Tick += (_, _) =>
        {
            // В быстром цикле кадры ведёт монитор; таймер лишь страж на случай, если отрисовка остановилась.
            // В энергосбережении быстрые кадры идут от таймера, а не от каждого кадра монитора.
            if (_loop != Loop.Fast || _services.PowerSaving || _clock.Elapsed.TotalSeconds - _lastFrame > 0.15)
                Frame();
        };
        services.PowerSavingChanged += () =>
        {
            _compact.SetPowerSaving(services.PowerSaving);
            _panel?.SetPowerSaving(services.PowerSaving);
            var loop = _loop;
            _loop = (Loop)(-1);
            SetLoop(loop);
        };

        _home = ScreenCapture.Monitors().FirstOrDefault(monitor => monitor.Primary, ScreenCapture.MonitorAtCursor());
        ApplySettings();

        SourceInitialized += OnSourceInitialized;
        new WindowInteropHelper(this).EnsureHandle();
    }

    /// <summary>Истина — окно стоит за пределами экрана (режим проверки: интерфейс снимается в файл).</summary>
    public bool Offscreen { get; }

    public IslandActions Actions { get; }

    internal IslandSettings Options => _services.Settings.Current;

    public event EventHandler? ExitRequested;

    public void RequestExit() => ExitRequested?.Invoke(this, EventArgs.Empty);

    protected override void OnClosed(EventArgs e)
    {
        App.Log(new Exception("IslandWindow OnClosed called!"));
        _timer.Stop();
        HookRendering(false);
        ReleaseNative();
        base.OnClosed(e);

        if (Application.Current is { Dispatcher.HasShutdownStarted: false })
            Application.Current.Shutdown();
    }

    // ── Цикл кадров ──────────────────────────────────────────────────────────

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_loop != Loop.Fast || e is not RenderingEventArgs args)
            return;

        // WPF может позвать дважды за один кадр, а на мониторах 240 Гц кадры идут чаще, чем нужно глазу:
        // пропускаем повтор и ограничиваем частоту примерно 160 кадрами в секунду.
        if (args.RenderingTime == _lastRenderingTime)
            return;
        if (_lastRenderingTime != default && (args.RenderingTime - _lastRenderingTime).TotalSeconds < 0.006)
            return;

        _lastRenderingTime = args.RenderingTime;
        Frame();
    }

    private void Frame()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            FrameCore();
            _frames++;
            if (_drewThisFrame)
                _drawn++;
            _drewThisFrame = false;
            _frameTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
        }
        catch (Exception ex)
        {
            // Сбой одного кадра не должен ронять оверлей.
            App.Log(ex);
        }
    }

    private void FrameCore()
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _lastFrame, 0.001, 0.05);
        _lastFrame = now;

        if (now - _lastSlowCheck > 0.3)
        {
            _lastSlowCheck = now;
            SlowCheck();
        }

        if (_suspended > 0 || _hiddenByFullscreen)
        {
            SetLoop(Loop.Idle);
            return;
        }

        var cursorPx = MonitorLayout.CursorPhysical();
        var cursor = Hwnd == IntPtr.Zero || PresentationSource.FromVisual(this) is null
            ? new Point(-9999, -9999)
            : PointFromScreen(new Point(cursorPx.X, cursorPx.Y));
        var cursorMoved = (cursor - _lastCursor).Length > 0.4;
        _lastCursor = cursor;

        // Попадание считается по форме прошлого кадра — именно её пользователь видит под курсором.
        var width = _motion.Width;
        var height = _motion.Height;
        var radius = _motion.Radius;
        var relX = cursor.X - CenterX(width);
        var relY = cursor.Y - (BodyTop + height / 2);
        var distance = IslandOutline.SignedDistance(relX, relY, width / 2, height / 2, radius);
        var expanded = _state.Mode == IslandMode.Expanded;
        var dragging = now < _dragOverUntil;
        var inside = distance <= 0 || _forceHover || dragging;

        // Перетаскивание закончилось (DragOver давно не приходит) — баннер «Отпустите» не должен залипнуть.
        if (_dragOverUntil > 0 && !dragging)
        {
            _dragOverUntil = 0;
            _panel?.ShowDropHint(false);
        }
        var summon = Options.EdgeSummon && AtTopEdge(cursorPx, width);

        // Пока по пилюле ведут жест, наведение её не раскрывает.
        if (_gesture && _gestureOnPill)
        {
            inside = false;
            summon = false;
        }

        _state.OpenOnClickOnly = Options.OpenMode == "click";
        var wasExpanded = expanded;
        _state.Update(inside, summon, now);
        expanded = _state.Mode == IslandMode.Expanded;
        if (wasExpanded && !expanded)
            EndTextInput(restoreFocus: true);

        _motion.SetMode(_state.Mode);
        _motion.SetPillWidth(_compact.DesiredPillWidth * _pillScale);
        if (expanded || _panel is not null)
            _motion.SetPanelHeight(Panel.DesiredHeight, MaxPanelHeight());
        FitHost(expanded);

        // Громкость музыки ведёт персонажа, эквалайзер и высоту фоновой волны.
        var playing = _services.NowPlaying?.IsPlaying == true;
        var shaker = Options.BeatPulse && Options.LiquidWave && !_services.PowerSaving;

        // Опрос уровня звука — это обращение к звуковой службе. Пока играет трек, уровень нужен
        // каждый кадр, иначе рябь и эквалайзер идут рывками. В тишине он не нужен вовсе, поэтому
        // без музыки остров лишь изредка прислушивается: звук, о котором плеер не сообщил
        // (игра, видео без SMTC), всё равно раскачает кромку, просто с небольшой задержкой.
        var wantLevel = playing || (shaker && now >= _nextPeakProbe);
        var peak = 0d;
        if (_services.Demo)
        {
            peak = 0.15 + 0.8 * Math.Pow(Math.Max(0, Math.Cos(now * Math.Tau * 2)), 8);
        }
        else if (wantLevel)
        {
            peak = _services.Volume.Peak();
            _nextPeakProbe = now + (peak > 0.002 ? 0.05 : 0.4);
        }

        _level += (peak - _level) * Math.Min(1, dt * 18);

        // Удар в музыке — короткий выгиб нижней кромки: пилюля пульсирует в такт.
        if (shaker && _beat.Step(peak, Math.Clamp(now - _lastBeatSample, 0, 0.25)))
            _edge.Beat(_beat.Strength * Options.BeatStrength);
        else if (!shaker)
            _beat.Reset();
        _lastBeatSample = now;

        var near = distance < IslandOutline.Influence;
        var hasActivity = _services.Hub.Active.Count > 0 || _toast is not null;

        // Открытая панель, в которой ничего не происходит 2,5 секунды, перестаёт качать кромку:
        // иначе читающий текст пользователь держал бы окно на вечных 30 кадрах в секунду.
        if (cursorMoved || !_motion.IsSettled || playing || hasActivity || dragging || _gesture || !expanded)
            _lastActive = now;
        _staticPanel = expanded && now - _lastActive > 2.5;

        _edge.AmbientTarget = !Options.LiquidWave || _services.PowerSaving
            ? 0
            : expanded
                ? _staticPanel ? 0 : 0.65
                : playing
                    ? 0.9
                    : (near || hasActivity || _forceHover)
                        ? 0.45
                        : 0;
        _edge.Loudness = _level;
        if (inside && !_wasInside && !expanded && !_forceHover)
            _edge.Kick(Math.Clamp((relX + width / 2) / width, 0, 1), 68);
        _wasInside = inside;

        _motion.Step(dt);
        _edge.Inertia(_motion.BottomAcceleration, dt);
        _edge.Step(dt);

        var open = _motion.OpenAmount;
        var pull = distance > 0 && distance < IslandOutline.Influence && !_forceHover ? Math.Clamp(1 - open * 10, 0, 1) : 0;
        Draw(relX, cursor.Y - (BodyTop + _motion.Height / 2), pull);
        UpdateCapture(distance <= 0.5 || dragging || _gesture);
        UpdateContent(open);

        _compact.Tick(cursor, _level, playing, dt, open < 0.5);
        _panel?.Tick(cursor, _level, playing, dt, _panelVisible);
        UpdateToast(now);

        var fast = !_motion.IsSettled || _edge.IsRippling || (pull > 0 && cursorMoved);
        // Курсор рядом — опрашиваем его чаще, чтобы панель откликалась на наведение без задержки.
        // Сама отрисовка при этом не идёт: контур не меняется.
        var ambient = (shaker && (playing || _level > 0.02)) || (_panelVisible && !_staticPanel) || _edge.IsActive || _compact.NeedsFrames || _toast is not null || distance < 190;
        SetLoop(fast ? Loop.Fast : ambient ? Loop.Ambient : Loop.Idle);
    }

    /// <summary>
    /// Подгоняет высоту окна под состояние. Каждый изменившийся кадр прозрачного окна копируется
    /// целиком, поэтому свёрнутому острову окно во весь рост ни к чему. Меняется только высота:
    /// левый верхний угол стоит на месте, и содержимое при смене размера не дёргается.
    /// </summary>
    private void FitHost(bool expanded)
    {
        double wanted;
        if (!expanded && _motion.OpenAmount < 0.002 && _motion.IsSettled)
        {
            wanted = SmallHeight;
        }
        else
        {
            var need = BodyTop + Math.Max(_motion.PanelHeightTarget, _motion.Height) + 78;
            wanted = need <= MediumHeight ? MediumHeight : HostHeight;

            // Пока панель открыта, окно только растёт: уменьшение посреди работы дало бы лишний рывок.
            if (wanted < _hostHeight)
                wanted = _hostHeight;
        }

        if (Math.Abs(wanted - _hostHeight) < 0.5)
            return;

        _hostHeight = wanted;
        Height = wanted;
    }

    private void SetLoop(Loop loop)
    {
        if (loop == _loop && _timer.IsEnabled)
            return;

        _loop = loop;
        var saving = _services.PowerSaving;
        _timer.Interval = TimeSpan.FromMilliseconds(loop switch
        {
            Loop.Idle => saving ? 250 : 120,
            Loop.Ambient => saving ? 66 : 33,
            // Без энергосбережения кадры ведёт монитор, таймер только сторожит (см. его обработчик).
            _ => saving ? 22 : 200
        });
        if (!_timer.IsEnabled)
            _timer.Start();
        HookRendering(loop == Loop.Fast && !saving);
    }

    private void HookRendering(bool hook)
    {
        if (hook == _renderingHooked)
            return;

        _renderingHooked = hook;
        if (hook)
            CompositionTarget.Rendering += OnRendering;
        else
            CompositionTarget.Rendering -= OnRendering;
    }

    /// <summary>Редкие проверки: полноэкранное приложение, смена монитора, положение окна.</summary>
    private void SlowCheck()
    {
        if (Hwnd == IntPtr.Zero)
            return;

        var hide = _suspended == 0 && !Offscreen
                   && ((Options.HideInFullscreen && FullscreenDetector.IsFullscreen(Hwnd, _home.Handle)) || HiddenForApp());
        if (hide != _hiddenByFullscreen)
        {
            _hiddenByFullscreen = hide;
            if (hide)
                HideNow();
            else
                ShowAgain();
        }

        if (Options.FollowCursorMonitor && _state.Mode == IslandMode.Collapsed && !Offscreen)
        {
            // Пока курсор над своим монитором, перечислять экраны незачем.
            var point = MonitorLayout.CursorPhysical();
            var onHome = point.X >= _home.Left && point.X < _home.Left + _home.Width && point.Y >= _home.Top && point.Y < _home.Top + _home.Height;
            if (!onHome)
            {
                var under = ScreenCapture.MonitorAtCursor();
                var centre = WindowLeft(under) + CenterX(_motion.PillWidthTarget) * under.Scale;
                if (under.Handle != _home.Handle && point.Y <= under.Top + 10 * under.Scale && Math.Abs(point.X - centre) < 220 * under.Scale)
                    _home = under;
            }
        }

        Place();
    }

    private void Place()
    {
        if (Hwnd == IntPtr.Zero)
            return;

        var x = Offscreen ? -20000 : WindowLeft(_home);
        var y = Offscreen ? -20000 : (int)Math.Round(_home.Top + (Options.TopOffset - BodyTop) * _home.Scale);
        var bounds = WindowChrome.Bounds(Hwnd);
        if (Math.Abs(bounds.Left - x) > 1 || Math.Abs(bounds.Top - y) > 1)
            WindowChrome.MoveTo(Hwnd, x, y);
    }

    private bool AtTopEdge((int X, int Y) cursorPx, double pillWidth)
    {
        if (cursorPx.Y > _home.Top + 2 * _home.Scale || cursorPx.Y < _home.Top)
            return false;

        var centre = WindowLeft(_home) + CenterX(pillWidth) * _home.Scale;
        return Math.Abs(cursorPx.X - centre) < (pillWidth / 2 + 28) * _home.Scale;
    }

    /// <summary>
    /// Середина острова в координатах окна при ширине <paramref name="width"/>. У края экрана
    /// остров прижат к краю и растёт от него; панель во всю ширину стоит одинаково при любом выборе.
    /// </summary>
    private double CenterX(double width) => Options.Position switch
    {
        "left" => PanelInset + width / 2,
        "right" => HostWidth - PanelInset - width / 2,
        _ => HostWidth / 2
    };

    /// <summary>Левый край окна на мониторе, физические пиксели.</summary>
    private int WindowLeft(ScreenMonitor monitor) => Options.Position switch
    {
        "left" => (int)Math.Round(monitor.Left + (Options.SideMargin - PanelInset) * monitor.Scale),
        "right" => (int)Math.Round(monitor.Left + monitor.Width - (HostWidth - PanelInset + Options.SideMargin) * monitor.Scale),
        _ => (int)Math.Round(monitor.Left + (monitor.Width - HostWidth * monitor.Scale) / 2)
    };

    /// <summary>Активна программа из списка «прятать остров» в настройках.</summary>
    private bool HiddenForApp()
    {
        var hidden = Options.HiddenApps;
        if (hidden.Count == 0)
            return false;

        var name = ForegroundApp.ProcessName(Hwnd);
        return name.Length > 0 && hidden.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private double MaxPanelHeight()
    {
        var available = _home.Height / _home.Scale - Options.TopOffset - 48;
        return Math.Clamp(available, IslandMotion.MinPanelHeight, HostHeight - BodyTop - 60);
    }

    // ── Отрисовка ────────────────────────────────────────────────────────────

    private void Draw(double relX, double relY, double pull)
    {
        var width = _motion.Width;
        var height = _motion.Height;
        var radius = _motion.Radius;
        var open = _motion.OpenAmount;
        var live = _edge.IsActive || pull > 0.001;
        var held = Math.Abs(_drawnWidth - width) < 0.05
                   && Math.Abs(_drawnHeight - height) < 0.05
                   && Math.Abs(_drawnRadius - radius) < 0.05;
        if (held && !live && !_drawnLive)
            return;

        var originX = CenterX(width);
        var originY = BodyTop + height / 2;

        if (!held)
        {
            // Содержимое пилюли стоит по её середине — у края экрана середина едет вместе с шириной.
            var compactLeft = originX - HostWidth / 2;
            if (Math.Abs(Canvas.GetLeft(CompactHost) - compactLeft) > 0.05)
                Canvas.SetLeft(CompactHost, compactLeft);

            // Обрезка содержимого — простой скруглённый прямоугольник: он меняется только вместе с размером.
            // Тень рисуется в масштабе 0.25× (размытие 8.5 px и апскейл 4×): визуально то же, но в 16 раз меньше пикселей.
            var box = new Rect(originX - width / 2, BodyTop, width, height);
            _clip.Rect = box;
            _clip.RadiusX = radius;
            _clip.RadiusY = radius;
            _shadow.Rect = new Rect(box.X / 4, (box.Y + 13) / 4, box.Width / 4, box.Height / 4);
            _shadow.RadiusX = radius / 4;
            _shadow.RadiusY = radius / 4;

            var color = Ui.Mix(_pillColor, _panelColor, open);
            color.A = (byte)Math.Round(255 * _fillOpacity);
            if (_fill.Color != color)
                _fill.Color = color;

            // На белом острове чёрная тень в 0.56 выглядела грязной — в светлой теме она мягче.
            var shade = _light ? 0.08 + 0.14 * open : 0.2 + 0.36 * open;
            if (Math.Abs(ShadowHost.Opacity - shade) > 0.004)
                ShadowHost.Opacity = shade;
        }

        ReadOnlySpan<double> wave = default;
        if (_edge.IsActive)
        {
            _edge.Fill(_wave);

            // На широкой панели та же волна терялась бы — там она выше.
            var gain = 1.3 + 0.95 * open;
            for (var i = 0; i < _wave.Length; i++)
                _wave[i] *= gain;
            wave = _wave;
        }

        IslandOutline.Build(_points, width, height, radius, open, wave, relX, relY, pull);
        _drewThisFrame = true;

        // Тело — одна фигура без шва; перерисовка не запускает проход компоновки.
        Body.Shape = WholeGeometry(originX, originY);

        _drawnWidth = width;
        _drawnHeight = height;
        _drawnRadius = radius;
        _drawnLive = live;
    }

    private StreamGeometry WholeGeometry(double originX, double originY)
    {
        for (var i = 1; i < _points.Length; i++)
            _polyline[i - 1] = new Point(_points[i].X + originX, _points[i].Y + originY);

        // Фигура строится заново только на живом кадре (волна, курсор): в покое Draw() сюда
        // не заходит. Переиспользовать один объект нельзя — замороженную геометрию не изменить,
        // а незамороженная не сообщит Path'у об изменении, и кромка застыла бы на экране.
        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(_points[0].X + originX, _points[0].Y + originY), isFilled: true, isClosed: true);
            context.PolyLineTo(_polyline, isStroked: true, isSmoothJoin: true);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>Клики принимаются, только пока курсор внутри силуэта. Иначе окно прозрачно для мыши.</summary>
    private void UpdateCapture(bool inside)
    {
        if (Hwnd == IntPtr.Zero || inside == _capturing)
            return;

        _capturing = inside;
        WindowChrome.SetClickThrough(Hwnd, !inside);
    }

    /// <summary>Перекрёстное проявление: содержимое пилюли гаснет в начале раскрытия, панель проступает ближе к концу.</summary>
    private void UpdateContent(double open)
    {
        var show = open > 0.004 || _state.Mode == IslandMode.Expanded;
        if (show != _panelVisible)
        {
            _panelVisible = show;
            PanelHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
                Panel.OnShown();
            else
                Panel.OnHidden();
        }

        var compact = 1 - Smooth(open / 0.28);
        if (Math.Abs(CompactHost.Opacity - compact) > 0.003)
            CompactHost.Opacity = compact;
        CompactHost.IsHitTestVisible = open < 0.3;

        if (!show)
            return;

        // Панель проступает раньше, чем пилюля гаснет полностью: пустой тёмный кадр посередине раскрытия не виден.
        var reveal = Smooth((open - 0.14) / 0.64);
        if (Math.Abs(PanelHost.Opacity - reveal) > 0.003)
            PanelHost.Opacity = reveal;
        PanelHost.IsHitTestVisible = open > 0.7;

        var isChat = _panel?.CurrentPage == "chat";
        var scale = isChat ? 1.0 : 0.93 + 0.07 * reveal;
        PanelScale.ScaleX = scale;
        PanelScale.ScaleY = scale;
        PanelShift.Y = isChat ? 0 : (1 - reveal) * -5;

        // Высота панели следует за силуэтом: при переходе с высокой страницы на низкую нижняя полоса плавно
        // поднимается вместе с нижней кромкой, а не перепрыгивает вверх, оставляя пустоту.
        var target = _motion.PanelHeightTarget;
        var desired = target;
        if (open > 0.97 && !_motion.IsSettled && !double.IsNaN(PanelHost.Height))
        {
            desired = PanelHost.Height > target
                ? Math.Max(target, _motion.Height)
                : Math.Min(target, _motion.Height);
            desired = Math.Round(desired);
        }

        if (Math.Abs(PanelHost.Height - desired) > 0.5 || double.IsNaN(PanelHost.Height))
            PanelHost.Height = desired;

        // Пока панель масштабируется, она рисуется из кэша: текст не пересчитывается каждый кадр.
        // Исключение — страница чата, где WebView2 рисует через собственную GPU-поверхность D3DImage.
        var moving = !isChat && open is > 0.01 and < 0.995 && !_motion.IsSettled;
        if (moving && PanelHost.CacheMode is null)
        {
            _panelCache ??= new BitmapCache { RenderAtScale = VisualTreeHelper.GetDpi(this).DpiScaleX, EnableClearType = false };
            PanelHost.CacheMode = _panelCache;
        }
        else if (!moving && PanelHost.CacheMode is not null)
        {
            PanelHost.CacheMode = null;
        }
    }

    private static double Smooth(double value)
    {
        var t = Math.Clamp(value, 0, 1);
        return t * t * (3 - 2 * t);
    }

    // ── Внешний вид ──────────────────────────────────────────────────────────

    private void ApplySettings()
    {
        var options = Options;

        // Тема: светлая, тёмная или как в Windows. Палитра меняется до того, как страницы
        // перечитают настройки, — они видят уже новую тему.
        var light = options.IsLight(Platform.Personalization.ThemeSwitch.IsDark());
        _light = light;
        Ui.ApplyTheme(light);
        _pillColor = light ? Ui.ParseColor(options.LightPillColor, Colors.White) : Ui.ParseColor(options.PillColor, Colors.Black);
        _panelColor = light ? Ui.ParseColor(options.LightPanelColor, Color.FromRgb(0xF2, 0xF2, 0xF7)) : Ui.ParseColor(options.PanelColor, Color.FromRgb(0x1C, 0x1C, 0x1E));
        Body.Light = light;
        _glass = options.GlassMode && !Offscreen;
        Body.Glass = _glass;

        // Размер пилюли: высота, ширина и содержимое масштабируются вместе.
        _pillScale = options.PillSize switch
        {
            "small" => 0.86,
            "large" => 1.16,
            _ => 1.0
        };
        _motion.SetPillScale(_pillScale);
        CompactHost.Height = _motion.PillHeight;
        _compact.LayoutTransform = Math.Abs(_pillScale - 1) < 0.01 ? Transform.Identity : new ScaleTransform(_pillScale, _pillScale);
        PanelScale.CenterX = options.Position switch
        {
            "left" => 0,
            "right" => IslandMotion.PanelWidth,
            _ => IslandMotion.PanelWidth / 2
        };
        _fillOpacity = _glass ? Math.Min(options.Opacity, 0.52) : options.Opacity;
        Ui.SetAccent(Ui.ParseColor(options.AccentColor, Color.FromRgb(0x0A, 0x84, 0xFF)));

        _compact.ApplySettings();
        _panel?.ApplySettings();
        _drawnWidth = double.NaN;
        ApplyGlass();
        ApplyHotkeys();
        Place();
    }

    /// <summary>
    /// Стекло: заливка полупрозрачная, а поверх неё ложится матовая зернистость (см. <see cref="IslandBodyElement"/>).
    /// Раньше окно обрезалось полигональным регионом GDI — края были без сглаживания, а тень пропадала.
    /// Теперь контур остаётся гладким, тень на месте, а системное размытие фона не используется.
    /// </summary>
    private void ApplyGlass()
    {
        if (Hwnd == IntPtr.Zero)
            return;

        ShadowHost.Visibility = Visibility.Visible;
        WindowChrome.SetBlurBehind(Hwnd, false, 0);
        WindowChrome.ClearShape(Hwnd);
    }

    // ── Колесо мыши и жесты ──────────────────────────────────────────────────

    /// <summary>Колесо над пилюлей или шапкой панели меняет громкость. Ниже шапки оно листает страницу.</summary>
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Options.WheelVolume)
            return;

        if (_motion.OpenAmount > 0.3 && e.GetPosition(this).Y > BodyTop + PanelView.HeaderHeight)
            return;

        e.Handled = true;
        Actions.AdjustVolume(e.Delta > 0 ? 0.02 : -0.02);
    }

    /// <summary>
    /// Жест начинается на пилюле либо на свободном месте шапки панели. По пилюле: влево и вправо —
    /// следующий и предыдущий трек, вниз — чат. По шапке: влево и вправо — соседняя вкладка,
    /// вниз — чат, вверх — свернуть. Жесты по пилюле доступны, пока она свёрнута, то есть в режиме
    /// «по щелчку»; при раскрытии наведением под курсором сразу оказывается шапка.
    /// </summary>
    private void OnGestureDown(object sender, MouseButtonEventArgs e)
    {
        if (!Options.Gestures || _gesture || _panel?.IsMenuOpen == true)
            return;

        // Что под рукой, решает состояние, а не доля раскрытия: в режиме «по наведению» панель
        // начинает раскрываться раньше, чем успеешь нажать, и жест тогда относится уже к шапке.
        var open = _motion.OpenAmount;
        var point = e.GetPosition(this);
        var expanded = _state.Mode == IslandMode.Expanded;
        var onPill = !expanded && open < 0.3;
        var onHeader = expanded
                       && point.Y < BodyTop + PanelView.HeaderHeight
                       && (open <= 0.7 || !IsControl(e.OriginalSource as DependencyObject));
        if (!onPill && !onHeader)
            return;

        _gesture = true;
        _gestureOnPill = onPill;
        // Нажали, пока под курсором ещё видна пилюля: без движения это щелчок по ней.
        _gestureOverPill = open < 0.3;
        _gestureStart = point;
        _state.Hold("gesture");
        CaptureMouse();
        e.Handled = true;
    }

    private void OnGestureUp(object sender, MouseButtonEventArgs e)
    {
        if (!_gesture)
            return;

        var onPill = _gestureOnPill;
        var point = e.GetPosition(this);
        var delta = point - _gestureStart;
        EndGesture();
        e.Handled = true;

        if (Math.Abs(delta.X) < 30 && Math.Abs(delta.Y) < 24)
        {
            // Мышь почти не сдвинулась — это обычный щелчок.
            if (onPill || _gestureOverPill)
                PillClick();
            else
                ClickThrough(point);
            return;
        }

        var horizontal = Math.Abs(delta.X) > Math.Abs(delta.Y) * 1.2;
        if (onPill)
        {
            if (horizontal)
            {
                _edge.Kick(delta.X < 0 ? 0.25 : 0.75, 110);
                _ = delta.X < 0 ? _services.NextAsync() : _services.PreviousAsync();
            }
            else if (delta.Y > 0)
            {
                OpenPinned("chat");
            }
        }
        else if (horizontal)
        {
            Panel.StepTab(delta.X < 0 ? 1 : -1);
        }
        else if (delta.Y < 0)
        {
            Collapse();
        }
        else
        {
            // Вниз по шапке — чат, как и вниз по пилюле: жест один в обоих режимах раскрытия.
            Panel.Navigate("chat");
        }
    }

    private void EndGesture()
    {
        if (!_gesture)
            return;

        _gesture = false;
        _state.Release("gesture");
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    /// <summary>
    /// Щелчок пришёлся на момент раскрытия, когда панель ещё не принимала мышь, и его захватил жест. Возвращаем его
    /// кнопке под курсором, иначе такой щелчок пропадал бы бесследно.
    /// </summary>
    private void ClickThrough(Point point)
    {
        if (_panel is null || _motion.OpenAmount < 0.7)
            return;

        DependencyObject? hit = InputHitTest(point) as DependencyObject;
        while (hit is not null && hit is not System.Windows.Controls.Primitives.ButtonBase)
        {
            hit = hit is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(hit)
                : LogicalTreeHelper.GetParent(hit);
        }

        if (hit is System.Windows.Controls.Primitives.ButtonBase { IsEnabled: true } button)
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
    }

    /// <summary>Истина, если под курсором кнопка, поле ввода или ползунок — там жест не начинается.</summary>
    private bool IsControl(DependencyObject? element)
    {
        while (element is not null && !ReferenceEquals(element, this))
        {
            if (element is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.Primitives.RangeBase or System.Windows.Controls.Primitives.Thumb)
                return true;

            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    // ── Раскрытие, закрепление, уведомления ──────────────────────────────────

    /// <summary>Раскрывает панель и держит её открытой, пока пользователь сам не закроет.</summary>
    internal void OpenPinned(string? page = null)
    {
        if (_suspended > 0 || _hiddenByFullscreen)
            return;

        if (_state.Mode != IslandMode.Expanded)
            _services.Chime("open");
        _state.Pinned = true;
        _state.Open();
        if (page is not null)
            Panel.Navigate(page);
        _panel?.RefreshHeader();
        SetLoop(Loop.Fast);
    }

    internal void TogglePin()
    {
        _state.Pinned = !_state.Pinned;
        if (_state.Pinned && _suspended == 0 && !_hiddenByFullscreen)
            _state.Open();
        _panel?.RefreshHeader();
    }

    internal bool IsPinned => _state.Pinned;

    internal void Collapse()
    {
        if (_state.Mode == IslandMode.Expanded)
            _services.Chime("close");
        EndTextInput(restoreFocus: false);
        _state.Close();
        _panel?.RefreshHeader();
    }

    internal void Navigate(string page) => Panel.Navigate(page);

    /// <summary>Сколько места по высоте может занять панель на текущем мониторе.</summary>
    internal double MaxPanelRoom => MaxPanelHeight();

    /// <summary>Мягкий всплеск на нижней жидкой кромке при переключении вкладок и режимов.</summary>
    internal void PulseEdge(double position = 0.5, double strength = 65)
    {
        if (Options.LiquidWave)
            _edge.Kick(Math.Clamp(position, 0.08, 0.92), strength);
    }

    /// <summary>Открывает чат и сразу отправляет вопрос (из командной строки).</summary>
    internal void AskChat(string text)
    {
        OpenPinned("chat");
        Panel.AskChat(text);
    }

    internal PanelView Panel
    {
        get
        {
            if (_panel is null)
            {
                _panel = new PanelView(_services, this, Actions);
                PanelHost.Children.Add(_panel);
                _panel.ApplySettings();
                _panel.SetPowerSaving(_services.PowerSaving);
                _panel.ShowToast(_toast);
            }
            return _panel;
        }
    }

    /// <summary>Не даёт панели свернуться, пока открыт диалог или идёт перетаскивание.</summary>
    internal IDisposable HoldOpen(string reason)
    {
        _state.Hold(reason);
        return new Releaser(() => _state.Release(reason));
    }

    /// <summary>Уведомление с меткой показывается сразу и заменяет прежнее с той же меткой; остальные встают в очередь.</summary>
    private void OnNotified(ToastInfo toast)
    {
        // Мягкий щелчок для обычных сообщений; громкость и яркость (с меткой) — без звука.
        if (toast.Tag is null && !toast.Ambient && toast.Kind is "ok" or "info")
            _services.Chime("toast");

        if (toast.Tag is null)
        {
            _toasts.Enqueue(toast);
        }
        else
        {
            var kept = _toasts.Where(item => item.Tag != toast.Tag).ToList();
            _toasts.Clear();
            foreach (var item in kept)
                _toasts.Enqueue(item);

            var replaced = _toast?.Tag == toast.Tag;
            _toast = toast;
            _toastUntil = _clock.Elapsed.TotalSeconds + toast.Seconds;
            _compact.ShowToast(toast);
            _panel?.ShowToast(toast);
            if (!replaced)
                _edge.Kick(0.5, 60);
        }

        if (_loop == Loop.Idle)
            SetLoop(Loop.Ambient);
    }

    private void OnPillClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        PillClick();
    }

    private void PillClick()
    {
        _edge.Kick(0.5, 130);
        if (_toast?.Click is { } click)
        {
            var toast = _toast;
            _toastUntil = 0;
            click();
            if (ReferenceEquals(toast, _toast))
            {
                // Без этого после клика тост оставался на пилюле навсегда: UpdateToast видит null и не гасит представления.
                _toast = null;
                _compact.ShowToast(null);
                _panel?.ShowToast(null);
            }

            return;
        }

        if (_state.Mode != IslandMode.Expanded)
            _services.Chime("open");
        _state.Open();
    }

    private void UpdateToast(double now)
    {
        if (_toast is not null && now > _toastUntil)
        {
            _toast = null;
            _compact.ShowToast(null);
            _panel?.ShowToast(null);
        }

        if (_toast is null && _toasts.Count > 0)
        {
            _toast = _toasts.Dequeue();
            _toastUntil = now + _toast.Seconds;
            _compact.ShowToast(_toast);
            _panel?.ShowToast(_toast);
            _edge.Kick(0.5, 80);
        }
    }

    // ── Скрытие на время снимков и полноэкранных приложений ──────────────────

    /// <summary>
    /// Прячет остров, пока снимается экран: иначе он сам попал бы в кадр.
    /// Возвращённый объект возвращает остров на место.
    /// </summary>
    internal IDisposable Suspend()
    {
        _suspended++;
        HideNow();
        return new Releaser(() =>
        {
            _suspended = Math.Max(0, _suspended - 1);
            if (_suspended == 0 && !_hiddenByFullscreen)
                ShowAgain();
        });
    }

    private void HideNow()
    {
        EndTextInput(restoreFocus: false);
        _state.Close();
        _motion.SetMode(IslandMode.Collapsed);
        _motion.Snap();
        Opacity = 0;
        _capturing = false;
        if (Hwnd != IntPtr.Zero)
            WindowChrome.SetClickThrough(Hwnd, true);
        _panel?.RefreshHeader();
    }

    private void ShowAgain()
    {
        _drawnWidth = double.NaN;
        Opacity = 1;
        if (Hwnd != IntPtr.Zero)
            WindowChrome.BringToTop(Hwnd);
        SetLoop(Loop.Ambient);
    }

    // ── Ввод текста ──────────────────────────────────────────────────────────

    /// <summary>
    /// Остров обычно не забирает фокус. Но чтобы печатать в его поле, окно приходится сделать
    /// активным — на это время панель удерживается раскрытой, а прежнее окно запоминается.
    /// </summary>
    internal void BeginTextInput(Control box)
    {
        if (!IsActive)
        {
            var foreground = ForegroundTracker.Current();
            if (foreground != Hwnd && foreground != IntPtr.Zero)
                _previousForeground = foreground;
        }

        _state.Hold("text");
        Activate();
        box.Focus();
        Keyboard.Focus(box);
    }

    internal void EndTextInput(bool restoreFocus)
    {
        _state.Release("text");
        if (Keyboard.FocusedElement is not null && IsKeyboardFocusWithin)
            Keyboard.ClearFocus();
        if (restoreFocus && IsActive)
            ForegroundTracker.Activate(_previousForeground);
    }

    /// <summary>Окно, в которое нужно вставлять из буфера: то, с которым работали до острова.</summary>
    internal IntPtr PasteTarget => IsActive ? _previousForeground : IntPtr.Zero;

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        // Ctrl+1..4 — быстрые вкладки раскрытой панели: Главная, Чат, Буфер, Полка.
        if (Keyboard.Modifiers == ModifierKeys.Control && _state.Mode == IslandMode.Expanded && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            var page = e.Key switch
            {
                Key.D1 or Key.NumPad1 => "home",
                Key.D2 or Key.NumPad2 => "chat",
                Key.D3 or Key.NumPad3 => "clipboard",
                Key.D4 or Key.NumPad4 => "shelf",
                _ => null
            };
            if (page is not null)
            {
                e.Handled = true;
                Panel.Navigate(page);
                return;
            }
        }

        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        if (_panel?.CloseMenu() == true)
            return;

        // Ввод текста закрывается первым Esc, сам остров — вторым.
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
        {
            EndTextInput(restoreFocus: true);
            return;
        }

        EndTextInput(restoreFocus: true);
        if (_state.Mode == IslandMode.Expanded)
        {
            _services.Chime("close");
            _state.ForceCollapse();
            _panel?.RefreshHeader();
        }
    }

    // ── Перетаскивание на остров ─────────────────────────────────────────────

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var accepts = e.Data.GetDataPresent(DataFormats.FileDrop)
                      || e.Data.GetDataPresent(DataFormats.UnicodeText)
                      || e.Data.GetDataPresent(DataFormats.Bitmap);
        e.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (!accepts)
            return;

        _dragOverUntil = _clock.Elapsed.TotalSeconds + 0.35;
        _state.Open();
        var textOnly = !e.Data.GetDataPresent(DataFormats.FileDrop) && !e.Data.GetDataPresent(DataFormats.Bitmap);
        Panel.ShowDropHint(true, textOnly);
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        _dragOverUntil = 0;
        Panel.ShowDropHint(false);
        Panel.AcceptDrop(e.Data);
    }

    // ── Команды от второго экземпляра и снимок интерфейса ────────────────────

    /// <summary>
    /// Команда из командной строки («Island.exe --cmd …»): ею пользуются ярлыки, сценарии и проверка.
    /// </summary>
    public void HandleCommand(string line)
    {
        var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return;

        var argument = parts.Length > 1 ? parts[1].Trim() : "";
        switch (parts[0].ToLowerInvariant())
        {
            case "open":
                OpenPinned(argument.Length > 0 ? argument : null);
                break;
            case "close":
                Collapse();
                break;
            case "toggle":
                if (_state.Mode == IslandMode.Expanded)
                    Collapse();
                else
                    OpenPinned();
                break;
            case "page":
                Navigate(argument);
                break;
            case "toast":
                _services.Notify(argument.Length > 0 ? argument : "Проверка уведомления");
                break;
            case "tool":
                Actions.Run(argument);
                break;
            case "command":
                Actions.Run("command");
                break;
            case "settings":
                Actions.OpenSettings(argument.Length > 0 ? argument : null);
                break;
            case "palette":
                Actions.OpenCommandPalette(argument);
                break;
            case "editor":
                Actions.OpenEditorSample();
                break;
            case "snap-settings":
                Snapshot.SaveWindow(Actions.SettingsView, argument);
                break;
            case "snap-palette":
                Snapshot.SaveWindow(Actions.PaletteView, argument);
                break;
            case "snap-editor":
                Snapshot.SaveWindow(Actions.EditorView, argument);
                break;
            case "demo":
                _services.EnableDemo();
                Panel.EnableDemo();
                break;
            case "hover":
                _forceHover = argument != "off";
                break;
            case "snap":
                Snapshot.Save(this, Root, argument, _motion.Height);
                break;
            case "state":
                WriteState(argument);
                break;
            case "quit":
                RequestExit();
                break;
        }
    }

    /// <summary>Пишет текущее состояние острова в файл JSON.</summary>
    private void WriteState(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var bounds = WindowChrome.Bounds(Hwnd);
            var now = _clock.Elapsed.TotalSeconds;
            var span = Math.Max(0.001, now - _statsSince);
            var fps = Math.Round(_frames / span, 1);
            var drawFps = Math.Round(_drawn / span, 1);
            var frameMs = _frames == 0 ? 0 : Math.Round(_frameTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _frames, 3);
            _frames = 0;
            _drawn = 0;
            _frameTicks = 0;
            _statsSince = now;
            var state = new
            {
                fps,
                drawFps,
                frameMs,
                hostHeight = _hostHeight,
                mode = _state.Mode.ToString(),
                pinned = _state.Pinned,
                held = _state.IsHeld,
                open = Math.Round(_motion.OpenAmount, 3),
                width = Math.Round(_motion.Width, 1),
                height = Math.Round(_motion.Height, 1),
                page = _panel?.CurrentPage ?? "home",
                loop = _loop.ToString(),
                active = IsActive,
                focus = Keyboard.FocusedElement?.GetType().Name ?? "",
                focusText = (Keyboard.FocusedElement as TextBox)?.Text ?? "",
                capturing = _capturing,
                hidden = _hiddenByFullscreen || _suspended > 0,
                opacity = Opacity,
                hwnd = Hwnd.ToInt64(),
                left = bounds.Left,
                top = bounds.Top,
                right = bounds.Right,
                bottom = bounds.Bottom,
                scale = _home.Scale,
                toast = _toast?.Text ?? "",
                track = _services.NowPlaying?.HasTrack == true,
                playing = _services.NowPlaying?.IsPlaying == true,
                clips = _services.Clips.Count(),
                shelf = _services.Shelf.List().Count,
                points = _panel?.DebugPoints() ?? []
            };
            System.IO.File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(state));
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
        {
            _release?.Invoke();
            _release = null;
        }
    }
}
