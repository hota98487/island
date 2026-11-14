using Island.Core.Settings;
using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

/// <summary>
/// Локальная база: буфер, заметки, напоминания, чаты, полка, кэш текстов песен.
/// Файл — %AppData%\Island\island.db. Схема наращивается шагами по PRAGMA user_version,
/// поэтому база прототипа открывается без потери данных.
/// </summary>
public sealed class IslandDatabase : IDisposable
{
    private readonly SqliteConnection _connection;

    public IslandDatabase(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(AppPaths.Data, "island.db");
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connection = new SqliteConnection($"Data Source={Path}");
        _connection.Open();

        // LIKE в SQLite не различает регистр только у латиницы, поэтому «привет» не нашёл бы «Привет».
        _connection.CreateFunction<string?, string?, bool>(
            "icontains",
            (text, part) => string.IsNullOrEmpty(part) || (text is not null && text.Contains(part, StringComparison.CurrentCultureIgnoreCase)));
        Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;");
        Migrate();
    }

    public string Path { get; }

    public SqliteConnection Connection => _connection;

    /// <summary>Папка рядом с базой для файлов: картинки буфера, вложения чата, обложки.</summary>
    public string Folder(string name)
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    public void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose() => _connection.Dispose();

    private void Migrate()
    {
        // Шаг 0 — схема прототипа.
        Execute(
            """
            CREATE TABLE IF NOT EXISTS clipboard (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              kind TEXT NOT NULL,
              text TEXT,
              image_path TEXT,
              pinned INTEGER NOT NULL DEFAULT 0,
              created INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS notes (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              title TEXT NOT NULL,
              body TEXT NOT NULL,
              updated INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS reminders (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              text TEXT NOT NULL,
              due INTEGER NOT NULL,
              fired INTEGER NOT NULL DEFAULT 0
            );
            """);

        var version = Version();
        if (version < 1)
        {
            AddColumn("clipboard", "hash", "TEXT");
            AddColumn("reminders", "created", "INTEGER NOT NULL DEFAULT 0");
            Execute(
                """
                CREATE TABLE IF NOT EXISTS kv (
                  key TEXT PRIMARY KEY,
                  value TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS lyrics (
                  key TEXT PRIMARY KEY,
                  synced TEXT,
                  plain TEXT,
                  instrumental INTEGER NOT NULL DEFAULT 0,
                  found INTEGER NOT NULL DEFAULT 0,
                  fetched INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS shelf (
                  id INTEGER PRIMARY KEY AUTOINCREMENT,
                  path TEXT NOT NULL,
                  name TEXT NOT NULL,
                  owned INTEGER NOT NULL DEFAULT 0,
                  added INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS clipboard_hash ON clipboard (hash);
                PRAGMA user_version = 1;
                """);
        }

        if (version < 2)
        {
            // Шаг 2 — шаблоны текста.
            Execute(
                """
                CREATE TABLE IF NOT EXISTS snippets (
                  id INTEGER PRIMARY KEY AUTOINCREMENT,
                  title TEXT NOT NULL,
                  body TEXT NOT NULL,
                  uses INTEGER NOT NULL DEFAULT 0,
                  updated INTEGER NOT NULL
                );
                PRAGMA user_version = 2;
                """);
        }
    }

    private int Version()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    private void AddColumn(string table, string column, string definition)
    {
        using var probe = _connection.CreateCommand();
        probe.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (Convert.ToInt32(probe.ExecuteScalar() ?? 0) > 0)
            return;
        Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }
}

/// <summary>Мелкие значения «ключ — строка»: дата первого запуска, последняя погода, отметки обновлений.</summary>
public sealed class KeyValueStore
{
    private readonly IslandDatabase _database;

    public KeyValueStore(IslandDatabase database) => _database = database;

    public string? Get(string key)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "SELECT value FROM kv WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public void Set(string key, string value)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "INSERT INTO kv (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    public void Remove(string key)
    {
        using var command = _database.Connection.CreateCommand();
        command.CommandText = "DELETE FROM kv WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }
}
