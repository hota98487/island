using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Island.Core.Settings;
using Microsoft.Data.Sqlite;

namespace Island.Platform.Storage;

/// <summary>Перенос настроек панели и пользовательских записей с проверкой размера и содержимого архива.</summary>
public static class ProfileArchive
{
    private const string Pending = "profile.pendingPanel";
    private const int MaxJsonBytes = 16 * 1024 * 1024;
    private const int MaxPngBytes = 16 * 1024 * 1024;

    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly string[] UnsafePinnedExtensions =
    [
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".hta", ".scr", ".pif", ".com", ".reg", ".msi"
    ];

    private sealed record Panel(Dictionary<string, string> Hotkeys, List<string> HomeTools, List<string> QuickStrip,
        List<PinnedApp> PinnedApps, bool HomeShowTools, bool HomeShowStrip, bool HomeShowLyrics,
        string Theme, string Position, string PillSize, string CharacterId, string PillColor, string PanelColor,
        string LightPillColor, string LightPanelColor, string AccentColor, bool LiquidWave, bool BeatPulse, double BeatStrength);
    private sealed record Header(int Version, Panel Panel);
    private sealed record Note(string Title, string Body, long Updated);
    private sealed record Snippet(string Title, string Body, int Uses, long Updated);
    private sealed record Clip(string Kind, string? Text, bool Pinned, long Created);

    public static void Export(string path, string databasePath, IslandSettings s, bool clipboard)
    {
        var panel = new Panel(s.Hotkeys, s.HomeTools, s.QuickStrip, SanitizePinnedApps(s.PinnedApps), s.HomeShowTools, s.HomeShowStrip,
            s.HomeShowLyrics, s.Theme, s.Position, s.PillSize, s.CharacterId, s.PillColor, s.PanelColor,
            s.LightPillColor, s.LightPanelColor, s.AccentColor, s.LiquidWave, s.BeatPulse, s.BeatStrength);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var db = new IslandDatabase(databasePath))
            using (var snapshot = db.Connection.BeginTransaction(deferred: true))
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                Write(zip, "profile.json", new Header(1, panel));
                using var query = db.Connection.CreateCommand();
                query.Transaction = snapshot;
                query.CommandText = "SELECT id, title, body, updated FROM notes";
                using (var rows = query.ExecuteReader())
                    while (rows.Read())
                        Write(zip, $"notes/{rows.GetInt64(0)}.json", new Note(rows.GetString(1), rows.GetString(2), rows.GetInt64(3)));
                query.CommandText = "SELECT id, title, body, uses, updated FROM snippets";
                using (var rows = query.ExecuteReader())
                    while (rows.Read())
                        Write(zip, $"snippets/{rows.GetInt64(0)}.json", new Snippet(rows.GetString(1), rows.GetString(2), rows.GetInt32(3), rows.GetInt64(4)));
                if (clipboard)
                {
                    query.CommandText = "SELECT id, kind, text, image_path, pinned, created FROM clipboard";
                    using var rows = query.ExecuteReader();
                    while (rows.Read())
                    {
                        var stem = $"clipboard/{rows.GetInt64(0)}";
                        var kind = rows.GetString(1);
                        if (kind == "image")
                        {
                            if (rows.IsDBNull(3))
                                continue;
                            var imagePath = rows.GetString(3);
                            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                                continue;

                            try
                            {
                                zip.CreateEntryFromFile(imagePath, stem + ".png", CompressionLevel.NoCompression);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // Файл картинки недоступен или удалён — пропускаем запись без обрыва экспорта.
                                continue;
                            }

                            Write(zip, stem + ".json", new Clip(kind, null, rows.GetBoolean(4), rows.GetInt64(5)));
                        }
                        else
                        {
                            var rawText = rows.IsDBNull(2) ? null : rows.GetString(2);
                            var plainText = rawText is null ? null : DpapiProtector.Unprotect(rawText);
                            Write(zip, stem + ".json", new Clip(kind, plainText, rows.GetBoolean(4), rows.GetInt64(5)));
                        }
                    }
                }
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    public static void Import(string path, string databasePath, bool clipboard)
    {
        using var zip = ZipFile.OpenRead(path);
        var header = Read<Header>(zip.GetEntry("profile.json"));
        if (header.Version != 1 || header.Panel is not { Hotkeys: not null, HomeTools: not null, QuickStrip: not null, PinnedApps: not null })
            throw new InvalidDataException("Неизвестный формат профиля.");

        var sanitizedPanel = header.Panel with { PinnedApps = SanitizePinnedApps(header.Panel.PinnedApps) };

        using var db = new IslandDatabase(databasePath);
        var createdFiles = new List<string>();
        lock (db.SyncRoot)
        {
            using var transaction = db.Connection.BeginTransaction();
            using var command = db.Connection.CreateCommand();
            command.Transaction = transaction;
            try
            {
                foreach (var entry in zip.Entries)
                {
                    if (!entry.Name.EndsWith(".json", StringComparison.Ordinal))
                        continue;
                    if (entry.FullName.StartsWith("notes/", StringComparison.Ordinal))
                    {
                        var note = Read<Note>(entry);
                        Run(command, """
                            INSERT INTO notes(title,body,updated) SELECT $title,$body,$time
                            WHERE NOT EXISTS(SELECT 1 FROM notes WHERE title=$title AND body=$body)
                            """, ("$title", note.Title), ("$body", note.Body), ("$time", note.Updated));
                    }
                    else if (entry.FullName.StartsWith("snippets/", StringComparison.Ordinal))
                    {
                        var snippet = Read<Snippet>(entry);
                        Run(command, """
                            INSERT INTO snippets(title,body,uses,updated) SELECT $title,$body,$uses,$time
                            WHERE NOT EXISTS(SELECT 1 FROM snippets WHERE title=$title AND body=$body)
                            """, ("$title", snippet.Title), ("$body", snippet.Body), ("$uses", snippet.Uses), ("$time", snippet.Updated));
                    }
                    else if (clipboard && entry.FullName.StartsWith("clipboard/", StringComparison.Ordinal))
                    {
                        ImportClip(zip, db, command, entry, createdFiles);
                    }
                }

                // Если запись settings.json прервётся, завершим применение при следующем запуске.
                Run(command, "INSERT OR REPLACE INTO kv(key,value) VALUES($key,$value)",
                    ("$key", Pending), ("$value", JsonSerializer.Serialize(sanitizedPanel)));
                transaction.Commit();
            }
            catch
            {
                foreach (var file in createdFiles)
                    TryDeleteFile(file);
                throw;
            }
        }

        if (clipboard)
            new ClipboardStore(db).Prune();
    }

    public static void ApplyPending(IslandDatabase db, SettingsStore settings)
    {
        var values = new KeyValueStore(db);
        if (values.Get(Pending) is not { } json)
            return;

        Panel? p;
        try
        {
            p = JsonSerializer.Deserialize<Panel>(json);
        }
        catch (JsonException)
        {
            // Битый отложенный профиль удаляем, чтобы он не ронял каждый следующий запуск.
            values.Remove(Pending);
            return;
        }

        if (p is not { Hotkeys: not null, HomeTools: not null, QuickStrip: not null, PinnedApps: not null })
        {
            values.Remove(Pending);
            return;
        }

        var s = settings.Current;
        s.Hotkeys = p.Hotkeys;
        s.HomeTools = p.HomeTools;
        s.QuickStrip = p.QuickStrip;
        s.PinnedApps = SanitizePinnedApps(p.PinnedApps);
        s.HomeShowTools = p.HomeShowTools;
        s.HomeShowStrip = p.HomeShowStrip;
        s.HomeShowLyrics = p.HomeShowLyrics;
        s.Theme = p.Theme;
        s.Position = p.Position;
        s.PillSize = p.PillSize;
        s.CharacterId = p.CharacterId;
        s.PillColor = p.PillColor;
        s.PanelColor = p.PanelColor;
        s.LightPillColor = p.LightPillColor;
        s.LightPanelColor = p.LightPanelColor;
        s.AccentColor = p.AccentColor;
        s.LiquidWave = p.LiquidWave;
        s.BeatPulse = p.BeatPulse;
        s.BeatStrength = p.BeatStrength;
        settings.SaveImported();
        values.Remove(Pending);
    }

    private static void ImportClip(ZipArchive zip, IslandDatabase db, SqliteCommand command, ZipArchiveEntry entry, List<string> created)
    {
        var clip = Read<Clip>(entry);
        string? storedText = null;
        string? image = null;
        string hash;
        if (clip.Kind == "image")
        {
            var png = zip.GetEntry(entry.FullName[..^5] + ".png") ?? throw new InvalidDataException("В архиве отсутствует изображение буфера.");
            var bytes = ReadBoundedBytes(png, MaxPngBytes);
            if (bytes.Length < PngMagic.Length || !bytes.AsSpan(0, PngMagic.Length).SequenceEqual(PngMagic))
                throw new InvalidDataException("Файл буфера в архиве не является PNG-изображением.");

            hash = Convert.ToHexString(SHA256.HashData(bytes));
            image = Path.Combine(db.Folder("clipboard"), Guid.NewGuid().ToString("N") + ".png");
            created.Add(image);
            File.WriteAllBytes(image, bytes);
        }
        else if (clip.Kind == "text" && clip.Text is not null)
        {
            var text = clip.Text.Length > ClipboardStore.MaxTextLength ? clip.Text[..ClipboardStore.MaxTextLength] : clip.Text;
            hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            storedText = DpapiProtector.Protect(text);
        }
        else
        {
            throw new InvalidDataException("Неизвестная запись буфера.");
        }

        var added = Run(command, """
            INSERT INTO clipboard(kind,text,image_path,pinned,created,hash) SELECT $kind,$text,$image,$pin,$time,$hash
            WHERE NOT EXISTS(SELECT 1 FROM clipboard WHERE hash=$hash AND kind=$kind)
            """, ("$kind", clip.Kind), ("$text", storedText), ("$image", image), ("$pin", clip.Pinned), ("$time", clip.Created), ("$hash", hash));
        if (added != 0)
            return;

        if (image is not null)
            TryDeleteFile(image);
        if (clip.Pinned)
            Run(command, "UPDATE clipboard SET pinned=1 WHERE hash=$hash AND kind=$kind", ("$hash", hash), ("$kind", clip.Kind));
    }

    private static List<PinnedApp> SanitizePinnedApps(List<PinnedApp>? apps)
    {
        var result = new List<PinnedApp>();
        if (apps is null)
            return result;

        foreach (var app in apps)
        {
            if (app is null || !IsSafeShellId(app.ShellId))
                continue;

            result.Add(new PinnedApp
            {
                Name = (app.Name ?? "").Trim(),
                ShellId = app.ShellId.Trim(),
                InAppsFolder = app.InAppsFolder
            });
            if (result.Count >= IslandSettings.MaxPinnedApps)
                break;
        }

        return result;
    }

    private static bool IsSafeShellId(string? shellId)
    {
        if (string.IsNullOrWhiteSpace(shellId))
            return false;

        var trimmed = shellId.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var ch in trimmed)
        {
            if (ch < 32)
                return false;
        }

        foreach (var ext in UnsafePinnedExtensions)
        {
            if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static int Run(SqliteCommand command, string sql, params (string Key, object? Value)[] parameters)
    {
        command.CommandText = sql;
        command.Parameters.Clear();
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private static T Read<T>(ZipArchiveEntry? entry) where T : class
    {
        if (entry is null)
            throw new InvalidDataException("В архиве отсутствуют данные профиля.");

        var bytes = ReadBoundedBytes(entry, MaxJsonBytes);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Пустая запись профиля.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Повреждённая запись профиля.", ex);
        }
    }

    private static byte[] ReadBoundedBytes(ZipArchiveEntry entry, int maxBytes)
    {
        if (entry.Length > maxBytes)
            throw new InvalidDataException("Запись архива превышает допустимый размер.");

        using var source = entry.Open();
        using var memory = new MemoryStream(entry.Length is > 0 and <= 65_536 ? (int)entry.Length : 4096);
        var buffer = new byte[16_384];
        var total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("Запись архива превышает допустимый размер.");
            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    private static void Write<T>(ZipArchive zip, string name, T value)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        JsonSerializer.Serialize(stream, value);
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
