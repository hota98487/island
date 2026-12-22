using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Settings;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Island.App.Pages;

/// <summary>
/// Вкладка «Чат»: полноценные встроенные веб-приложения Gemini и DeepSeek прямо внутри острова
/// на базе композитного WebView2 (без API-ключей и сложных настроек).
/// Сессия и вход сохраняются локально, переключение между сервисами мгновенное,
/// а высота острова плавно растёт по мере развития переписки.
/// </summary>
internal sealed class ChatPage : PageBase
{
    private const double ToolbarHeight = 40;
    private const double QuickBarHeight = 40;
    private const double GripHeight = 14;
    private const double MinWebHeight = 330;
    private const double BaseWebHeight = 380;

    private static readonly ServiceSpec GeminiSpec = new(
        "gemini",
        "Gemini",
        "Google Gemini",
        "https://gemini.google.com/app",
        Icons.Sparkle,
        Color.FromRgb(0x4E, 0x95, 0xFF));

    private static readonly ServiceSpec DeepSeekSpec = new(
        "deepseek",
        "DeepSeek",
        "DeepSeek Chat",
        "https://chat.deepseek.com/",
        Icons.Globe,
        Color.FromRgb(0x4D, 0x6B, 0xFE));

    private static readonly ServiceSpec[] Specs = [GeminiSpec, DeepSeekSpec];

    private readonly Dictionary<string, SessionSlot> _slots = [];
    private readonly Dictionary<string, (Button Button, Border Dot)> _tabs = [];
    private readonly Grid _webStage = new();
    private readonly Border _webFrame;
    private readonly Border _loadingOverlay;
    private readonly TextBlock _loadingTitle = Ui.Label("Загружаю чат…", 14, weight: FontWeights.SemiBold);
    private readonly TextBlock _loadingSub = Ui.Label("Сессия сохраняется на этом компьютере", 12, Ui.Faint);
    private readonly Border _fallbackOverlay;
    private readonly Grid _demoStage = new() { Visibility = Visibility.Collapsed };
    private readonly Button _backBtn;
    private readonly Button _reloadBtn;
    private readonly Button _sizeBtn;
    private readonly TextBlock _sizeLabel = Ui.Label("Авто", 11.5, Ui.Muted);
    private readonly TextBox _quickInput = Ui.Box("Быстрый вопрос в Gemini… (или печатайте прямо в окне выше)");
    private readonly Border _gripBar;

    private CoreWebView2Environment? _environment;
    private Task<CoreWebView2Environment?>? _envTask;
    private string _activeId = "gemini";
    private string? _queuedPrompt;
    private bool _demoMode;
    private int _demoMessages = 2;
    private bool _draggingGrip;
    private Point _gripStartPoint;
    private double _gripStartHeight;

    public ChatPage(PanelView panel) : base(panel, "chat", ToolbarHeight + BaseWebHeight + QuickBarHeight + GripHeight + 14)
    {
        _activeId = Services.Settings.Current.ChatService is "deepseek" ? "deepseek" : "gemini";

        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ToolbarHeight) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(QuickBarHeight + 8) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(GripHeight) });

        // ── 1. Верхняя панель: переключатель Gemini / DeepSeek и действия ──
        var switcherRow = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var spec in Specs)
        {
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = new SolidColorBrush(spec.Accent),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(dot);
            content.Children.Add(Ui.Label(spec.Title, 13, weight: FontWeights.SemiBold));

            var tab = new Button
            {
                Style = Ui.Style("IslandChipButton"),
                Content = content,
                Padding = new Thickness(13, 6, 14, 6),
                Margin = new Thickness(1, 0, 1, 0),
                ToolTip = $"Переключиться на {spec.FullTitle}"
            };
            var id = spec.Id;
            tab.Click += (_, _) => SelectService(id, userAction: true);
            var indicator = new Border();
            _tabs[spec.Id] = (tab, indicator);
            switcherRow.Children.Add(tab);
        }

        var switcherCapsule = new Border
        {
            Child = switcherRow,
            Background = Ui.Overlay,
            BorderBrush = Ui.OverlayStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(3, 2, 3, 2),
            VerticalAlignment = VerticalAlignment.Center
        };

        var newChatBtn = Ui.ChipButton(Icons.Add, "Новый чат", StartNewChat, "Начать новый диалог");
        newChatBtn.Margin = new Thickness(10, 0, 0, 0);
        newChatBtn.Padding = new Thickness(11, 6, 12, 6);

        _backBtn = Ui.IconButton(Icons.Back, GoBack, "Назад", 30, 13);
        _backBtn.IsEnabled = false;
        _reloadBtn = Ui.IconButton(Icons.Refresh, ReloadActive, "Обновить страницу", 30, 13);

        var sizeContent = new StackPanel { Orientation = Orientation.Horizontal };
        sizeContent.Children.Add(Ui.Icon(Icons.FullScreen, 12, Ui.Muted).Margin(0, 0, 6, 0));
        sizeContent.Children.Add(_sizeLabel);
        _sizeBtn = new Button
        {
            Style = Ui.Style("IslandChipButton"),
            Tag = "flat",
            Content = sizeContent,
            Padding = new Thickness(9, 5, 10, 5),
            Margin = new Thickness(2, 0, 2, 0),
            ToolTip = "Высота чата: Авто-рост / Компактный / Высокий"
        };
        _sizeBtn.Click += (_, _) => CycleHeightPreset();

        var externalBtn = Ui.IconButton(Icons.OpenExternal, OpenInBrowser, "Открыть в обычном браузере", 30, 13);

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightTools.Children.Add(_sizeBtn);
        rightTools.Children.Add(_backBtn);
        rightTools.Children.Add(_reloadBtn);
        rightTools.Children.Add(externalBtn);

        var toolbar = Ui.Columns("auto", "auto", "*", "auto");
        toolbar.Children.Add(switcherCapsule.At(0, 0));
        toolbar.Children.Add(newChatBtn.At(0, 1));
        toolbar.Children.Add(rightTools.At(0, 3));
        Root.Children.Add(toolbar.At(0, 0));

        // ── 2. Сцена встроенных веб-приложений ──
        foreach (var spec in Specs)
        {
            var control = new WebView2CompositionControl
            {
                DefaultBackgroundColor = Ui.IsLight ? System.Drawing.Color.FromArgb(255, 255, 255, 255) : System.Drawing.Color.FromArgb(255, 20, 20, 23),
                Focusable = true,
                Visibility = Visibility.Hidden,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            var slot = new SessionSlot(spec, control);
            control.PreviewMouseDown += (_, _) =>
            {
                if (!control.IsKeyboardFocusWithin || !Panel.Window.IsActive)
                    Panel.Window.BeginTextInput(control);
            };
            _slots[spec.Id] = slot;
            _webStage.Children.Add(control);
        }

        _loadingOverlay = BuildLoadingOverlay();
        _fallbackOverlay = BuildFallbackOverlay();
        _webStage.Children.Add(_loadingOverlay);
        _webStage.Children.Add(_fallbackOverlay);
        _webStage.Children.Add(_demoStage);

        _webFrame = new Border
        {
            Child = _webStage,
            Background = Ui.Deep,
            BorderBrush = Ui.OverlayStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Margin = new Thickness(0, 6, 0, 0)
        };
        _webStage.SizeChanged += (_, args) =>
        {
            _webStage.Clip = new RectangleGeometry(new Rect(0, 0, args.NewSize.Width, args.NewSize.Height), 15, 15);
        };
        Root.Children.Add(_webFrame.At(1, 0));

        // ── 3. Быстрая строка ввода (отправка промпта в активный веб-чат в 1 нажатие) ──
        IslandInput.Attach(_quickInput, panel.Window);
        _quickInput.Background = Brushes.Transparent;
        _quickInput.FontSize = 13;
        _quickInput.Padding = new Thickness(10, 7, 8, 7);
        _quickInput.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                return;

            args.Handled = true;
            SubmitQuickInput();
        };

        var sendBtn = Ui.IconButton(Icons.Send, SubmitQuickInput, "Отправить в чат · Enter", 30, 13);
        sendBtn.Background = Ui.Accent;
        sendBtn.Margin = new Thickness(4, 0, 3, 0);

        var quickRow = Ui.Columns("auto", "*", "auto");
        quickRow.Children.Add(Ui.Icon(Icons.Sparkle, 13, Ui.Accent).Margin(11, 0, 2, 0).At(0, 0));
        quickRow.Children.Add(_quickInput.At(0, 1));
        quickRow.Children.Add(sendBtn.At(0, 2));

        var quickCard = new Border
        {
            Child = quickRow,
            Background = Ui.Overlay,
            BorderBrush = Ui.OverlayStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Height = QuickBarHeight,
            Margin = new Thickness(0, 8, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Root.Children.Add(quickCard.At(2, 0));

        // ── 4. Нижняя ручка плавного изменения высоты чата мышью ──
        var pill = new Border
        {
            Width = 42,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = Ui.Track,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _gripBar = new Border
        {
            Child = pill,
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeNS,
            ToolTip = "Потяните, чтобы изменить высоту чата (двойной клик — авто-рост)"
        };
        _gripBar.MouseEnter += (_, _) => pill.Background = Ui.Faint;
        _gripBar.MouseLeave += (_, _) =>
        {
            if (!_draggingGrip)
                pill.Background = Ui.Track;
        };
        _gripBar.MouseLeftButtonDown += OnGripDown;
        _gripBar.MouseMove += OnGripMove;
        _gripBar.MouseLeftButtonUp += OnGripUp;
        Root.Children.Add(_gripBar.At(3, 0));

        UpdateTabsVisual();
        UpdateSizeBadge();
        RecalculateHeight();
    }

    public override bool ShowsStrip => false;

    internal FrameworkElement InputBox => _quickInput;

    private DispatcherTimer? _sleep;

    /// <summary>
    /// Чат скрыт: встроенным веб-приложениям сразу разрешается отдать память системе, а через
    /// пять минут они засыпают, как вкладки в браузере. Ответ, который ещё печатается, успеет
    /// дописаться; при следующем показе всё просыпается само.
    /// </summary>
    protected override void Hidden()
    {
        SetWebMemory(Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Low);
        _sleep ??= new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _sleep.Tick -= OnSleep;
        _sleep.Tick += OnSleep;
        _sleep.Stop();
        _sleep.Start();
    }

    private async void OnSleep(object? sender, EventArgs e)
    {
        _sleep?.Stop();
        if (IsShown)
            return;

        foreach (var slot in _slots.Values)
        {
            try
            {
                if (slot.Control.CoreWebView2 is { IsSuspended: false } core)
                    await core.TrySuspendAsync();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException)
            {
                // Приложение ещё на экране или уже закрыто — засыпать нечему.
            }
        }
    }

    private void SetWebMemory(Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel level)
    {
        foreach (var slot in _slots.Values)
        {
            try
            {
                if (slot.Control.CoreWebView2 is not { } core)
                    continue;

                if (level == Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Normal && slot.Spec.Id != _activeId)
                    continue;
                if (level == Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Normal && core.IsSuspended)
                    core.Resume();
                core.MemoryUsageTargetLevel = level;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException)
            {
            }
        }
    }

    protected override void Shown()
    {
        _sleep?.Stop();
        SetWebMemory(Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Normal);

        if (_demoMode || Services.Demo)
        {
            LoadDemo();
            return;
        }

        _demoStage.Visibility = Visibility.Collapsed;
        _ = EnsureActiveReadyAsync();
        RecalculateHeight();
    }

    /// <summary>Сайтам чата сообщается тема острова — Gemini и DeepSeek перекрашиваются вслед за ней.</summary>
    private static void ApplyColorScheme(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        try
        {
            core.Profile.PreferredColorScheme = Ui.IsLight
                ? Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Light
                : Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Dark;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or NotImplementedException)
        {
        }
    }

    public override void ApplySettings()
    {
        foreach (var slot in _slots.Values)
        {
            slot.Control.DefaultBackgroundColor = Ui.IsLight ? System.Drawing.Color.FromArgb(255, 255, 255, 255) : System.Drawing.Color.FromArgb(255, 20, 20, 23);
            if (slot.Control.CoreWebView2 is { } core)
                ApplyColorScheme(core);
        }

        var preferred = Services.Settings.Current.ChatService is "deepseek" ? "deepseek" : "gemini";
        if (preferred != _activeId && !_slots[_activeId].Initialized)
            SelectService(preferred, userAction: false);

        UpdateSizeBadge();
        RecalculateHeight();
    }

    public override bool AcceptDrop(IDataObject data)
    {
        if (data.GetData(DataFormats.UnicodeText) is string text && text.Trim().Length > 0)
        {
            Ask(text.Trim());
            return true;
        }

        return false;
    }

    /// <summary>Открывает чат и отправляет вопрос в активное веб-приложение (из Alt+Space или быстрого поля).</summary>
    public void Ask(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return;

        if (_demoMode || Services.Demo)
        {
            AppendDemoTurn(text);
            return;
        }

        Services.CopyText(text, remember: false);
        var slot = _slots[_activeId];
        if (slot is { Initialized: true, Loading: false } && slot.Control.CoreWebView2 is not null)
        {
            _ = InjectPromptAsync(slot, text);
            slot.SuggestedHeight = Math.Max(slot.SuggestedHeight, 520);
            RecalculateHeight();
        }
        else
        {
            _queuedPrompt = text;
            _ = EnsureActiveReadyAsync();
        }
    }

    /// <summary>Наглядное превью встроенных веб-приложений Gemini и DeepSeek для демо-режима.</summary>
    public void LoadDemo()
    {
        _demoMode = true;
        _loadingOverlay.Visibility = Visibility.Collapsed;
        _fallbackOverlay.Visibility = Visibility.Collapsed;
        foreach (var slot in _slots.Values)
            slot.Control.Visibility = Visibility.Hidden;

        _demoStage.Visibility = Visibility.Visible;
        RenderDemoView();
        RecalculateHeight();
    }

    // ── Переключение Gemini ↔ DeepSeek ───────────────────────────────────────

    private void SelectService(string id, bool userAction)
    {
        if (!_slots.ContainsKey(id))
            return;

        _activeId = id;
        if (userAction)
        {
            Services.Settings.Current.ChatService = id;
            Services.Settings.Save();
            Panel.Window.PulseEdge(id == "gemini" ? 0.25 : 0.42, 58);
        }

        UpdateTabsVisual();
        SetWebMemory(CoreWebView2MemoryUsageTargetLevel.Low);
        if (IsShown)
            SetWebMemory(CoreWebView2MemoryUsageTargetLevel.Normal);

        if (_demoMode || Services.Demo)
        {
            RenderDemoView();
            RecalculateHeight();
            return;
        }

        foreach (var (key, slot) in _slots)
            slot.Control.Visibility = key == id && slot.Initialized ? Visibility.Visible : Visibility.Hidden;

        if (IsShown)
            _ = EnsureActiveReadyAsync();

        UpdateNavigationButtons();
        RecalculateHeight();
    }

    private void UpdateTabsVisual()
    {
        var activeSpec = _activeId == "deepseek" ? DeepSeekSpec : GeminiSpec;
        foreach (var (id, pair) in _tabs)
            pair.Button.Tag = id == _activeId ? "on" : "flat";

        _quickInput.Tag = $"Быстрый вопрос в {activeSpec.Title}… (или печатайте прямо в окне выше)";
    }

    // ── Инициализация и работа WebView2 ──────────────────────────────────────

    private async Task EnsureActiveReadyAsync()
    {
        var slot = _slots[_activeId];
        if (slot.Initialized)
        {
            slot.Control.Visibility = Visibility.Visible;
            _loadingOverlay.Visibility = slot.Loading ? Visibility.Visible : Visibility.Collapsed;
            _fallbackOverlay.Visibility = Visibility.Collapsed;
            UpdateNavigationButtons();
            return;
        }

        _fallbackOverlay.Visibility = Visibility.Collapsed;
        _loadingTitle.Text = $"Открываю {slot.Spec.FullTitle}…";
        _loadingSub.Text = "Вход требуется только один раз — без API-ключей";
        _loadingOverlay.Visibility = Visibility.Visible;

        var env = await GetEnvironmentAsync();
        if (env is null)
        {
            _loadingOverlay.Visibility = Visibility.Collapsed;
            _fallbackOverlay.Visibility = Visibility.Visible;
            return;
        }

        if (!slot.Initializing)
            await InitializeSlotAsync(slot, env);
    }

    private Task<CoreWebView2Environment?> GetEnvironmentAsync()
    {
        return _envTask ??= CreateEnvironmentAsync();
    }

    private async Task<CoreWebView2Environment?> CreateEnvironmentAsync()
    {
        try
        {
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrWhiteSpace(version))
                return null;

            var userDataFolder = System.IO.Path.Combine(AppPaths.Data, "webview2");
            Directory.CreateDirectory(userDataFolder);
            _environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            return _environment;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    private async Task InitializeSlotAsync(SessionSlot slot, CoreWebView2Environment env)
    {
        slot.Initializing = true;
        slot.Loading = true;
        try
        {
            await slot.Control.EnsureCoreWebView2Async(env);
            var core = slot.Control.CoreWebView2;
            if (core is null)
                return;

            core.Settings.IsStatusBarEnabled = false;
            ApplyColorScheme(core);
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsZoomControlEnabled = true;

            await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript);

            core.NavigationStarting += (_, args) =>
            {
                if (args.IsUserInitiated && IsExternalLink(slot, args.Uri))
                {
                    args.Cancel = true;
                    IslandActions.OpenExternal(args.Uri);
                    return;
                }

                slot.Loading = true;
                if (slot.Spec.Id == _activeId)
                    UpdateNavigationButtons();
            };

            core.NavigationCompleted += (_, _) =>
            {
                slot.Loading = false;
                if (slot.Spec.Id == _activeId)
                {
                    _loadingOverlay.Visibility = Visibility.Collapsed;
                    slot.Control.Visibility = Visibility.Visible;
                    UpdateNavigationButtons();
                }

                if (_queuedPrompt is { Length: > 0 } pending && slot.Spec.Id == _activeId)
                {
                    _queuedPrompt = null;
                    _ = InjectPromptAsync(slot, pending);
                }
            };

            core.HistoryChanged += (_, _) =>
            {
                if (slot.Spec.Id == _activeId)
                    UpdateNavigationButtons();
            };

            core.WebMessageReceived += (_, args) => OnWebMessage(slot, args);
            core.NewWindowRequested += OnNewWindowRequested;

            slot.Initialized = true;
            if (slot.Spec.Id == _activeId)
                slot.Control.Visibility = Visibility.Visible;

            slot.Control.Source = new Uri(slot.Spec.Url);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            if (slot.Spec.Id == _activeId)
            {
                _loadingOverlay.Visibility = Visibility.Collapsed;
                _fallbackOverlay.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            slot.Initializing = false;
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var uri = e.Uri ?? "";
        if (IsAuthOrInternalUri(uri))
        {
            if (_environment is null)
                return;

            var deferral = e.GetDeferral();
            _ = OpenAuthPopupAsync(e, deferral, uri);
            return;
        }

        e.Handled = true;
        if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            IslandActions.OpenExternal(uri);
    }

    private async Task OpenAuthPopupAsync(CoreWebView2NewWindowRequestedEventArgs e, CoreWebView2Deferral deferral, string uri)
    {
        IDisposable? hold = null;
        try
        {
            hold = Panel.Window.HoldOpen("web-auth");
            var popup = new WebAuthWindow(_environment!, uri);
            popup.Closed += (_, _) => hold.Dispose();
            popup.Show();
            var core = await popup.InitTask;
            if (core is not null)
            {
                e.NewWindow = core;
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            hold?.Dispose();
            App.Log(ex);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static bool IsAuthOrInternalUri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return false;

        var host = parsed.Host;
        return IsHostUnder(host, "accounts.google.com")
               || IsHostUnder(host, "gemini.google.com")
               || IsHostUnder(host, "deepseek.com")
               || IsHostUnder(host, "appleid.apple.com")
               || IsHostUnder(host, "login.microsoftonline.com")
               || IsHostUnder(host, "github.com") && parsed.AbsolutePath.Contains("login", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExternalLink(SessionSlot slot, string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https"))
            return false;

        var host = parsed.Host;
        if (Uri.TryCreate(slot.Spec.Url, UriKind.Absolute, out var baseUri) && IsHostUnder(host, baseUri.Host))
            return false;

        return !(IsHostUnder(host, "accounts.google.com")
                 || IsHostUnder(host, "google.com") && parsed.AbsolutePath.StartsWith("/accounts", StringComparison.OrdinalIgnoreCase)
                 || IsHostUnder(host, "googleusercontent.com")
                 || IsHostUnder(host, "gemini.google.com")
                 || IsHostUnder(host, "deepseek.com")
                 || IsHostUnder(host, "appleid.apple.com")
                 || IsHostUnder(host, "login.microsoftonline.com")
                 || IsHostUnder(host, "github.com"));
    }

    private static bool IsHostUnder(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    // ── Авто-рост высоты чата по метрикам переписки ─────────────────────────

    private void OnWebMessage(SessionSlot slot, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var nested = JsonDocument.Parse(root.GetString() ?? "{}");
                ApplyMetrics(slot, nested.RootElement);
                return;
            }

            ApplyMetrics(slot, root);
        }
        catch (JsonException)
        {
        }
    }

    private void ApplyMetrics(SessionSlot slot, JsonElement element)
    {
        if (!element.TryGetProperty("kind", out var kind) || kind.GetString() != "metrics")
            return;

        var messages = element.TryGetProperty("messages", out var m) ? m.GetInt32() : 0;
        var inputBoost = element.TryGetProperty("inputLines", out var l) ? Math.Clamp((l.GetInt32() - 1) * 22, 0, 88) : 0;

        var target = messages switch
        {
            <= 0 => BaseWebHeight + inputBoost,
            1 => 475 + inputBoost / 2.0,
            2 => 545,
            3 => 600,
            _ => 660
        };

        if (Math.Abs(target - slot.SuggestedHeight) < 8)
            return;

        slot.SuggestedHeight = target;
        if (slot.Spec.Id == _activeId && Services.Settings.Current.ChatHeight == 0 && Services.Settings.Current.ChatAutoGrow)
            RecalculateHeight();
    }

    private void RecalculateHeight()
    {
        var settings = Services.Settings.Current;
        var chrome = ToolbarHeight + 6 + QuickBarHeight + 8 + GripHeight;
        var maxWeb = Math.Max(MinWebHeight, Panel.Window.MaxPanelRoom - PanelView.HeaderHeight - PanelView.BottomPadding - chrome);

        double webHeight;
        if (settings.ChatHeight > 0)
        {
            webHeight = settings.ChatHeight;
        }
        else if (!settings.ChatAutoGrow)
        {
            webHeight = 460;
        }
        else if (_demoMode || Services.Demo)
        {
            webHeight = _demoMessages <= 2 ? 430 : Math.Min(600, 430 + (_demoMessages - 2) * 65);
        }
        else
        {
            webHeight = _slots.TryGetValue(_activeId, out var slot) ? slot.SuggestedHeight : BaseWebHeight;
        }

        webHeight = Math.Clamp(webHeight, MinWebHeight, maxWeb);
        SetHeight(Math.Round(chrome + webHeight));
    }

    private void CycleHeightPreset()
    {
        var settings = Services.Settings.Current;
        if (settings.ChatHeight == 0 && settings.ChatAutoGrow)
        {
            // Переключаем в высокий режим
            settings.ChatHeight = 680;
        }
        else if (settings.ChatHeight >= 560)
        {
            // Переключаем в компактный режим
            settings.ChatHeight = 370;
        }
        else
        {
            // Возвращаем умный авто-рост
            settings.ChatHeight = 0;
            settings.ChatAutoGrow = true;
        }

        Services.Settings.Save();
        UpdateSizeBadge();
        RecalculateHeight();
        Panel.Window.PulseEdge(0.75, 55);
    }

    private void UpdateSizeBadge()
    {
        var settings = Services.Settings.Current;
        _sizeLabel.Text = settings.ChatHeight switch
        {
            0 when settings.ChatAutoGrow => "Авто-рост",
            0 => "Средний",
            >= 560 => "Высокий",
            _ => $"{settings.ChatHeight} пикс"
        };
    }

    // ── Ручное растягивание за нижнюю полоску ────────────────────────────────

    private void OnGripDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Services.Settings.Current.ChatHeight = 0;
            Services.Settings.Current.ChatAutoGrow = true;
            Services.Settings.Save();
            UpdateSizeBadge();
            RecalculateHeight();
            e.Handled = true;
            return;
        }

        _draggingGrip = true;
        _gripStartPoint = e.GetPosition(Panel.Window);
        _gripStartHeight = _webFrame.ActualHeight > 0 ? _webFrame.ActualHeight : BaseWebHeight;
        _gripBar.CaptureMouse();
        e.Handled = true;
    }

    private void OnGripMove(object sender, MouseEventArgs e)
    {
        if (!_draggingGrip)
            return;

        var delta = e.GetPosition(Panel.Window).Y - _gripStartPoint.Y;
        var chrome = ToolbarHeight + 6 + QuickBarHeight + 8 + GripHeight;
        var maxWeb = Math.Max(MinWebHeight, Panel.Window.MaxPanelRoom - PanelView.HeaderHeight - PanelView.BottomPadding - chrome);
        var next = (int)Math.Round(Math.Clamp(_gripStartHeight + delta, MinWebHeight, maxWeb));

        Services.Settings.Current.ChatHeight = next;
        UpdateSizeBadge();
        RecalculateHeight();
    }

    private void OnGripUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingGrip)
            return;

        _draggingGrip = false;
        _gripBar.ReleaseMouseCapture();
        Services.Settings.Save();
        e.Handled = true;
    }

    // ── Команды тулбара и быстрая отправка текста ────────────────────────────

    private void SubmitQuickInput()
    {
        var text = _quickInput.Text.Trim();
        if (text.Length == 0)
            return;

        _quickInput.Text = "";
        Ask(text);
    }

    private async Task InjectPromptAsync(SessionSlot slot, string text)
    {
        if (slot.Control.CoreWebView2 is not { } core)
            return;

        try
        {
            var payload = JsonSerializer.Serialize(text);
            await core.ExecuteScriptAsync($"window.__islandSendPrompt && window.__islandSendPrompt({payload});");
            Panel.Window.BeginTextInput(slot.Control);
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    private void StartNewChat()
    {
        if (_demoMode || Services.Demo)
        {
            _demoMessages = 1;
            RenderDemoView();
            RecalculateHeight();
            return;
        }

        var slot = _slots[_activeId];
        slot.SuggestedHeight = BaseWebHeight;
        RecalculateHeight();
        if (slot.Control.CoreWebView2 is { } core)
            core.Navigate(slot.Spec.Url);
    }

    private void GoBack()
    {
        if (_slots[_activeId].Control.CoreWebView2 is { CanGoBack: true } core)
            core.GoBack();
    }

    private void ReloadActive()
    {
        if (_demoMode || Services.Demo)
        {
            RenderDemoView();
            return;
        }

        if (_slots[_activeId].Control.CoreWebView2 is { } core)
            core.Reload();
        else
            _ = EnsureActiveReadyAsync();
    }

    private void OpenInBrowser()
    {
        var slot = _slots[_activeId];
        var url = slot.Control.CoreWebView2?.Source;
        IslandActions.OpenExternal(!string.IsNullOrWhiteSpace(url) && url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : slot.Spec.Url);
    }

    private void UpdateNavigationButtons()
    {
        var core = _slots[_activeId].Control.CoreWebView2;
        _backBtn.IsEnabled = core?.CanGoBack == true;
    }

    // ── Состояния загрузки, ошибки WebView2, пробного периода и демо ─────────

    private Border BuildLoadingOverlay()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Ui.Icon(Icons.Sparkle, 30, Ui.Accent));
        _loadingTitle.HorizontalAlignment = HorizontalAlignment.Center;
        _loadingSub.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(_loadingTitle.Margin(0, 12, 0, 4));
        stack.Children.Add(_loadingSub);
        return new Border
        {
            Child = stack,
            Background = Ui.Deep,
            Visibility = Visibility.Collapsed
        };
    }

    private Border BuildFallbackOverlay()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 440 };
        stack.Children.Add(Ui.Icon(Icons.Globe, 30, Ui.Orange));
        var title = Ui.Label("Требуется Microsoft Edge WebView2", 15.5, weight: FontWeights.SemiBold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(title.Margin(0, 10, 0, 6));

        var desc = Ui.Wrapped("Для работы встроенных веб-приложений Gemini и DeepSeek внутри острова нужен системный компонент Microsoft WebView2 Runtime.", 12.5, Ui.Muted);
        desc.TextAlignment = TextAlignment.Center;
        stack.Children.Add(desc);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        var install = Ui.ChipButton(Icons.Download, "Установить WebView2", () => IslandActions.OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703"));
        install.Tag = "on";
        install.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(install);
        actions.Children.Add(Ui.ChipButton(Icons.Refresh, "Повторить", () =>
        {
            _envTask = null;
            _ = EnsureActiveReadyAsync();
        }));
        stack.Children.Add(actions);

        return new Border
        {
            Child = stack,
            Background = Ui.Deep,
            Visibility = Visibility.Collapsed
        };
    }

    private void AppendDemoTurn(string prompt)
    {
        _demoMessages = Math.Min(6, _demoMessages + 2);
        RenderDemoView(prompt);
        RecalculateHeight();
    }

    private void RenderDemoView(string? latestPrompt = null)
    {
        _demoStage.Children.Clear();
        var spec = _activeId == "deepseek" ? DeepSeekSpec : GeminiSpec;
        var accent = new SolidColorBrush(spec.Accent);

        var layout = Ui.Rows("42", "*");
        layout.Background = Ui.Deep;

        // Имитация шапки встроенного веб-приложения для превью
        var webTop = Ui.Columns("auto", "*", "auto");
        webTop.Background = Ui.Tile;
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0) };
        brand.Children.Add(Ui.Icon(spec.Glyph, 14, accent).Margin(0, 0, 8, 0));
        brand.Children.Add(Ui.Label(spec.FullTitle, 13, weight: FontWeights.SemiBold));
        brand.Children.Add(Ui.Label(" · Web App", 12, Ui.Faint));
        webTop.Children.Add(brand.At(0, 0));

        var badgeText = _activeId == "deepseek" ? "DeepThink (R1)  ·  Search" : "2.5 Pro  ·  Без API-ключа";
        webTop.Children.Add(Ui.Label(badgeText, 11.5, Ui.Muted).Margin(0, 0, 16, 0).At(0, 2));
        layout.Children.Add(webTop.At(0, 0));

        var feed = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        var question = latestPrompt ?? (_activeId == "deepseek"
            ? "Покажи короткий пример пружинной анимации на C# и объясни, как работает затухание."
            : "Привет! Что умеет Island на Windows и как быстро вызывать инструменты?");

        feed.Children.Add(new Border
        {
            Child = Ui.Wrapped(question, 13.5, Brushes.White),
            Background = new SolidColorBrush(Color.FromArgb(0xD8, spec.Accent.R, spec.Accent.G, spec.Accent.B)),
            CornerRadius = new CornerRadius(16, 16, 4, 16),
            Padding = new Thickness(14, 9, 14, 10),
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 520,
            Margin = new Thickness(0, 0, 0, 14)
        });

        var replyCard = new StackPanel { MaxWidth = 650, HorizontalAlignment = HorizontalAlignment.Left };
        if (_activeId == "deepseek")
        {
            replyCard.Children.Add(new Border
            {
                Child = Ui.Wrapped("Размышление · 2 сек: классический гармонический осциллятор F = −k·x − c·v интегрируется полунеявным методом Эйлера без потери устойчивости.", 12, Ui.Muted),
                BorderBrush = accent,
                BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(10, 2, 0, 2),
                Margin = new Thickness(0, 0, 0, 10)
            });
            replyCard.Children.Add(MarkdownView.Render(
                "В **DeepSeek** прямо внутри острова доступны режимы **DeepThink** и **Search** без настройки API-ключей:\n\n" +
                "```cs\nvar force = -stiffness * (value - target) - damping * velocity;\nvelocity += force * dt;\nvalue += velocity * dt;\n```\n\n" +
                "- Переключение между **Gemini** и **DeepSeek** сохраняет контекст обеих вкладок;\n" +
                "- Остров автоматически и плавно растёт по высоте вместе с диалогом.",
                text => Services.CopyText(text)));
        }
        else
        {
            replyCard.Children.Add(MarkdownView.Render(
                "**Gemini** встроен в Island как полноценное веб-приложение — никаких API-ключей не нужно:\n\n" +
                "- **Главная**: плеер с синхронным текстом песен и 8 быстрых инструментов;\n" +
                "- **Чат**: мгновенное переключение между `Gemini` и `DeepSeek` в один клик;\n" +
                "- **Alt + Пробел**: командная строка, таймеры, калькулятор и быстрый вопрос в ИИ.",
                text => Services.CopyText(text)));
        }

        feed.Children.Add(Ui.Card(replyCard, 15, new Thickness(16, 12, 16, 12), Ui.Overlay));
        layout.Children.Add(Ui.Scroll(feed).At(1, 0));
        _demoStage.Children.Add(layout);
    }

    // ── Скрипт моста внутри WebView2 (троттлинг метрик высоты + вставка промпта) ──

    private const string BridgeScript = """
        (() => {
            if (window.__islandBridgeInstalled) return;
            window.__islandBridgeInstalled = true;

            const style = document.createElement('style');
            style.textContent = `
                ::-webkit-scrollbar { width: 6px; height: 6px; }
                ::-webkit-scrollbar-track { background: transparent; }
                ::-webkit-scrollbar-thumb { background: rgba(255,255,255,0.2); border-radius: 3px; }
                ::-webkit-scrollbar-thumb:hover { background: rgba(255,255,255,0.35); }
            `;
            const attachStyle = () => (document.head || document.documentElement)?.appendChild(style);
            if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', attachStyle, { once: true });
            else attachStyle();

            let timer = 0;
            const report = () => {
                timer = 0;
                try {
                    const selectors = 'user-query, model-response, message-content, .ds-markdown, [data-message-author-role], .fbb737a4';
                    const nodes = document.querySelectorAll(selectors);
                    const box = document.querySelector('textarea, rich-textarea [contenteditable="true"], div[contenteditable="true"]');
                    const inputLines = box ? Math.max(1, Math.round(box.clientHeight / 24)) : 1;
                    window.chrome?.webview?.postMessage({
                        kind: 'metrics',
                        messages: nodes.length,
                        inputLines
                    });
                } catch {}
            };

            const schedule = () => {
                if (!timer) timer = setTimeout(report, 200);
            };

            window.addEventListener('load', () => {
                report();
                const observer = new MutationObserver(schedule);
                if (document.body) observer.observe(document.body, { childList: true, subtree: true });
                document.addEventListener('input', schedule, true);
            });

            window.__islandSendPrompt = (text) => {
                const textarea = document.querySelector('textarea#chat-input, textarea');
                if (textarea) {
                    textarea.focus();
                    const setter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, 'value')?.set;
                    if (setter) setter.call(textarea, text);
                    else textarea.value = text;
                    textarea.dispatchEvent(new Event('input', { bubbles: true }));
                    setTimeout(() => {
                        const send = document.querySelector('[role="button"][aria-disabled="false"] svg, button[type="submit"], .ds-icon-button:not([aria-disabled="true"])');
                        const btn = send?.closest('[role="button"], button');
                        if (btn) btn.click();
                        else textarea.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
                    }, 90);
                    return true;
                }

                const editable = document.querySelector('rich-textarea [contenteditable="true"], div[contenteditable="true"]');
                if (editable) {
                    editable.focus();
                    document.execCommand('selectAll', false, null);
                    document.execCommand('insertText', false, text);
                    editable.dispatchEvent(new InputEvent('input', { bubbles: true, data: text }));
                    setTimeout(() => {
                        const btn = document.querySelector('button.send-button, button[aria-label*="Send"], button[aria-label*="Отправить"]');
                        if (btn && !btn.disabled) btn.click();
                        else editable.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
                    }, 110);
                    return true;
                }
                return false;
            };
        })();
        """;

    private sealed record ServiceSpec(string Id, string Title, string FullTitle, string Url, string Glyph, Color Accent);

    private sealed class SessionSlot(ServiceSpec spec, WebView2CompositionControl control)
    {
        public ServiceSpec Spec { get; } = spec;
        public WebView2CompositionControl Control { get; } = control;
        public bool Initialized { get; set; }
        public bool Initializing { get; set; }
        public bool Loading { get; set; }
        public double SuggestedHeight { get; set; } = BaseWebHeight;
    }
}
