using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Island.Platform.Notifications;

public sealed record SystemToast(uint Id, string AppName, string Title, string Body);

/// <summary>
/// Наблюдатель за системными уведомлениями Windows (UserNotificationListener).
/// Показывает в острове новые уведомления от мессенджеров, браузера, почты и системных служб.
/// Если доступ к уведомлениям не выдан в Windows, тихо отключается без ошибок.
/// </summary>
public sealed class SystemNotificationWatch
{
    private readonly HashSet<uint> _seen = [];
    private bool _primed;
    private bool _unavailable;
    private int _polling;

    public event Action<SystemToast>? Received;

    public bool IsSupported => !_unavailable;

    public async Task StartAsync()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            var access = await listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                _unavailable = true;
                return;
            }

            await PollCoreAsync(initial: true);
        }
        catch
        {
            _unavailable = true;
        }
    }

    public void Poll()
    {
        if (_unavailable || Interlocked.Exchange(ref _polling, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await PollCoreAsync(initial: !_primed);
            }
            catch
            {
                _unavailable = true;
            }
            finally
            {
                Interlocked.Exchange(ref _polling, 0);
            }
        });
    }

    private async Task PollCoreAsync(bool initial)
    {
        var listener = UserNotificationListener.Current;
        var list = await listener.GetNotificationsAsync(NotificationKinds.Toast);
        if (initial)
        {
            foreach (var item in list)
                _seen.Add(item.Id);
            _primed = true;
            return;
        }

        var activeIds = new HashSet<uint>();
        foreach (var item in list)
        {
            activeIds.Add(item.Id);
            if (!_seen.Add(item.Id))
                continue;

            var parsed = Extract(item);
            if (parsed is not null)
                Received?.Invoke(parsed);
        }

        if (_seen.Count > 256)
            _seen.IntersectWith(activeIds);
    }

    private static SystemToast? Extract(UserNotification item)
    {
        var binding = item.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
        if (binding is null)
            return null;

        var texts = binding.GetTextElements()
            .Select(element => (element.Text ?? "").Trim())
            .Where(text => text.Length > 0)
            .ToList();
        if (texts.Count == 0)
            return null;

        var appName = "";
        try
        {
            appName = item.AppInfo?.DisplayInfo?.DisplayName ?? "";
        }
        catch
        {
        }

        // Не дублируем собственные уведомления Island, если они когда-либо идут через систему.
        if (appName.Equals("Island", StringComparison.OrdinalIgnoreCase))
            return null;

        var title = texts[0];
        var body = texts.Count > 1 ? texts[1] : "";
        return new SystemToast(item.Id, appName, title, body);
    }
}
