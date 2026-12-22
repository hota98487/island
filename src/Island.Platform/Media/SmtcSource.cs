using System.Diagnostics;
using System.Runtime.InteropServices;
using Island.Core.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Island.Platform.Media;

/// <summary>
/// Системный медиатранспорт Windows (SMTC): Spotify, браузеры, Яндекс Музыка, новые AIMP
/// и любой плеер, который регистрирует сеанс. Из нескольких сеансов берётся играющий.
/// </summary>
public sealed class SmtcSource : IMediaSource, IDisposable
{
    private static readonly (string Token, string Name)[] KnownApps =
    [
        ("spotify", "Spotify"), ("chrome", "Chrome"), ("msedge", "Edge"), ("firefox", "Firefox"),
        ("opera", "Opera"), ("yandex", "Яндекс"), ("brave", "Brave"), ("aimp", "AIMP"),
        ("vlc", "VLC"), ("foobar", "foobar2000"), ("zunemusic", "Медиаплеер"), ("applemusic", "Apple Music"),
        ("itunes", "iTunes"), ("tidal", "TIDAL"), ("deezer", "Deezer"), ("musicbee", "MusicBee"),
        ("winamp", "Winamp"), ("telegram", "Telegram"), ("vk", "VK")
    ];

    private readonly object _gate = new();
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private int _generation;
    private string _coverKey = "";
    private byte[]? _cover;
    private bool _disposed;

    public MediaSnapshot? Current { get; private set; }

    public event Action? Changed;

    public async Task StartAsync()
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            lock (_gate)
            {
                if (_disposed)
                    return;
                _manager = manager;
            }

            manager.CurrentSessionChanged += OnCurrentSessionChanged;
            manager.SessionsChanged += OnSessionsChanged;
            Post(PickSession);
        }
        catch (Exception ex)
        {
            // На редакциях без медиаслужбы менеджер недоступен — остаются классические плееры.
            Debug.WriteLine(ex);
        }
    }

    public Task PlayPauseAsync() => Run(session => session.TryTogglePlayPauseAsync().AsTask());

    public Task NextAsync() => Run(session => session.TrySkipNextAsync().AsTask());

    public Task PreviousAsync() => Run(session => session.TrySkipPreviousAsync().AsTask());

    public Task SeekAsync(TimeSpan position) => Run(session => session.TryChangePlaybackPositionAsync(position.Ticks).AsTask());

    public void Dispose()
    {
        GlobalSystemMediaTransportControlsSessionManager? manager;
        GlobalSystemMediaTransportControlsSession? session;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            manager = _manager;
            _manager = null;
            session = _session;
            _session = null;
            _coverKey = "";
            _cover = null;
        }

        if (manager is not null)
        {
            try
            {
                manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                manager.SessionsChanged -= OnSessionsChanged;
            }
            catch (COMException)
            {
            }
        }

        UnsubscribeSession(session);
    }

    private async Task Run(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> action)
    {
        GlobalSystemMediaTransportControlsSession? session;
        lock (_gate)
            session = _session;
        if (session is null)
            return;

        try
        {
            await action(session);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        => Post(PickSession);

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        => Post(PickSession);

    /// <summary>Играющий сеанс важнее «текущего» по мнению системы: пауза в браузере не должна прятать Spotify.</summary>
    private void PickSession()
    {
        GlobalSystemMediaTransportControlsSessionManager? manager;
        GlobalSystemMediaTransportControlsSession? existing;
        lock (_gate)
        {
            if (_disposed || _manager is null)
                return;
            manager = _manager;
            existing = _session;
        }

        GlobalSystemMediaTransportControlsSession? chosen = null;
        try
        {
            var sessions = manager.GetSessions();
            foreach (var candidate in sessions)
            {
                if (candidate.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    chosen = candidate;
                    break;
                }
            }

            chosen ??= manager.GetCurrentSession() ?? sessions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }

        // Сравниваем сам объект сеанса (идентичность COM-сеанса), а не только AUMID,
        // чтобы перезапущенный плеер не застревал на мёртвом сеансе.
        if (chosen is not null && existing is not null && Equals(chosen, existing))
        {
            RequestRefresh(reloadCover: false);
            return;
        }

        GlobalSystemMediaTransportControlsSession? previous;
        lock (_gate)
        {
            if (_disposed)
                return;
            previous = _session;
            _session = chosen;
            _coverKey = "";
            _cover = null;
        }

        UnsubscribeSession(previous);

        if (chosen is null)
        {
            Interlocked.Increment(ref _generation);
            Publish(null);
            return;
        }

        chosen.MediaPropertiesChanged += OnMediaChanged;
        chosen.PlaybackInfoChanged += OnPlaybackChanged;
        chosen.TimelinePropertiesChanged += OnTimelineChanged;
        RequestRefresh(reloadCover: true);
    }

    private void UnsubscribeSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null)
            return;

        try
        {
            session.MediaPropertiesChanged -= OnMediaChanged;
            session.PlaybackInfoChanged -= OnPlaybackChanged;
            session.TimelinePropertiesChanged -= OnTimelineChanged;
        }
        catch (COMException)
        {
        }
    }

    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => RequestRefresh(reloadCover: true);

    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        RequestRefresh(reloadCover: false);
        // Другой сеанс мог начать играть — пересмотреть выбор.
        Post(PickSession);
    }

    /// <summary>
    /// Тик шкалы времени: обновляет только позицию/длительность и статус, не дёргая
    /// тяжёлый TryGetMediaPropertiesAsync и не отменяя идущую загрузку обложки.
    /// </summary>
    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        MediaSnapshot? current;
        lock (_gate)
        {
            if (_disposed || !Equals(_session, sender))
                return;
            current = Current;
        }

        if (current is null)
        {
            RequestRefresh(reloadCover: false);
            return;
        }

        try
        {
            var timeline = sender.GetTimelineProperties();
            var playback = sender.GetPlaybackInfo();
            var duration = timeline.EndTime - timeline.StartTime;
            var updated = current with
            {
                Duration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero,
                Position = timeline.Position - timeline.StartTime,
                PositionStamp = NormalizeStamp(timeline.LastUpdatedTime.UtcDateTime),
                Rate = playback?.PlaybackRate is { } rate && rate > 0 ? rate : 1,
                IsPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                CanSeek = playback?.Controls?.IsPlaybackPositionEnabled == true && duration > TimeSpan.Zero
            };

            Post(() =>
            {
                MediaSnapshot? toPublish = null;
                lock (_gate)
                {
                    if (_disposed || !Equals(_session, sender))
                        return;
                    // Если трек уже сменился — отбрасываем устаревший тик.
                    if (Current is not null && Current.TrackKey != updated.TrackKey)
                        return;
                    // Сохраняем обложку, если она успела догрузиться параллельно.
                    toPublish = updated.Cover is null && Current?.Cover is not null
                        ? updated with { Cover = Current.Cover }
                        : updated;
                    Current = toPublish;
                }

                if (toPublish is not null)
                    Changed?.Invoke();
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private void RequestRefresh(bool reloadCover)
    {
        var generation = Interlocked.Increment(ref _generation);
        _ = RefreshAsync(generation, reloadCover);
    }

    private async Task RefreshAsync(int generation, bool reloadCover)
    {
        GlobalSystemMediaTransportControlsSession? session;
        lock (_gate)
        {
            if (_disposed)
                return;
            session = _session;
        }

        if (session is null)
            return;

        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            if (generation != Volatile.Read(ref _generation))
                return;

            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            var title = properties?.Title ?? "";
            var artist = properties?.Artist ?? "";
            if (artist.Length == 0)
                artist = properties?.AlbumArtist ?? "";
            var album = properties?.AlbumTitle ?? "";
            var key = $"{session.SourceAppUserModelId}|{artist}|{title}|{album}";

            byte[]? cover;
            bool needCover;
            lock (_gate)
            {
                if (_disposed || !Equals(_session, session))
                    return;

                var keyChanged = key != _coverKey;
                if (keyChanged)
                {
                    _cover = null;
                    // Не записываем _coverKey заранее — иначе отменённая загрузка оставит Cover == null навсегда.
                    _coverKey = "";
                }

                cover = _cover;
                needCover = (reloadCover || keyChanged || cover is null) && properties?.Thumbnail is not null;
            }

            if (needCover && properties?.Thumbnail is { } thumbnail)
            {
                var bytes = await ReadAsync(thumbnail);
                if (generation != Volatile.Read(ref _generation))
                    return;

                lock (_gate)
                {
                    if (_disposed || !Equals(_session, session))
                        return;

                    if (bytes is not null)
                    {
                        _cover = bytes;
                        _coverKey = key;
                        cover = bytes;
                    }
                    else
                    {
                        cover = _cover;
                    }
                }
            }

            var duration = timeline.EndTime - timeline.StartTime;
            var snapshot = new MediaSnapshot
            {
                SourceId = "smtc:" + session.SourceAppUserModelId,
                SourceName = FriendlyName(session.SourceAppUserModelId),
                Title = title,
                Artist = artist,
                Album = album,
                Duration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero,
                Position = timeline.Position - timeline.StartTime,
                PositionStamp = NormalizeStamp(timeline.LastUpdatedTime.UtcDateTime),
                Rate = playback?.PlaybackRate is { } rate && rate > 0 ? rate : 1,
                IsPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                CanSeek = playback?.Controls?.IsPlaybackPositionEnabled == true && duration > TimeSpan.Zero,
                Cover = cover
            };

            Post(() =>
            {
                if (generation == Volatile.Read(ref _generation))
                    Publish(snapshot);
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private static DateTime NormalizeStamp(DateTime stamp)
    {
        // Часть плееров не обновляет метку времени — тогда считаем от текущего момента.
        return stamp.Year < 2000 || stamp > DateTime.UtcNow.AddSeconds(2) ? DateTime.UtcNow : stamp;
    }

    private void Publish(MediaSnapshot? snapshot)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            Current = snapshot;
        }

        Changed?.Invoke();
    }

    private void Post(Action action)
    {
        if (_ui is null || SynchronizationContext.Current == _ui)
            action();
        else
            _ui.Post(_ => action(), null);
    }

    private static async Task<byte[]?> ReadAsync(IRandomAccessStreamReference reference)
    {
        try
        {
            using var stream = await reference.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 12 * 1024 * 1024)
                return null;

            using var reader = new DataReader(stream);
            var loaded = await reader.LoadAsync((uint)stream.Size);
            if (loaded == 0)
                return null;

            var bytes = new byte[loaded];
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    private static string FriendlyName(string appId)
    {
        if (string.IsNullOrEmpty(appId))
            return "";

        var lower = appId.ToLowerInvariant();
        foreach (var (token, name) in KnownApps)
        {
            if (lower.Contains(token))
                return name;
        }

        var file = Path.GetFileNameWithoutExtension(appId.Split('!')[0]);
        return file.Length > 24 ? file[..24] : file;
    }
}
