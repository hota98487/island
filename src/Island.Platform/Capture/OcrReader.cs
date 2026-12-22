using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace Island.Platform.Capture;

/// <summary>Распознавание текста встроенным движком Windows. Работает без сети.</summary>
public static class OcrReader
{
    /// <summary>Языки, для которых в системе установлены пакеты распознавания.</summary>
    public static IReadOnlyList<string> Languages()
    {
        return OcrEngine.AvailableRecognizerLanguages.Select(language => language.LanguageTag).ToList();
    }

    /// <summary>Возвращает распознанный текст либо пустую строку, если на картинке ничего нет.</summary>
    public static Task<string> ReadAsync(CapturedImage image)
    {
        // Увеличение и копирование пикселей выполняются в пуле потоков, чтобы не фризить UI-поток.
        return Task.Run(async () =>
        {
            if (image.Width <= 0 || image.Height <= 0 || image.Pixels.Length < image.Width * image.Height * 4)
                return "";

            var engine = OcrEngine.TryCreateFromUserProfileLanguages()
                         ?? OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(candidate => candidate is not null)
                         ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"));
            if (engine is null)
                throw new InvalidOperationException("В Windows не установлен ни один языковой пакет распознавания текста.");

            // Мелкий интерфейсный шрифт движок читает плохо — увеличиваем вдвое, пока позволяет предел.
            var limit = (int)OcrEngine.MaxImageDimension;
            var source = image;
            if (image.Height < 1400 && image.Width * 2 <= limit && image.Height * 2 <= limit)
                source = ScreenCapture.Upscale(image, 2);

            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                source.Pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                source.Width,
                source.Height,
                BitmapAlphaMode.Premultiplied);
            var result = await engine.RecognizeAsync(bitmap);

            var builder = new StringBuilder();
            foreach (var line in result.Lines)
                builder.AppendLine(line.Text);
            return builder.ToString().Trim();
        });
    }
}

/// <summary>QR-коды: поиск на снимке экрана и построение из текста.</summary>
public static class QrTools
{
    public static IReadOnlyList<string> Decode(CapturedImage image)
    {
        if (image.Width <= 0 || image.Height <= 0 || image.Pixels.Length < image.Width * image.Height * 4)
            return [];

        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                TryInverted = true,
                PossibleFormats = [BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX, BarcodeFormat.AZTEC]
            }
        };

        var found = new List<string>();
        Collect(reader, image, found);

        // На экране с большим масштабом код может быть слишком крупным для поиска — пробуем уменьшенную копию.
        if (found.Count == 0 && image.Width > 1400)
            Collect(reader, Half(image), found);
        return found;
    }

    /// <summary>Матрица модулей кода: истина — тёмный модуль. Поля в один модуль уже включены.</summary>
    public static bool[,]? Encode(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 2000)
            return null;

        try
        {
            var hints = new Dictionary<EncodeHintType, object>
            {
                [EncodeHintType.CHARACTER_SET] = "UTF-8",
                [EncodeHintType.MARGIN] = 1,
                [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M
            };
            var matrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
            var modules = new bool[matrix.Height, matrix.Width];
            for (var y = 0; y < matrix.Height; y++)
            {
                for (var x = 0; x < matrix.Width; x++)
                    modules[y, x] = matrix[x, y];
            }

            return modules;
        }
        catch (WriterException)
        {
            return null;
        }
    }

    private static void Collect(BarcodeReaderGeneric reader, CapturedImage image, List<string> found)
    {
        var source = new RGBLuminanceSource(image.Pixels, image.Width, image.Height, RGBLuminanceSource.BitmapFormat.BGRA32);
        var results = reader.DecodeMultiple(source);
        if (results is null || results.Length == 0)
        {
            var single = reader.Decode(source);
            if (single is not null)
                results = [single];
        }

        if (results is null || results.Length == 0)
            return;

        foreach (var result in results)
        {
            if (!string.IsNullOrEmpty(result?.Text) && !found.Contains(result.Text))
                found.Add(result.Text);
        }
    }

    /// <summary>Уменьшение вдвое с усреднением блоков 2×2 — без ступенчатого алиасинга на мелких модулях QR.</summary>
    private static CapturedImage Half(CapturedImage image)
    {
        var width = image.Width / 2;
        var height = image.Height / 2;
        if (width <= 0 || height <= 0)
            return image;

        var src = image.Pixels;
        var srcStride = image.Width * 4;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var row0 = (y * 2) * srcStride;
            var row1 = row0 + srcStride;
            var dstRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var c0 = row0 + x * 8;
                var c1 = c0 + 4;
                var c2 = row1 + x * 8;
                var c3 = c2 + 4;
                var to = dstRow + x * 4;
                pixels[to] = (byte)((src[c0] + src[c1] + src[c2] + src[c3] + 2) >> 2);
                pixels[to + 1] = (byte)((src[c0 + 1] + src[c1 + 1] + src[c2 + 1] + src[c3 + 1] + 2) >> 2);
                pixels[to + 2] = (byte)((src[c0 + 2] + src[c1 + 2] + src[c2 + 2] + src[c3 + 2] + 2) >> 2);
                pixels[to + 3] = 255;
            }
        }

        return new CapturedImage(image.Left, image.Top, width, height, pixels);
    }
}
