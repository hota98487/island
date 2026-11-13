using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Licensing;
using Island.Core.Lyrics;
using Island.Core.Media;

namespace Island.App.Pages;

/// <summary>
/// Вкладка «Главная»: слева плеер (обложка, текст песни в такт, название, полоса прогресса,
/// кнопки), справа сетка из восьми инструментов. Состав настраивается.
/// </summary>
internal sealed class HomePage : IIslandPage
{
    private const double CoverSize = 132;
    private const double ContentHeight = 206;

    private readonly PanelView _panel;
    private readonly IslandServices _services;
    private readonly Grid _root = new() { Height = ContentHeight };
    private readonly ColumnDefinition _toolsColumn = new() { Width = GridLength.Auto };

    private readonly Border _cover = new() { Width = CoverSize, Height = CoverSize, CornerRadius = new CornerRadius(22) };
    private readonly TextBlock _coverIcon = Ui.Icon(Icons.Music, 40, Ui.Faint);
    private readonly LyricsView _lyrics = new();
    private readonly StackPanel _lyricsHint = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _hintTitle = Ui.Wrapped("", 14.5, Ui.Muted);
    private readonly TextBlock _hintDetail = Ui.Wrapped("", 12, Ui.Faint);
    private readonly TextBlock _title = Ui.Label("", 14.5, weight: FontWeights.SemiBold);
    private readonly TextBlock _artist = Ui.Label("", 12.5, Ui.Muted);
    private readonly TextBlock _elapsed = Ui.Label("0:00", 11, Ui.Faint);
    private readonly TextBlock _total = Ui.Label("0:00", 11, Ui.Faint);
    private readonly ScrubBar _scrub = new();
    private readonly Button _previous;
    private readonly Button _play;
    private readonly Button _next;
    private readonly UniformGrid _tools = new() { Columns = 4, Rows = 2, Width = 324, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(20, 0, 0, 0) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Dictionary<string, (TextBlock Icon, TextBlock Label, Border Plate)> _tiles = [];

    private string _trackKey = "\0";
    private byte[]? _coverBytes;
    private CancellationTokenSource? _lyricsCancel;
    private LyricsDocument _document = LyricsDocument.Empty;
    private bool _lyricsLoading;

    public HomePage(PanelView panel)
    {
        _panel = panel;
        _services = panel.Services;

        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(_toolsColumn);

        // ── Плеер ──
        var player = Ui.Rows("132", "10", "auto", "4", "auto");

        var top = Ui.Columns("132", "16", "*");
        _cover.Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));
        _cover.Child = _coverIcon;
        top.Children.Add(_cover.At(0, 0));
        _lyrics.SeekRequested += time => _ = _services.SeekAsync(time);
        top.Children.Add(_lyrics.At(0, 2));
        _lyricsHint.Children.Add(_hintTitle);
        _lyricsHint.Children.Add(_hintDetail.Margin(0, 5, 0, 0));
        top.Children.Add(_lyricsHint.At(0, 2));
        player.Children.Add(top.At(0, 0));

        var middle = Ui.Columns("*", "auto");
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(_title);
        names.Children.Add(_artist.Margin(0, 1, 0, 0));
        middle.Children.Add(names.At(0, 0));

        _previous = Ui.IconButton(Icons.Previous, () => _ = _services.PreviousAsync(), "Предыдущий", 36, 16);
        _play = Ui.IconButton(Icons.Play, () => _ = _services.PlayPauseAsync(), "Пауза / воспроизведение", 40, 20);
        _next = Ui.IconButton(Icons.Next, () => _ = _services.NextAsync(), "Следующий", 36, 16);
        var transport = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, -4, 0) };
        transport.Children.Add(_previous);
        transport.Children.Add(_play);
        transport.Children.Add(_next);
        middle.Children.Add(transport.At(0, 1));
        player.Children.Add(middle.At(2, 0));

        var bottom = Ui.Columns("auto", "*", "auto");
        _elapsed.MinWidth = 30;
        _total.MinWidth = 30;
        _total.TextAlignment = TextAlignment.Right;
        bottom.Children.Add(_elapsed.At(0, 0));
        bottom.Children.Add(_scrub.Margin(8, 0, 8, 0).At(0, 1));
        bottom.Children.Add(_total.At(0, 2));
        _scrub.Preview += fraction =>
        {
            if (_services.NowPlaying is { } track)
                _elapsed.Text = Ui.Clock(track.Duration * fraction);
        };
        _scrub.Seek += fraction =>
        {
            if (_services.NowPlaying is { } track)
                _ = _services.SeekAsync(track.Duration * fraction);
        };
        player.Children.Add(bottom.At(4, 0));

        _root.Children.Add(player.At(0, 0));
        _root.Children.Add(_tools.At(0, 1));

        _timer.Tick += (_, _) => UpdateProgress();
        _services.Media.MediaChanged += UpdateTrack;
        _services.Recorder.StateChanged += UpdateRecordTile;
        _services.Ticked += UpdateRecordTile;
        _services.License.Changed += BuildTools;

        ApplySettings();
        UpdateTrack();
    }

    public string Id => "home";

    public FrameworkElement View => _root;

    public double PreferredHeight => ContentHeight;

    public bool ShowsStrip => true;

    public event Action? HeightChanged
    {
        add { }
        remove { }
    }

    public void OnShown()
    {
        UpdateTrack();
        UpdateProgress();
        _timer.Start();
    }

    public void OnHidden() => _timer.Stop();

    public void ApplySettings()
    {
        var options = _services.Settings.Current;
        _tools.Visibility = options.HomeShowTools ? Visibility.Visible : Visibility.Collapsed;
        _lyrics.Offset = TimeSpan.FromMilliseconds(options.LyricsOffsetMs);
        BuildTools();
        _trackKey = "\0";
        UpdateTrack();
    }

    // ── Трек ─────────────────────────────────────────────────────────────────

    private void UpdateTrack()
    {
        var track = _services.NowPlaying;
        var has = track is { HasTrack: true };
        _title.Text = has ? track!.Title : "Ничего не играет";
        _artist.Text = has ? (track!.Artist.Length > 0 ? track.Artist : track.Album) : "Включите музыку в любом плеере";
        _play.Content = track?.IsPlaying == true ? Icons.Pause : Icons.Play;
        _previous.IsEnabled = has;
        _play.IsEnabled = has;
        _next.IsEnabled = has;
        _scrub.CanSeek = track?.CanSeek == true;

        if (!ReferenceEquals(_coverBytes, track?.Cover))
        {
            _coverBytes = track?.Cover;
            var image = Ui.Image(_coverBytes, 320);
            if (image is null)
            {
                _cover.Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));
                _coverIcon.Visibility = Visibility.Visible;
            }
            else
            {
                _cover.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                _coverIcon.Visibility = Visibility.Collapsed;
                Ui.Fade(_cover, 1, 0);
                _cover.Opacity = 0.4;
                Ui.Fade(_cover, 1, 260);
            }
        }

        var key = has ? track!.TrackKey : "";
        if (key != _trackKey)
        {
            _trackKey = key;
            LoadLyrics(track);
        }

        UpdateLyricsArea(track);
        UpdateProgress();
    }

    private void UpdateProgress()
    {
        var track = _services.NowPlaying;
        if (track is not { HasTrack: true })
        {
            _scrub.Value = 0;
            _elapsed.Text = "0:00";
            _total.Text = "0:00";
            return;
        }

        var position = track.PositionNow();
        var progress = track.Progress() ?? 0;
        if (!_scrub.IsDragging)
        {
            _scrub.Value = progress;
            _elapsed.Text = Ui.Clock(position);
        }

        _total.Text = track.Duration > TimeSpan.Zero ? Ui.Clock(track.Duration) : "";
        if (_lyrics.Visibility == Visibility.Visible)
            _lyrics.SetPosition(position, progress);
    }

    // ── Текст песни ──────────────────────────────────────────────────────────

    private async void LoadLyrics(MediaSnapshot? track)
    {
        _lyricsCancel?.Cancel();
        _document = LyricsDocument.Empty;
        _lyrics.SetDocument(_document);
        _lyricsLoading = false;

        var options = _services.Settings.Current;
        if (track is not { HasTrack: true } || !options.LyricsEnabled || !options.HomeShowLyrics || !_services.License.Allows(ProFeature.SyncedLyrics))
            return;

        var cancel = new CancellationTokenSource();
        _lyricsCancel = cancel;
        _lyricsLoading = true;
        UpdateLyricsArea(track);
        try
        {
            // Короткая пауза: при быстром перелистывании треков не спрашиваем текст для каждого.
            await Task.Delay(350, cancel.Token);
            var document = await _services.Lyrics.GetAsync(track.Artist, track.Title, track.Album, track.Duration, cancel.Token);
            if (cancel.IsCancellationRequested)
                return;

            _document = document;
            _lyrics.SetDocument(document);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }

        _lyricsLoading = false;
        UpdateLyricsArea(_services.NowPlaying);
        UpdateProgress();
    }

    /// <summary>Справа от обложки — либо текст песни, либо пояснение, почему его нет.</summary>
    private void UpdateLyricsArea(MediaSnapshot? track)
    {
        var options = _services.Settings.Current;
        var show = !_document.IsEmpty && options.HomeShowLyrics;
        _lyrics.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _lyricsHint.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (show)
            return;

        if (track is not { HasTrack: true })
        {
            _hintTitle.Text = "Здесь появится текст песни";
            _hintDetail.Text = "Остров видит Spotify, браузеры, Яндекс Музыку, AIMP, Winamp и любые плееры Windows.";
            return;
        }

        var detail = string.Join(" · ", new[] { track.Album, track.SourceName }.Where(part => part.Length > 0));
        if (!options.HomeShowLyrics || !options.LyricsEnabled)
            (_hintTitle.Text, _hintDetail.Text) = (track.Album.Length > 0 ? track.Album : track.Title, track.SourceName);
        else if (!_services.License.Allows(ProFeature.SyncedLyrics))
            (_hintTitle.Text, _hintDetail.Text) = ("Текст песен в такт — в Pro", detail);
        else if (_lyricsLoading)
            (_hintTitle.Text, _hintDetail.Text) = ("Ищу текст…", detail);
        else if (_document.Instrumental)
            (_hintTitle.Text, _hintDetail.Text) = ("Инструментальная композиция", detail);
        else
            (_hintTitle.Text, _hintDetail.Text) = ("Текст не найден", detail);
    }

    // ── Сетка инструментов ───────────────────────────────────────────────────

    private void BuildTools()
    {
        _tools.Children.Clear();
        _tiles.Clear();
        foreach (var id in _services.Settings.Current.HomeTools.Take(8))
        {
            var tool = _panel.Actions.Find(id);
            if (tool is null)
                continue;

            var locked = tool.Feature is { } feature && !_services.License.Allows(feature);
            var icon = Ui.Icon(locked ? Icons.Lock : tool.Glyph, 19, locked ? Ui.Faint : Ui.Text);
            var plate = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)),
                Child = icon,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = tool.Title,
                FontSize = 10.8,
                FontFamily = Ui.TextFont,
                Foreground = locked ? Ui.Faint : Ui.Muted,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                LineHeight = 13,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                MaxHeight = 27,
                Margin = new Thickness(0, 7, 0, 0)
            };
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            content.Children.Add(plate);
            content.Children.Add(label);

            var button = Ui.BareButton(content, () => _panel.Actions.Run(id), new Thickness(2, 8, 2, 4));
            button.Width = 79;
            button.Height = 99;
            button.Margin = new Thickness(1, 0, 1, 4);
            button.ToolTip = tool.Hint;
            _tools.Children.Add(button);
            _tiles[id] = (icon, label, plate);
        }

        UpdateRecordTile();
    }

    private void UpdateRecordTile()
    {
        if (!_tiles.TryGetValue("record", out var tile))
            return;

        var recording = _services.Recorder.IsRecording;
        tile.Plate.Background = recording ? Ui.Danger : new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));
        tile.Icon.Text = recording ? Icons.Stop : Icons.Record;
        tile.Label.Text = recording ? "Стоп " + Ui.Clock(_services.Recorder.Elapsed) : "Запись экрана";
    }
}
