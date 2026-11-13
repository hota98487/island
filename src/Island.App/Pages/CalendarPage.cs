using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Island.App.Controls;
using Island.App.Overlay;
using Island.Core.Calendar;

namespace Island.App.Pages;

/// <summary>
/// Мини-календарь: слева месяц, справа ближайшие события. События берутся из подписки iCal
/// (Google, Outlook, Яндекс), календаря Windows — если система даёт к нему доступ — и собственных
/// напоминаний острова.
/// </summary>
internal sealed class CalendarPage : PageBase
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly string[] Weekdays = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];

    private readonly TextBlock _monthTitle = Ui.Label("", 15, weight: FontWeights.SemiBold);
    private readonly UniformGrid _days = new() { Columns = 7, Rows = 6 };
    private readonly TextBlock _listTitle = Ui.Label("", 13, Ui.Muted, FontWeights.SemiBold);
    private readonly StackPanel _list = new();
    private readonly TextBlock _status = Ui.Wrapped("", 11.5, Ui.Faint);
    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateTime? _selected;

    public CalendarPage(PanelView panel) : base(panel, "calendar", 318)
    {
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(292) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ── Месяц ──
        var left = Ui.Rows("auto", "auto", "*");
        var head = Ui.Columns("*", "auto", "auto", "auto");
        head.Margin = new Thickness(4, 0, 0, 8);
        head.Children.Add(_monthTitle.At(0, 0));
        var today = Ui.ChipButton(null, "Сегодня", () => Go(DateTime.Today, select: null));
        today.Padding = new Thickness(9, 4, 9, 4);
        head.Children.Add(today.At(0, 1));
        head.Children.Add(Ui.IconButton(Icons.Back, () => Shift(-1), "Предыдущий месяц", 28, 11).Margin(4, 0, 0, 0).At(0, 2));
        head.Children.Add(Ui.IconButton(Icons.Forward, () => Shift(1), "Следующий месяц", 28, 11).At(0, 3));
        left.Children.Add(head.At(0, 0));

        var names = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 2) };
        for (var i = 0; i < 7; i++)
        {
            var name = Ui.Label(Weekdays[i], 11, i >= 5 ? Ui.Orange : Ui.Faint);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            names.Children.Add(name);
        }

        left.Children.Add(names.At(1, 0));
        left.Children.Add(_days.At(2, 0));
        Root.Children.Add(left.At(0, 0));

        // ── События ──
        var right = Ui.Rows("auto", "*", "auto");
        right.Margin = new Thickness(18, 0, 0, 0);
        var listHead = Ui.Columns("*", "auto");
        listHead.Margin = new Thickness(0, 4, 0, 8);
        listHead.Children.Add(_listTitle.At(0, 0));
        listHead.Children.Add(Ui.IconButton(Icons.Refresh, () => _ = Services.Calendar.RefreshAsync(Services.Settings.Current.CalendarFeeds), "Обновить календарь", 28, 12).At(0, 1));
        right.Children.Add(listHead.At(0, 0));
        right.Children.Add(Ui.Scroll(_list).At(1, 0));
        right.Children.Add(_status.Margin(0, 6, 0, 2).At(2, 0));
        Root.Children.Add(right.At(0, 1));

        Services.Calendar.Changed += () =>
        {
            if (IsShown)
                Render();
        };
        Services.Reminders.Changed += (_, _) =>
        {
            if (IsShown)
                Render();
        };
    }

    protected override void Shown()
    {
        Render();
        if (DateTime.Now - Services.Calendar.Loaded > TimeSpan.FromMinutes(10))
            _ = Services.Calendar.RefreshAsync(Services.Settings.Current.CalendarFeeds);
    }

    private void Shift(int months)
    {
        _month = _month.AddMonths(months);
        _selected = null;
        Render();
    }

    private void Go(DateTime day, DateTime? select)
    {
        _month = new DateTime(day.Year, day.Month, 1);
        _selected = select;
        Render();
    }

    /// <summary>События календаря вместе с напоминаниями острова, по времени.</summary>
    private List<CalendarEvent> AllEvents()
    {
        var all = new List<CalendarEvent>(Services.Calendar.Events);
        foreach (var reminder in Services.Reminders.Upcoming())
            all.Add(new CalendarEvent(reminder.Text, reminder.Due, reminder.Due, false, "", "Напоминание"));
        all.Sort((left, right) => left.Start.CompareTo(right.Start));
        return all;
    }

    private void Render()
    {
        var events = AllEvents();
        var title = _month.ToString("MMMM yyyy", Russian);
        _monthTitle.Text = char.ToUpper(title[0], Russian) + title[1..];

        // Сетка всегда начинается с понедельника недели, в которую попало первое число.
        var first = _month.AddDays(-(((int)_month.DayOfWeek + 6) % 7));
        var busy = new HashSet<DateTime>();
        foreach (var item in events)
        {
            for (var day = item.Start.Date; day <= (item.AllDay ? item.End.AddSeconds(-1) : item.End).Date && busy.Count < 400; day = day.AddDays(1))
                busy.Add(day);
        }

        _days.Children.Clear();
        for (var i = 0; i < 42; i++)
        {
            var day = first.AddDays(i);
            var inMonth = day.Month == _month.Month;
            var isToday = day == DateTime.Today;
            var selected = _selected == day;

            var number = Ui.Label(day.Day.ToString(), 12.5, isToday ? Brushes.White : inMonth ? Ui.Text : Ui.Faint, isToday ? FontWeights.SemiBold : FontWeights.Normal);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            var plate = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = isToday ? Ui.Accent : selected ? Ui.ChipHover : Brushes.Transparent,
                Child = number,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var dot = new Border
            {
                Width = 4,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = busy.Contains(day) ? (isToday ? Ui.Text : Ui.Accent) : Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0)
            };
            var cell = new StackPanel();
            cell.Children.Add(plate);
            cell.Children.Add(dot);
            _days.Children.Add(Ui.BareButton(cell, () => Go(day, _selected == day ? null : day), new Thickness(0, 2, 0, 2)));
        }

        _list.Children.Clear();
        var now = DateTime.Now;
        List<CalendarEvent> shown;
        if (_selected is { } pick)
        {
            _listTitle.Text = pick.ToString("d MMMM, dddd", Russian).ToUpper(Russian);
            shown = events.Where(item => item.Start.Date <= pick && (item.AllDay ? item.End.AddSeconds(-1) : item.End).Date >= pick).ToList();
        }
        else
        {
            _listTitle.Text = "БЛИЖАЙШЕЕ";
            shown = events.Where(item => item.End >= now).Take(20).ToList();
        }

        foreach (var item in shown)
            _list.Children.Add(Row(item, now));

        if (shown.Count == 0)
            _list.Children.Add(Ui.Wrapped(_selected is null ? "Ближайших событий нет." : "В этот день событий нет.", 12.5, Ui.Faint).Margin(2, 4, 0, 0));

        var hasFeed = Services.Settings.Current.CalendarFeeds.Trim().Length > 0;
        if (!hasFeed)
        {
            var connect = Ui.ChipButton(Icons.Add, "Подключить календарь Google или Outlook", () => Panel.Actions.OpenSettings("extras"), "Вставьте адрес календаря в формате iCal в настройках");
            connect.HorizontalAlignment = HorizontalAlignment.Left;
            connect.Margin = new Thickness(0, 10, 0, 0);
            _list.Children.Add(connect);
        }

        _status.Text = Services.Calendar.LastError.Length > 0
            ? Services.Calendar.LastError
            : hasFeed && Services.Calendar.Loaded > DateTime.MinValue
                ? "Обновлено в " + Services.Calendar.Loaded.ToString("HH:mm")
                : Services.Calendar.WindowsUnavailable
                    ? "Календарь Windows этой программе недоступен — подключите адрес iCal, и события появятся здесь."
                    : "";
        _status.Foreground = Services.Calendar.LastError.Length > 0 ? Ui.Orange : Ui.Faint;
    }

    private static UIElement Row(CalendarEvent item, DateTime now)
    {
        var soon = !item.AllDay && item.Start > now && item.Start - now < TimeSpan.FromHours(1);
        var day = item.Start.Date == now.Date ? "сегодня" : item.Start.Date == now.Date.AddDays(1) ? "завтра" : item.Start.ToString("d MMM", Russian);
        var time = item.AllDay ? "весь день" : item.Start.ToString("HH:mm");

        var when = new StackPanel { Width = 74, VerticalAlignment = VerticalAlignment.Center };
        var timeLabel = Ui.Label(time, 13, soon ? Ui.Orange : Ui.Text, FontWeights.SemiBold);
        timeLabel.FontFamily = Ui.DisplayFont;
        when.Children.Add(timeLabel);
        when.Children.Add(Ui.Label(day, 11, Ui.Faint));

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Label(item.Title, 13));
        var detail = item.Location.Length > 0 ? $"{item.Location} · {item.Source}" : item.Source;
        if (!item.AllDay && item.End > item.Start)
            detail = $"до {item.End:HH:mm} · {detail}";
        text.Children.Add(Ui.Label(detail, 11, Ui.Faint));

        var row = Ui.Columns("auto", "3", "*");
        row.Children.Add(when.At(0, 0));
        row.Children.Add(new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Background = item.Source == "Напоминание" ? Ui.Orange : Ui.Accent, Margin = new Thickness(0, 2, 0, 2) }.At(0, 1));
        row.Children.Add(text.Margin(10, 0, 0, 0).At(0, 2));
        return new Border { Child = row, Padding = new Thickness(2, 5, 4, 5) };
    }
}
