using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Platform.Shell;

namespace Island.App.Pages;

/// <summary>Недавние файлы: документы и картинки, которые вы открывали, и свежие загрузки.</summary>
internal sealed class RecentPage : PageBase
{
    private static readonly Dictionary<string, ImageSource?> Thumbs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сбрасывает кэш миниатюр: при следующем показе они загрузятся заново.</summary>
    internal static void ReleaseThumbs() => Thumbs.Clear();

    private static readonly (string Kind, string Title)[] Filters =
    [
        ("", "Все"),
        ("document", "Документы"),
        ("image", "Картинки"),
        ("download", "Загрузки")
    ];

    private readonly StackPanel _list = new();
    private readonly Dictionary<string, Button> _filters = [];
    private IReadOnlyList<RecentFile> _files = [];
    private string _kind = "";
    private bool _loading;

    public RecentPage(PanelView panel) : base(panel, "recent", 360)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = Ui.Columns("auto", "*", "auto", "auto");
        bar.Children.Add(Ui.Label("Недавние файлы", 16, weight: FontWeights.SemiBold).Margin(2, 0, 14, 0).At(0, 0));
        var filters = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (kind, title) in Filters)
        {
            var chip = Ui.ChipButton(null, title, () =>
            {
                _kind = kind;
                Render();
            });
            chip.Margin = new Thickness(0, 0, 4, 0);
            _filters[kind] = chip;
            filters.Children.Add(chip);
        }

        bar.Children.Add(filters.At(0, 1));
        bar.Children.Add(Ui.IconButton(Icons.Folder, () => IslandActions.OpenExternal(RecentFiles.DownloadsFolder), "Открыть «Загрузки»", 30, 13).At(0, 2));
        bar.Children.Add(Ui.IconButton(Icons.Refresh, () => _ = LoadAsync(), "Обновить", 30, 13).At(0, 3));
        Root.Children.Add(bar.At(0, 0));

        var scroll = Ui.Scroll(_list);
        scroll.Margin = new Thickness(0, 10, 0, 0);
        Root.Children.Add(scroll.At(1, 0));
    }

    protected override void Shown() => _ = LoadAsync();

    private async Task LoadAsync()
    {
        if (_loading)
            return;

        _loading = true;
        try
        {
            if (_files.Count == 0)
            {
                _list.Children.Clear();
                _list.Children.Add(Empty("Собираю недавние файлы…"));
            }

            _files = await RecentFiles.LoadAsync();
            Render();
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private void Render()
    {
        foreach (var (kind, chip) in _filters)
            chip.Tag = kind == _kind ? "on" : null;

        var files = _kind switch
        {
            "" => _files,
            "download" => _files.Where(file => file.FromDownloads).ToList(),
            _ => _files.Where(file => file.Kind == _kind).ToList()
        };

        _list.Children.Clear();
        foreach (var file in files.Take(60))
            _list.Children.Add(Row(file));

        if (files.Count == 0)
        {
            _list.Children.Add(Empty(_kind switch
            {
                "download" => "В «Загрузках» пусто.",
                "image" => "Недавно открытых картинок нет.",
                "document" => "Недавно открытых документов нет.",
                _ => "Недавних файлов нет. Windows запоминает файлы, которые вы открываете, — они появятся здесь."
            }));
        }
    }

    private UIElement Row(RecentFile file)
    {
        var row = Ui.Columns("42", "*", "auto", "auto");
        row.MinHeight = 42;

        var thumb = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(7),
            Background = Ui.Chip,
            ClipToBounds = true,
            Child = Ui.Icon(file.Kind switch
            {
                "image" => Icons.Picture,
                "video" => Icons.Video,
                "audio" => Icons.Music,
                "archive" => Icons.Folder,
                _ => Icons.Document
            }, 14, Ui.Muted)
        };
        row.Children.Add(thumb.At(0, 0));
        _ = LoadThumbAsync(file, thumb);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) };
        text.Children.Add(Ui.Label(file.Name, 13, weight: FontWeights.Medium));
        var folder = Path.GetDirectoryName(file.Path) ?? "";
        var place = file.FromDownloads ? "Загрузки" : Path.GetFileName(folder) is { Length: > 0 } name ? name : folder;
        text.Children.Add(Ui.Label($"{place}  ·  {Ui.Ago(file.When)}", 11.5, Ui.Faint));
        text.ToolTip = file.Path;
        row.Children.Add(text.At(0, 1));

        row.Children.Add(Ui.IconButton(Icons.Copy, () =>
        {
            Services.CopyText(file.Path);
            Services.Notify("Путь скопирован", Icons.Copy);
        }, "Скопировать путь", 28, 12).At(0, 2));
        row.Children.Add(Ui.IconButton(Icons.Folder, () => IslandActions.Reveal(file.Path), "Показать в папке", 28, 12).At(0, 3));

        var button = Ui.BareButton(row, () => Open(file), new Thickness(6, 2, 4, 2));
        button.ToolTip = "Открыть";
        return button;
    }

    private void Open(RecentFile file)
    {
        if (!File.Exists(file.Path))
        {
            Services.Notify("Файла уже нет на месте", Icons.Warning, "warn");
            _ = LoadAsync();
            return;
        }

        IslandActions.OpenExternal(file.Path);
        if (!Panel.Window.IsPinned)
            Panel.Window.Collapse();
    }

    private static async Task LoadThumbAsync(RecentFile file, Border host)
    {
        if (!Thumbs.TryGetValue(file.Path, out var source))
        {
            var image = await Task.Run(() => ShellThumbnail.Get(file.Path, 64, iconOnly: file.Kind is not ("image" or "video")));
            source = image is null ? null : Ui.Bitmap(image);
            Thumbs[file.Path] = source;
        }

        if (source is null)
            return;

        host.Background = new ImageBrush(source) { Stretch = file.Kind is "image" or "video" ? Stretch.UniformToFill : Stretch.Uniform };
        host.Child = null;
        if (file.Kind is not ("image" or "video"))
        {
            host.Background = Brushes.Transparent;
            host.Child = new Image { Source = source, Width = 26, Height = 26 };
        }
    }
}
