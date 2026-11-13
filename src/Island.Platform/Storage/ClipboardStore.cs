using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

public sealed record ClipboardEntry(long Id, string Kind, string? Text, string? ImagePath, bool Pinned, DateTime Created);

/// <summary>
/// История буфера обмена. Повтор уже лежащей записи не плодит дубль, а поднимает её наверх.
/// Незакреплённые записи сверх лимита удаляются вместе с файлами картинок.
/// </summary>
public sealed class ClipboardStore
{
    private readonly IslandDatabase _database;
    private readonly string _images;

    public ClipboardStore(IslandDatabase database)
    {
        _database = database;
        _images = database.Folder("clipboard");
    }

    /// <summary>Сколько незакреплённых записей хранить.</summary>
    public int Limit { get; set; } = 300;

    public event Action? Changed;

    public void AddText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        // Очень длинный текст (мегабайты) в историю не кладём — он только раздует базу.
        if (text.Length > 200_000)
            text = text[..200_000];

        var hash = Hash(Encoding.UTF8.GetBytes(text));
        if (!Bump(hash))
            Insert("text", text, null, hash);
        Prune();
        Changed?.Invoke();
    }

    public void AddImage(byte[] png)
    {
        if (png.Length == 0)
            return;

        var hash = Hash(png);
        if (!Bump(hash))
        {
            var path = Path.Combine(_images, $"{Guid.NewGuid():N}.png");
            File.WriteAllBytes(path, png);
            Insert("image", null, path, hash);
        }

        Prune();
        Changed?.Invoke();
    }

    /// <param name="kind">text, image, pinned или null — всё подряд.</param>
    public IReadOnlyList<ClipboardEntry> Search(string? query, string? kind = null, int limit = 60)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, kind, text, image_path, pinned, created
            FROM clipboard
            WHERE icontains(text, $q)
              AND ($kind = '' OR ($kind = 'pinned' AND pinned = 1) OR kind = $kind)
            ORDER BY pinned DESC, created DESC, id DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$q", query?.Trim() ?? "");
        command.Parameters.AddWithValue("$kind", kind ?? "");
        command.Parameters.AddWithValue("$limit", limit);
        return Read(command);
    }

    public void SetPinned(long id, bool pinned)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "UPDATE clipboard SET pinned = $pinned WHERE id = $id";
        command.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        Changed?.Invoke();
    }

    public void Delete(long id)
    {
        DeleteWhere("id = $id", command => command.Parameters.AddWithValue("$id", id));
        Changed?.Invoke();
    }

    /// <summary>Удаляет всё, кроме закреплённого.</summary>
    public void Clear()
    {
        DeleteWhere("pinned = 0", _ => { });
        Changed?.Invoke();
    }

    public int Count()
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM clipboard";
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    private bool Bump(string hash)
    {
        using var command = _database.Connection.CreateCommand();
        // Повтор в ту же миллисекунду тоже должен оказаться наверху, поэтому время не меньше «последнее + 1».
        command.CommandText = "UPDATE clipboard SET created = MAX($created, (SELECT IFNULL(MAX(created), 0) + 1 FROM clipboard)) WHERE hash = $hash";
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$hash", hash);
        return command.ExecuteNonQuery() > 0;
    }

    private void Insert(string kind, string? text, string? imagePath, string hash)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO clipboard (kind, text, image_path, pinned, created, hash)
            VALUES ($kind, $text, $image, 0, $created, $hash)
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$text", (object?)text ?? DBNull.Value);
        command.Parameters.AddWithValue("$image", (object?)imagePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$hash", hash);
        command.ExecuteNonQuery();
    }

    private void Prune()
    {
        DeleteWhere(
            "pinned = 0 AND id NOT IN (SELECT id FROM clipboard WHERE pinned = 0 ORDER BY created DESC, id DESC LIMIT $limit)",
            command => command.Parameters.AddWithValue("$limit", Limit));
    }

    private void DeleteWhere(string where, Action<SqliteCommand> bind)
    {
        var files = new List<string>();
        using (var select = _database.Connection.CreateCommand())
        {
            select.CommandText = $"SELECT image_path FROM clipboard WHERE image_path IS NOT NULL AND {where}";
            bind(select);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                files.Add(reader.GetString(0));
        }

        using (var delete = _database.Connection.CreateCommand())
        {
            delete.CommandText = $"DELETE FROM clipboard WHERE {where}";
            bind(delete);
            delete.ExecuteNonQuery();
        }

        foreach (var file in files)
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (IOException)
            {
                // Файл занят просмотром — останется до следующей чистки.
            }
        }
    }

    private static List<ClipboardEntry> Read(SqliteCommand command)
    {
        var list = new List<ClipboardEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ClipboardEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4) == 1,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)).LocalDateTime));
        }

        return list;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
