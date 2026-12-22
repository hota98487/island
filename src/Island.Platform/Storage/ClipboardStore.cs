using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

public sealed record ClipboardEntry(long Id, string Kind, string? Text, string? ImagePath, bool Pinned, DateTime Created);

/// <summary>
/// История буфера обмена. Повтор уже лежащей записи не плодит дубль, а поднимает её наверх.
/// Незакреплённые записи сверх лимита удаляются вместе с файлами картинок.
/// Текст по умолчанию шифруется в базе через Windows DPAPI.
/// </summary>
public sealed class ClipboardStore
{
    public const int MaxTextLength = 200_000;
    public const int MaxImageBytes = 16 * 1024 * 1024;

    private readonly IslandDatabase _database;
    private readonly string _images;

    public ClipboardStore(IslandDatabase database)
    {
        _database = database;
        _images = database.Folder("clipboard");
        try
        {
            SweepOrphanImages();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
        }
    }

    /// <summary>Сколько незакреплённых записей хранить.</summary>
    public int Limit { get; set; } = 300;

    /// <summary>Шифровать текстовые записи на диске через DPAPI текущего пользователя.</summary>
    public bool EncryptAtRest { get; set; } = true;

    public event Action? Changed;

    public void AddText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        // Очень длинный текст (мегабайты) в историю не кладём — он только раздует базу.
        if (text.Length > MaxTextLength)
            text = text[..MaxTextLength];

        var hash = Hash(Encoding.UTF8.GetBytes(text));
        var stored = EncryptAtRest ? DpapiProtector.Protect(text) : text;

        List<string> toDelete;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            if (!Bump(hash, tx))
                Insert("text", stored, null, hash, tx);
            toDelete = PruneUnlocked(tx);
            tx.Commit();
        }

        DeleteFilesQuiet(toDelete);
        Changed?.Invoke();
    }

    public void AddImage(byte[] png)
    {
        if (png.Length == 0 || png.Length > MaxImageBytes)
            return;

        var hash = Hash(png);
        List<string> toDelete;
        string? writtenFile = null;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            try
            {
                if (!Bump(hash, tx))
                {
                    writtenFile = Path.Combine(_images, $"{Guid.NewGuid():N}.png");
                    File.WriteAllBytes(writtenFile, png);
                    Insert("image", null, writtenFile, hash, tx);
                }

                toDelete = PruneUnlocked(tx);
                tx.Commit();
            }
            catch
            {
                if (writtenFile is not null)
                    TryDeleteFile(writtenFile);
                throw;
            }
        }

        DeleteFilesQuiet(toDelete);
        Changed?.Invoke();
    }

    /// <param name="kind">text, image, pinned или null — всё подряд.</param>
    public IReadOnlyList<ClipboardEntry> Search(string? query, string? kind = null, int limit = 60)
    {
        var q = query?.Trim() ?? "";
        var k = kind ?? "";
        if (limit <= 0)
            return [];

        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            if (q.Length == 0)
            {
                command.CommandText =
                    """
                    SELECT id, kind, text, image_path, pinned, created
                    FROM clipboard
                    WHERE ($kind = '' OR ($kind = 'pinned' AND pinned = 1) OR kind = $kind)
                    ORDER BY pinned DESC, created DESC, id DESC
                    LIMIT $limit
                    """;
                command.Parameters.AddWithValue("$kind", k);
                command.Parameters.AddWithValue("$limit", limit);
                return Read(command, filter: null, maxCount: limit);
            }

            // Текст в базе зашифрован DPAPI, поэтому ищем после расшифровки в памяти по ограниченному окну.
            var scanLimit = Math.Max(limit, Math.Max(Limit, 500) + 200);
            command.CommandText =
                """
                SELECT id, kind, text, image_path, pinned, created
                FROM clipboard
                WHERE text IS NOT NULL
                  AND ($kind = '' OR ($kind = 'pinned' AND pinned = 1) OR kind = $kind)
                ORDER BY pinned DESC, created DESC, id DESC
                LIMIT $scan
                """;
            command.Parameters.AddWithValue("$kind", k);
            command.Parameters.AddWithValue("$scan", scanLimit);
            return Read(command, filter: q, maxCount: limit);
        }
    }

    public void SetPinned(long id, bool pinned)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "UPDATE clipboard SET pinned = $pinned WHERE id = $id";
            command.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        Changed?.Invoke();
    }

    public void Delete(long id)
    {
        List<string> toDelete;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            (_, toDelete) = DeleteWhereUnlocked("id = $id", command => command.Parameters.AddWithValue("$id", id), tx);
            tx.Commit();
        }

        DeleteFilesQuiet(toDelete);
        Changed?.Invoke();
    }

    /// <summary>Удаляет всё, кроме закреплённого.</summary>
    public void Clear()
    {
        List<string> toDelete;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            (_, toDelete) = DeleteWhereUnlocked("pinned = 0", _ => { }, tx);
            tx.Commit();
        }

        DeleteFilesQuiet(toDelete);
        Changed?.Invoke();
    }

    /// <summary>Урезает незакреплённые записи до <see cref="Limit"/> и удаляет их файлы.</summary>
    public void Prune()
    {
        List<string> toDelete;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            toDelete = PruneUnlocked(tx);
            tx.Commit();
        }

        DeleteFilesQuiet(toDelete);
    }

    /// <summary>Удаляет незакреплённые записи старше <paramref name="ttlDays"/> дней.</summary>
    public int PruneExpired(int ttlDays)
    {
        if (ttlDays <= 0)
            return 0;

        var cutoff = DateTimeOffset.UtcNow.AddDays(-ttlDays).ToUnixTimeMilliseconds();
        int removed;
        List<string> toDelete;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            (removed, toDelete) = DeleteWhereUnlocked(
                "pinned = 0 AND created < $cutoff",
                command => command.Parameters.AddWithValue("$cutoff", cutoff),
                tx);
            tx.Commit();
        }

        DeleteFilesQuiet(toDelete);
        if (removed > 0)
            Changed?.Invoke();
        return removed;
    }

    /// <summary>Удаляет осиротевшие PNG-файлы в папке clipboard, на которые больше нет ссылок в базе.</summary>
    public int SweepOrphanImages()
    {
        if (!Directory.Exists(_images))
            return 0;

        // Список файлов снимаем ДО блокировки базы: любой файл из этого снимка, которого нет в базе
        // после захвата блокировки, гарантированно не принадлежит текущей операции вставки.
        string[] files;
        try
        {
            files = Directory.GetFiles(_images, "*.png");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        if (files.Length == 0)
            return 0;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "SELECT image_path FROM clipboard WHERE image_path IS NOT NULL";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    known.Add(reader.GetString(0));
            }
        }

        var removed = 0;
        foreach (var file in files)
        {
            if (known.Contains(file))
                continue;

            if (TryDeleteFile(file))
                removed++;
        }

        return removed;
    }

    public int Count()
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM clipboard";
            return Convert.ToInt32(command.ExecuteScalar() ?? 0);
        }
    }

    private bool Bump(string hash, SqliteTransaction tx)
    {
        using var command = _database.Connection.CreateCommand();
        command.Transaction = tx;
        // Повтор в ту же миллисекунду тоже должен оказаться наверху, поэтому время не меньше «последнее + 1».
        command.CommandText = "UPDATE clipboard SET created = MAX($created, (SELECT IFNULL(MAX(created), 0) + 1 FROM clipboard)) WHERE hash = $hash";
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$hash", hash);
        return command.ExecuteNonQuery() > 0;
    }

    private void Insert(string kind, string? text, string? imagePath, string hash, SqliteTransaction tx)
    {
        using var command = _database.Connection.CreateCommand();
        command.Transaction = tx;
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

    private List<string> PruneUnlocked(SqliteTransaction tx)
    {
        var limit = Math.Max(0, Limit);
        var (_, files) = DeleteWhereUnlocked(
            "pinned = 0 AND id NOT IN (SELECT id FROM clipboard WHERE pinned = 0 ORDER BY created DESC, id DESC LIMIT $limit)",
            command => command.Parameters.AddWithValue("$limit", limit),
            tx);
        return files;
    }

    private (int Removed, List<string> Files) DeleteWhereUnlocked(string where, Action<SqliteCommand> bind, SqliteTransaction tx)
    {
        var files = new List<string>();
        using (var select = _database.Connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = $"SELECT image_path FROM clipboard WHERE image_path IS NOT NULL AND {where}";
            bind(select);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    files.Add(reader.GetString(0));
            }
        }

        int removed;
        using (var delete = _database.Connection.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = $"DELETE FROM clipboard WHERE {where}";
            bind(delete);
            removed = delete.ExecuteNonQuery();
        }

        return (removed, files);
    }

    private static void DeleteFilesQuiet(List<string> files)
    {
        foreach (var file in files)
            TryDeleteFile(file);
    }

    private static bool TryDeleteFile(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                File.Delete(file);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл занят просмотром — подберёт SweepOrphanImages при следующей чистке.
        }

        return false;
    }

    private static List<ClipboardEntry> Read(SqliteCommand command, string? filter, int maxCount)
    {
        var list = new List<ClipboardEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var rawText = reader.IsDBNull(2) ? null : reader.GetString(2);
            var text = rawText is null ? null : DpapiProtector.Unprotect(rawText);
            if (filter is not null && (text is null || text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
                continue;

            list.Add(new ClipboardEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                text,
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4) == 1,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)).LocalDateTime));

            if (list.Count >= maxCount)
                break;
        }

        return list;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
