namespace Island.Core.Activities;

public enum ActivityKind
{
    Music,
    Download,
    Timer,
    Reminder,
    Microphone,
    Camera,
    Vpn,
    Recording,
    Update,

    /// <summary>Рабочий отрезок помодоро.</summary>
    Pomodoro,

    /// <summary>Перерыв помодоро.</summary>
    Break,

    /// <summary>Секундомер.</summary>
    Stopwatch
}
