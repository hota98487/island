using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Island.Platform.Capture;
using Island.Platform.Shell;

namespace Island.App.Controls;

/// <summary>
/// Значки из системного шрифта «Segoe Fluent Icons» (в Windows 10 — «Segoe MDL2 Assets»).
/// Берутся только коды, которые есть в обоих шрифтах.
/// </summary>
internal static class Icons
{
    public const string Previous = "\uE892";
    public const string Play = "\uE768";
    public const string Pause = "\uE769";
    public const string Next = "\uE893";
    public const string Home = "\uE80F";
    public const string Chat = "\uE8BD";
    public const string Pin = "\uE718";
    public const string Pinned = "\uE840";
    public const string Settings = "\uE713";
    public const string Close = "\uE711";
    public const string Add = "\uE710";
    public const string Delete = "\uE74D";
    public const string Copy = "\uE8C8";
    public const string Paste = "\uE77F";
    public const string Save = "\uE74E";
    public const string Search = "\uE721";
    public const string Send = "\uE724";
    public const string Attach = "\uE723";
    public const string Stop = "\uE71A";
    public const string Refresh = "\uE72C";
    public const string Back = "\uE72B";
    public const string More = "\uE712";
    public const string Edit = "\uE70F";
    public const string Undo = "\uE7A7";
    public const string Redo = "\uE7A6";
    public const string Folder = "\uE8B7";
    public const string Document = "\uE8A5";
    public const string Picture = "\uEB9F";
    public const string Link = "\uE71B";
    public const string Globe = "\uE774";
    public const string History = "\uE81C";
    public const string Clock = "\uE823";
    public const string Timer = "\uE916";
    public const string Microphone = "\uE720";
    public const string Mic = "\uE720";
    public const string MicOff = "\uEC54";
    public const string Camera = "\uE722";
    public const string Video = "\uE714";
    public const string Volume = "\uE767";
    public const string Mute = "\uE74F";
    public const string Wifi = "\uE701";
    public const string Bluetooth = "\uE702";
    public const string Vpn = "\uE705";
    public const string Moon = "\uE708";
    public const string Sun = "\uE706";
    public const string Lock = "\uE72E";
    public const string Download = "\uE896";
    public const string Share = "\uE72D";
    public const string Star = "\uE734";
    public const string Emoji = "\uE76E";
    public const string Color = "\uE790";
    public const string Eyedropper = "\uEF3C";
    public const string Qr = "\uED14";
    public const string Crop = "\uE7A8";
    public const string FullScreen = "\uE740";
    public const string Record = "\uE7C8";
    public const string TextScan = "\uE8D2";
    public const string PlainText = "\uE8E9";
    public const string Command = "\uE756";
    public const string Clipboard = "\uF0E3";
    public const string Shelf = "\uE8F1";
    public const string Note = "\uE70B";
    public const string Control = "\uE9E9";
    public const string Bulb = "\uEA80";
    public const string Check = "\uE73E";
    public const string ChevronDown = "\uE70D";
    public const string ChevronRight = "\uE76C";
    public const string ChevronUp = "\uE70E";
    public const string Info = "\uE946";
    public const string Warning = "\uE7BA";
    public const string Music = "\uE8D6";
    public const string Arrow = "\uE8AD";
    public const string Rectangle = "\uE739";
    public const string Highlight = "\uE7E6";
    public const string Pen = "\uED63";
    public const string Blur = "\uE7B3";
    public const string Text = "\uE8D2";
    public const string App = "\uE71D";
    public const string Calculator = "\uE8EF";
    public const string Bell = "\uEA8F";
    public const string Battery = "\uE83F";
    public const string Bolt = "\uE945";
    public const string Keyboard = "\uE765";
    public const string Robot = "\uE99A";
    public const string OpenExternal = "\uE8A7";
    public const string Sparkle = "\uE734";
    public const string Update = "\uE777";
    public const string Key = "\uE8D7";
    public const string Profile = "\uE77B";

    public const string Calendar = "\uE787";
    public const string Phone = "\uE8EA";
    public const string Widgets = "\uE71D";
    public const string Translate = "\uE8C1";
    public const string Brightness = "\uE706";
    public const string Speaker = "\uE7F5";
    public const string Stats = "\uE9D9";
    public const string Gallery = "\uEB9F";
    public const string Forward = "\uE72A";
    public const string Mixer = "\uE995";
    public const string Focus = "\uE916";
    public const string Snippet = "\uE8A1";
    public const string Leaf = "\uE8BE";
    public const string Theme = "\uE793";
    public const string DockLeft = "\uE90C";
    public const string DockRight = "\uE90D";

    public const string Coffee = "\uEC32";
    public const string Power = "\uE7E8";
    public const string Swap = "\uE8AB";

    /// <summary>Все значки с именами — для листа проверки шрифта.</summary>
    public static IEnumerable<(string Name, string Glyph)> All()
    {
        return typeof(Icons)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (field.Name, (string)field.GetRawConstantValue()!));
    }
}

/// <summary>Мелкие строительные блоки интерфейса: текст, кнопки, поля, картинки, анимации.</summary>
internal static class Ui
{
    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public static readonly FontFamily TextFont = new("Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily DisplayFont = new("Segoe UI Variable Display, Segoe UI");
    public static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    // ── Палитра темы ─────────────────────────────────────────────────────────
    // Кисти не заморожены: при смене темы меняется их цвет, и все элементы, которые на них
    // ссылаются, перекрашиваются сами. Поэтому создаются они на потоке интерфейса —
    // App вызывает ApplyTheme до того, как появится первое окно.

    public static readonly SolidColorBrush Text = Mutable(0xF5, 0xF5, 0xF7);
    public static readonly SolidColorBrush Muted = Mutable(0xA1, 0xA1, 0xA8);
    public static readonly SolidColorBrush Faint = Mutable(0x8E, 0x8E, 0x95);
    public static readonly SolidColorBrush Chip = Mutable(0xFF, 0xFF, 0xFF, 0x16);
    public static readonly SolidColorBrush ChipHover = Mutable(0xFF, 0xFF, 0xFF, 0x26);
    public static readonly SolidColorBrush Stroke = Mutable(0xFF, 0xFF, 0xFF, 0x1C);

    /// <summary>Тонкая обводка карточек: слегка высвечивает края в тёмной и мягко отделяет белые карточки в светлой теме.</summary>
    public static readonly SolidColorBrush Border = Mutable(0xFF, 0xFF, 0xFF, 0x16);

    /// <summary>Подложка карточек: полупрозрачная в тёмной теме, чистая белая приподнятая в светлой.</summary>
    public static readonly SolidColorBrush CardBack = Mutable(0xFF, 0xFF, 0xFF, 0x16);

    public static readonly SolidColorBrush Danger = Mutable(0xFF, 0x45, 0x3A);
    public static readonly SolidColorBrush Green = Mutable(0x30, 0xD1, 0x58);
    public static readonly SolidColorBrush Orange = Mutable(0xFF, 0x9F, 0x0A);
    public static readonly SolidColorBrush Field = Mutable(0x2C, 0x2C, 0x2E);

    /// <summary>Плашки без прозрачности: обложка, плитки инструментов.</summary>
    public static readonly SolidColorBrush Tile = Mutable(0x2C, 0x2C, 0x2E);

    /// <summary>Всплывающие поверхности: меню, подсказки, списки.</summary>
    public static readonly SolidColorBrush Surface = Mutable(0x2C, 0x2C, 0x2E);

    public static readonly SolidColorBrush SurfaceStroke = Mutable(0xFF, 0xFF, 0xFF, 0x34);

    /// <summary>Уведомление внутри панели.</summary>
    public static readonly SolidColorBrush ToastBack = Mutable(0x3A, 0x3A, 0x3C);

    /// <summary>Лёгкая подложка капсулы вкладок и нижней полоски.</summary>
    public static readonly SolidColorBrush Overlay = Mutable(0xFF, 0xFF, 0xFF, 0x12);

    public static readonly SolidColorBrush OverlayStroke = Mutable(0xFF, 0xFF, 0xFF, 0x16);

    /// <summary>Фон обычных окон: настройки, редактор.</summary>
    public static readonly SolidColorBrush WindowBack = Mutable(0x1C, 0x1C, 0x1E);

    /// <summary>Боковая колонка окна настроек.</summary>
    public static readonly SolidColorBrush SideBack = Mutable(0x15, 0x15, 0x17);

    /// <summary>Глубокие поверхности чата и блоков кода.</summary>
    public static readonly SolidColorBrush Deep = Mutable(0x14, 0x14, 0x17);

    /// <summary>Подложка подсказки «отпустите файл»: почти непрозрачный цвет панели.</summary>
    public static readonly SolidColorBrush Shade = Mutable(0x1C, 0x1C, 0x1E, 0xEE);

    /// <summary>Незаполненная часть ползунков и полос прогресса.</summary>
    public static readonly SolidColorBrush Track = Mutable(0xFF, 0xFF, 0xFF, 0x38);

    /// <summary>Облака и луна на значках погоды — на светлом фоне им нужно быть темнее.</summary>
    public static readonly SolidColorBrush Cloud = Mutable(0xD1, 0xD1, 0xD6);

    public static readonly SolidColorBrush DarkCloud = Mutable(0x9A, 0x9A, 0xA2);

    public static readonly SolidColorBrush MoonFill = Mutable(0xE5, 0xE5, 0xEA);

    /// <summary>Тонкий ободок вокруг белых глаз персонажа, чтобы они не терялись на светлой пилюле.</summary>
    public static readonly SolidColorBrush EyeRim = Mutable(0x00, 0x00, 0x00, 0x00);

    /// <summary>Сейчас действует светлая тема.</summary>
    public static bool IsLight { get; private set; }

    /// <summary>Тема сменилась — элементы, которые рисуют себя сами, перерисовываются.</summary>
    public static event Action? ThemeChanged;

    /// <summary>
    /// Включает светлую или тёмную палитру: перекрашивает общие кисти и подменяет ресурсы,
    /// на которые ссылаются стили (через DynamicResource).
    /// </summary>
    public static void ApplyTheme(bool light)
    {
        var changed = light != IsLight;
        IsLight = light;

        Set(Text, light ? 0x1C1C1E : 0xF5F5F7);
        Set(Muted, light ? 0x5E5E63 : 0xA1A1A8);
        Set(Faint, light ? 0x6B6B72 : 0x8E8E95);
        Set(Chip, light ? 0x0F000000 : 0x16FFFFFF, alpha: true);
        Set(ChipHover, light ? 0x1C000000 : 0x26FFFFFF, alpha: true);
        Set(Stroke, light ? 0x1A000000 : 0x22FFFFFF, alpha: true);
        Set(Border, light ? 0x1C000000 : 0x20FFFFFF, alpha: true);
        Set(CardBack, light ? 0xFFFFFFFF : 0x18FFFFFF, alpha: true);
        Set(Danger, light ? 0xFF3B30 : 0xFF453A);
        Set(Green, light ? 0x28B24B : 0x30D158);
        Set(Orange, light ? 0xF08A00 : 0xFF9F0A);
        Set(Field, light ? 0xE8E8EE : 0x2C2C2E);
        Set(Tile, light ? 0xFFFFFF : 0x303037);
        Set(Surface, light ? 0xFFFFFF : 0x2C2C2E);
        Set(SurfaceStroke, light ? 0x22000000 : 0x34FFFFFF, alpha: true);
        Set(ToastBack, light ? 0xFFFFFF : 0x3A3A3C);
        Set(Overlay, light ? 0x0B000000 : 0x12FFFFFF, alpha: true);
        Set(OverlayStroke, light ? 0x12000000 : 0x16FFFFFF, alpha: true);
        Set(WindowBack, light ? 0xF2F2F7 : 0x1C1C1E);
        Set(SideBack, light ? 0xE6E6EB : 0x151517);
        Set(Deep, light ? 0xFFFFFF : 0x141417);
        Set(Shade, light ? 0xEEF2F2F7 : 0xEE1C1C1E, alpha: true);
        Set(Track, light ? 0x24000000 : 0x38FFFFFF, alpha: true);
        Set(Cloud, light ? 0xA4A4AE : 0xD1D1D6);
        Set(DarkCloud, light ? 0x76767E : 0x9A9AA2);
        Set(MoonFill, light ? 0x9A9AA2 : 0xE5E5EA);
        Set(EyeRim, light ? 0x40000000 : 0x00000000, alpha: true);

        // Ресурсы для стилей из IslandTheme.xaml.
        if (Application.Current is not null)
        {
            var resources = Application.Current.Resources;
            resources["IslandText"] = Copy(Text);
            resources["IslandMuted"] = Copy(Muted);
            resources["IslandFaint"] = Copy(Faint);
            resources["IslandChip"] = Copy(Chip);
            resources["IslandChipHover"] = Copy(ChipHover);
            resources["IslandStroke"] = Copy(Stroke);
            resources["IslandBorder"] = Copy(Border);
            resources["IslandDanger"] = Copy(Danger);
            resources["IslandGreen"] = Copy(Green);
            resources["IslandOrange"] = Copy(Orange);
            resources["IslandAccentText"] = Brushes.White;
            resources["IslandField"] = Copy(Field);
            resources["IslandWindow"] = Copy(WindowBack);
            resources["IslandSurface"] = Copy(Surface);
            resources["IslandSurfaceStroke"] = Copy(SurfaceStroke);
            resources["IslandHoverSoft"] = FrozenBrush(light ? 0x0A000000u : 0x12FFFFFFu);
            resources["IslandPressSoft"] = FrozenBrush(light ? 0x14000000u : 0x20FFFFFFu);
            resources["IslandScrollBar"] = FrozenBrush(light ? 0x33000000u : 0x38FFFFFFu);
            resources["IslandScrollBarHover"] = FrozenBrush(light ? 0x5C000000u : 0x66FFFFFFu);
            resources["IslandSliderTrack"] = FrozenBrush(light ? 0x24000000u : 0x2EFFFFFFu);
            resources["IslandSwitchOff"] = FrozenBrush(light ? 0xFFD1D1D6u : 0xFF39393Du);
            resources["IslandKnobStroke"] = FrozenBrush(light ? 0x26000000u : 0x00000000u);
            resources["IslandTabText"] = TabTextBrush();
        }

        if (changed)
            ThemeChanged?.Invoke();
    }

    private static void Set(SolidColorBrush brush, long value, bool alpha = false)
    {
        var color = alpha
            ? Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value)
            : Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        if (brush.Color != color)
            brush.Color = color;
    }

    private static SolidColorBrush Copy(SolidColorBrush source)
    {
        var brush = new SolidColorBrush(source.Color);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FrozenBrush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Mutable(byte r, byte g, byte b, byte a = 255) => new(Color.FromArgb(a, r, g, b));

    private static readonly SolidColorBrush DefaultAccent = FrozenBrush(0xFF0A84FFu);
    private static readonly SolidColorBrush DefaultAccentSoft = FrozenBrush(0x380A84FFu);

    /// <summary>Акцент из настроек. Кисть заморожена и синхронизирована с ресурсами приложения.</summary>
    public static SolidColorBrush Accent => Application.Current?.Resources["IslandAccent"] as SolidColorBrush ?? DefaultAccent;

    /// <summary>Полупрозрачный акцент для мягких подложек и выделений.</summary>
    public static SolidColorBrush AccentSoft => Application.Current?.Resources["IslandAccentSoft"] as SolidColorBrush ?? DefaultAccentSoft;

    public static Color AccentColor => Accent.Color;

    /// <summary>Записывает замороженные кисти акцента в ресурсы приложения.</summary>
    public static void SetAccent(Color color)
    {
        var accent = new SolidColorBrush(color);
        accent.Freeze();
        var soft = new SolidColorBrush(Color.FromArgb(0x38, color.R, color.G, color.B));
        soft.Freeze();
        var hover = new SolidColorBrush(Mix(color, Colors.White, 0.16));
        hover.Freeze();

        if (Application.Current is null)
            return;

        var resources = Application.Current.Resources;
        resources["IslandAccent"] = accent;
        resources["IslandAccentSoft"] = soft;
        resources["IslandAccentHover"] = hover;
        resources["IslandTabText"] = TabTextBrush();
    }

    private static SolidColorBrush TabTextBrush()
    {
        var c = Accent.Color;
        var text = IsLight ? Mix(c, Colors.Black, 0.12) : Mix(c, Colors.White, 0.28);
        return FrozenBrush((uint)(text.A << 24 | text.R << 16 | text.G << 8 | text.B));
    }

    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    // ── Текст и значки ───────────────────────────────────────────────────────

    public static TextBlock Label(string text, double size = 13, Brush? brush = null, FontWeight? weight = null)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = size,
            FontFamily = TextFont,
            FontWeight = weight ?? FontWeights.Normal,
            Foreground = brush ?? Text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static TextBlock Wrapped(string text, double size = 13, Brush? brush = null)
    {
        var label = Label(text, size, brush);
        label.TextWrapping = TextWrapping.Wrap;
        label.TextTrimming = TextTrimming.None;
        return label;
    }

    /// <summary>Табличные цифры одинаковой ширины: часы, таймеры и счётчики не дёргаются каждую секунду.</summary>
    public static TextBlock Tabular(this TextBlock tb)
    {
        System.Windows.Documents.Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    public static TextBlock Icon(string glyph, double size = 16, Brush? brush = null)
    {
        return new TextBlock
        {
            Text = glyph,
            FontFamily = IconFont,
            FontSize = size,
            Foreground = brush ?? Text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }

    // ── Кнопки ───────────────────────────────────────────────────────────────

    public static Button IconButton(string glyph, Action click, string? tip = null, double size = 32, double glyphSize = 15)
    {
        var button = new Button
        {
            Style = Style("IslandIconButton"),
            Content = glyph,
            Width = size,
            Height = size,
            FontSize = glyphSize,
            ToolTip = tip
        };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Плашка «значок + текст». Tag = "on" подсвечивает её акцентом, "flat" убирает фон.</summary>
    public static Button ChipButton(string? glyph, string text, Action click, string? tip = null)
    {
        // Текст и значок берут цвет у кнопки: на выбранной (акцентной) плашке он белый в любой теме.
        var button = new Button { Style = Style("IslandChipButton"), ToolTip = tip };
        var follow = new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = button };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph is not null)
        {
            var icon = Icon(glyph, 13);
            icon.Margin = new Thickness(0, 0, text.Length > 0 ? 6 : 0, 0);
            icon.SetBinding(TextBlock.ForegroundProperty, follow);
            content.Children.Add(icon);
        }

        if (text.Length > 0)
        {
            var label = Label(text, 12.5);
            label.SetBinding(TextBlock.ForegroundProperty, follow);
            content.Children.Add(label);
        }

        button.Content = content;
        button.Click += (_, _) => click();
        return button;
    }

    public static Button BareButton(UIElement content, Action click, Thickness? padding = null)
    {
        var button = new Button { Style = Style("IslandBareButton"), Content = content, Padding = padding ?? new Thickness(0) };
        button.Click += (_, _) => click();
        return button;
    }

    public static TextBox Box(string placeholder = "", string text = "")
    {
        return new TextBox { Style = Style("IslandTextBox"), Tag = placeholder, Text = text };
    }

    public static ScrollViewer Scroll(UIElement content, double maxHeight = double.PositiveInfinity)
    {
        return new ScrollViewer
        {
            Content = content,
            MaxHeight = maxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            PanningMode = PanningMode.VerticalOnly
        };
    }

    /// <summary>
    /// Вложенная горизонтальная прокрутка «съедает» колесо мыши. Этот приём отдаёт его родителю,
    /// чтобы список продолжал листаться, когда курсор стоит над блоком кода или таблицей.
    /// </summary>
    public static ScrollViewer PassWheel(ScrollViewer inner)
    {
        inner.PreviewMouseWheel += (sender, args) =>
        {
            args.Handled = true;
            var forwarded = new System.Windows.Input.MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = sender };
            (VisualTreeHelper.GetParent((DependencyObject)sender) as UIElement)?.RaiseEvent(forwarded);
        };
        return inner;
    }

    public static Border Card(UIElement child, double radius = 14, Thickness? padding = null, Brush? background = null)
    {
        return new Border
        {
            Child = child,
            CornerRadius = new CornerRadius(radius),
            Padding = padding ?? new Thickness(12),
            Background = background ?? CardBack,
            BorderBrush = Border,
            BorderThickness = new Thickness(1)
        };
    }

    public static T At<T>(this T element, int row, int column, int rowSpan = 1, int columnSpan = 1) where T : UIElement
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetRowSpan(element, rowSpan);
        Grid.SetColumnSpan(element, columnSpan);
        return element;
    }

    public static T Margin<T>(this T element, double left, double top, double right, double bottom) where T : FrameworkElement
    {
        element.Margin = new Thickness(left, top, right, bottom);
        return element;
    }

    public static Grid Columns(params string[] widths)
    {
        var grid = new Grid();
        foreach (var width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Length(width) });
        return grid;
    }

    public static Grid Rows(params string[] heights)
    {
        var grid = new Grid();
        foreach (var height in heights)
            grid.RowDefinitions.Add(new RowDefinition { Height = Length(height) });
        return grid;
    }

    private static GridLength Length(string value) => value switch
    {
        "*" => new GridLength(1, GridUnitType.Star),
        "auto" => GridLength.Auto,
        _ when value.EndsWith('*') => new GridLength(double.Parse(value[..^1], System.Globalization.CultureInfo.InvariantCulture), GridUnitType.Star),
        _ => new GridLength(double.Parse(value, System.Globalization.CultureInfo.InvariantCulture))
    };

    // ── Картинки ─────────────────────────────────────────────────────────────

    /// <summary>Декодирует JPEG/PNG из памяти. <paramref name="decodeWidth"/> экономит память на миниатюрах.</summary>
    public static BitmapSource? Image(byte[]? encoded, int decodeWidth = 0)
    {
        if (encoded is null || encoded.Length == 0)
            return null;

        using var stream = new MemoryStream(encoded, writable: false);
        return DecodeImage(stream, decodeWidth);
    }

    private static BitmapSource? DecodeImage(Stream stream, int decodeWidth)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0)
                bitmap.DecodePixelWidth = decodeWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    public static BitmapSource? ImageFile(string? path, int decodeWidth = 0)
    {
        if (path is null || !File.Exists(path))
            return null;

        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return DecodeImage(input, decodeWidth);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static BitmapSource Bitmap(CapturedImage image)
    {
        var bitmap = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null, image.Pixels, image.Stride);
        bitmap.Freeze();
        return bitmap;
    }

    public static BitmapSource Bitmap(ShellThumbnail.ShellImage image)
    {
        var bitmap = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null, image.Pixels, image.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // ── Цвет ─────────────────────────────────────────────────────────────────

    public static Color ParseColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex.Trim()) is Color color)
                return color;
        }
        catch (FormatException)
        {
            // В файле настроек может оказаться не цвет, а произвольная строка.
        }

        return fallback;
    }

    public static Color Mix(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(from.A + (to.A - from.A) * t),
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    public static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>
    /// Извлекает доминирующий насыщенный оттенок из обложки трека (быстрая выборка 16×16)
    /// с ограничением HSL (S: 0.45..0.80, L: 0.48..0.65) для мягкого свечения и акцента плеера.
    /// </summary>
    public static Color? ExtractDominantColor(BitmapSource? source)
    {
        if (source is null || source.PixelWidth <= 0 || source.PixelHeight <= 0)
            return null;

        try
        {
            const int sampleSize = 16;
            var scaleX = (double)sampleSize / source.PixelWidth;
            var scaleY = (double)sampleSize / source.PixelHeight;
            var scaled = new TransformedBitmap(source, new ScaleTransform(scaleX, scaleY));
            var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            var w = Math.Max(1, converted.PixelWidth);
            var h = Math.Max(1, converted.PixelHeight);
            var stride = w * 4;
            var pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            const int bins = 24;
            Span<double> weights = stackalloc double[bins];
            Span<double> sumR = stackalloc double[bins];
            Span<double> sumG = stackalloc double[bins];
            Span<double> sumB = stackalloc double[bins];

            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 128)
                    continue;

                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                RgbToHsl(r, g, b, out var hue, out var sat, out var light);
                if (sat < 0.14 || light < 0.08 || light > 0.92)
                    continue;

                var bin = Math.Clamp((int)(hue * bins) % bins, 0, bins - 1);
                var weight = sat * sat * (1.0 - Math.Abs(2.0 * light - 1.0));
                weights[bin] += weight;
                sumR[bin] += r * weight;
                sumG[bin] += g * weight;
                sumB[bin] += b * weight;
            }

            var best = -1;
            var bestWeight = 0.0;
            for (var i = 0; i < bins; i++)
            {
                if (weights[i] > bestWeight)
                {
                    bestWeight = weights[i];
                    best = i;
                }
            }

            if (best < 0 || bestWeight <= 0.001)
                return null;

            var avgR = (byte)Math.Clamp(Math.Round(sumR[best] / bestWeight), 0, 255);
            var avgG = (byte)Math.Clamp(Math.Round(sumG[best] / bestWeight), 0, 255);
            var avgB = (byte)Math.Clamp(Math.Round(sumB[best] / bestWeight), 0, 255);
            RgbToHsl(avgR, avgG, avgB, out var bestH, out var bestS, out var bestL);
            return HslToRgb(bestH, Math.Clamp(bestS, 0.45, 0.80), Math.Clamp(bestL, 0.48, 0.65));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static void RgbToHsl(byte rByte, byte gByte, byte bByte, out double h, out double s, out double l)
    {
        var r = rByte / 255.0;
        var g = gByte / 255.0;
        var b = bByte / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        l = (max + min) * 0.5;
        var delta = max - min;
        if (delta < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }

        s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);
        if (max == r)
            h = ((g - b) / delta + (g < b ? 6.0 : 0.0)) / 6.0;
        else if (max == g)
            h = ((b - r) / delta + 2.0) / 6.0;
        else
            h = ((r - g) / delta + 4.0) / 6.0;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        var q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
        var p = 2.0 * l - q;
        var r = HueToRgb(p, q, h + 1.0 / 3.0);
        var g = HueToRgb(p, q, h);
        var b = HueToRgb(p, q, h - 1.0 / 3.0);
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255.0), 0, 255));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0)
            t += 1.0;
        if (t > 1)
            t -= 1.0;
        if (t < 1.0 / 6.0)
            return p + (q - p) * 6.0 * t;
        if (t < 0.5)
            return q;
        if (t < 2.0 / 3.0)
            return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
        return p;
    }

    // ── Время ────────────────────────────────────────────────────────────────

    public static string Clock(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    public static string Ago(DateTime time)
    {
        var span = DateTime.Now - time;
        if (span.TotalSeconds < 50)
            return "сейчас";
        if (span.TotalMinutes < 60)
            return $"{Math.Max(1, (int)span.TotalMinutes)} мин";
        if (span.TotalHours < 24)
            return $"{(int)span.TotalHours} ч";
        if (span.TotalDays < 7)
            return $"{(int)span.TotalDays} дн";
        return time.ToString("d MMM", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
    }

    // ── Анимации ─────────────────────────────────────────────────────────────

    public static readonly IEasingFunction EaseOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    public static void Fade(UIElement element, double to, int milliseconds = 160, Action? done = null)
    {
        var animation = new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = EaseOut };
        if (done is not null)
            animation.Completed += (_, _) => done();
        element.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    /// <summary>Появление снизу: содержимое проявляется и поднимается на несколько пикселей.</summary>
    public static void Rise(FrameworkElement element, double from = 8, int milliseconds = 220)
    {
        var shift = new TranslateTransform(0, from);
        element.RenderTransform = shift;
        element.Opacity = 0;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = EaseOut });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = EaseOut });
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
