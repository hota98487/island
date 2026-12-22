using Island.Core.Activities;

namespace Island.Core.Focus;

public enum PomodoroPhase
{
    Idle,
    Work,
    ShortBreak,
    LongBreak
}

/// <summary>
/// Таймер помодоро: работа, короткий перерыв, снова работа, а после нескольких рабочих
/// отрезков — длинный перерыв. Отрезки сменяют друг друга сами; пока идёт таймер,
/// пилюля показывает обратный отсчёт. Вызовы — с потока UI, раз в секунду <see cref="Poll"/>.
/// </summary>
public sealed class Pomodoro : IActivitySource
{
    private TimeSpan _left;
    private DateTime _today = DateTime.Today;

    public string Id => "pomodoro";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Отрезок закончился: какой закончился и какой начался.</summary>
    public event Action<PomodoroPhase, PomodoroPhase>? PhaseFinished;

    /// <summary>Длительность отрезка. Задаёт приложение — из настроек.</summary>
    public Func<PomodoroPhase, TimeSpan> Durations { get; set; } = phase => phase switch
    {
        PomodoroPhase.Work => TimeSpan.FromMinutes(25),
        PomodoroPhase.ShortBreak => TimeSpan.FromMinutes(5),
        PomodoroPhase.LongBreak => TimeSpan.FromMinutes(15),
        _ => TimeSpan.Zero
    };

    /// <summary>Через сколько рабочих отрезков длинный перерыв.</summary>
    public int Rounds { get; set; } = 4;

    public PomodoroPhase Phase { get; private set; }

    public bool IsPaused { get; private set; }

    public bool IsRunning => Phase != PomodoroPhase.Idle && !IsPaused;

    /// <summary>Когда закончится отрезок (пока таймер идёт).</summary>
    public DateTime Ends { get; private set; }

    /// <summary>Длина текущего отрезка.</summary>
    public TimeSpan Length { get; private set; }

    /// <summary>Сколько рабочих отрезков завершено с момента запуска.</summary>
    public int Completed { get; private set; }

    /// <summary>Сколько рабочих отрезков завершено сегодня.</summary>
    public int CompletedToday { get; private set; }

    public TimeSpan Remaining(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle)
            return Durations(PomodoroPhase.Work);
        if (IsPaused)
            return _left;
        var left = Ends - now;
        return left < TimeSpan.Zero ? TimeSpan.Zero : left;
    }

    /// <summary>Доля пройденного отрезка, 0..1.</summary>
    public double Progress(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle || Length <= TimeSpan.Zero)
            return 0;
        return Math.Clamp(1 - Remaining(now).TotalSeconds / Length.TotalSeconds, 0, 1);
    }

    /// <summary>Номер текущего рабочего отрезка в цикле, с единицы.</summary>
    public int Round
    {
        get
        {
            if (Rounds <= 0)
                return 1;

            // Во время работы идёт следующий отрезок; в перерыве — тот, что только что закончился.
            var done = Completed % Rounds;
            if (Phase is PomodoroPhase.Work or PomodoroPhase.Idle)
                return done + 1;
            return done == 0 ? Rounds : done;
        }
    }

    public void Start(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle)
        {
            Completed = 0;
            Begin(PomodoroPhase.Work, now);
            return;
        }

        if (IsPaused)
            Resume(now);
    }

    public void Pause(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle || IsPaused)
            return;

        _left = Remaining(now);
        IsPaused = true;
        Publish(now);
    }

    public void Resume(DateTime now)
    {
        if (!IsPaused)
            return;

        IsPaused = false;
        Ends = now + _left;
        Publish(now);
    }

    /// <summary>Запуск, пауза или продолжение — одна кнопка.</summary>
    public void Toggle(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle || IsPaused)
            Start(now);
        else
            Pause(now);
    }

    /// <summary>Сразу к следующему отрезку. Пропущенная работа в счёт не идёт и длинный перерыв не даёт.</summary>
    public void Skip(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle)
            return;

        var next = Phase == PomodoroPhase.Work ? PomodoroPhase.ShortBreak : PomodoroPhase.Work;
        var finished = Phase;
        Begin(next, now);
        PhaseFinished?.Invoke(finished, next);
    }

    public void Stop(DateTime now)
    {
        Phase = PomodoroPhase.Idle;
        IsPaused = false;
        Completed = 0;
        Publish(now);
    }

    /// <summary>Раз в секунду: смена отрезка и обратный отсчёт в пилюле.</summary>
    public void Poll(DateTime now)
    {
        if (now.Date != _today)
        {
            _today = now.Date;
            CompletedToday = 0;
        }

        if (Phase == PomodoroPhase.Idle || IsPaused)
            return;

        if (now >= Ends)
        {
            var finished = Phase;
            PomodoroPhase next;
            if (finished == PomodoroPhase.Work)
            {
                Completed++;
                CompletedToday++;
                next = NextBreak(Completed);
            }
            else
            {
                next = PomodoroPhase.Work;
            }

            Begin(next, now);
            PhaseFinished?.Invoke(finished, next);
            return;
        }

        Publish(now);
    }

    public static string Describe(PomodoroPhase phase) => phase switch
    {
        PomodoroPhase.Work => "Фокус",
        PomodoroPhase.ShortBreak => "Перерыв",
        PomodoroPhase.LongBreak => "Длинный перерыв",
        _ => "Помодоро"
    };

    public static string Format(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;
        var seconds = (int)Math.Ceiling(time.TotalSeconds);
        return seconds >= 3600
            ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
    }

    private PomodoroPhase NextBreak(int completed) => Rounds > 0 && completed > 0 && completed % Rounds == 0 ? PomodoroPhase.LongBreak : PomodoroPhase.ShortBreak;

    private void Begin(PomodoroPhase phase, DateTime now)
    {
        Phase = phase;
        IsPaused = false;
        Length = Durations(phase);
        if (Length <= TimeSpan.Zero)
            Length = TimeSpan.FromMinutes(1);
        Ends = now + Length;
        Publish(now);
    }

    private void Publish(DateTime now)
    {
        if (Phase == PomodoroPhase.Idle)
        {
            if (Current is null)
                return;

            Current = null;
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var kind = Phase == PomodoroPhase.Work ? ActivityKind.Pomodoro : ActivityKind.Break;
        var title = Describe(Phase);
        var left = Format(Remaining(now));
        var subtitle = IsPaused ? "пауза · " + left : left;
        if (Current is { } existing && existing.Kind == kind && existing.Title == title && existing.Subtitle == subtitle)
            return;

        Current = new ActivityModel
        {
            Id = Id,
            Kind = kind,
            Title = title,
            Subtitle = subtitle,
            Progress = Progress(now),
            Priority = 70,
            IsActive = true
        };
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
