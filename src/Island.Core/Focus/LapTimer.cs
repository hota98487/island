using Island.Core.Activities;

namespace Island.Core.Focus;

/// <summary>
/// Секундомер: старт, пауза, круги, сброс. Пока он запущен или стоит на паузе с ненулевым
/// временем, пилюля показывает отсчёт. Вызовы — с потока UI, раз в секунду <see cref="Poll"/>.
/// </summary>
public sealed class LapTimer : IActivitySource
{
    public const int MaxLaps = 99;

    private readonly List<TimeSpan> _laps = [];
    private TimeSpan _banked;
    private DateTime _started;

    public string Id => "stopwatch";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    public bool IsRunning { get; private set; }

    /// <summary>Секундомер запущен либо остановлен с накопленным временем.</summary>
    public bool IsActive => IsRunning || _banked > TimeSpan.Zero;

    /// <summary>Отметки кругов: время от старта до каждой отметки.</summary>
    public IReadOnlyList<TimeSpan> Laps => _laps;

    public TimeSpan Elapsed(DateTime now) => IsRunning ? _banked + Max(now - _started, TimeSpan.Zero) : _banked;

    public void Start(DateTime now)
    {
        if (IsRunning)
            return;

        IsRunning = true;
        _started = now;
        Publish(now);
    }

    public void Pause(DateTime now)
    {
        if (!IsRunning)
            return;

        _banked = Elapsed(now);
        IsRunning = false;
        Publish(now);
    }

    public void Toggle(DateTime now)
    {
        if (IsRunning)
            Pause(now);
        else
            Start(now);
    }

    /// <summary>Отмечает круг. Возвращает его длительность или null, если секундомер стоит.</summary>
    public TimeSpan? Lap(DateTime now)
    {
        if (!IsRunning || _laps.Count >= MaxLaps)
            return null;

        var total = Elapsed(now);
        var lap = total - (_laps.Count > 0 ? _laps[^1] : TimeSpan.Zero);
        _laps.Add(total);
        return lap;
    }

    public void Reset()
    {
        IsRunning = false;
        _banked = TimeSpan.Zero;
        _laps.Clear();
        Publish(DateTime.Now);
    }

    public void Poll(DateTime now)
    {
        if (IsRunning)
            Publish(now);
    }

    /// <summary>«0:07», «12:34», «1:02:03».</summary>
    public static string Format(TimeSpan time)
    {
        var seconds = (long)Math.Max(0, Math.Floor(time.TotalSeconds));
        return seconds >= 3600
            ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
    }

    private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;

    private void Publish(DateTime now)
    {
        if (!IsActive)
        {
            if (Current is null)
                return;

            Current = null;
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var time = Format(Elapsed(now));
        var subtitle = IsRunning ? time : "пауза · " + time;
        if (Current is { } existing && existing.Subtitle == subtitle)
            return;

        Current = new ActivityModel
        {
            Id = Id,
            Kind = ActivityKind.Stopwatch,
            Title = "Секундомер",
            Subtitle = subtitle,
            Priority = 55,
            IsActive = true
        };
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Напоминание дать глазам отдохнуть: после заданного времени работы без перерыва.
/// Если пользователь сам отошёл от компьютера на несколько минут, отсчёт начинается заново.
/// </summary>
public sealed class BreakReminder
{
    private DateTime? _since;

    /// <summary>Сколько работать без перерыва до напоминания.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>Простой, после которого считается, что перерыв уже был.</summary>
    public TimeSpan Rest { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>Отсчёт с начала — режим только что включили или настройку поменяли.</summary>
    public void Restart() => _since = null;

    /// <param name="idle">Сколько времени не было ввода с клавиатуры и мыши.</param>
    /// <returns>Истина — пора напомнить.</returns>
    public bool Poll(DateTime now, TimeSpan idle)
    {
        if (_since is not { } since || idle >= Rest || now < since)
        {
            _since = now;
            return false;
        }

        if (now - since < Interval)
            return false;

        _since = now;
        return true;
    }
}
