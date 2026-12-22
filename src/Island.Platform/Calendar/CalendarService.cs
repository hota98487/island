using System.Net.Http;
using Island.Core.Calendar;
using Island.Platform.Network;
using Island.Platform.Notifications;
using Windows.ApplicationModel.Appointments;

namespace Island.Platform.Calendar;

/// <summary>
/// События календаря из двух источников: подписки iCal по HTTPS (.ics — Google, Outlook, Яндекс)
/// и календаря Windows (только если приложение запущено в MSIX-пакете).
/// </summary>
public sealed class CalendarService
{
    private const int MaxFeedBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(15);

    private bool _windowsUnavailable = !SystemNotificationWatch.HasPackageIdentity();
    private int _busy;

    /// <summary>События от начала прошлого месяца на три месяца вперёд, по времени.</summary>
    public IReadOnlyList<CalendarEvent> Events { get; private set; } = [];

    public DateTime Loaded { get; private set; }

    /// <summary>
    /// Истина — Windows отказала в доступе к своему календарю (так бывает у программ вне Microsoft Store / MSIX).
    /// Тогда события приходят только из подписок iCal, и об этом стоит сказать пользователю.
    /// </summary>
    public bool WindowsUnavailable => _windowsUnavailable;

    /// <summary>Что пошло не так при последней загрузке подписки; пусто, если всё хорошо.</summary>
    public string LastError { get; private set; } = "";

    public event Action? Changed;

    public CalendarEvent? Next(DateTime now)
    {
        foreach (var item in Events)
        {
            if (!item.AllDay && item.End > now && item.Start > now.AddMinutes(-5))
                return item;
        }

        return null;
    }

    /// <param name="feeds">Адреса подписок iCal (только https:// или webcal://) через пробел, запятую или перевод строки.</param>
    public async Task RefreshAsync(string? feeds, CancellationToken cancel = default)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
            return;

        try
        {
            var now = DateTime.Now;
            var from = new DateTime(now.Year, now.Month, 1).AddMonths(-1);
            var to = now.Date.AddDays(92);
            var all = new List<CalendarEvent>();
            var error = "";

            foreach (var feed in (feeds ?? "").Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                var url = feed.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) ? "https://" + feed[9..] : feed;
                if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Адрес календаря должен начинаться с https://";
                    continue;
                }

                try
                {
                    var text = await PlatformHttp.GetStringLimitedAsync(url, MaxFeedBytes, FeedTimeout, cancel, allowHttp: false);
                    all.AddRange(await Task.Run(() => Ics.Parse(text, from, to, "Календарь"), cancel));
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException)
                {
                    error = "Не удалось загрузить календарь: " + ex.Message;
                }
            }

            all.AddRange(await WindowsEventsAsync(now, to));
            all.Sort((left, right) => left.Start.CompareTo(right.Start));

            Events = all;
            Loaded = now;
            LastError = error;
            Changed?.Invoke();
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private async Task<List<CalendarEvent>> WindowsEventsAsync(DateTime now, DateTime to)
    {
        var list = new List<CalendarEvent>();
        if (_windowsUnavailable)
            return list;

        try
        {
            var store = await AppointmentManager.RequestStoreAsync(AppointmentStoreAccessType.AllCalendarsReadOnly);
            if (store is null)
            {
                _windowsUnavailable = true;
                return list;
            }

            var found = await store.FindAppointmentsAsync(new DateTimeOffset(now.Date), to - now.Date);
            foreach (var item in found)
            {
                var start = item.StartTime.LocalDateTime;
                list.Add(new CalendarEvent(
                    string.IsNullOrWhiteSpace(item.Subject) ? "Без названия" : item.Subject,
                    start,
                    start + item.Duration,
                    item.AllDay,
                    item.Location ?? "",
                    "Windows"));
            }
        }
        catch (Exception)
        {
            // Нет доступа к календарю Windows (так бывает у программ вне Microsoft Store / MSIX).
            _windowsUnavailable = true;
        }

        return list;
    }
}
