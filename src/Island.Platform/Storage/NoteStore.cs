using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

public sealed record NoteEntry(long Id, string Title, string Body, DateTime Updated);

public sealed class NoteStore
{
    private readonly IslandDatabase _database;

    public NoteStore(IslandDatabase database) => _database = database;

    public IReadOnlyList<NoteEntry> List(string? query = null)
    {
        var q = query?.Trim() ?? "";
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            if (q.Length == 0)
            {
                command.CommandText = "SELECT id, title, body, updated FROM notes ORDER BY updated DESC";
            }
            else
            {
                command.CommandText =
                    """
                    SELECT id, title, body, updated FROM notes
                    WHERE icontains(title, $q) OR icontains(body, $q)
                    ORDER BY updated DESC
                    """;
                command.Parameters.AddWithValue("$q", q);
            }

            var list = new List<NoteEntry>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new NoteEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime));
            }

            return list;
        }
    }

    public long Save(long? id, string title, string body)
    {
        var normalizedTitle = string.IsNullOrWhiteSpace(title) ? "Заметка" : title.Trim();
        var normalizedBody = body ?? "";
        var updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.Parameters.AddWithValue("$title", normalizedTitle);
            command.Parameters.AddWithValue("$body", normalizedBody);
            command.Parameters.AddWithValue("$updated", updated);
            if (id is null)
            {
                command.CommandText = "INSERT INTO notes (title, body, updated) VALUES ($title, $body, $updated) RETURNING id";
                return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
            }

            command.CommandText = "UPDATE notes SET title = $title, body = $body, updated = $updated WHERE id = $id";
            command.Parameters.AddWithValue("$id", id.Value);
            command.ExecuteNonQuery();
            return id.Value;
        }
    }

    public NoteEntry? Delete(long id)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "DELETE FROM notes WHERE id = $id RETURNING id, title, body, updated";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? new NoteEntry(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime)
                : null;
        }
    }
}
