using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Island.App.Controls;
using Island.App.Host;
using Island.Core.Text;

namespace Island.App.Pages;

/// <summary>Превращает разобранный Markdown в элементы интерфейса: абзацы, списки, код, таблицы.</summary>
internal static class MarkdownView
{
    private const double FontSize = 13.5;

    private static readonly SolidColorBrush CodeBack = new(Color.FromRgb(0x12, 0x12, 0x14));
    private static readonly SolidColorBrush InlineCodeBack = new(Color.FromArgb(0x22, 255, 255, 255));

    /// <param name="copy">Как скопировать текст (кнопка у блока кода).</param>
    public static StackPanel Render(string text, Action<string> copy)
    {
        var panel = new StackPanel();
        Fill(panel, text, copy);
        return panel;
    }

    public static void Fill(StackPanel panel, string text, Action<string> copy)
    {
        panel.Children.Clear();
        foreach (var block in Markdown.Parse(text))
        {
            switch (block.Kind)
            {
                case MdBlockKind.Heading:
                    var heading = Text(block.Inlines, block.Level <= 1 ? 17 : block.Level == 2 ? 15.5 : 14.5);
                    heading.FontWeight = FontWeights.SemiBold;
                    heading.Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 8, 0, 5);
                    panel.Children.Add(heading);
                    break;

                case MdBlockKind.Code:
                    panel.Children.Add(CodeBlock(block, copy));
                    break;

                case MdBlockKind.ListItem:
                    var item = Ui.Columns("auto", "*");
                    item.Margin = new Thickness(2 + block.Level * 16, 0, 0, 4);
                    var marker = Ui.Label(block.Marker, FontSize, Ui.Muted);
                    marker.VerticalAlignment = VerticalAlignment.Top;
                    marker.MinWidth = 14;
                    marker.Margin = new Thickness(0, 0, 7, 0);
                    item.Children.Add(marker.At(0, 0));
                    item.Children.Add(Text(block.Inlines, FontSize).At(0, 1));
                    panel.Children.Add(item);
                    break;

                case MdBlockKind.Quote:
                    var quote = Text(block.Inlines, FontSize);
                    quote.Foreground = Ui.Muted;
                    panel.Children.Add(new Border
                    {
                        Child = quote,
                        BorderBrush = Ui.Faint,
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(10, 2, 0, 2),
                        Margin = new Thickness(0, 2, 0, 8)
                    });
                    break;

                case MdBlockKind.Rule:
                    panel.Children.Add(new Border { Height = 1, Background = Ui.Stroke, Margin = new Thickness(0, 6, 0, 10) });
                    break;

                case MdBlockKind.Table:
                    panel.Children.Add(Table(block));
                    break;

                default:
                    var paragraph = Text(block.Inlines, FontSize);
                    paragraph.Margin = new Thickness(0, 0, 0, 8);
                    panel.Children.Add(paragraph);
                    break;
            }
        }

        // У последнего блока нижний отступ лишний.
        if (panel.Children.Count > 0 && panel.Children[^1] is FrameworkElement last)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
    }

    private static TextBlock Text(IReadOnlyList<MdInline> inlines, double size)
    {
        var block = new TextBlock
        {
            FontSize = size,
            FontFamily = Ui.TextFont,
            Foreground = Ui.Text,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = size * 1.48,
            LineStackingStrategy = LineStackingStrategy.MaxHeight
        };

        foreach (var inline in inlines)
        {
            Inline element;
            if (inline.Link is { } link)
            {
                var hyperlink = new Hyperlink(new Run(inline.Text)) { Foreground = Ui.Accent, TextDecorations = null, Focusable = false, ToolTip = link };
                hyperlink.Click += (_, _) => IslandActions.OpenExternal(link);
                element = hyperlink;
            }
            else
            {
                var run = new Run(inline.Text);
                if (inline.Code)
                {
                    run.FontFamily = Ui.MonoFont;
                    run.FontSize = size - 0.5;
                    run.Background = InlineCodeBack;
                }

                element = run;
            }

            if (inline.Bold)
                element.FontWeight = FontWeights.SemiBold;
            if (inline.Italic)
                element.FontStyle = FontStyles.Italic;
            if (inline.Strike)
                element.TextDecorations = TextDecorations.Strikethrough;
            block.Inlines.Add(element);
        }

        return block;
    }

    private static UIElement CodeBlock(MdBlock block, Action<string> copy)
    {
        var header = Ui.Columns("*", "auto");
        header.Children.Add(Ui.Label(block.Language.Length > 0 ? block.Language : "код", 11, Ui.Faint).At(0, 0));
        header.Children.Add(Ui.IconButton(Icons.Copy, () => copy(block.Code), "Скопировать код", 24, 11).At(0, 1));

        var code = new TextBlock
        {
            Text = block.Code,
            FontFamily = Ui.MonoFont,
            FontSize = 12.5,
            Foreground = Ui.Text,
            LineHeight = 18
        };
        var scroll = new ScrollViewer
        {
            Content = code,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Padding = new Thickness(0, 0, 0, 2)
        };

        var content = new StackPanel();
        content.Children.Add(header);
        content.Children.Add(Ui.PassWheel(scroll));
        return new Border
        {
            Child = content,
            Background = CodeBack,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 6, 8, 10),
            Margin = new Thickness(0, 2, 0, 8)
        };
    }

    private static UIElement Table(MdBlock block)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 8) };
        var columns = block.Rows.Max(row => row.Count);
        for (var i = 0; i < columns; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        for (var r = 0; r < block.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < block.Rows[r].Count; c++)
            {
                var cell = Text(Markdown.ParseInline(block.Rows[r][c]), 12.5);
                cell.MaxWidth = 260;
                if (r == 0)
                    cell.FontWeight = FontWeights.SemiBold;
                grid.Children.Add(new Border
                {
                    Child = cell,
                    BorderBrush = Ui.Stroke,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 5, 18, 5)
                }.At(r, c));
            }
        }

        return Ui.PassWheel(new ScrollViewer
        {
            Content = grid,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        });
    }
}
