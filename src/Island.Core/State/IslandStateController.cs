namespace Island.Core.State;

/// <summary>
/// Свёрнут остров или раскрыт. Раскрытие ждёт короткую паузу, чтобы проезжающий мимо
/// курсор не дёргал панель. Закрытие начинается почти сразу, как только курсор покинул
/// силуэт, — если панель не закреплена и её ничто не удерживает (ввод текста, перетаскивание).
/// </summary>
public sealed class IslandStateController
{
    private readonly HashSet<string> _holds = [];
    private double _wantSince = -1;
    private double _leaveSince = -1;
    private bool _suppressHoverUntilLeave;

    public IslandMode Mode { get; private set; } = IslandMode.Collapsed;

    /// <summary>Закрепление: панель не сворачивается, когда курсор ушёл.</summary>
    public bool Pinned { get; set; }

    /// <summary>Пауза перед раскрытием при наведении, секунды. Приложение настраивает её через HoverOpenDelayMs.</summary>
    public double OpenDelay { get; set; } = 0.07;

    /// <summary>Пауза перед закрытием: прощает случайный выход курсора за край на долю секунды.</summary>
    public double CloseDelay { get; set; } = 0.28;

    /// <summary>Истина — панель раскрывается только по клику, наведение её не трогает.</summary>
    public bool OpenOnClickOnly { get; set; }

    public bool IsHeld => _holds.Count > 0;

    public event Action<IslandMode>? ModeChanged;

    /// <summary>
    /// Удерживает панель раскрытой, пока причина не снята: ввод текста, перетаскивание, меню.
    /// </summary>
    public void Hold(string reason) => _holds.Add(reason);

    public void Release(string reason) => _holds.Remove(reason);

    public void Update(bool pointerInside, bool summon, double now)
    {
        if (Mode == IslandMode.Expanded)
        {
            if (pointerInside || Pinned || IsHeld)
            {
                _leaveSince = -1;
                return;
            }

            if (_leaveSince < 0)
                _leaveSince = now;
            if (now - _leaveSince >= CloseDelay)
                Set(IslandMode.Collapsed);
            return;
        }

        if (_suppressHoverUntilLeave)
        {
            if (!pointerInside && !summon)
                _suppressHoverUntilLeave = false;
            else
            {
                _wantSince = -1;
                return;
            }
        }

        var want = !OpenOnClickOnly && (pointerInside || summon);
        if (!want)
        {
            _wantSince = -1;
            return;
        }

        if (_wantSince < 0)
            _wantSince = now;
        if (now - _wantSince >= OpenDelay)
            Set(IslandMode.Expanded);
    }

    public void Open()
    {
        _suppressHoverUntilLeave = false;
        Set(IslandMode.Expanded);
    }

    public void Close()
    {
        Pinned = false;
        _holds.Clear();
        Set(IslandMode.Collapsed);
    }

    /// <summary>
    /// Принудительно сворачивает остров (например, по клавише Escape): снимает закрепление и удержания
    /// и не даёт наведению снова открыть панель, пока курсор не покинет силуэт.
    /// </summary>
    public void ForceCollapse()
    {
        Pinned = false;
        _holds.Clear();
        _suppressHoverUntilLeave = true;
        _wantSince = -1;
        _leaveSince = -1;
        Set(IslandMode.Collapsed);
    }

    private void Set(IslandMode mode)
    {
        if (Mode == mode)
            return;

        Mode = mode;
        _wantSince = -1;
        _leaveSince = -1;
        ModeChanged?.Invoke(mode);
    }
}
