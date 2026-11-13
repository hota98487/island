using System.Text.Json;

namespace Island.Core.Settings;

/// <summary>Читает и пишет настройки. Битый файл не роняет приложение: берутся значения по умолчанию.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public SettingsStore(string? path = null)
    {
        FilePath = path ?? Path.Combine(AppPaths.Data, "settings.json");
    }

    public string FilePath { get; }

    public IslandSettings Current { get; private set; } = new();

    /// <summary>Срабатывает после каждого сохранения — окна перечитывают цвета и состав панели.</summary>
    public event Action? Changed;

    public IslandSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                Current = JsonSerializer.Deserialize<IslandSettings>(json, Json) ?? new IslandSettings();
            }
            else
            {
                Current = new IslandSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Current = new IslandSettings();
        }

        Current.Clamp();
        return Current;
    }

    public void Save()
    {
        try
        {
            Current.Clamp();
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // Сначала во временный файл: обрыв записи не оставит половину настроек.
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Current, Json));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Настройки остаются в памяти. Следующее сохранение снова попробует записать файл.
        }

        Changed?.Invoke();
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
