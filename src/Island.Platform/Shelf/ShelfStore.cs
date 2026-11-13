using System.Text;
using Island.Platform.Storage;

namespace Island.Platform.Shelf;

/// <summary>Запись полки. <see cref="Owned"/> — файл создан самим островом (текст, картинка, ссылка) и лежит в его папке.</summary>
public sealed record ShelfItem(long Id, string Path, string Name, bool Owned, DateTime Added)
{
    public bool IsFolder => Directory.Exists(Path);

    public bool Exists => File.Exists(Path) || Directory.Exists(Path);
}

/// <summary>
/// Полка: временное место для файлов. Обычный файл не копируется — запоминается только путь,
/// поэтому гигабайтное видео ложится на полку мгновенно. Текст, картинки и ссылки, брошенные
/// из браузера, сохраняются файлами в папку полки.
/// </summary>
public sealed class ShelfStore
{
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
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "SELECT id, path, name, owned, added FROM shelf ORDER BY added DESC, id DESC";
        var list = new List<ShelfItem>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ShelfItem(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3) == 1,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)).LocalDateTime));
        }

        return list;
    }

    /// <summary>Кладёт на полку файл или папку по ссылке. Повтор того же пути не создаёт дубль.</summary>
    public void AddPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return;

        using (var probe = _database.Connection.CreateCommand())
        {
            probe.CommandText = "SELECT COUNT(*) FROM shelf WHERE path = $path COLLATE NOCASE";
            probe.Parameters.AddWithValue("$path", path);
            if (Convert.ToInt32(probe.ExecuteScalar() ?? 0) > 0)
                return;
        }

        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        Insert(path, name.Length == 0 ? path : name, owned: false);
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
        Insert(path, name, owned: true);
        Changed?.Invoke();
    }

    public void AddLink(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return;

        var name = Sanitize(uri.Host + uri.AbsolutePath.TrimEnd('/').Replace('/', '-')) + ".url";
        var path = Unique(name);
        File.WriteAllText(path, $"[InternetShortcut]\r\nURL={uri.AbsoluteUri}\r\n");
        Insert(path, name, owned: true);
        Changed?.Invoke();
    }

    public void AddImage(byte[] png)
    {
        if (png.Length == 0)
            return;

        var name = $"Картинка {DateTime.Now:dd.MM HH-mm-ss}.png";
        var path = Unique(name);
        File.WriteAllBytes(path, png);
        Insert(path, name, owned: true);
        Changed?.Invoke();
    }

    public void Remove(ShelfItem item)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "DELETE FROM shelf WHERE id = $id";
        command.Parameters.AddWithValue("$id", item.Id);
        command.ExecuteNonQuery();

        if (item.Owned)
        {
            try
            {
                if (File.Exists(item.Path))
                    File.Delete(item.Path);
            }
            catch (IOException)
            {
            }
        }

        Changed?.Invoke();
    }

    public void Clear()
    {
        foreach (var item in List())
            Remove(item);
    }

    private void Insert(string path, string name, bool owned)
    {
        using var command = _database.Connection.CreateCommand();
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
        var known = List().Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(_folder))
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
                    if (File.Exists(target) || Directory.Exists(target))
                        Insert(target, System.IO.Path.GetFileName(target), owned: false);
                    File.Delete(path);
                }
                catch (IOException)
                {
                }

                continue;
            }

            var split = file.IndexOf('_');
            var name = split == 32 ? file[(split + 1)..] : file;
            Insert(path, name, owned: true);
        }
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
        var clean = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim(' ', '.');
        return clean.Length == 0 ? "Текст" : clean;
    }
}
