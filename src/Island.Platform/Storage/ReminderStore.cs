using Island.Core.Activities;

namespace Island.Platform.Storage;

public sealed record ReminderEntry(long Id, string Text, DateTime Due, DateTime Created);

/// <summary>
/// Таймеры и напоминания. Пока срок не вышел, остров показывает обратный отсчёт ближайшего;
/// в момент срабатывания поднимается событие <see cref="Due"/>.
/// </summary>
public sealed class ReminderStore : IActivitySource
{
    private readonly IslandDatabase _database;

    public ReminderStore(IslandDatabase database) => _database = database;

    public string Id => "reminders";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Срок вышел: показать уведомление и подать звук.</summary>
    public event Action<ReminderEntry>? Due;

    public void Add(TimeSpan delay, string text)
    {
        AddAt(DateTime.Now.Add(delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay), text);
    }

    public void AddAt(DateTime due, string text)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "INSERT INTO reminders (text, due, fired, created) VALUES ($text, $due, 0, $created)";
        command.Parameters.AddWithValue("$text", string.IsNullOrWhiteSpace(text) ? "Таймер" : text.Trim());
        command.Parameters.AddWithValue("$due", new DateTimeOffset(due).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$created", DateTimeOffset.Now.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        Poll();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Cancel(long id)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "DELETE FROM reminders WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        Poll();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ReminderEntry> Upcoming()
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "SELECT id, text, due, created FROM reminders WHERE fired = 0 ORDER BY due";
        var list = new List<ReminderEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ReminderEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)).LocalDateTime,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime));
        }

        return list;
    }

    /// <summary>Вызывается раз в секунду: срабатывают просроченные, обновляется отсчёт ближайшего.</summary>
    public void Poll()
    {
        var upcoming = Upcoming();
        var now = DateTime.Now;
        ReminderEntry? next = null;
        foreach (var entry in upcoming)
        {
            if (entry.Due <= now)
            {
                MarkFired(entry.Id);
                Due?.Invoke(entry);
            }
            else
            {
                next ??= entry;
            }
        }

        if (next is null)
        {
            Set(null);
            return;
        }

        var remaining = next.Due - now;
        var total = next.Due - next.Created;
        var progress = total.TotalSeconds <= 0 ? 0 : 1 - remaining.TotalSeconds / total.TotalSeconds;

        // Далёкое напоминание пилюлю не занимает: отсчёт появляется за час до срока.
        if (remaining > TimeSpan.FromHours(1))
        {
            Set(null);
            return;
        }

        Set(new ActivityModel
        {
            Id = Id,
            Kind = ActivityKind.Timer,
            Title = next.Text,
            Subtitle = Format(remaining),
            Progress = Math.Clamp(progress, 0, 1),
            Priority = 80,
            IsActive = true
        });
    }

    public static string Format(TimeSpan remaining)
    {
        if (remaining < TimeSpan.Zero)
            remaining = TimeSpan.Zero;
        if (remaining.TotalHours >= 1)
            return $"{(int)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}";
        return $"{remaining.Minutes}:{remaining.Seconds:00}";
    }

    private void MarkFired(long id)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "UPDATE reminders SET fired = 1 WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private void Set(ActivityModel? model)
    {
        var same = Current?.Title == model?.Title && Current?.Subtitle == model?.Subtitle;
        Current = model;
        if (!same)
            Changed?.Invoke(this, EventArgs.Empty);
    }
}
