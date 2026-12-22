using Island.Core.Activities;
using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

public sealed record ReminderEntry(long Id, string Text, DateTime Due, DateTime Created);

/// <summary>
/// Таймеры и напоминания. Активный список держится в памяти, поэтому ежесекундный <see cref="Poll"/>
/// не обращается к SQLite, пока ни одно напоминание не подошло к сроку.
/// </summary>
public sealed class ReminderStore : IActivitySource
{
    private readonly IslandDatabase _database;
    private readonly List<ReminderEntry> _pending = [];

    public ReminderStore(IslandDatabase database)
    {
        _database = database;
        lock (_database.SyncRoot)
        {
            PruneOldFiredUnlocked();
            ReloadPendingUnlocked();
        }
    }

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
        var label = string.IsNullOrWhiteSpace(text) ? "Таймер" : text.Trim();
        var dueMs = new DateTimeOffset(due).ToUnixTimeMilliseconds();
        var createdMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();

        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "INSERT INTO reminders (text, due, fired, created) VALUES ($text, $due, 0, $created) RETURNING id";
            command.Parameters.AddWithValue("$text", label);
            command.Parameters.AddWithValue("$due", dueMs);
            command.Parameters.AddWithValue("$created", createdMs);
            var id = Convert.ToInt64(command.ExecuteScalar() ?? 0L);

            var entry = new ReminderEntry(
                id,
                label,
                DateTimeOffset.FromUnixTimeMilliseconds(dueMs).LocalDateTime,
                DateTimeOffset.FromUnixTimeMilliseconds(createdMs).LocalDateTime);
            InsertSortedUnlocked(entry);
        }

        Poll();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Cancel(long id)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "DELETE FROM reminders WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
            _pending.RemoveAll(item => item.Id == id);
        }

        Poll();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ReminderEntry> Upcoming()
    {
        lock (_database.SyncRoot)
            return _pending.Count == 0 ? [] : [.. _pending];
    }

    /// <summary>Вызывается раз в секунду: срабатывают просроченные, обновляется отсчёт ближайшего.</summary>
    public void Poll()
    {
        // Пока напоминаний нет, брать общий замок базы незачем: им пользуются и фоновые запросы
        // (тексты песен, полка), и ежесекундный опрос не должен их ждать.
        if (_pending.Count == 0 && Current is null)
            return;

        var now = DateTime.Now;
        List<ReminderEntry>? toFire = null;
        ReminderEntry? next = null;

        lock (_database.SyncRoot)
        {
            if (_pending.Count > 0)
            {
                for (var i = 0; i < _pending.Count; i++)
                {
                    var entry = _pending[i];
                    if (entry.Due <= now)
                    {
                        toFire ??= [];
                        toFire.Add(entry);
                    }
                    else
                    {
                        next = entry;
                        break;
                    }
                }

                if (toFire is not null)
                {
                    using var tx = _database.Connection.BeginTransaction();
                    using var command = _database.Connection.CreateCommand();
                    command.Transaction = tx;
                    command.CommandText = "UPDATE reminders SET fired = 1 WHERE id = $id";
                    var idParam = command.Parameters.Add("$id", SqliteType.Integer);
                    foreach (var entry in toFire)
                    {
                        idParam.Value = entry.Id;
                        command.ExecuteNonQuery();
                    }

                    tx.Commit();
                    _pending.RemoveRange(0, toFire.Count);
                }
            }
        }

        if (toFire is not null)
        {
            foreach (var entry in toFire)
                Due?.Invoke(entry);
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

    private void PruneOldFiredUnlocked()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "DELETE FROM reminders WHERE fired = 1 AND due < $cutoff";
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.ExecuteNonQuery();
    }

    private void ReloadPendingUnlocked()
    {
        _pending.Clear();
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "SELECT id, text, due, created FROM reminders WHERE fired = 0 ORDER BY due ASC, id ASC";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            _pending.Add(new ReminderEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)).LocalDateTime,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime));
        }
    }

    private void InsertSortedUnlocked(ReminderEntry entry)
    {
        var index = _pending.FindIndex(existing => existing.Due > entry.Due);
        if (index < 0)
            _pending.Add(entry);
        else
            _pending.Insert(index, entry);
    }

    private void Set(ActivityModel? model)
    {
        var same = Current?.Title == model?.Title && Current?.Subtitle == model?.Subtitle;
        Current = model;
        if (!same)
            Changed?.Invoke(this, EventArgs.Empty);
    }
}
