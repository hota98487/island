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
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => Post(PickSession);
            _manager.SessionsChanged += (_, _) => Post(PickSession);
            Post(PickSession);
        }
        catch (Exception ex)
        {
            // На редакциях без медиаслужбы менеджер недоступен — остаются AIMP и Winamp.
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    public Task PlayPauseAsync() => Run(session => session.TryTogglePlayPauseAsync().AsTask());

    public Task NextAsync() => Run(session => session.TrySkipNextAsync().AsTask());

    public Task PreviousAsync() => Run(session => session.TrySkipPreviousAsync().AsTask());

    public Task SeekAsync(TimeSpan position) => Run(session => session.TryChangePlaybackPositionAsync(position.Ticks).AsTask());

    public void Dispose()
    {
        _disposed = true;
        Detach();
    }

    private async Task Run(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> action)
    {
        var session = _session;
        if (session is null)
            return;

        try
        {
            await action(session);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    /// <summary>Играющий сеанс важнее «текущего» по мнению системы: пауза в браузере не должна прятать Spotify.</summary>
    private void PickSession()
    {
        if (_disposed || _manager is null)
            return;

        GlobalSystemMediaTransportControlsSession? chosen = null;
        try
        {
            var sessions = _manager.GetSessions();
            foreach (var session in sessions)
            {
                if (session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    chosen = session;
                    break;
                }
            }

            chosen ??= _manager.GetCurrentSession() ?? sessions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }

        if (chosen is not null && _session is not null && chosen.SourceAppUserModelId == _session.SourceAppUserModelId)
        {
            RequestRefresh(reloadCover: false);
            return;
        }

        Detach();
        _session = chosen;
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

    private void Detach()
    {
        if (_session is null)
            return;

        _session.MediaPropertiesChanged -= OnMediaChanged;
        _session.PlaybackInfoChanged -= OnPlaybackChanged;
        _session.TimelinePropertiesChanged -= OnTimelineChanged;
        _session = null;
    }

    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => RequestRefresh(reloadCover: true);

    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        RequestRefresh(reloadCover: false);
        // Другой сеанс мог начать играть — пересмотреть выбор.
        Post(PickSession);
    }

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        => RequestRefresh(reloadCover: false);

    private void RequestRefresh(bool reloadCover)
    {
        var generation = Interlocked.Increment(ref _generation);
        _ = RefreshAsync(generation, reloadCover);
    }

    private async Task RefreshAsync(int generation, bool reloadCover)
    {
        var session = _session;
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

            if (key != _coverKey)
            {
                _coverKey = key;
                _cover = null;
                reloadCover = true;
            }

            if (reloadCover && properties?.Thumbnail is { } thumbnail)
            {
                var bytes = await ReadAsync(thumbnail);
                if (generation != Volatile.Read(ref _generation))
                    return;
                if (bytes is not null)
                    _cover = bytes;
            }

            var duration = timeline.EndTime - timeline.StartTime;
            var stamp = timeline.LastUpdatedTime.UtcDateTime;
            // Часть плееров не обновляет метку времени — тогда считаем от текущего момента.
            if (stamp.Year < 2000 || stamp > DateTime.UtcNow.AddSeconds(2))
                stamp = DateTime.UtcNow;

            var snapshot = new MediaSnapshot
            {
                SourceId = "smtc:" + session.SourceAppUserModelId,
                SourceName = FriendlyName(session.SourceAppUserModelId),
                Title = title,
                Artist = artist,
                Album = album,
                Duration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero,
                Position = timeline.Position - timeline.StartTime,
                PositionStamp = stamp,
                Rate = playback?.PlaybackRate is { } rate && rate > 0 ? rate : 1,
                IsPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                CanSeek = playback?.Controls?.IsPlaybackPositionEnabled == true && duration > TimeSpan.Zero,
                Cover = _cover
            };

            Post(() =>
            {
                if (generation == Volatile.Read(ref _generation))
                    Publish(snapshot);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private void Publish(MediaSnapshot? snapshot)
    {
        if (_disposed)
            return;

        Current = snapshot;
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

            var bytes = new byte[stream.Size];
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    private static string FriendlyName(string appId)
    {
        if (string.IsNullOrEmpty(appId))
            return "";

        var lower = appId.ToLowerInvariant();
        (string Token, string Name)[] known =
        [
            ("spotify", "Spotify"), ("chrome", "Chrome"), ("msedge", "Edge"), ("firefox", "Firefox"),
            ("opera", "Opera"), ("yandex", "Яндекс"), ("brave", "Brave"), ("aimp", "AIMP"),
            ("vlc", "VLC"), ("foobar", "foobar2000"), ("zunemusic", "Медиаплеер"), ("applemusic", "Apple Music"),
            ("itunes", "iTunes"), ("tidal", "TIDAL"), ("deezer", "Deezer"), ("musicbee", "MusicBee"),
            ("winamp", "Winamp"), ("telegram", "Telegram"), ("vk", "VK")
        ];
        foreach (var (token, name) in known)
        {
            if (lower.Contains(token))
                return name;
        }

        var file = Path.GetFileNameWithoutExtension(appId.Split('!')[0]);
        return file.Length > 24 ? file[..24] : file;
    }
}
