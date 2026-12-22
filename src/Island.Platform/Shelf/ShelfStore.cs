using System.Text;
using Island.Platform.Storage;
using Microsoft.Data.Sqlite;

namespace Island.Platform.Shelf;

/// <summary>
/// Запись полки. <see cref="Owned"/> — файл создан самим островом (текст, картинка, ссылка) и лежит в его папке.
/// Признаки <see cref="IsFolder"/> и <see cref="Exists"/> вычисляются однократно, чтобы не дёргать диск на каждом обращении UI.
/// </summary>
public sealed record ShelfItem(long Id, string Path, string Name, bool Owned, DateTime Added)
{
    private bool? _isFolder;
    private bool? _exists;

    internal ShelfItem(long id, string path, string name, bool owned, DateTime added, bool isFolder, bool exists)
        : this(id, path, name, owned, added)
    {
        _isFolder = isFolder;
        _exists = exists;
    }

    public bool IsFolder
    {
        get
        {
            EnsureProbed();
            return _isFolder!.Value;
        }
    }

    public bool Exists
    {
        get
        {
            EnsureProbed();
            return _exists!.Value;
        }
    }

    /// <summary>Обновляет кэшированное состояние существования файла на диске.</summary>
    public bool CheckExistsNow()
    {
        (_isFolder, _exists) = Probe(Path);
        return _exists.Value;
    }

    private void EnsureProbed()
    {
        if (_exists is not null)
            return;
        (_isFolder, _exists) = Probe(Path);
    }

    internal static (bool IsFolder, bool Exists) Probe(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, false);

        try
        {
            if (Directory.Exists(path))
                return (true, true);
            return (false, File.Exists(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return (false, false);
        }
    }
}

/// <summary>
/// Полка: временное место для файлов. Обычный файл не копируется — запоминается только путь,
/// поэтому гигабайтное видео ложится на полку мгновенно. Текст, картинки и ссылки, брошенные
/// из браузера, сохраняются файлами в папку полки.
/// </summary>
public sealed class ShelfStore
{
    private const int MaxFileNameLength = 100;
    private const int MaxImageBytes = 32 * 1024 * 1024;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly IslandDatabase _database;
    private readonly string _folder;

    public ShelfStore(IslandDatabase database)
    {
        _database = database;
        _folder = database.Folder("shelf");
        AdoptLooseFiles();
    }

    public event Action? Changed;

    public IReadOnlyList<ShelfItem> List()
    {
        var raw = new List<(long Id, string Path, string Name, bool Owned, DateTime Added)>();
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "SELECT id, path, name, owned, added FROM shelf ORDER BY added DESC, id DESC";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                raw.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3) == 1,
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)).LocalDateTime));
            }
        }

        // Проверяем диск один раз при сборке списка и вне блокировки SQLite.
        var list = new List<ShelfItem>(raw.Count);
        foreach (var row in raw)
        {
            var (isFolder, exists) = ShelfItem.Probe(row.Path);
            list.Add(new ShelfItem(row.Id, row.Path, row.Name, row.Owned, row.Added, isFolder, exists));
        }

        return list;
    }

    /// <summary>Кладёт на полку файл или папку по ссылке. Повтор того же пути не создаёт дубль.</summary>
    public void AddPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            return;

        var inserted = false;
        lock (_database.SyncRoot)
        {
            using (var probe = _database.Connection.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM shelf WHERE path = $path COLLATE NOCASE";
                probe.Parameters.AddWithValue("$path", path);
                if (Convert.ToInt32(probe.ExecuteScalar() ?? 0) > 0)
                    return;
            }

            var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            InsertUnlocked(path, name.Length == 0 ? path : name, owned: false, tx: null);
            inserted = true;
        }

        if (inserted)
            Changed?.Invoke();
    }

    public void AddText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        var first = text.Trim().ReplaceLineEndings(" ");
        var name = Sanitize(first.Length > 40 ? first[..40] : first) + ".txt";
        var path = Unique(name);
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        lock (_database.SyncRoot)
            InsertUnlocked(path, name, owned: true, tx: null);
        Changed?.Invoke();
    }

    public void AddLink(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return;

        // Разрешаем строго http/https — file://, ms-msdt:, javascript: и прочие схемы отвергаются.
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return;

        var safeUri = uri.AbsoluteUri;
        if (safeUri.Contains('\r') || safeUri.Contains('\n'))
            return;

        var name = Sanitize(uri.Host + uri.AbsolutePath.TrimEnd('/').Replace('/', '-')) + ".url";
        var path = Unique(name);
        File.WriteAllText(path, $"[InternetShortcut]\r\nURL={safeUri}\r\n");
        lock (_database.SyncRoot)
            InsertUnlocked(path, name, owned: true, tx: null);
        Changed?.Invoke();
    }

    public void AddImage(byte[] png)
    {
        if (png.Length == 0 || png.Length > MaxImageBytes)
            return;

        var name = $"Картинка {DateTime.Now:dd.MM HH-mm-ss}.png";
        var path = Unique(name);
        File.WriteAllBytes(path, png);
        lock (_database.SyncRoot)
            InsertUnlocked(path, name, owned: true, tx: null);
        Changed?.Invoke();
    }

    public void Remove(ShelfItem item)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "DELETE FROM shelf WHERE id = $id";
            command.Parameters.AddWithValue("$id", item.Id);
            command.ExecuteNonQuery();
        }

        if (item.Owned)
            TryDeleteFile(item.Path);

        Changed?.Invoke();
    }

    public void Clear()
    {
        var ownedFiles = new List<string>();
        var deleted = 0;
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            using (var select = _database.Connection.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = "SELECT path FROM shelf WHERE owned = 1";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    ownedFiles.Add(reader.GetString(0));
            }

            using (var clear = _database.Connection.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM shelf";
                deleted = clear.ExecuteNonQuery();
            }

            tx.Commit();
        }

        foreach (var file in ownedFiles)
            TryDeleteFile(file);

        if (deleted > 0 || ownedFiles.Count > 0)
            Changed?.Invoke();
    }

    private void InsertUnlocked(string path, string name, bool owned, SqliteTransaction? tx)
    {
        using var command = _database.Connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO shelf (path, name, owned, added) VALUES ($path, $name, $owned, $added)";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$owned", owned ? 1 : 0);
        command.Parameters.AddWithValue("$added", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    /// <summary>Файлы, которые прототип копировал в папку полки, становятся записями базы.</summary>
    private void AdoptLooseFiles()
    {
        if (!Directory.Exists(_folder))
            return;

        string[] diskFiles;
        try
        {
            diskFiles = Directory.GetFiles(_folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (diskFiles.Length == 0)
            return;

        var linksToDelete = new List<string>();
        var addedAny = false;
        lock (_database.SyncRoot)
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var select = _database.Connection.CreateCommand())
            {
                select.CommandText = "SELECT path FROM shelf";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    known.Add(reader.GetString(0));
            }

            using var tx = _database.Connection.BeginTransaction();
            foreach (var path in diskFiles)
            {
                if (known.Contains(path))
                    continue;

                var file = System.IO.Path.GetFileName(path);
                if (file.EndsWith(".link", StringComparison.OrdinalIgnoreCase))
                {
                    // Прототип писал путь к большому файлу в «.link» — превращаем обратно в ссылку.
                    try
                    {
                        var target = File.ReadAllText(path).Trim();
                        if ((File.Exists(target) || Directory.Exists(target)) && known.Add(target))
                        {
                            InsertUnlocked(target, System.IO.Path.GetFileName(target), owned: false, tx);
                            addedAny = true;
                        }

                        linksToDelete.Add(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }

                    continue;
                }

                var split = file.IndexOf('_');
                var name = split == 32 ? file[(split + 1)..] : file;
                InsertUnlocked(path, name, owned: true, tx);
                known.Add(path);
                addedAny = true;
            }

            tx.Commit();
        }

        foreach (var link in linksToDelete)
            TryDeleteFile(link);

        if (addedAny)
            Changed?.Invoke();
    }

    private string Unique(string name)
    {
        var path = System.IO.Path.Combine(_folder, name);
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var extension = System.IO.Path.GetExtension(name);
        for (var i = 2; File.Exists(path); i++)
            path = System.IO.Path.Combine(_folder, $"{stem} ({i}){extension}");
        return path;
    }

    private static string Sanitize(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => c < 32 || invalid.Contains(c) ? ' ' : c).ToArray()).Trim(' ', '.');
        if (clean.Length > MaxFileNameLength)
            clean = clean[..MaxFileNameLength].TrimEnd(' ', '.');
        if (clean.Length == 0)
            return "Текст";

        // Зарезервированные имена устройств Windows (CON, PRN, AUX, NUL, COM1-9, LPT1-9) недопустимы как имя файла.
        var dot = clean.IndexOf('.');
        var stem = dot >= 0 ? clean[..dot] : clean;
        if (ReservedDeviceNames.Contains(stem))
            clean = "_" + clean;

        return clean;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
