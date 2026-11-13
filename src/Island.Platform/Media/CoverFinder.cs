using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Island.Core.Lyrics;
using Island.Core.Media;
using Island.Core.Settings;

namespace Island.Platform.Media;

/// <summary>
/// Ищет обложку, когда плеер её не отдал: картинка в папке трека, вшитая в файл (ID3v2, FLAC),
/// и в последнюю очередь — каталог iTunes. Найденное кэшируется на диске.
/// </summary>
public sealed class CoverFinder
{
    private static readonly string[] FolderNames = ["cover", "folder", "front", "album", "albumart", "albumartsmall"];
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly string _cache = Path.Combine(AppPaths.Data, "covers");
    private readonly HashSet<string> _missing = [];

    public CoverFinder()
    {
        Directory.CreateDirectory(_cache);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Island/1.0");
    }

    public async Task<byte[]?> FindAsync(MediaSnapshot track, bool allowOnline)
    {
        var (artist, title) = TrackCleaner.Normalize(track.Artist, track.Title);
        if (title.Length == 0)
            return null;

        var key = TrackCleaner.Key(artist, title);
        var cached = Path.Combine(_cache, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))) + ".img");
        if (File.Exists(cached))
            return await File.ReadAllBytesAsync(cached);

        byte[]? found = null;
        if (track.FilePath is { Length: > 0 } path && File.Exists(path))
            found = await Task.Run(() => FromFolder(path) ?? FromTags(path));

        if (found is null && allowOnline && !_missing.Contains(key))
        {
            found = await FromCatalogAsync(artist, title);
            if (found is null)
                _missing.Add(key);
        }

        if (found is not null)
        {
            try
            {
                await File.WriteAllBytesAsync(cached, found);
                Trim();
            }
            catch (IOException)
            {
            }
        }

        return found;
    }

    private static byte[]? FromFolder(string trackPath)
    {
        try
        {
            var folder = Path.GetDirectoryName(trackPath);
            if (folder is null)
                return null;

            var images = Directory.EnumerateFiles(folder)
                .Where(file => ImageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                .ToList();
            var best = images.FirstOrDefault(file => FolderNames.Contains(Path.GetFileNameWithoutExtension(file).ToLowerInvariant()))
                       ?? images.FirstOrDefault(file => Path.GetFileNameWithoutExtension(file).Contains("cover", StringComparison.OrdinalIgnoreCase));
            if (best is null || new FileInfo(best).Length > 12 * 1024 * 1024)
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

        var size = Synchsafe(head, 6);
        var tag = new byte[Math.Min(size, 24 * 1024 * 1024)];
        stream.ReadExactly(tag, 0, Math.Min(tag.Length, (int)(stream.Length - stream.Position)));
        var offset = 0;
        while (offset + 10 <= tag.Length)
        {
            var id = Encoding.ASCII.GetString(tag, offset, 4);
            if (id[0] == '\0')
                break;

            var frameSize = version == 4 ? Synchsafe(tag, offset + 4) : BigEndian(tag, offset + 4);
            var body = offset + 10;
            if (frameSize <= 0 || body + frameSize > tag.Length)
                break;

            if (id == "APIC")
            {
                var encoding = tag[body];
                var cursor = body + 1;
                while (cursor < body + frameSize && tag[cursor] != 0)
                    cursor++;
                cursor += 2; // нулевой байт MIME и байт типа картинки
                var wide = encoding is 1 or 2;
                while (cursor + (wide ? 1 : 0) < body + frameSize)
                {
                    if (tag[cursor] == 0 && (!wide || tag[cursor + 1] == 0))
                    {
                        cursor += wide ? 2 : 1;
                        break;
                    }

                    cursor += wide ? 2 : 1;
                }

                var length = body + frameSize - cursor;
                return length > 64 ? tag.AsSpan(cursor, length).ToArray() : null;
            }

            offset = body + frameSize;
        }

        return null;
    }

    private static byte[]? FromFlac(Stream stream)
    {
        stream.Position = 4;
        var header = new byte[4];
        while (stream.Read(header, 0, 4) == 4)
        {
            var last = (header[0] & 0x80) != 0;
            var type = header[0] & 0x7F;
            var length = (header[1] << 16) | (header[2] << 8) | header[3];
            if (type == 6 && length < 24 * 1024 * 1024)
            {
                var block = new byte[length];
                stream.ReadExactly(block, 0, length);
                var cursor = 4;
                cursor += 4 + BigEndian(block, cursor);
                cursor += 4 + BigEndian(block, cursor);
                cursor += 16;
                var dataLength = BigEndian(block, cursor);
                cursor += 4;
                return cursor + dataLength <= block.Length ? block.AsSpan(cursor, dataLength).ToArray() : null;
            }

            if (last)
                break;
            stream.Position += length;
        }

        return null;
    }

    private async Task<byte[]?> FromCatalogAsync(string artist, string title)
    {
        try
        {
            var term = Uri.EscapeDataString((artist + " " + title).Trim());
            var json = await _http.GetStringAsync($"https://itunes.apple.com/search?term={term}&entity=song&limit=5");
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("results", out var results))
                return null;

            string? url = null;
            foreach (var item in results.EnumerateArray())
            {
                var itemArtist = item.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
                var art = item.TryGetProperty("artworkUrl100", out var u) ? u.GetString() : null;
                if (art is null)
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

            return await _http.GetByteArrayAsync(url.Replace("100x100bb", "600x600bb"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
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
            catch (IOException)
            {
            }
        }
    }

    private static int Synchsafe(byte[] bytes, int offset)
    {
        return (bytes[offset] << 21) | (bytes[offset + 1] << 14) | (bytes[offset + 2] << 7) | bytes[offset + 3];
    }

    private static int BigEndian(byte[] bytes, int offset)
    {
        return (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
    }
}
