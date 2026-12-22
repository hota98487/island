using System.Windows;
using System.Windows.Controls;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Motion;

namespace Island.App.Pages;

/// <summary>Общая основа страниц панели: корневая сетка, высота, доступ к сервисам.</summary>
internal abstract class PageBase : IIslandPage
{
    protected PageBase(PanelView panel, string id, double height)
    {
        Panel = panel;
        Services = panel.Services;
        Id = id;
        PreferredHeight = height;
        Root.Height = height;
    }

    protected PanelView Panel { get; }

    protected IslandServices Services { get; }

    protected Grid Root { get; } = new();

    protected bool IsShown { get; private set; }

    public string Id { get; }

    public FrameworkElement View => Root;

    public double PreferredHeight { get; private set; }

    public virtual bool ShowsStrip => true;

    public event Action? HeightChanged;

    public void OnShown()
    {
        IsShown = true;
        Shown();
    }

    public void OnHidden()
    {
        IsShown = false;
        Hidden();
    }

    public virtual void Tick(double level, bool playing, double dt)
    {
    }

    public virtual bool AcceptDrop(IDataObject data) => false;

    public virtual void ApplySettings()
    {
    }

    protected virtual void Shown()
    {
    }

    protected virtual void Hidden()
    {
    }

    /// <summary>
    /// Подбирает высоту страницы под содержимое: реальная высота верхних Auto-строк плюс высота
    /// содержимого строки со списком. Пружина высоты панели плавно сжимает пустые «хвосты».
    /// </summary>
    protected double FitListHeight(int listRow, double listContentHeight, double minHeight, double maxHeight)
    {
        var width = double.IsNaN(Root.Width) || Root.Width <= 0
            ? IslandMotion.PanelWidth - PanelView.SidePadding * 2
            : Root.Width;
        double fixedHeight = 0;
        for (var row = 0; row < Root.RowDefinitions.Count; row++)
        {
            if (row == listRow || Root.RowDefinitions[row].Height.GridUnitType != GridUnitType.Auto)
                continue;

            foreach (FrameworkElement child in Root.Children)
            {
                if (Grid.GetRow(child) != row || child.Visibility != Visibility.Visible)
                    continue;

                child.Measure(new Size(width, double.PositiveInfinity));
                fixedHeight += child.DesiredSize.Height + child.Margin.Top + child.Margin.Bottom;
            }
        }

        return Math.Clamp(fixedHeight + listContentHeight, minHeight, maxHeight);
    }

    /// <summary>Меняет высоту страницы; панель плавно подстроится.</summary>
    protected void SetHeight(double height)
    {
        if (Math.Abs(height - PreferredHeight) < 0.5)
            return;

        PreferredHeight = height;
        Root.Height = height;
        HeightChanged?.Invoke();
    }

    /// <summary>Заголовок страницы с необязательным пояснением справа.</summary>
    protected static Grid Header(string title, params UIElement[] trailing)
    {
        var header = Ui.Columns("*", "auto");
        header.Margin = new Thickness(2, 0, 0, 8);
        header.Children.Add(Ui.Label(title, 16, weight: FontWeights.SemiBold).At(0, 0));
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var element in trailing)
            row.Children.Add(element);
        header.Children.Add(row.At(0, 1));
        return header;
    }

    protected static TextBlock Empty(string text)
    {
        var label = Ui.Wrapped(text, 13, Ui.Faint);
        label.TextAlignment = TextAlignment.Center;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.Margin = new Thickness(40, 34, 40, 0);
        return label;
    }

    /// <summary>Богатое пустое состояние: значок в мягком круге, заголовок и пояснение по центру.</summary>
    protected static UIElement EmptyState(string glyph, string title, string? subtitle = null, double boxHeight = 0)
    {
        var content = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 460
        };
        var circle = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(26),
            Background = Ui.AccentSoft,
            Child = Ui.Icon(glyph, 22, Ui.Accent),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(circle);

        var heading = Ui.Wrapped(title, 14, Ui.Text);
        heading.FontWeight = FontWeights.SemiBold;
        heading.TextAlignment = TextAlignment.Center;
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        heading.Margin = new Thickness(0, 12, 0, 0);
        content.Children.Add(heading);

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var note = Ui.Wrapped(subtitle, 12, Ui.Faint);
            note.TextAlignment = TextAlignment.Center;
            note.HorizontalAlignment = HorizontalAlignment.Center;
            note.Margin = new Thickness(0, 5, 0, 0);
            content.Children.Add(note);
        }

        if (boxHeight <= 0)
            return content;

        return new Grid { Height = boxHeight, Children = { content } };
    }
}
