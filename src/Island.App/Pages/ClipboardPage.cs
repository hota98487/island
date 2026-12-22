using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Platform.Shelf;
using Island.Platform.Shell;
using Island.Platform.Storage;

namespace Island.App.Pages;

/// <summary>История буфера обмена: поиск, фильтры, закрепление. Щелчок по записи вставляет её в активное окно.</summary>
internal sealed class ClipboardPage : PageBase
{
    private readonly TextBox _search = Ui.Box("Поиск по буферу");
    private readonly StackPanel _list = new();
    private readonly Dictionary<string, Button> _filters = [];
    private readonly StackPanel _aiBar = new() { Orientation = Orientation.Horizontal };
    private string? _kind;

    public ClipboardPage(PanelView panel) : base(panel, "clipboard", 372)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = Ui.Columns("*", "auto", "auto", "auto");
        IslandInput.Attach(_search, panel.Window);
        _search.TextChanged += (_, _) => Reload();
        bar.Children.Add(_search.At(0, 0));

        var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
        foreach (var (kind, title) in new[] { ("", "Всё"), ("text", "Текст"), ("image", "Картинки"), ("pinned", "Закреплённые") })
        {
            var button = Ui.ChipButton(null, title, () =>
            {
                _kind = kind.Length == 0 ? null : kind;
                Reload();
            });
            button.Margin = new Thickness(0, 0, 4, 0);
            _filters[kind] = button;
            filters.Children.Add(button);
        }

        bar.Children.Add(filters.At(0, 1));
        bar.Children.Add(Ui.IconButton(Icons.Delete, () =>
        {
            Services.Clips.Clear();
            Services.Notify("История очищена, закреплённое осталось", Icons.Delete, "info");
        }, "Очистить всё, кроме закреплённого", 32, 14).At(0, 2));
        bar.Children.Add(Ui.IconButton(Icons.Snippet, () => Panel.Navigate("snippets"), "Шаблоны текста", 32, 14).At(0, 3));
        Root.Children.Add(bar.At(0, 0));

        // Действия ИИ для последнего скопированного текста.
        _aiBar.Margin = new Thickness(0, 8, 0, 0);
        Root.Children.Add(_aiBar.At(1, 0));

        var scroll = Ui.Scroll(_list);
        scroll.Margin = new Thickness(0, 8, 0, 0);
        Root.Children.Add(scroll.At(2, 0));

        Services.Clips.Changed += () =>
        {
            if (IsShown)
                Reload();
        };
    }

    protected override void Shown() => Reload();

    protected override void Hidden()
    {
        _list.Children.Clear();
        _aiBar.Children.Clear();
    }

    internal FrameworkElement SearchBox => _search;

    private void Reload()
    {
        foreach (var (kind, button) in _filters)
            button.Tag = kind == (_kind ?? "") ? "on" : null;

        BuildAiBar();
        _list.Children.Clear();
        var entries = Services.Clips.Search(_search.Text, _kind, 80);
        foreach (var entry in entries)
            _list.Children.Add(Row(entry));

        if (entries.Count == 0)
        {
            UIElement state;
            if (_search.Text.Length > 0)
                state = EmptyState(Icons.Search, "Ничего не найдено", "Попробуйте другой запрос или сбросьте фильтр выше", boxHeight: 150);
            else if (!Services.Settings.Current.ClipboardHistory)
                state = EmptyState(Icons.Lock, "История буфера выключена", "Включите её в настройках «Данные и буфер», чтобы сохранять скопированное", boxHeight: 150);
            else
                state = EmptyState(Icons.Clipboard, "Буфер пока пуст", "Скопируйте текст или картинку — они появятся здесь. Щелчок вставляет запись в активное окно", boxHeight: 150);

            _list.Children.Add(state);
        }

        SetHeight(entries.Count == 0
            ? FitListHeight(2, 154, 222, 272)
            : FitListHeight(2, Math.Min(entries.Count, 7) * 50 + 8, 220, 372));
    }

    /// <summary>Полоска «последний текст → перевести, исправить, сократить, объяснить».</summary>
    private void BuildAiBar()
    {
        _aiBar.Children.Clear();
        var latest = Services.Clips.Search(null, "text", 1).FirstOrDefault()?.Text?.Trim();
        _aiBar.Visibility = string.IsNullOrEmpty(latest) ? Visibility.Collapsed : Visibility.Visible;
        if (string.IsNullOrEmpty(latest))
            return;

        _aiBar.Children.Add(Ui.Icon(Icons.Sparkle, 13, Ui.Accent).Margin(4, 0, 8, 0));
        _aiBar.Children.Add(Ui.Label("Последний текст:", 12.5, Ui.Muted).Margin(0, 0, 8, 0));
        foreach (var (id, title, glyph) in IslandActions.AiActions)
        {
            var chip = Ui.ChipButton(glyph, title, () => Panel.Actions.RunAi(id, latest));
            chip.Padding = new Thickness(10, 5, 11, 5);
            chip.Margin = new Thickness(0, 0, 6, 0);
            _aiBar.Children.Add(chip);
        }
    }

    private void ShowAiMenu(FrameworkElement anchor, string text)
    {
        var entries = IslandActions.AiActions
            .Select(action => new MenuEntry(action.Title, () => Panel.Actions.RunAi(action.Id, text), action.Glyph))
            .ToList();
        Panel.ShowMenu(anchor, entries, 210);
    }

    private UIElement Row(ClipboardEntry entry)
    {
        var row = Ui.Columns("46", "*", "auto", "auto", "auto", "auto");
        row.MinHeight = 40;

        if (entry.Kind == "image")
        {
            var thumb = new Border
            {
                Width = 38,
                Height = 30,
                CornerRadius = new CornerRadius(6),
                Background = Ui.ImageFile(entry.ImagePath, 96) is { } image ? new ImageBrush(image) { Stretch = Stretch.UniformToFill } : Ui.Chip,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            row.Children.Add(thumb.At(0, 0));
            row.Children.Add(Ui.Label("Изображение", 13, Ui.Muted).At(0, 1));
        }
        else
        {
            var text = (entry.Text ?? "").Trim();
            var isLink = Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
            row.Children.Add(Ui.Icon(isLink ? Icons.Link : Icons.Document, 15, Ui.Faint).At(0, 0));
            var label = Ui.Label(Preview(text), 13);
            label.TextWrapping = TextWrapping.Wrap;
            label.MaxHeight = 36;
            row.Children.Add(label.At(0, 1));

            if (!isLink && text.Length >= 3)
            {
                Button? ai = null;
                ai = Ui.IconButton(Icons.Sparkle, () => ShowAiMenu(ai!, text), "Перевести, исправить, сократить, объяснить", 28, 12);
                row.Children.Add(ai.At(0, 5));
            }
        }

        row.Children.Add(Ui.Label(Ui.Ago(entry.Created), 11.5, Ui.Faint).Margin(10, 0, 6, 0).At(0, 2));

        var pin = Ui.IconButton(entry.Pinned ? Icons.Pinned : Icons.Pin, () => Services.Clips.SetPinned(entry.Id, !entry.Pinned), entry.Pinned ? "Открепить" : "Закрепить", 28, 12);
        if (entry.Pinned)
            pin.Foreground = Ui.Accent;
        row.Children.Add(pin.At(0, 3));
        row.Children.Add(Ui.IconButton(Icons.Close, () => Services.Clips.Delete(entry.Id), "Удалить", 28, 10).At(0, 4));

        var button = Ui.BareButton(row, () => Paste(entry), new Thickness(8, 3, 4, 3));
        button.ToolTip = entry.Kind == "image" ? "Вставить изображение" : "Вставить в активное окно";
        return button;
    }

    private void Paste(ClipboardEntry entry)
    {
        var target = Panel.Window.PasteTarget;
        Panel.Window.EndTextInput(restoreFocus: false);
        Services.Paste(entry, target);
        Services.Notify("Вставлено", Icons.Paste);
        if (!Panel.Window.IsPinned)
            Panel.Window.Collapse();
    }

    private static string Preview(string text)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length > 180 ? flat[..180] + "…" : flat;
    }
}

/// <summary>Полка: временное место для файлов. Бросьте файл на остров, потом перетащите его с полки куда нужно.</summary>
internal sealed class ShelfPage : PageBase
{
    private readonly WrapPanel _tiles = new();
    private readonly TextBlock _count = Ui.Label("", 12, Ui.Faint);
    private readonly TextBlock _empty = Empty("Полка пустая. Перетащите файл, картинку или выделенный текст на остров — он полежит здесь, пока не понадобится.");
    private Point _dragStart;

    public ShelfPage(PanelView panel) : base(panel, "shelf", 300)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var clear = Ui.ChipButton(Icons.Delete, "Очистить", () => Services.Shelf.Clear());
        clear.Margin = new Thickness(10, 0, 0, 0);
        Root.Children.Add(Header("Полка", _count, clear).At(0, 0));
        Root.Children.Add(Ui.Scroll(_tiles).At(1, 0));
        _empty.Visibility = Visibility.Collapsed;
        Root.Children.Add(_empty.At(1, 0));

        Services.Shelf.Changed += () =>
        {
            if (IsShown)
                Reload();
        };
    }

    protected override void Shown() => Reload();

    private void Reload()
    {
        _tiles.Children.Clear();
        var items = Services.Shelf.List();
        _count.Text = items.Count == 0 ? "" : $"{items.Count} шт.";
        foreach (var item in items)
            _tiles.Children.Add(Tile(item));

        _empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private UIElement Tile(ShelfItem item)
    {
        var preview = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Center };
        var fallback = Ui.Icon(item.IsFolder ? Icons.Folder : Icons.Document, 26, Ui.Muted);
        preview.Child = fallback;
        _ = LoadPreviewAsync(item, preview);

        var name = new TextBlock
        {
            Text = item.Name,
            FontSize = 11.5,
            FontFamily = Ui.TextFont,
            Foreground = item.Exists ? Ui.Text : Ui.Faint,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            MaxHeight = 30,
            Margin = new Thickness(2, 6, 2, 0)
        };

        var content = new StackPanel { Width = 96 };
        content.Children.Add(preview);
        content.Children.Add(name);

        var remove = Ui.IconButton(Icons.Close, () => Services.Shelf.Remove(item), "Убрать с полки", 20, 8);
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Background = Ui.Field;
        remove.Opacity = 0;

        var cell = new Grid { Margin = new Thickness(0, 0, 6, 6) };
        var button = Ui.BareButton(content, () => { }, new Thickness(4, 8, 4, 8));
        button.ToolTip = item.Exists ? item.Path : "Файл перемещён или удалён";
        cell.Children.Add(button);
        cell.Children.Add(remove);
        cell.MouseEnter += (_, _) => remove.Opacity = 1;
        cell.MouseLeave += (_, _) => remove.Opacity = 0;

        button.PreviewMouseLeftButtonDown += (_, args) => _dragStart = args.GetPosition(null);
        button.MouseDoubleClick += (_, _) =>
        {
            if (item.Exists)
                IslandActions.OpenExternal(item.Path);
        };
        button.PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed || !item.Exists)
                return;

            var moved = args.GetPosition(null) - _dragStart;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            // Пока идёт перетаскивание, панель не сворачивается, даже если курсор ушёл с острова.
            using (Panel.Window.HoldOpen("drag-out"))
            {
                var data = new DataObject(DataFormats.FileDrop, new[] { item.Path });
                var effect = DragDrop.DoDragDrop(button, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
                if (effect == DragDropEffects.Move && !item.Exists)
                    Services.Shelf.Remove(item);
            }
        };
        return cell;
    }

    private static async Task LoadPreviewAsync(ShelfItem item, Border preview)
    {
        if (!item.Exists)
            return;

        var image = await Task.Run(() => ShellThumbnail.Get(item.Path, 112));
        if (image is null)
            return;

        preview.Child = new Image { Source = Ui.Bitmap(image), Stretch = Stretch.Uniform };
    }
}
