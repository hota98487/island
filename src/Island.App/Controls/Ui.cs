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
    public const string Previous = "";
    public const string Play = "";
    public const string Pause = "";
    public const string Next = "";
    public const string Home = "";
    public const string Chat = "";
    public const string Pin = "";
    public const string Pinned = "";
    public const string Settings = "";
    public const string Close = "";
    public const string Add = "";
    public const string Delete = "";
    public const string Copy = "";
    public const string Paste = "";
    public const string Save = "";
    public const string Search = "";
    public const string Send = "";
    public const string Attach = "";
    public const string Stop = "";
    public const string Refresh = "";
    public const string Back = "";
    public const string More = "";
    public const string Edit = "";
    public const string Undo = "";
    public const string Folder = "";
    public const string Document = "";
    public const string Picture = "";
    public const string Link = "";
    public const string Globe = "";
    public const string History = "";
    public const string Clock = "";
    public const string Timer = "";
    public const string Microphone = "";
    public const string Camera = "";
    public const string Video = "";
    public const string Volume = "";
    public const string Mute = "";
    public const string Wifi = "";
    public const string Bluetooth = "";
    public const string Vpn = "";
    public const string Moon = "";
    public const string Sun = "";
    public const string Lock = "";
    public const string Download = "";
    public const string Share = "";
    public const string Star = "";
    public const string Emoji = "";
    public const string Color = "";
    public const string Eyedropper = "";
    public const string Qr = "";
    public const string Crop = "";
    public const string FullScreen = "";
    public const string Record = "";
    public const string TextScan = "";
    public const string PlainText = "";
    public const string Command = "";
    public const string Clipboard = "";
    public const string Shelf = "";
    public const string Note = "";
    public const string Control = "";
    public const string Bulb = "";
    public const string Check = "";
    public const string ChevronDown = "";
    public const string ChevronRight = "";
    public const string ChevronUp = "";
    public const string Info = "";
    public const string Warning = "";
    public const string Music = "";
    public const string Arrow = "";
    public const string Rectangle = "";
    public const string Highlight = "";
    public const string Pen = "";
    public const string Blur = "";
    public const string Text = "";
    public const string App = "";
    public const string Calculator = "";
    public const string Bell = "";
    public const string Battery = "";
    public const string Keyboard = "";
    public const string Robot = "";
    public const string OpenExternal = "";
    public const string Sparkle = "";
    public const string Update = "";
    public const string Key = "";

    public const string Calendar = "";
    public const string Phone = "";
    public const string Widgets = "";
    public const string Translate = "";
    public const string Brightness = "";
    public const string Speaker = "";
    public const string Stats = "";
    public const string Gallery = "";
    public const string Forward = "";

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

    public static readonly SolidColorBrush Text = Frozen(0xF5, 0xF5, 0xF7);
    public static readonly SolidColorBrush Muted = Frozen(0xA1, 0xA1, 0xA8);
    public static readonly SolidColorBrush Faint = Frozen(0x6C, 0x6C, 0x72);
    public static readonly SolidColorBrush Chip = Frozen(0xFF, 0xFF, 0xFF, 0x16);
    public static readonly SolidColorBrush ChipHover = Frozen(0xFF, 0xFF, 0xFF, 0x26);
    public static readonly SolidColorBrush Stroke = Frozen(0xFF, 0xFF, 0xFF, 0x1C);
    public static readonly SolidColorBrush Danger = Frozen(0xFF, 0x45, 0x3A);
    public static readonly SolidColorBrush Green = Frozen(0x30, 0xD1, 0x58);
    public static readonly SolidColorBrush Orange = Frozen(0xFF, 0x9F, 0x0A);
    public static readonly SolidColorBrush Field = Frozen(0x2C, 0x2C, 0x2E);

    /// <summary>Акцент из настроек. Кисть общая, поэтому смена цвета сразу видна везде.</summary>
    public static SolidColorBrush Accent => (SolidColorBrush)Application.Current.Resources["IslandAccent"];

    public static Color AccentColor => Accent.Color;

    /// <summary>Записывает акцент в ресурсы приложения.</summary>
    public static void SetAccent(Color color)
    {
        Application.Current.Resources["IslandAccent"] = new SolidColorBrush(color);
        Application.Current.Resources["IslandAccentSoft"] = new SolidColorBrush(Color.FromArgb(0x38, color.R, color.G, color.B));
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
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph is not null)
        {
            var icon = Icon(glyph, 13);
            icon.Margin = new Thickness(0, 0, text.Length > 0 ? 6 : 0, 0);
            content.Children.Add(icon);
        }

        if (text.Length > 0)
            content.Children.Add(Label(text, 12.5));

        var button = new Button { Style = Style("IslandChipButton"), Content = content, ToolTip = tip };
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

    public static CheckBox Switch(string caption, bool value, Action<bool> changed)
    {
        var box = new CheckBox { Style = Style("IslandSwitch"), Content = caption, IsChecked = value };
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        return box;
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
            Background = background ?? Chip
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

        try
        {
            using var stream = new MemoryStream(encoded);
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
            return Image(File.ReadAllBytes(path), decodeWidth);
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

    private static SolidColorBrush Frozen(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
