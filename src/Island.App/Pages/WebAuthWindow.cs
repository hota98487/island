using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.App.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Island.App.Pages;

/// <summary>
/// Аккуратное окно авторизации для входа в аккаунт внутри встроенных веб-приложений (Google / DeepSeek).
/// Использует общий профиль WebView2 острова, поэтому после входа сессия сразу подхватывается чатом,
/// а само окно автоматически закрывается по сигналу сайта.
/// </summary>
internal sealed class WebAuthWindow : Window
{
    private readonly WebView2 _browser;
    private readonly TextBlock _address = Ui.Label("Авторизация…", 12, Ui.Muted);

    public WebAuthWindow(CoreWebView2Environment environment, string initialUri)
    {
        Title = "Вход в аккаунт — Island";
        Width = 520;
        Height = 680;
        MinWidth = 420;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1B));
        Foreground = Ui.Text;
        FontFamily = Ui.TextFont;

        var root = Ui.Rows("38", "*");

        var bar = Ui.Columns("auto", "*");
        bar.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x16));
        bar.Children.Add(Ui.Icon(Icons.Lock, 12, Ui.Green).Margin(14, 0, 8, 0).At(0, 0));
        _address.Text = FormatHost(initialUri);
        bar.Children.Add(_address.At(0, 1));
        root.Children.Add(bar.At(0, 0));

        _browser = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 24, 24, 27)
        };
        root.Children.Add(_browser.At(1, 0));
        Content = root;

        Closed += (_, _) => _browser.Dispose();
        _ = InitTask = InitializeAsync(environment);
    }

    public Task<CoreWebView2?> InitTask { get; }

    private async Task<CoreWebView2?> InitializeAsync(CoreWebView2Environment environment)
    {
        try
        {
            await _browser.EnsureCoreWebView2Async(environment);
            var core = _browser.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WindowCloseRequested += (_, _) => Close();
            core.SourceChanged += (_, _) => _address.Text = FormatHost(core.Source);
            core.DocumentTitleChanged += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                    Title = core.DocumentTitle + " — Island";
            };
            return core;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Close();
            return null;
        }
    }

    private static string FormatHost(string? raw)
    {
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) ? uri.Host : "Безопасный вход";
    }
}
