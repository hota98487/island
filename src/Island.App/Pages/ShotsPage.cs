using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Capture;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;

namespace Island.App.Pages;

/// <summary>
/// История снимков и записей экрана: всё, что лежит в папке снимков, с поиском по названию и дате.
/// Щелчок открывает снимок в редакторе, перетаскивание — отдаёт файл в другую программу.
/// </summary>
internal sealed class ShotsPage : PageBase
{
    private const int Limit = 80;

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".mp4"];

    private readonly TextBox _search = Ui.Box("Поиск: название, «13 ноября», «запись»");
    private readonly WrapPanel _tiles = new();
    private readonly TextBlock _count = Ui.Label("", 12, Ui.Faint);
    private readonly TextBlock _empty = Empty("");
    private List<FileInfo> _files = [];
    private Point _dragStart;
    private int _generation;
    private int _request;
    private readonly SemaphoreSlim _decoders = new(3);

    public ShotsPage(PanelView panel) : base(panel, "shots", 340)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = Ui.Columns("auto", "*", "auto", "auto");
        bar.Margin = new Thickness(0, 0, 0, 8);
        bar.Children.Add(Ui.Label("Снимки", 16, weight: FontWeights.SemiBold).Margin(2, 0, 14, 0).At(0, 0));
        IslandInput.Attach(_search, panel.Window);
        _search.TextChanged += (_, _) => Render();
        bar.Children.Add(_search.At(0, 1));
        bar.Children.Add(_count.Margin(12, 0, 8, 0).At(0, 2));
        bar.Children.Add(Ui.IconButton(Icons.Folder, () => IslandActions.OpenExternal(Services.CaptureFolder), "Открыть папку снимков", 32, 14).At(0, 3));
        Root.Children.Add(bar.At(0, 0));

        Root.Children.Add(Ui.Scroll(_tiles).At(1, 0));
        _empty.Visibility = Visibility.Collapsed;
        Root.Children.Add(_empty.At(1, 0));
    }

    protected override void Shown() => _ = ReloadAsync();

    protected override void Hidden()
    {
        _generation++;
        _request++;
        _tiles.Children.Clear();
        _files.Clear();
    }

    private async Task ReloadAsync()
    {
        var request = ++_request;
        var folder = Services.CaptureFolder;
        try
        {
            var files = await Task.Run(() => new DirectoryInfo(folder)
                .EnumerateFiles()
                .Where(file => Extensions.Contains(file.Extension.ToLowerInvariant()))
                .OrderByDescending(file => file.LastWriteTime)
                .Take(400)
                .ToList());
            if (!IsShown || request != _request)
                return;
            _files = files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!IsShown || request != _request)
                return;
            _files = [];
        }

        Render();
    }

    private void Render()
    {
        var generation = ++_generation;
        var query = _search.Text.Trim();
        var found = _files.Where(file => Matches(file, query)).ToList();
        _tiles.Children.Clear();
        foreach (var file in found.Take(Limit))
            _tiles.Children.Add(Tile(file, generation));

        _count.Text = found.Count == 0 ? "" : found.Count > Limit ? $"{Limit} из {found.Count}" : $"{found.Count} шт.";
        _empty.Text = query.Length > 0 ? "Ничего не найдено." : "Снимков пока нет. Сделайте снимок области или всего экрана — он появится здесь.";
        _empty.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Каждое слово запроса должно найтись в названии файла или в дате, написанной словами.</summary>
    private static bool Matches(FileInfo file, string query)
    {
        if (query.Length == 0)
            return true;

        var time = file.LastWriteTime;
        var haystack = string.Join(' ', file.Name, time.ToString("d MMMM yyyy dddd", Russian), time.ToString("dd.MM.yyyy"),
            file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? "запись видео" : "снимок картинка");
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => haystack.Contains(word, StringComparison.CurrentCultureIgnoreCase));
    }

    private UIElement Tile(FileInfo file, int generation)
    {
        var video = file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        var preview = new Border
        {
            Width = 150,
            Height = 92,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Chip,
            Child = Ui.Icon(video ? Icons.Video : Icons.Picture, 24, Ui.Faint)
        };
        if (!video)
            _ = LoadPreviewAsync(file.FullName, preview, generation);

        var caption = Ui.Label(Ui.Ago(file.LastWriteTime) + (video ? " · запись" : ""), 11.5, Ui.Muted);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        caption.Margin = new Thickness(0, 5, 0, 0);

        var content = new StackPanel { Width = 150 };
        content.Children.Add(preview);
        content.Children.Add(caption);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 6, 0), Opacity = 0 };
        if (!video)
            buttons.Children.Add(Round(Icons.Copy, "Скопировать снимок", () => CopyImage(file.FullName)));
        buttons.Children.Add(Round(Icons.Folder, "Показать в папке", () => IslandActions.Reveal(file.FullName)));
        buttons.Children.Add(Round(Icons.Delete, "Удалить в корзину", () => Delete(file)));

        var button = Ui.BareButton(content, () => Open(file, video), new Thickness(5, 5, 5, 6));
        button.ToolTip = $"{file.Name}\n{file.LastWriteTime.ToString("d MMMM yyyy, HH:mm", Russian)}";
        var cell = new Grid { Margin = new Thickness(0, 0, 4, 4) };
        cell.Children.Add(button);
        cell.Children.Add(buttons);
        cell.MouseEnter += (_, _) => buttons.Opacity = 1;
        cell.MouseLeave += (_, _) => buttons.Opacity = 0;

        button.PreviewMouseLeftButtonDown += (_, args) => _dragStart = args.GetPosition(null);
        button.PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed || !File.Exists(file.FullName))
                return;

            var moved = args.GetPosition(null) - _dragStart;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            using (Panel.Window.HoldOpen("drag-out"))
                DragDrop.DoDragDrop(button, new DataObject(DataFormats.FileDrop, new[] { file.FullName }), DragDropEffects.Copy);
        };
        return cell;
    }

    private static Button Round(string glyph, string tip, Action click)
    {
        var button = Ui.IconButton(glyph, click, tip, 24, 11);
        button.Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x1C, 0x1C, 0x1E));
        button.Margin = new Thickness(3, 0, 0, 0);
        return button;
    }

    private async Task LoadPreviewAsync(string path, Border preview, int generation)
    {
        await _decoders.WaitAsync();
        try
        {
            if (generation != _generation)
                return;
            var pixels = (int)Math.Ceiling(preview.Width * VisualTreeHelper.GetDpi(View).DpiScaleX);
            var image = await Task.Run(() => Ui.ImageFile(path, pixels));
            if (image is null || generation != _generation)
                return;
            preview.Child = null;
            preview.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        }
        finally
        {
            _decoders.Release();
        }
    }

    private void Open(FileInfo file, bool video)
    {
        if (!File.Exists(file.FullName))
        {
            _ = ReloadAsync();
            return;
        }

        if (video || Ui.ImageFile(file.FullName) is not { } bitmap)
        {
            IslandActions.OpenExternal(file.FullName);
            return;
        }

        new EditorWindow(Services, bitmap, file.FullName).Show();
    }

    private void CopyImage(string path)
    {
        if (Ui.ImageFile(path) is not { } bitmap)
            return;

        Services.CopyImage(bitmap);
        Services.Notify("Снимок в буфере", Icons.Copy);
    }

    private void Delete(FileInfo file)
    {
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                file.FullName,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            Services.Notify("Снимок в корзине", Icons.Delete, "info");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Services.Notify("Не удалось удалить файл", Icons.Warning, "warn");
        }

        _ = ReloadAsync();
    }
}
