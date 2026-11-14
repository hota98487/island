using Island.Core.Activities;
using Microsoft.Win32;

namespace Island.Platform.Privacy;

/// <summary>
/// Микрофон и камера по журналу CapabilityAccessManager:
/// если LastUsedTimeStart новее LastUsedTimeStop, устройство занято.
/// </summary>
public sealed class PrivacyWatch : IActivitySource
{
    public string Id => "privacy";

    public ActivityModel? Current { get; private set; }

    public bool MicrophoneInUse => MicrophoneApps.Count > 0 || _micUnknown;

    public bool CameraInUse => CameraApps.Count > 0 || _cameraUnknown;

    /// <summary>Программы, которые сейчас пишут звук с микрофона.</summary>
    public IReadOnlyList<string> MicrophoneApps { get; private set; } = [];

    /// <summary>Программы, которые сейчас снимают камерой.</summary>
    public IReadOnlyList<string> CameraApps { get; private set; } = [];

    private bool _micUnknown;
    private bool _cameraUnknown;

    public event EventHandler? Changed;

    /// <summary>Программа только что включила микрофон (true) или камеру (false).</summary>
    public event Action<string, bool>? Started;

    public void Poll()
    {
        var micBefore = MicrophoneApps;
        var cameraBefore = CameraApps;
        (MicrophoneApps, _micUnknown) = AppsInUse("microphone");
        (CameraApps, _cameraUnknown) = AppsInUse("webcam");

        foreach (var app in MicrophoneApps.Except(micBefore))
            Started?.Invoke(app, true);
        foreach (var app in CameraApps.Except(cameraBefore))
            Started?.Invoke(app, false);

        ActivityModel? model = null;
        if (MicrophoneInUse || CameraInUse)
        {
            var title = MicrophoneInUse && CameraInUse
                ? "Микрофон и камера"
                : MicrophoneInUse ? "Микрофон" : "Камера";
            var names = MicrophoneApps.Concat(CameraApps).Distinct().ToList();
            model = new ActivityModel
            {
                Id = Id,
                Kind = MicrophoneInUse ? ActivityKind.Microphone : ActivityKind.Camera,
                Title = title,
                Subtitle = names.Count > 0 ? string.Join(", ", names) : "Используется",
                Priority = 90,
                IsActive = true
            };
        }

        if (Current?.Title == model?.Title && Current?.Subtitle == model?.Subtitle)
            return;

        Current = model;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Кто занял устройство. Записи о программах из Store лежат прямо под ключом устройства,
    /// о классических — под NonPackaged, где путь к файлу записан через «#» вместо «\».
    /// Второе значение — устройство занято, но программу определить не удалось.
    /// </summary>
    private static (IReadOnlyList<string> Apps, bool Unknown) AppsInUse(string capability)
    {
        var root = $@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}";
        using var key = Registry.CurrentUser.OpenSubKey(root);
        if (key is null)
            return ([], false);

        var names = new List<string>();
        var unknown = PairInUse(key);
        foreach (var child in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(child);
            if (sub is null)
                continue;

            if (child.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var program in sub.GetSubKeyNames())
                {
                    using var entry = sub.OpenSubKey(program);
                    if (entry is not null && PairInUse(entry))
                        names.Add(FromPath(program));
                }
            }
            else if (PairInUse(sub))
            {
                names.Add(FromPackage(child));
            }
        }

        var list = names.Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        return (list, unknown && list.Count == 0);
    }

    private static string FromPath(string encoded)
    {
        var path = encoded.Replace('#', Path.DirectorySeparatorChar);
        return Audio.AppVolumes.NameOf(0, path);
    }

    /// <summary>«Microsoft.WindowsCamera_8wekyb3d8bbwe» → «WindowsCamera».</summary>
    private static string FromPackage(string family)
    {
        var name = family.Split('_')[0];
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }

    private static bool PairInUse(RegistryKey key)
    {
        var start = ReadTime(key, "LastUsedTimeStart");
        var stop = ReadTime(key, "LastUsedTimeStop");
        return start > 0 && start > stop;
    }

    private static long ReadTime(RegistryKey key, string name)
    {
        var value = key.GetValue(name);
        return value switch
        {
            long number => number,
            int number => number,
            byte[] bytes when bytes.Length >= 8 => BitConverter.ToInt64(bytes, 0),
            _ => 0
        };
    }
}
