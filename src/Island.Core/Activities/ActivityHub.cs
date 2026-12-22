namespace Island.Core.Activities;

/// <summary>Выбирает одно событие с наибольшим приоритетом — его рисует пилюля.</summary>
public sealed class ActivityHub
{
    private readonly List<IActivitySource> _sources = [];
    private readonly List<ActivityModel> _buffer = [];
    private ActivityModel[] _active = [];

    public ActivityModel? Primary { get; private set; }

    public IReadOnlyList<ActivityModel> Active => _active;

    public event EventHandler? Changed;

    public void Add(IActivitySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_sources.Contains(source))
            return;

        _sources.Add(source);
        source.Changed += OnSourceChanged;
        Refresh();
    }

    public bool Remove(IActivitySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sources.Remove(source))
            return false;

        source.Changed -= OnSourceChanged;
        Refresh();
        return true;
    }

    private void OnSourceChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        _buffer.Clear();
        for (var i = 0; i < _sources.Count; i++)
        {
            var activity = _sources[i].Current;
            if (activity is { IsActive: true })
                _buffer.Add(activity);
        }

        // Стабильная сортировка вставками по убыванию приоритета — без LINQ и лишних аллокаций.
        for (var i = 1; i < _buffer.Count; i++)
        {
            var item = _buffer[i];
            var j = i - 1;
            while (j >= 0 && _buffer[j].Priority < item.Priority)
            {
                _buffer[j + 1] = _buffer[j];
                j--;
            }

            _buffer[j + 1] = item;
        }

        if (Same(_active, _buffer))
            return;

        _active = _buffer.Count == 0 ? [] : _buffer.ToArray();
        Primary = _active.Length > 0 ? _active[0] : null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool Same(ActivityModel[] previous, List<ActivityModel> next)
    {
        if (previous.Length != next.Count)
            return false;

        for (var i = 0; i < previous.Length; i++)
        {
            var a = previous[i];
            var b = next[i];
            if (ReferenceEquals(a, b))
                continue;
            if (a.Id != b.Id || a.Kind != b.Kind || a.Title != b.Title || a.Subtitle != b.Subtitle
                || a.Progress != b.Progress || a.Priority != b.Priority || a.IsActive != b.IsActive)
                return false;
        }

        return true;
    }
}
