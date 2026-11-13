using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

public sealed record NoteEntry(long Id, string Title, string Body, DateTime Updated);

public sealed class NoteStore
{
    private readonly IslandDatabase _database;

    public NoteStore(IslandDatabase database) => _database = database;

    public IReadOnlyList<NoteEntry> List(string? query = null)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, title, body, updated FROM notes
            WHERE icontains(title, $q) OR icontains(body, $q)
            ORDER BY updated DESC
            """;
        command.Parameters.AddWithValue("$q", query?.Trim() ?? "");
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

    public long Save(long? id, string title, string body)
    {
        using var command = _database.Connection.CreateCommand();
        command.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(title) ? "Заметка" : title.Trim());
        command.Parameters.AddWithValue("$body", body ?? "");
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (id is null)
        {
            command.CommandText = "INSERT INTO notes (title, body, updated) VALUES ($title, $body, $updated)";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT last_insert_rowid()";
            command.Parameters.Clear();
            return (long)(command.ExecuteScalar() ?? 0L);
        }

        command.CommandText = "UPDATE notes SET title = $title, body = $body, updated = $updated WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.Value);
        command.ExecuteNonQuery();
        return id.Value;
    }

    public void Delete(long id)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "DELETE FROM notes WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}
