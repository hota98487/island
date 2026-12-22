using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Media;

namespace Island.App.Host;

/// <summary>
/// Тихие звуки интерфейса. Файлов со звуками нет: короткие мягкие ноты синтезируются при первом
/// использовании (22 050 Гц, 16-бит моно PCM) и хранятся в ограниченном кэше.
/// open/close — раскрытие и сворачивание, toast — уведомление, success — готово, alert — таймер.
/// </summary>
internal static class UiSounds
{
    private const int Rate = 22050;
    private const int MaxCacheEntries = 32;
    private const long SameKindCooldownMs = 350;
    private const long DistinctDebounceMs = 80;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();
    private static SoundPlayer? _player;
    private static MemoryStream? _stream;
    private static long _lastAt;
    private static int _lastPriority;
    private static string _lastKind = "";

    public static void Play(string kind, double volume)
    {
        if (volume <= 0.001)
            return;

        // Звуки не накладываются: повтор одного вида ограничен 350 мс, разные виды — 80 мс,
        // а важный звук (alert/success) не перебивается тихим и сам проходит сразу.
        var priority = kind switch
        {
            "alert" => 3,
            "success" => 2,
            _ => 1
        };

        lock (Gate)
        {
            var now = Environment.TickCount64;
            var elapsed = now - _lastAt;
            if (string.Equals(kind, _lastKind, StringComparison.Ordinal))
            {
                if (elapsed < SameKindCooldownMs)
                    return;
            }
            else if (priority < _lastPriority)
            {
                if (elapsed < SameKindCooldownMs)
                    return;
            }
            else if (priority == _lastPriority && elapsed < DistinctDebounceMs)
            {
                return;
            }

            _lastAt = now;
            _lastPriority = priority;
            _lastKind = kind;

            var rounded = Math.Round(Math.Clamp(volume, 0, 1), 2);
            var key = kind + ":" + rounded.ToString(CultureInfo.InvariantCulture);
            if (!Cache.TryGetValue(key, out var wave))
            {
                wave = Build(kind, rounded);
                while (Cache.Count >= MaxCacheEntries && CacheOrder.Count > 0)
                    Cache.Remove(CacheOrder.Dequeue());
                Cache[key] = wave;
                CacheOrder.Enqueue(key);
            }

            try
            {
                _player ??= new SoundPlayer();
                _player.Stop();
                _stream?.Dispose();
                _stream = new MemoryStream(wave, writable: false);
                _player.Stream = _stream;
                _player.Play();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
            {
                App.Log(ex);
            }
        }
    }

    /// <summary>Останавливает воспроизведение и освобождает ресурсы плеера и кэш WAV-буферов.</summary>
    public static void Dispose()
    {
        lock (Gate)
        {
            try
            {
                _player?.Stop();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
            {
            }

            _player?.Dispose();
            _player = null;
            _stream?.Dispose();
            _stream = null;
            Cache.Clear();
            CacheOrder.Clear();
            _lastAt = 0;
            _lastPriority = 0;
            _lastKind = "";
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
        var total = 0.0;
        for (var j = 0; j < notes.Length; j++)
        {
            var end = notes[j].Start + notes[j].Length;
            if (end > total)
                total = end;
        }

        total += 0.03;
        var count = (int)(total * Rate);
        var dataBytes = count * 2;
        var buffer = new byte[44 + dataBytes];

        // Заголовок RIFF/WAVE PCM16 моно пишется напрямую в итоговый массив без промежуточных аллокаций.
        "RIFF"u8.CopyTo(buffer.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(buffer.AsSpan(8, 4));
        "fmt "u8.CopyTo(buffer.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(24, 4), Rate);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(28, 4), Rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(34, 2), 16);
        "data"u8.CopyTo(buffer.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(40, 4), dataBytes);

        // Предвычисляем параметры нот (до 3 штук) и синтезируем PCM-сэмплы напрямую, без double[count].
        Span<NoteSpan> prepared = stackalloc NoteSpan[notes.Length];
        for (var j = 0; j < notes.Length; j++)
        {
            var (frequency, start, length) = notes[j];
            prepared[j] = new NoteSpan(
                (int)(start * Rate),
                (int)(length * Rate),
                2 * Math.PI * frequency,
                length,
                length * 0.38);
        }

        var amplitude = Math.Clamp(volume, 0, 1) * gain * 0.42 * short.MaxValue;
        const double invRate = 1.0 / Rate;
        var pcm = buffer.AsSpan(44);
        for (var n = 0; n < count; n++)
        {
            var sum = 0.0;
            for (var j = 0; j < prepared.Length; j++)
            {
                var note = prepared[j];
                var i = n - note.From;
                if ((uint)i >= (uint)note.Size)
                    continue;

                var t = i * invRate;
                // Мягкая атака, затем затухание как у колокольчика и короткий спад в конце.
                var attack = Math.Min(1.0, t / 0.006);
                var decay = Math.Exp(-t / note.DecayTau);
                var tail = Math.Min(1.0, (note.Length - t) / 0.015);
                var envelope = attack * decay * Math.Max(0.0, tail);
                var phase = note.Omega * t;
                sum += envelope * (Math.Sin(phase) + 0.22 * Math.Sin(2 * phase) + 0.06 * Math.Sin(3 * phase));
            }

            var value = (short)Math.Clamp(sum * amplitude, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(n * 2, 2), value);
        }

        return buffer;
    }

    private readonly record struct NoteSpan(int From, int Size, double Omega, double Length, double DecayTau);
}
