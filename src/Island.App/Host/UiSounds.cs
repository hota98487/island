using System.IO;
using System.Media;

namespace Island.App.Host;

/// <summary>
/// Тихие звуки интерфейса. Файлов со звуками нет: короткие мягкие ноты синтезируются при первом
/// использовании и хранятся в памяти. Громкость заложена прямо в сигнал.
/// open/close — раскрытие и сворачивание, toast — уведомление, success — готово, alert — таймер.
/// </summary>
internal static class UiSounds
{
    private const int Rate = 44100;

    private static readonly Dictionary<string, byte[]> Cache = [];
    private static SoundPlayer? _player;
    private static long _lastAt;
    private static int _lastPriority;

    public static void Play(string kind, double volume)
    {
        if (volume <= 0.001)
            return;

        // Звуки не накладываются: в короткий промежуток после важного звука тихий не играет.
        var priority = kind switch
        {
            "alert" => 3,
            "success" => 2,
            _ => 1
        };
        var now = Environment.TickCount64;
        if (now - _lastAt < 400 && priority <= _lastPriority)
            return;

        _lastAt = now;
        _lastPriority = priority;

        var key = kind + ":" + Math.Round(volume, 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!Cache.TryGetValue(key, out var wave))
        {
            wave = Build(kind, volume);
            Cache[key] = wave;
        }

        try
        {
            _player?.Stop();
            _player?.Dispose();
            _player = new SoundPlayer(new MemoryStream(wave));
            _player.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            App.Log(ex);
        }
    }

    /// <summary>Ноты звука: частота, начало и длительность в секундах; общий множитель громкости.</summary>
    private static ((double Frequency, double Start, double Length)[] Notes, double Gain) Recipe(string kind) => kind switch
    {
        "open" => ([(784, 0, 0.09), (1175, 0.045, 0.13)], 0.55),
        "close" => ([(1175, 0, 0.08), (784, 0.04, 0.12)], 0.5),
        "toast" => ([(1046.5, 0, 0.14)], 0.45),
        "success" => ([(1046.5, 0, 0.2), (1318.5, 0.1, 0.28)], 0.75),
        _ => ([(784, 0, 0.32), (1046.5, 0.16, 0.32), (1318.5, 0.32, 0.55)], 1.0)
    };

    private static byte[] Build(string kind, double volume)
    {
        var (notes, gain) = Recipe(kind);
        var total = notes.Max(note => note.Start + note.Length) + 0.03;
        var count = (int)(total * Rate);
        var samples = new double[count];
        foreach (var (frequency, start, length) in notes)
        {
            var from = (int)(start * Rate);
            var size = (int)(length * Rate);
            for (var i = 0; i < size && from + i < count; i++)
            {
                var t = i / (double)Rate;
                // Мягкая атака, затем затухание как у колокольчика и короткий спад в конце.
                var attack = Math.Min(1, t / 0.006);
                var decay = Math.Exp(-t / (length * 0.38));
                var tail = Math.Min(1, (length - t) / 0.015);
                var envelope = attack * decay * Math.Max(0, tail);
                var phase = 2 * Math.PI * frequency * t;
                samples[from + i] += envelope * (Math.Sin(phase) + 0.22 * Math.Sin(2 * phase) + 0.06 * Math.Sin(3 * phase));
            }
        }

        var amplitude = Math.Clamp(volume, 0, 1) * gain * 0.42 * short.MaxValue;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var dataBytes = count * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write((short)Math.Clamp(sample * amplitude, short.MinValue, short.MaxValue));
        writer.Flush();
        return stream.ToArray();
    }
}
