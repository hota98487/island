using Island.Core.Activities;
using Island.Core.Media;

namespace Island.Platform.Media;

/// <summary>
/// Сводит плееры в один «текущий трек». Играющий источник важнее стоящего на паузе;
/// среди равных порядок: системный сеанс, AIMP, Winamp. Недостающую обложку добирает
/// <see cref="CoverFinder"/> и подставляет в снимок, когда она найдётся.
/// </summary>
public sealed class MediaHub : IActivitySource, IDisposable
{
    private readonly IMediaSource[] _sources;
    private readonly CoverFinder _covers;
    private IMediaSource? _active;
    private string _coverKey = "";
    private byte[]? _foundCover;

    public MediaHub(SmtcSource smtc, AimpSource aimp, WinampSource winamp, CoverFinder covers)
    {
        Smtc = smtc;
        Aimp = aimp;
        Winamp = winamp;
        _covers = covers;
        _sources = [smtc, aimp, winamp];
        foreach (var source in _sources)
            source.Changed += Select;
    }

    public SmtcSource Smtc { get; }

    public AimpSource Aimp { get; }

    public WinampSource Winamp { get; }

    /// <summary>Что играет сейчас, либо null.</summary>
    public MediaSnapshot? Now { get; private set; }

    /// <summary>Искать обложку в сети, если плеер её не дал.</summary>
    public bool OnlineCovers { get; set; } = true;

    /// <summary>Опрашивать устаревшие интерфейсы AIMP и Winamp (opt-in: современные плееры работают через SMTC).</summary>
    public bool ClassicPlayersEnabled { get; set; }

    /// <summary>Снимок сменился: трек, пауза, перемотка или пришла обложка.</summary>
    public event Action? MediaChanged;

    public bool IsPlaying => Now?.IsPlaying == true;

    // IActivitySource: пилюля показывает трек как одно из «живых» событий.
    public string Id => "music";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    public Task StartAsync() => Smtc.StartAsync();

    /// <summary>Раз в секунду: опрос старых плееров без событий (только если включено и SMTC не играет).</summary>
    public void Poll()
    {
        if (!ClassicPlayersEnabled)
            return;

        if (Smtc.Current is { HasTrack: true, IsPlaying: true })
            return;

        Aimp.Poll();
        Winamp.Poll();
    }

    public Task PlayPauseAsync() => _active?.PlayPauseAsync() ?? Task.CompletedTask;

    public Task NextAsync() => _active?.NextAsync() ?? Task.CompletedTask;

    public Task PreviousAsync() => _active?.PreviousAsync() ?? Task.CompletedTask;

    public Task SeekAsync(TimeSpan position) => _active?.SeekAsync(position) ?? Task.CompletedTask;

    public void Dispose()
    {
        foreach (var source in _sources)
            source.Changed -= Select;
        Smtc.Dispose();
    }

    /// <summary>Сообщает подписчикам, что показываемый трек сменился не по вине плеера (демо-режим).</summary>
    public void RaiseChanged()
    {
        MediaChanged?.Invoke();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Select()
    {
        var playing = _sources.FirstOrDefault(source => source.Current is { HasTrack: true, IsPlaying: true });
        var chosen = playing
                     ?? (_active?.Current is { HasTrack: true } ? _active : null)
                     ?? _sources.FirstOrDefault(source => source.Current is { HasTrack: true });
        _active = chosen;
        var snapshot = chosen?.Current;

        if (snapshot is not null)
        {
            if (snapshot.TrackKey != _coverKey)
            {
                _coverKey = snapshot.TrackKey;
                _foundCover = null;
            }

            if (snapshot.Cover is null && _foundCover is not null)
                snapshot = snapshot with { Cover = _foundCover };
            else if (snapshot.Cover is null)
                _ = FindCoverAsync(snapshot);
        }

        Publish(snapshot);
    }

    private async Task FindCoverAsync(MediaSnapshot snapshot)
    {
        var key = snapshot.TrackKey;
        var cover = await _covers.FindAsync(snapshot, OnlineCovers);
        if (cover is null || key != _coverKey)
            return;

        _foundCover = cover;
        if (Now is not null && Now.TrackKey == key && Now.Cover is null)
            Publish(Now with { Cover = cover });
    }

    private void Publish(MediaSnapshot? snapshot)
    {
        Now = snapshot;
        Current = snapshot is { HasTrack: true }
            ? new ActivityModel
            {
                Id = Id,
                Kind = ActivityKind.Music,
                Title = snapshot.Title,
                Subtitle = snapshot.Artist.Length > 0 ? snapshot.Artist : snapshot.Album,
                Progress = snapshot.Progress(),
                Priority = snapshot.IsPlaying ? 50 : 10,
                IsActive = true
            }
            : null;

        MediaChanged?.Invoke();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
