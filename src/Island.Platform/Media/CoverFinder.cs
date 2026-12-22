using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Island.Core.Lyrics;
using Island.Core.Media;
using Island.Core.Settings;
using Island.Platform.Network;

namespace Island.Platform.Media;

/// <summary>
/// Ищет обложку, когда плеер её не отдал: картинка в папке трека, вшитая в файл (ID3v2, FLAC),
/// и в последнюю очередь — каталог iTunes. Найденное кэшируется на диске.
/// </summary>
public sealed class CoverFinder
{
    private const int MaxCoverBytes = 5 * 1024 * 1024;
    private const int MaxCatalogJsonBytes = 256 * 1024;
    private const int MaxTagBytes = 12 * 1024 * 1024;
    private const int MaxFolderScanFiles = 200;
    private const int MaxFlacBlocks = 128;
    private const int MaxMissingCache = 500;
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(8);

    private static readonly string[] FolderNames = ["cover", "folder", "front", "album", "albumart", "albumartsmall"];
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];

    private readonly string _cache = Path.Combine(AppPaths.Data, "covers");
    private readonly ConcurrentDictionary<string, byte> _missing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflight = new(StringComparer.Ordinal);
    private int _trimming;

    public CoverFinder()
    {
        Directory.CreateDirectory(_cache);
    }

    public async Task<byte[]?> FindAsync(MediaSnapshot track, bool allowOnline, CancellationToken cancel = default)
    {
        var (artist, title) = TrackCleaner.Normalize(track.Artist, track.Title);
        if (title.Length == 0)
            return null;

        var key = TrackCleaner.Key(artist, title);
        var inflightKey = key + (allowOnline ? "|1" : "|0");
        var task = _inflight.GetOrAdd(inflightKey, _ => FindCoreAsync(track, artist, title, key, allowOnline, inflightKey));
        return cancel.CanBeCanceled ? await task.WaitAsync(cancel) : await task;
    }

    private async Task<byte[]?> FindCoreAsync(MediaSnapshot track, string artist, string title, string key, bool allowOnline, string inflightKey)
    {
        try
        {
            var cached = Path.Combine(_cache, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))) + ".img");
            if (File.Exists(cached))
            {
                try
                {
                    return await File.ReadAllBytesAsync(cached).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
            }

            byte[]? found = null;
            if (track.FilePath is { Length: > 0 } path && File.Exists(path))
                found = await Task.Run(() => FromFolder(path) ?? FromTags(path)).ConfigureAwait(false);

            if (found is null && allowOnline && !_missing.ContainsKey(key))
            {
                found = await FromCatalogAsync(artist, title).ConfigureAwait(false);
                if (found is null)
                {
                    if (_missing.Count >= MaxMissingCache)
                        _missing.Clear();
                    _missing.TryAdd(key, 0);
                }
            }

            if (found is not null)
            {
                try
                {
                    await File.WriteAllBytesAsync(cached, found).ConfigureAwait(false);
                    ScheduleTrim();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return found;
        }
        finally
        {
            _inflight.TryRemove(inflightKey, out _);
        }
    }

    private static byte[]? FromFolder(string trackPath)
    {
        try
        {
            var folder = Path.GetDirectoryName(trackPath);
            if (folder is null)
                return null;

            var images = Directory.EnumerateFiles(folder)
                .Take(MaxFolderScanFiles)
                .Where(file => ImageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                .ToList();
            var best = images.FirstOrDefault(file => FolderNames.Contains(Path.GetFileNameWithoutExtension(file).ToLowerInvariant()))
                       ?? images.FirstOrDefault(file => Path.GetFileNameWithoutExtension(file).Contains("cover", StringComparison.OrdinalIgnoreCase));
            if (best is null)
                return null;

            var length = new FileInfo(best).Length;
            if (length <= 0 || length > MaxCoverBytes)
                return null;

            return File.ReadAllBytes(best);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Вшитая картинка: кадр APIC в ID3v2.3/2.4 либо блок PICTURE во FLAC.</summary>
    private static byte[]? FromTags(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[10];
            if (stream.Read(head, 0, 10) < 10)
                return null;

            if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                return FromId3(stream, head);
            if (head[0] == 'f' && head[1] == 'L' && head[2] == 'a' && head[3] == 'C')
                return FromFlac(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return null;
    }

    private static byte[]? FromId3(Stream stream, byte[] head)
    {
        var version = head[3];
        if (version is not (3 or 4) || (head[5] & 0x80) != 0)
            return null;

        if (((head[6] | head[7] | head[8] | head[9]) & 0x80) != 0)
            return null;

        var size = Synchsafe(head, 6);
        var remaining = stream.Length - stream.Position;
        if (size <= 10 || remaining <= 10)
            return null;

        var toRead = (int)Math.Min(Math.Min(size, MaxTagBytes), remaining);
        var tag = new byte[toRead];
        stream.ReadExactly(tag, 0, toRead);

        long offset = 0;
        // Пропускаем расширенный заголовок ID3v2, если установлен флаг 0x40.
        if ((head[5] & 0x40) != 0)
        {
            if (tag.Length < 4)
                return null;
            if (version == 4)
            {
                if (((tag[0] | tag[1] | tag[2] | tag[3]) & 0x80) != 0)
                    return null;
                offset = Synchsafe(tag, 0);
            }
            else
            {
                offset = 4L + BigEndianUInt(tag, 0);
            }

            if (offset < 4 || offset >= tag.Length)
                return null;
        }

        while (offset <= tag.Length - 10)
        {
            var pos = (int)offset;
            if (tag[pos] == 0)
                break;

            long frameSize;
            if (version == 4)
            {
                if (((tag[pos + 4] | tag[pos + 5] | tag[pos + 6] | tag[pos + 7]) & 0x80) != 0)
                    break;
                frameSize = Synchsafe(tag, pos + 4);
            }
            else
            {
                frameSize = BigEndianUInt(tag, pos + 4);
            }

            var body = offset + 10;
            if (frameSize <= 0 || body + frameSize > tag.Length)
                break;

            if (tag[pos] == 'A' && tag[pos + 1] == 'P' && tag[pos + 2] == 'I' && tag[pos + 3] == 'C')
            {
                var frameEnd = (int)(body + frameSize);
                var bodyIndex = (int)body;
                var encoding = tag[bodyIndex];
                var cursor = bodyIndex + 1;
                while (cursor < frameEnd && tag[cursor] != 0)
                    cursor++;

                // Пропускаем завершающий ноль MIME и 1 байт типа картинки.
                cursor += 2;
                if (cursor >= frameEnd)
                    return null;

                var wide = encoding is 1 or 2;
                if (wide)
                {
                    var foundTerminator = false;
                    while (cursor <= frameEnd - 2)
                    {
                        if (tag[cursor] == 0 && tag[cursor + 1] == 0)
                        {
                            cursor += 2;
                            foundTerminator = true;
                            break;
                        }

                        cursor += 2;
                    }

                    if (!foundTerminator)
                        return null;
                }
                else
                {
                    var foundTerminator = false;
                    while (cursor < frameEnd)
                    {
                        if (tag[cursor] == 0)
                        {
                            cursor++;
                            foundTerminator = true;
                            break;
                        }

                        cursor++;
                    }

                    if (!foundTerminator)
                        return null;
                }

                var length = frameEnd - cursor;
                return length > 64 && length <= MaxCoverBytes && cursor >= bodyIndex && cursor + length <= tag.Length
                    ? tag.AsSpan(cursor, length).ToArray()
                    : null;
            }

            offset = body + frameSize;
        }

        return null;
    }

    private static byte[]? FromFlac(Stream stream)
    {
        stream.Position = 4;
        var header = new byte[4];
        for (var blockIndex = 0; blockIndex < MaxFlacBlocks && stream.Read(header, 0, 4) == 4; blockIndex++)
        {
            var last = (header[0] & 0x80) != 0;
            var type = header[0] & 0x7F;
            var length = (header[1] << 16) | (header[2] << 8) | header[3];
            var remaining = stream.Length - stream.Position;
            if (length < 0 || length > remaining)
                break;

            if (type == 6 && length > 32 && length <= MaxTagBytes)
            {
                var block = new byte[length];
                stream.ReadExactly(block, 0, length);

                long cursor = 4; // тип картинки (4 байта)
                if (cursor + 4 > block.Length)
                    return null;
                cursor += 4L + BigEndianUInt(block, (int)cursor); // MIME

                if (cursor + 4 > block.Length)
                    return null;
                cursor += 4L + BigEndianUInt(block, (int)cursor); // описание

                cursor += 16; // ширина, высота, глубина, палитра
                if (cursor + 4 > block.Length)
                    return null;

                var dataLength = BigEndianUInt(block, (int)cursor);
                cursor += 4;
                if (dataLength < 64 || dataLength > MaxCoverBytes || cursor + dataLength > block.Length)
                    return null;

                return block.AsSpan((int)cursor, (int)dataLength).ToArray();
            }

            if (last)
                break;

            stream.Position += length;
        }

        return null;
    }

    private static async Task<byte[]?> FromCatalogAsync(string artist, string title)
    {
        try
        {
            var term = Uri.EscapeDataString((artist + " " + title).Trim());
            var json = await PlatformHttp.GetStringLimitedAsync(
                $"https://itunes.apple.com/search?term={term}&entity=song&limit=5",
                MaxCatalogJsonBytes,
                NetworkTimeout,
                allowHttp: false).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return null;

            string? url = null;
            foreach (var item in results.EnumerateArray())
            {
                var itemArtist = item.TryGetProperty("artistName", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                var art = item.TryGetProperty("artworkUrl100", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (art is null || !art.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Без исполнителя берём первый результат, с исполнителем — только совпавший.
                if (artist.Length == 0 || itemArtist.Contains(artist, StringComparison.OrdinalIgnoreCase) || artist.Contains(itemArtist, StringComparison.OrdinalIgnoreCase))
                {
                    url = art;
                    break;
                }
            }

            if (url is null)
                return null;

            return await PlatformHttp.GetBytesLimitedAsync(
                url.Replace("100x100bb", "600x600bb"),
                MaxCoverBytes,
                NetworkTimeout,
                allowHttp: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            return null;
        }
    }

    private void ScheduleTrim()
    {
        if (Interlocked.Exchange(ref _trimming, 1) == 1)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _trimming, 0);
            }
        });
    }

    /// <summary>Держим не больше трёхсот обложек: старые удаляются.</summary>
    private void Trim()
    {
        var files = new DirectoryInfo(_cache).GetFiles("*.img");
        if (files.Length <= 300)
            return;

        foreach (var file in files.OrderBy(file => file.LastWriteTimeUtc).Take(files.Length - 250))
        {
            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static int Synchsafe(byte[] bytes, int offset)
    {
        return ((bytes[offset] & 0x7F) << 21)
            | ((bytes[offset + 1] & 0x7F) << 14)
            | ((bytes[offset + 2] & 0x7F) << 7)
            | (bytes[offset + 3] & 0x7F);
    }

    private static uint BigEndianUInt(byte[] bytes, int offset)
    {
        return ((uint)bytes[offset] << 24)
            | ((uint)bytes[offset + 1] << 16)
            | ((uint)bytes[offset + 2] << 8)
            | bytes[offset + 3];
    }
}
