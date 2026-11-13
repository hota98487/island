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

    public bool MicrophoneInUse { get; private set; }

    public bool CameraInUse { get; private set; }

    public event EventHandler? Changed;

    public void Poll()
    {
        MicrophoneInUse = InUse("microphone");
        CameraInUse = InUse("webcam");
        ActivityModel? model = null;
        if (MicrophoneInUse || CameraInUse)
        {
            var title = MicrophoneInUse && CameraInUse
                ? "Микрофон и камера"
                : MicrophoneInUse ? "Микрофон" : "Камера";
            model = new ActivityModel
            {
                Id = Id,
                Kind = MicrophoneInUse ? ActivityKind.Microphone : ActivityKind.Camera,
                Title = title,
                Subtitle = "Используется",
                Priority = 90,
                IsActive = true
            };
        }

        if (Current?.Title == model?.Title)
            return;

        Current = model;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool InUse(string capability)
    {
        var root = $@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}";
        using var key = Registry.CurrentUser.OpenSubKey(root);
        return key is not null && TreeInUse(key);
    }

    private static bool TreeInUse(RegistryKey key)
    {
        if (PairInUse(key))
            return true;

        foreach (var name in key.GetSubKeyNames())
        {
            using var child = key.OpenSubKey(name);
            if (child is not null && TreeInUse(child))
                return true;
        }

        return false;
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
