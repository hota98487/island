namespace Island.Core.Media;

/// <summary>
/// Что сейчас играет. Позиция хранится вместе с моментом, когда её сняли:
/// между обновлениями плеера остров сам досчитывает время по часам.
/// </summary>
public sealed record MediaSnapshot
{
    /// <summary>Откуда трек: «smtc:Spotify.exe», «aimp», «winamp».</summary>
    public required string SourceId { get; init; }

    public string SourceName { get; init; } = "";

    public string Title { get; init; } = "";

    public string Artist { get; init; } = "";

    public string Album { get; init; } = "";

    public TimeSpan Duration { get; init; }

    public TimeSpan Position { get; init; }

    /// <summary>Когда снята <see cref="Position"/>, UTC.</summary>
    public DateTime PositionStamp { get; init; } = DateTime.UtcNow;

    public double Rate { get; init; } = 1;

    public bool IsPlaying { get; init; }

    public bool CanSeek { get; init; }

    /// <summary>Обложка в исходном виде (JPEG или PNG). Может прийти позже остальных полей.</summary>
    public byte[]? Cover { get; init; }

    /// <summary>Путь к файлу, если плеер его сообщил. По нему ищется обложка.</summary>
    public string? FilePath { get; init; }

    /// <summary>Меняется при смене трека — по нему перезапрашиваются текст и обложка.</summary>
    public string TrackKey => $"{Artist}\u001f{Title}\u001f{Album}";

    public bool HasTrack => Title.Length > 0;

    /// <summary>Позиция на текущий момент с учётом времени, прошедшего после снимка.</summary>
    public TimeSpan PositionNow()
    {
        if (!IsPlaying)
            return Clamp(Position);

        var elapsed = DateTime.UtcNow - PositionStamp;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        return Clamp(Position + elapsed * Rate);
    }

    /// <summary>Доля проигранного, 0..1, либо null, когда длительность неизвестна.</summary>
    public double? Progress()
    {
        if (Duration <= TimeSpan.Zero)
            return null;
        return Math.Clamp(PositionNow().TotalSeconds / Duration.TotalSeconds, 0, 1);
    }

    private TimeSpan Clamp(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
            return TimeSpan.Zero;
        return Duration > TimeSpan.Zero && value > Duration ? Duration : value;
    }
}

/// <summary>Один плеер: системный сеанс Windows, AIMP или Winamp.</summary>
public interface IMediaSource
{
    MediaSnapshot? Current { get; }

    /// <summary>Вызывается с потока интерфейса.</summary>
    event Action? Changed;

    Task PlayPauseAsync();

    Task NextAsync();

    Task PreviousAsync();

    Task SeekAsync(TimeSpan position);
}
