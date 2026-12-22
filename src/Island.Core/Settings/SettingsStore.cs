using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace Island.Core.Settings;

/// <summary>Чем закончилась загрузка настроек.</summary>
public enum SettingsLoad
{
    /// <summary>Файл прочитан.</summary>
    Ok,

    /// <summary>Файла ещё нет — первый запуск.</summary>
    Missing,

    /// <summary>Файл не читается, настройки взяты из резервной копии прошлого сохранения.</summary>
    RestoredFromBackup,

    /// <summary>Файл не читается и копии нет: действуют значения по умолчанию.</summary>
    ResetToDefaults
}

/// <summary>
/// Читает и атомарно пишет настройки (уникальный временный файл + сброс буферов на диск + File.Replace).
/// Битый файл не роняет приложение и не пропадает: настройки берутся из резервной копии (settings.json.bak),
/// а сам файл перед первой записью откладывается в settings.broken.json — в нём остаются ручные правки.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // Кириллица пишется напрямую, а не как \uXXXX.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private readonly Lock _sync = new();
    private Timer? _debounceTimer;
    private bool _savePending;
    private bool _disposed;

    public SettingsStore(string? path = null)
    {
        FilePath = path ?? Path.Combine(AppPaths.Data, "settings.json");
    }

    public string FilePath { get; }

    public IslandSettings Current { get; private set; } = new();

    /// <summary>Срабатывает после изменения настроек — окна перечитывают цвета и состав панели.</summary>
    public event Action? Changed;

    /// <summary>Срабатывает, если запись настроек на диск не удалась.</summary>
    public event Action<Exception>? SaveFailed;

    /// <summary>Копия настроек, какими они были до последнего сохранения.</summary>
    public string BackupPath => FilePath + ".bak";

    /// <summary>Сюда откладывается файл, который не удалось прочитать.</summary>
    public string BrokenPath => Path.Combine(Path.GetDirectoryName(FilePath) ?? "", Path.GetFileNameWithoutExtension(FilePath) + ".broken" + Path.GetExtension(FilePath));

    /// <summary>Итог последней загрузки — по нему приложение сообщает о сбое.</summary>
    public SettingsLoad LoadResult { get; private set; } = SettingsLoad.Missing;

    /// <summary>Текст последней ошибки записи на диск либо null, если последнее сохранение прошло успешно.</summary>
    public string? LastSaveError { get; private set; }

    /// <summary>Файл настроек есть, но прочитать его не вышло: затирать его нельзя.</summary>
    private bool _unread;

    public IslandSettings Load()
    {
        lock (_sync)
        {
            _unread = false;
            if (!File.Exists(FilePath))
            {
                Current = new IslandSettings();
                LoadResult = SettingsLoad.Missing;
            }
            else if (TryRead(FilePath) is { } loaded)
            {
                Current = loaded;
                LoadResult = SettingsLoad.Ok;
            }
            else
            {
                _unread = true;
                var backup = File.Exists(BackupPath) ? TryRead(BackupPath) : null;
                Current = backup ?? new IslandSettings();
                LoadResult = backup is null ? SettingsLoad.ResetToDefaults : SettingsLoad.RestoredFromBackup;
            }

            Current.Clamp();
            return Current;
        }
    }

    public void Save() => TrySave();

    /// <summary>Сразу записывает настройки на диск. Возвращает false при ошибке ввода-вывода.</summary>
    public bool TrySave()
    {
        Exception? error;
        lock (_sync)
        {
            _savePending = false;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            error = TryWriteLocked();
        }

        if (error is not null)
            SaveFailed?.Invoke(error);

        Changed?.Invoke();
        return error is null;
    }

    /// <summary>
    /// Немедленно уведомляет интерфейс о смене настроек, а запись на диск откладывает на
    /// <paramref name="delayMs"/> мс (удобно для слайдеров, чтобы не делать десятки fsync в секунду).
    /// </summary>
    public void SaveDebounced(int delayMs = 250)
    {
        var clampedDelay = Math.Clamp(delayMs, 10, 5000);
        var immediate = false;
        lock (_sync)
        {
            Current.Clamp();
            if (_disposed)
            {
                immediate = true;
            }
            else
            {
                _savePending = true;
                _debounceTimer ??= new Timer(OnDebounceTick, null, Timeout.Infinite, Timeout.Infinite);
                _debounceTimer.Change(clampedDelay, Timeout.Infinite);
            }
        }

        if (immediate)
        {
            TrySave();
            return;
        }

        Changed?.Invoke();
    }

    /// <summary>Синхронно дописывает отложенное сохранение на диск — вызывать при закрытии приложения.</summary>
    public void FlushPendingSave()
    {
        Exception? error = null;
        lock (_sync)
        {
            if (!_savePending)
                return;

            _savePending = false;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            error = TryWriteLocked();
        }

        if (error is not null)
            SaveFailed?.Invoke(error);
    }

    public void SaveImported()
    {
        lock (_sync)
        {
            _savePending = false;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            WriteCurrentLocked();
            LastSaveError = null;
        }

        Changed?.Invoke();
    }

    public void Dispose()
    {
        Timer? timer;
        Exception? error = null;
        lock (_sync)
        {
            if (_disposed)
                return;

            if (_savePending)
            {
                _savePending = false;
                error = TryWriteLocked();
            }

            _disposed = true;
            timer = _debounceTimer;
            _debounceTimer = null;
        }

        timer?.Dispose();
        if (error is not null)
            SaveFailed?.Invoke(error);
    }

    private void OnDebounceTick(object? state) => FlushPendingSave();

    private Exception? TryWriteLocked()
    {
        try
        {
            WriteCurrentLocked();
            LastSaveError = null;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastSaveError = ex.Message;
            return ex;
        }
    }

    private void WriteCurrentLocked()
    {
        Current.Clamp();
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Уникальный временный файл + принудительный сброс на диск, чтобы сбой питания не обрезал JSON.
        var temp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096))
            {
                JsonSerializer.Serialize(stream, Current, Json);
                stream.Flush(flushToDisk: true);
            }

            if (_unread)
            {
                // Непрочитанный файл не затираем и в резервную копию не берём — откладываем как есть.
                if (File.Exists(FilePath))
                    File.Move(FilePath, BrokenPath, overwrite: true);
                _unread = false;
                File.Move(temp, FilePath, overwrite: true);
            }
            else if (File.Exists(FilePath))
            {
                // Атомарная замена основного файла с одновременным обновлением резервной копии.
                File.Replace(temp, FilePath, BackupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, FilePath, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>
    /// Настройки из файла либо null, если он не читается или в нём не настройки.
    /// Занятый файл (антивирус, синхронизация) пробуем прочитать ещё пару раз.
    /// </summary>
    private static IslandSettings? TryRead(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return JsonSerializer.Deserialize<IslandSettings>(File.ReadAllText(path), Json);
            }
            catch (JsonException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(60);
            }
        }

        return null;
    }
}

/// <summary>
/// Где остров держит свои файлы. Переменная ISLAND_DATA_DIR уводит данные в другую папку —
/// так тестовый экземпляр не трогает настоящую базу и настройки.
/// </summary>
public static class AppPaths
{
    public static string Data { get; } = Resolve();

    private static string Resolve()
    {
        var custom = Environment.GetEnvironmentVariable("ISLAND_DATA_DIR");
        var path = string.IsNullOrWhiteSpace(custom)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Island")
            : custom;
        Directory.CreateDirectory(path);
        return path;
    }
}
