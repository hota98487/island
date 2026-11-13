namespace Island.Core.Motion;

/// <summary>
/// Ловит удары в музыке по громкости выхода: удар — это резкий скачок уровня над его
/// недавним средним. Спектр не нужен, поэтому расчёт почти ничего не стоит.
/// </summary>
public sealed class BeatDetector
{
    private double _average;
    private double _previous;
    private double _cooldown;

    /// <summary>Сила последнего удара, 0..1.</summary>
    public double Strength { get; private set; }

    /// <param name="level">Пиковый уровень звука прямо сейчас, 0..1.</param>
    /// <returns>Истина в кадре, на который пришёлся удар.</returns>
    public bool Step(double level, double dt)
    {
        level = Math.Clamp(level, 0, 1);
        var rise = level - _previous;
        _previous = level;
        _cooldown -= dt;

        var hit = _cooldown <= 0 && level > 0.06 && rise > 0.035 && level > _average * 1.22 + 0.03;
        _average += (level - _average) * Math.Min(1, dt * 2.2);
        if (!hit)
            return false;

        // Чаще пяти ударов в секунду не бывает даже в быстрой музыке.
        _cooldown = 0.2;
        Strength = Math.Clamp((level - _average) * 3.2 + 0.25, 0.25, 1);
        return true;
    }

    public void Reset()
    {
        _average = 0;
        _previous = 0;
        _cooldown = 0;
        Strength = 0;
    }
}
