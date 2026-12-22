using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
    private bool _disposed;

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

        Execute(
            """
            PRAGMA busy_timeout = 5000;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA auto_vacuum = INCREMENTAL;
            PRAGMA secure_delete = ON;
            """);
        Migrate();
    }

    public string Path { get; }

    public SqliteConnection Connection => _connection;

    /// <summary>Объект синхронизации для потокобезопасного доступа к общему <see cref="Connection"/>.</summary>
    public object SyncRoot { get; } = new();

    public T WithLock<T>(Func<SqliteConnection, T> action)
    {
        lock (SyncRoot)
            return action(_connection);
    }

    public void WithLock(Action<SqliteConnection> action)
    {
        lock (SyncRoot)
            action(_connection);
    }

    /// <summary>Папка рядом с базой для файлов: картинки буфера, вложения чата, обложки.</summary>
    public string Folder(string name)
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    public void Execute(string sql)
    {
        lock (SyncRoot)
            ExecuteUnlocked(sql);
    }

    public void Dispose()
    {
        lock (SyncRoot)
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                ExecuteUnlocked("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;");
            }
            catch (Exception ex) when (ex is SqliteException or ObjectDisposedException or InvalidOperationException)
            {
            }

            _connection.Dispose();
        }
    }

    private void ExecuteUnlocked(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Migrate()
    {
        lock (SyncRoot)
        {
            // Шаг 0 — схема прототипа.
            ExecuteUnlocked(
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
                ExecuteUnlocked(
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
                ExecuteUnlocked(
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

            if (version < 3)
            {
                // Шаг 3 — индексы для сортировки и поиска без полного сканирования таблиц.
                ExecuteUnlocked(
                    """
                    CREATE INDEX IF NOT EXISTS clipboard_order ON clipboard(pinned DESC, created DESC, id DESC);
                    CREATE INDEX IF NOT EXISTS notes_updated ON notes(updated DESC);
                    CREATE INDEX IF NOT EXISTS snippets_order ON snippets(uses DESC, updated DESC);
                    CREATE INDEX IF NOT EXISTS reminders_pending ON reminders(fired, due) WHERE fired = 0;
                    CREATE INDEX IF NOT EXISTS shelf_path ON shelf(path COLLATE NOCASE);
                    CREATE INDEX IF NOT EXISTS shelf_order ON shelf(added DESC, id DESC);
                    PRAGMA user_version = 3;
                    """);
            }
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
        ExecuteUnlocked($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }
}

/// <summary>Мелкие значения «ключ — строка»: дата первого запуска, последняя погода, отметки обновлений.</summary>
public sealed class KeyValueStore
{
    private readonly IslandDatabase _database;

    public KeyValueStore(IslandDatabase database) => _database = database;

    public string? Get(string key)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "SELECT value FROM kv WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    public void Set(string key, string value)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "INSERT INTO kv (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            command.ExecuteNonQuery();
        }
    }

    public void Remove(string key)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "DELETE FROM kv WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            command.ExecuteNonQuery();
        }
    }
}

/// <summary>
/// Шифрование строк средствами Windows DPAPI (ключ привязан к текущему пользователю Windows).
/// Зашифрованные значения помечаются префиксом «dpapi:»; старые открытые строки читаются прозрачно.
/// </summary>
internal static class DpapiProtector
{
    private const string Prefix = "dpapi:";
    private const uint CryptProtectUiForbidden = 0x1;

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return plaintext;

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var output = default(DataBlob);
        try
        {
            var input = new DataBlob { Size = bytes.Length, Data = handle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                return plaintext;

            if (output.Data == IntPtr.Zero || output.Size <= 0)
                return plaintext;

            var cipher = new byte[output.Size];
            Marshal.Copy(output.Data, cipher, 0, output.Size);
            return Prefix + Convert.ToBase64String(cipher);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            handle.Free();
            if (output.Data != IntPtr.Zero)
                LocalFree(output.Data);
        }
    }

    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal))
            return stored;

        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(stored[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return "";
        }

        if (cipher.Length == 0)
            return "";

        var handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        var output = default(DataBlob);
        try
        {
            var input = new DataBlob { Size = cipher.Length, Data = handle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                return "";

            if (output.Data == IntPtr.Zero || output.Size <= 0)
                return "";

            var plain = new byte[output.Size];
            Marshal.Copy(output.Data, plain, 0, output.Size);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return "";
        }
        finally
        {
            handle.Free();
            if (output.Data != IntPtr.Zero)
                LocalFree(output.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? dataDescr,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr dataDescr,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
