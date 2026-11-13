using Island.Core.Activities;

namespace Island.Platform.Downloads;

/// <summary>
/// Следит за папкой «Загрузки»: растущий файл считается активной загрузкой.
/// Точный процент браузер не отдаёт, поэтому шкала — оценка по объёму, пока файл растёт.
/// </summary>
public sealed class DownloadWatcher : IActivitySource
{
    private readonly string _folder;
    private readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);

    public DownloadWatcher()
    {
        _folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public string Id => "downloads";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    public void Poll()
    {
        ActivityModel? next = null;
        if (Directory.Exists(_folder))
        {
            foreach (var path in Directory.EnumerateFiles(_folder))
            {
                long length;
                try
                {
                    length = new FileInfo(path).Length;
                }
                catch (IOException)
                {
                    continue;
                }

                var growing = _sizes.TryGetValue(path, out var previous) && length > previous && length > 0;
                _sizes[path] = length;
                if (!growing)
                    continue;

                var megabytes = length / (1024d * 1024d);
                var estimate = 1 - Math.Exp(-megabytes / 25d);
                next = new ActivityModel
                {
                    Id = Id,
                    Kind = ActivityKind.Download,
                    Title = Path.GetFileName(path),
                    Subtitle = $"{megabytes:0.0} МБ",
                    Progress = Math.Clamp(0.08 + estimate * 0.84, 0, 0.95),
                    Priority = 60,
                    IsActive = true
                };
            }
        }

        if (Current?.Title == next?.Title && Current?.Subtitle == next?.Subtitle)
            return;

        Current = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
