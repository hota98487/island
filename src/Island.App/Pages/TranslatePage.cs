using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Overlay;
using Island.Platform.Translate;

namespace Island.App.Pages;

/// <summary>
/// Переводчик: слева исходный текст, справа перевод. Сюда же попадает текст, выделенный
/// в любой программе, — по Ctrl+Alt+T или из действий с буфером обмена.
/// </summary>
internal sealed class TranslatePage : PageBase
{
    private readonly TextBox _input = Ui.Box("Введите текст или выделите его где угодно и нажмите Ctrl+Alt+T");
    private readonly TextBox _output = Ui.Box("Здесь появится перевод");
    private readonly TextBlock _direction = Ui.Label("", 12, Ui.Faint);
    private readonly Button _target;
    private readonly TextBlock _targetLabel = Ui.Label("", 12.5);
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private CancellationTokenSource? _cancel;
    private bool _setting;

    public TranslatePage(PanelView panel) : base(panel, "translate", 300)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var targetContent = new StackPanel { Orientation = Orientation.Horizontal };
        targetContent.Children.Add(Ui.Icon(Icons.Translate, 13).Margin(0, 0, 6, 0));
        targetContent.Children.Add(_targetLabel);
        targetContent.Children.Add(Ui.Icon(Icons.ChevronDown, 9, Ui.Muted).Margin(6, 1, 0, 0));
        _target = new Button { Style = Ui.Style("IslandChipButton"), Content = targetContent, ToolTip = "На какой язык переводить" };
        _target.Click += (_, _) => PickLanguage();
        Root.Children.Add(Header("Перевод", _direction.Margin(0, 0, 12, 0), _target).At(0, 0));

        foreach (var box in new[] { _input, _output })
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.VerticalContentAlignment = VerticalAlignment.Top;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.FontSize = 13.5;
            IslandInput.Attach(box, panel.Window);
        }

        _output.IsReadOnly = true;
        var texts = Ui.Columns("*", "10", "*");
        texts.Children.Add(_input.At(0, 0));
        texts.Children.Add(_output.At(0, 2));
        Root.Children.Add(texts.At(1, 0));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 4) };
        var run = Ui.ChipButton(Icons.Translate, "Перевести", () => _ = RunAsync(), "Ctrl+Enter");
        run.Tag = "on";
        actions.Children.Add(run);
        actions.Children.Add(Chip(Icons.Copy, "Копировать перевод", CopyResult));
        actions.Children.Add(Chip(Icons.Paste, "Из буфера", FromClipboard));
        actions.Children.Add(Chip(Icons.Sparkle, "Спросить ИИ", AskAi));
        Root.Children.Add(actions.At(2, 0));

        _input.TextChanged += (_, _) =>
        {
            if (_setting)
                return;

            _typing.Stop();
            _typing.Start();
        };
        _input.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                return;

            args.Handled = true;
            _ = RunAsync();
        };
        _typing.Tick += (_, _) => _ = RunAsync();
        UpdateTarget();
    }

    /// <summary>Подставляет текст и сразу переводит.</summary>
    public void Show(string text)
    {
        _setting = true;
        _input.Text = text.Trim();
        _setting = false;
        _ = RunAsync();
    }

    public override void ApplySettings() => UpdateTarget();

    protected override void Hidden() => _typing.Stop();

    private static Button Chip(string glyph, string text, Action click)
    {
        var chip = Ui.ChipButton(glyph, text, click);
        chip.Margin = new Thickness(6, 0, 0, 0);
        return chip;
    }

    private void UpdateTarget()
    {
        _targetLabel.Text = "На " + Translator.LanguageName(Services.Settings.Current.TranslateTo).ToLowerInvariant();
    }

    private void PickLanguage()
    {
        var current = Services.Settings.Current.TranslateTo;
        var entries = Translator.Languages
            .Select(language => new MenuEntry(language.Name, () => SetLanguage(language.Code), Selected: language.Code == current))
            .ToList();
        Panel.ShowMenu(_target, entries, 200);
    }

    private void SetLanguage(string code)
    {
        var settings = Services.Settings.Current;
        if (settings.TranslateTo != code)
        {
            // Прежний основной язык становится запасным: текст на новом языке переводится обратно на него.
            settings.TranslateAlt = settings.TranslateTo;
            settings.TranslateTo = code;
            Services.Settings.Save();
        }

        UpdateTarget();
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        _typing.Stop();
        _cancel?.Cancel();
        var text = _input.Text.Trim();
        if (text.Length == 0)
        {
            _output.Text = "";
            _direction.Text = "";
            return;
        }

        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _direction.Text = "Перевожу…";
        var settings = Services.Settings.Current;
        try
        {
            var result = await Services.Translator.TranslateAsync(text, settings.TranslateTo, settings.TranslateAlt, cancel.Token);
            if (cancel.IsCancellationRequested)
                return;

            if (result is null)
            {
                _output.Text = "";
                _direction.Text = "Не удалось перевести — проверьте подключение к сети";
                return;
            }

            _output.Text = result.Text;
            _direction.Text = result.From.Length > 0
                ? $"{Translator.LanguageName(result.From)} → {Translator.LanguageName(result.To)}"
                : "→ " + Translator.LanguageName(result.To);
            if (text.Length >= Translator.MaxLength)
                _direction.Text += $" · первые {Translator.MaxLength} знаков";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.Log(ex);
            _direction.Text = "Не удалось перевести";
        }
    }

    private void CopyResult()
    {
        if (_output.Text.Trim().Length == 0)
            return;

        Services.CopyText(_output.Text);
        Services.Notify("Перевод скопирован", Icons.Copy);
    }

    private void FromClipboard()
    {
        try
        {
            if (Clipboard.ContainsText())
                Show(Clipboard.GetText());
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    private void AskAi()
    {
        var text = _input.Text.Trim();
        if (text.Length > 0)
            Panel.Actions.RunAi("explain", text);
    }
}
