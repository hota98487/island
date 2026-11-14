using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Platform.Storage;

namespace Island.App.Pages;

/// <summary>
/// Шаблоны текста: частые фразы, почты, адреса, подписи. Щелчок по шаблону вставляет его
/// в окно, где вы работали. В тексте можно использовать {дата}, {время} и {буфер}.
/// </summary>
internal sealed class SnippetsPage : PageBase
{
    private readonly TextBox _search = Ui.Box("Поиск по шаблонам");
    private readonly StackPanel _list = new();
    private readonly Border _editor = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox _title = Ui.Box("Название, например «Моя почта»");
    private readonly TextBox _body = Ui.Box("Текст шаблона. Подстановки: {дата}, {время}, {буфер}");
    private readonly Button _delete;
    private long? _editing;

    public SnippetsPage(PanelView panel) : base(panel, "snippets", 360)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = Ui.Columns("*", "auto");
        IslandInput.Attach(_search, panel.Window);
        _search.TextChanged += (_, _) => Reload();
        bar.Children.Add(_search.At(0, 0));
        var add = Ui.ChipButton(Icons.Add, "Новый шаблон", () => Edit(null));
        add.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(add.At(0, 1));
        Root.Children.Add(bar.At(0, 0));

        // Редактор: название, текст и кнопки. Появляется над списком.
        IslandInput.Attach(_title, panel.Window);
        IslandInput.Attach(_body, panel.Window);
        _body.AcceptsReturn = true;
        _body.TextWrapping = TextWrapping.Wrap;
        _body.Height = 86;
        _body.VerticalContentAlignment = VerticalAlignment.Top;
        _body.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var save = Ui.ChipButton(Icons.Save, "Сохранить", SaveEditor);
        save.Tag = "on";
        buttons.Children.Add(save);
        var cancel = Ui.ChipButton(null, "Отмена", CloseEditor);
        cancel.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(cancel);
        _delete = Ui.ChipButton(Icons.Delete, "Удалить", DeleteEditing);
        _delete.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(_delete);
        buttons.Children.Add(Ui.Label("Ctrl+Enter — сохранить", 11.5, Ui.Faint).Margin(12, 0, 0, 0));

        var form = new StackPanel();
        form.Children.Add(_title);
        form.Children.Add(_body.Margin(0, 6, 0, 0));
        form.Children.Add(buttons);
        _editor.Child = form;
        _editor.Margin = new Thickness(0, 10, 0, 0);
        Root.Children.Add(_editor.At(1, 0));

        foreach (var box in new[] { _title, _body })
        {
            box.PreviewKeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                {
                    args.Handled = true;
                    SaveEditor();
                }
            };
        }

        var scroll = Ui.Scroll(_list);
        scroll.Margin = new Thickness(0, 8, 0, 0);
        Root.Children.Add(scroll.At(2, 0));

        Services.Snippets.Changed += () =>
        {
            if (IsShown)
                Reload();
        };
    }

    protected override void Shown() => Reload();

    protected override void Hidden()
    {
        if (_editor.Visibility == Visibility.Visible && _body.Text.Trim().Length > 0)
            SaveEditor();
    }

    private void Reload()
    {
        _list.Children.Clear();
        var entries = Services.Snippets.List(_search.Text);
        foreach (var entry in entries)
            _list.Children.Add(Row(entry));

        if (entries.Count == 0)
        {
            _list.Children.Add(Empty(_search.Text.Length > 0
                ? "Ничего не найдено."
                : "Шаблонов пока нет. Добавьте то, что часто печатаете: почту, адрес, подпись, ответ клиенту. Щелчок по шаблону вставит его в окно, где вы работаете."));
        }
    }

    private UIElement Row(SnippetEntry entry)
    {
        var row = Ui.Columns("34", "*", "auto", "auto");
        row.MinHeight = 40;
        row.Children.Add(Ui.Icon(Icons.Snippet, 15, Ui.Faint).At(0, 0));

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Label(entry.Title, 13, weight: FontWeights.Medium));
        var preview = entry.Body.ReplaceLineEndings(" ").Trim();
        if (preview.Length > 0 && preview != entry.Title)
            text.Children.Add(Ui.Label(preview.Length > 120 ? preview[..120] + "…" : preview, 11.5, Ui.Faint));
        row.Children.Add(text.At(0, 1));

        row.Children.Add(Ui.IconButton(Icons.Copy, () =>
        {
            Services.CopyText(Expand(entry));
            Services.Snippets.MarkUsed(entry.Id);
            Services.Notify("Шаблон скопирован", Icons.Copy);
        }, "Скопировать, не вставляя", 28, 12).At(0, 2));
        row.Children.Add(Ui.IconButton(Icons.Edit, () => Edit(entry), "Изменить", 28, 12).At(0, 3));

        var button = Ui.BareButton(row, () => Paste(entry), new Thickness(8, 3, 4, 3));
        button.ToolTip = "Вставить в активное окно";
        return button;
    }

    private string Expand(SnippetEntry entry) => SnippetStore.Expand(entry.Body, IslandServices.ClipboardText(), DateTime.Now);

    private void Paste(SnippetEntry entry)
    {
        var text = Expand(entry);
        var target = Panel.Window.PasteTarget;
        Panel.Window.EndTextInput(restoreFocus: false);
        Services.PasteText(text, target);
        Services.Snippets.MarkUsed(entry.Id);
        Services.Notify("Вставлено: " + entry.Title, Icons.Paste);
        if (!Panel.Window.IsPinned)
            Panel.Window.Collapse();
    }

    private void Edit(SnippetEntry? entry)
    {
        _editing = entry?.Id;
        _title.Text = entry?.Title ?? "";
        _body.Text = entry?.Body ?? "";
        _delete.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        _editor.Visibility = Visibility.Visible;
        SetHeight(470);
        Panel.Window.BeginTextInput(entry is null ? _title : _body);
    }

    private void SaveEditor()
    {
        var body = _body.Text;
        if (body.Trim().Length == 0)
        {
            Services.Notify("Текст шаблона пустой", Icons.Warning, "warn");
            return;
        }

        Services.Snippets.Save(_editing, _title.Text, body);
        Services.Notify(_editing is null ? "Шаблон добавлен" : "Шаблон сохранён", Icons.Check);
        CloseEditor();
    }

    private void DeleteEditing()
    {
        if (_editing is { } id)
            Services.Snippets.Delete(id);
        CloseEditor();
    }

    private void CloseEditor()
    {
        _editing = null;
        _title.Text = "";
        _body.Text = "";
        _editor.Visibility = Visibility.Collapsed;
        SetHeight(360);
        Reload();
    }
}
