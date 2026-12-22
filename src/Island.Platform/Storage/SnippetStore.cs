using System.Globalization;

namespace Island.Platform.Storage;

public sealed record SnippetEntry(long Id, string Title, string Body, int Uses, DateTime Updated);

/// <summary>
/// Шаблоны текста: подпись, почта, адрес, частые ответы. Вставляются в активное окно одним щелчком.
/// Часто используемые поднимаются наверх списка.
/// </summary>
public sealed class SnippetStore
{
    private readonly IslandDatabase _database;

    public SnippetStore(IslandDatabase database) => _database = database;

    public event Action? Changed;

    public IReadOnlyList<SnippetEntry> List(string? query = null, int limit = 200)
    {
        var q = query?.Trim() ?? "";
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            if (q.Length == 0)
            {
                command.CommandText =
                    """
                    SELECT id, title, body, uses, updated FROM snippets
                    ORDER BY uses DESC, updated DESC
                    LIMIT $limit
                    """;
            }
            else
            {
                command.CommandText =
                    """
                    SELECT id, title, body, uses, updated FROM snippets
                    WHERE icontains(title, $q) OR icontains(body, $q)
                    ORDER BY uses DESC, updated DESC
                    LIMIT $limit
                    """;
                command.Parameters.AddWithValue("$q", q);
            }

            command.Parameters.AddWithValue("$limit", limit);
            var list = new List<SnippetEntry>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SnippetEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)).LocalDateTime));
            }

            return list;
        }
    }

    public long Save(long? id, string title, string body)
    {
        var text = body ?? "";
        var name = string.IsNullOrWhiteSpace(title) ? DefaultTitle(text) : title.Trim();
        var updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long result;

        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.Parameters.AddWithValue("$title", name);
            command.Parameters.AddWithValue("$body", text);
            command.Parameters.AddWithValue("$updated", updated);
            if (id is null)
            {
                command.CommandText = "INSERT INTO snippets (title, body, uses, updated) VALUES ($title, $body, 0, $updated) RETURNING id";
                result = Convert.ToInt64(command.ExecuteScalar() ?? 0L);
            }
            else
            {
                command.CommandText = "UPDATE snippets SET title = $title, body = $body, updated = $updated WHERE id = $id";
                command.Parameters.AddWithValue("$id", id.Value);
                command.ExecuteNonQuery();
                result = id.Value;
            }
        }

        Changed?.Invoke();
        return result;
    }

    public void Delete(long id)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "DELETE FROM snippets WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        Changed?.Invoke();
    }

    /// <summary>Шаблон вставили: он поднимается в списке.</summary>
    public void MarkUsed(long id)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "UPDATE snippets SET uses = uses + 1 WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Подстановки в тексте шаблона: {дата}, {время}, {буфер} (и то же по-английски:
    /// {date}, {time}, {clipboard}).
    /// </summary>
    public static string Expand(string body, string? clipboard, DateTime now)
    {
        var russian = CultureInfo.GetCultureInfo("ru-RU");
        return body
            .Replace("{дата}", now.ToString("d MMMM yyyy", russian), StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", now.ToString("d MMMM yyyy", russian), StringComparison.OrdinalIgnoreCase)
            .Replace("{время}", now.ToString("HH:mm", russian), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", now.ToString("HH:mm", russian), StringComparison.OrdinalIgnoreCase)
            .Replace("{буфер}", clipboard ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{clipboard}", clipboard ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private static string DefaultTitle(string body)
    {
        var first = body.Trim().ReplaceLineEndings("\n").Split('\n')[0].Trim();
        if (first.Length == 0)
            return "Шаблон";
        return first.Length > 40 ? first[..40] + "…" : first;
    }
}
