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
    public static async Task<string> ReadAsync(CapturedImage image)
    {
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
    }
}

/// <summary>QR-коды: поиск на снимке экрана и построение из текста.</summary>
public static class QrTools
{
    public static IReadOnlyList<string> Decode(CapturedImage image)
    {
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
        if (results is null)
        {
            var single = reader.Decode(source);
            if (single is not null)
                results = [single];
        }

        if (results is null)
            return;

        foreach (var result in results)
        {
            if (!string.IsNullOrEmpty(result?.Text) && !found.Contains(result.Text))
                found.Add(result.Text);
        }
    }

    private static CapturedImage Half(CapturedImage image)
    {
        var width = image.Width / 2;
        var height = image.Height / 2;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var from = (y * 2 * image.Width + x * 2) * 4;
                var to = (y * width + x) * 4;
                pixels[to] = image.Pixels[from];
                pixels[to + 1] = image.Pixels[from + 1];
                pixels[to + 2] = image.Pixels[from + 2];
                pixels[to + 3] = 255;
            }
        }

        return new CapturedImage(image.Left, image.Top, width, height, pixels);
    }
}
