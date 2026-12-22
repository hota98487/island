using System.Runtime.InteropServices;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Island.Platform.Notifications;

public sealed record SystemToast(uint Id, string AppName, string Title, string Body);

/// <summary>
/// Наблюдатель за системными уведомлениями Windows (UserNotificationListener).
/// Требует MSIX-идентичности пакета; в обычном Win32-приложении без пакета
/// <see cref="IsSupported"/> сразу возвращает <c>false</c>, а <see cref="StartAsync"/> и <see cref="Poll"/>
/// безопасно ничего не делают без исключений WinRT.
/// </summary>
public sealed class SystemNotificationWatch : IDisposable
{
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int AppModelErrorNoPackage = 15700;

    private readonly HashSet<uint> _seen = [];
    private readonly object _seenLock = new();
    private UserNotificationListener? _listener;
    private bool _primed;
    private bool _unavailable;
    private bool _subscribed;
    private bool _disposed;
    private int _polling;
    private int _dirty = 1;

    public SystemNotificationWatch()
    {
        _unavailable = !HasPackageIdentity();
    }

    public event Action<SystemToast>? Received;

    public bool IsSupported => !_unavailable;

    public async Task StartAsync()
    {
        if (_unavailable || _disposed)
            return;

        try
        {
            var listener = UserNotificationListener.Current;
            var access = await listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                _unavailable = true;
                return;
            }

            _listener = listener;
            if (!_subscribed)
            {
                listener.NotificationChanged += OnNotificationChanged;
                _subscribed = true;
            }

            await PollCoreAsync(initial: true).ConfigureAwait(false);
        }
        catch
        {
            _unavailable = true;
        }
    }

    public void Poll()
    {
        if (_unavailable || _disposed)
            return;
        if (_subscribed && _primed && Volatile.Read(ref _dirty) == 0)
            return;
        if (Interlocked.Exchange(ref _polling, 1) == 1)
            return;

        Interlocked.Exchange(ref _dirty, 0);
        _ = Task.Run(async () =>
        {
            try
            {
                await PollCoreAsync(initial: !_primed).ConfigureAwait(false);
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

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_subscribed && _listener is not null)
        {
            try
            {
                _listener.NotificationChanged -= OnNotificationChanged;
            }
            catch
            {
            }

            _subscribed = false;
        }

        _listener = null;
    }

    /// <summary>Проверяет наличие MSIX / Sparse MSIX package identity у текущего процесса.</summary>
    internal static bool HasPackageIdentity()
    {
        try
        {
            uint length = 0;
            var result = GetCurrentPackageFullName(ref length, IntPtr.Zero);
            return result != AppModelErrorNoPackage && result is ErrorSuccess or ErrorInsufficientBuffer;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (args.ChangeKind != UserNotificationChangedKind.Added || _disposed)
            return;

        Interlocked.Exchange(ref _dirty, 1);
        Poll();
    }

    private async Task PollCoreAsync(bool initial)
    {
        var listener = _listener ?? UserNotificationListener.Current;
        var list = await listener.GetNotificationsAsync(NotificationKinds.Toast);
        if (initial)
        {
            lock (_seenLock)
            {
                foreach (var item in list)
                    _seen.Add(item.Id);
                _primed = true;
            }

            return;
        }

        var fresh = new List<SystemToast>();
        var activeIds = new HashSet<uint>();
        lock (_seenLock)
        {
            foreach (var item in list)
            {
                activeIds.Add(item.Id);
                if (!_seen.Add(item.Id))
                    continue;

                var parsed = Extract(item);
                if (parsed is not null)
                    fresh.Add(parsed);
            }

            if (_seen.Count > 256)
                _seen.IntersectWith(activeIds);
        }

        foreach (var toast in fresh)
            Received?.Invoke(toast);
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);
}
