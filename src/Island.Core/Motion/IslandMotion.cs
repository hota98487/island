using Island.Core.State;

namespace Island.Core.Motion;

/// <summary>
/// Размер острова в каждый момент. Один прогресс раскрытия 0..1 ведёт ширину, высоту и радиус
/// вместе, поэтому силуэт меняется цельно. Пружина слегка недодемпфирована: в конце
/// раскрытия остров чуть перелетает и садится на место, при закрытии — коротко «сжимается».
/// </summary>
public sealed class IslandMotion
{
    public const double DefaultPillHeight = 38;
    public const double DefaultPillMinWidth = 132;
    public const double DefaultPillMaxWidth = 460;
    public const double PanelWidth = 820;
    public const double PanelRadius = 36;
    public const double MinPanelHeight = 180;

    private readonly Spring _open = new(0);
    private readonly Spring _pillWidth = new(176) { Stiffness = 380, Damping = 30 };
    private readonly Spring _panelHeight = new(316) { Stiffness = 330, Damping = 31 };
    private double _lastBottomVelocity;

    /// <summary>Высота свёрнутой пилюли — зависит от выбранного размера.</summary>
    public double PillHeight { get; private set; } = DefaultPillHeight;

    public double PillMinWidth { get; private set; } = DefaultPillMinWidth;

    public double PillMaxWidth { get; private set; } = DefaultPillMaxWidth;

    /// <summary>Масштаб пилюли: 1 — обычная, меньше — компактная, больше — крупная.</summary>
    public void SetPillScale(double scale)
    {
        var value = Math.Clamp(scale, 0.7, 1.4);
        PillHeight = Math.Round(DefaultPillHeight * value);
        PillMinWidth = Math.Round(DefaultPillMinWidth * value);
        PillMaxWidth = Math.Round(DefaultPillMaxWidth * value);
    }

    /// <summary>Прогресс раскрытия с перелётом: от −0.04 до 1.05.</summary>
    public double Open => Math.Clamp(_open.Value, -0.04, 1.05);

    /// <summary>Прогресс без перелёта — для прозрачности содержимого.</summary>
    public double OpenAmount => Math.Clamp(_open.Value, 0, 1);

    public double Width => Lerp(_pillWidth.Value, PanelWidth, Open);

    public double Height => Math.Max(24, Lerp(PillHeight, _panelHeight.Value, Open));

    public double Radius => Math.Min(Height / 2, Lerp(PillHeight / 2, PanelRadius, OpenAmount));

    /// <summary>Высота панели, к которой идёт пружина. По ней сразу раскладывается содержимое.</summary>
    public double PanelHeightTarget => _panelHeight.Target;

    public double PillWidthTarget => _pillWidth.Target;

    /// <summary>Ускорение нижней кромки, пикс/с². Им раскачивается жидкий край.</summary>
    public double BottomAcceleration { get; private set; }

    public bool IsOpening => _open.Target > 0.5;

    public void SetPillWidth(double width) => _pillWidth.Target = Math.Clamp(width, PillMinWidth, PillMaxWidth);

    public void SetPanelHeight(double height, double max = 820)
    {
        _panelHeight.Target = Math.Clamp(height, MinPanelHeight, Math.Max(MinPanelHeight, max));
    }

    public void SetMode(IslandMode mode)
    {
        var opening = mode == IslandMode.Expanded;
        if (opening == IsOpening)
            return;

        // При развороте в полёте против текущего движения гасим инерцию, чтобы не было лишнего перелёта.
        if ((opening && _open.Velocity < 0) || (!opening && _open.Velocity > 0))
            _open.KillVelocity();

        // Раскрытие мягкое, закрытие быстрее и почти без перелёта.
        _open.Stiffness = opening ? 230 : 430;
        _open.Damping = opening ? 23.5 : 37;
        _open.Target = opening ? 1 : 0;
    }

    public void Step(double dt)
    {
        if (dt <= 0)
            return;

        var before = Height;
        _open.Step(dt);
        _pillWidth.Step(dt);
        _panelHeight.Step(dt);

        var velocity = (Height - before) / dt;
        BottomAcceleration = (velocity - _lastBottomVelocity) / dt;
        _lastBottomVelocity = velocity;
    }

    /// <summary>Мгновенно ставит остров в конечное положение — для превью и первого кадра.</summary>
    public void Snap()
    {
        _open.Snap();
        _pillWidth.Snap();
        _panelHeight.Snap();
        _lastBottomVelocity = 0;
        BottomAcceleration = 0;
    }

    public bool IsSettled => _open.IsSettled(0.004) && _pillWidth.IsSettled(0.3) && _panelHeight.IsSettled(0.5);

    private static double Lerp(double from, double to, double amount) => from + (to - from) * amount;
}
