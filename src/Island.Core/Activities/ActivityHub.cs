namespace Island.Core.Activities;

/// <summary>Выбирает одно событие с наибольшим приоритетом — его рисует пилюля.</summary>
public sealed class ActivityHub
{
    private readonly List<IActivitySource> _sources = [];

    public ActivityModel? Primary { get; private set; }

    public IReadOnlyList<ActivityModel> Active { get; private set; } = [];

    public event EventHandler? Changed;

    public void Add(IActivitySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _sources.Add(source);
        source.Changed += OnSourceChanged;
        Refresh();
    }

    private void OnSourceChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        Active = _sources
            .Select(source => source.Current)
            .Where(activity => activity is { IsActive: true })
            .OrderByDescending(activity => activity!.Priority)
            .Cast<ActivityModel>()
            .ToList();
        Primary = Active.FirstOrDefault();

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
