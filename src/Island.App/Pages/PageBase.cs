using System.Windows;
using System.Windows.Controls;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;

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
}
