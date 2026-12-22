using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace Island.Platform.Network;

/// <summary>
/// Общий сетевой клиент для всего Island: один пул соединений <see cref="SocketsHttpHandler"/>,
/// сжатие GZip/Brotli/Deflate, безопасные редиректы без понижения HTTPS → HTTP,
/// ограничение размера ответов и защита от SSRF (блокировка локальных/частных IP).
/// </summary>
public static class PlatformHttp
{
    private const int MaxRedirects = 5;

    private static readonly HttpRequestOptionsKey<bool> AllowHttpOption = new("Island.AllowHttp");
    private static readonly HttpRequestOptionsKey<bool> BlockPrivateIpOption = new("Island.BlockPrivateIp");

    static PlatformHttp()
    {
        var sockets = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
            AllowAutoRedirect = false
        };

        Shared = new HttpClient(new SafeRedirectHandler(sockets), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        Shared.DefaultRequestHeaders.UserAgent.ParseAdd("Island/2.2");
    }

    public static HttpClient Shared { get; }

    public static async Task<string> GetStringLimitedAsync(
        string url,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken ct = default,
        bool allowHttp = false,
        bool blockPrivateIp = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ParseUrl(url, allowHttp));
        req.Options.Set(AllowHttpOption, allowHttp);
        req.Options.Set(BlockPrivateIpOption, blockPrivateIp);

        using var cts = CreateTimeoutCts(timeout, ct);
        using var response = await Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var bytes = await ReadLimitedBytesAsync(response.Content, maxBytes, cts.Token).ConfigureAwait(false);
        return DecodeString(bytes, response.Content.Headers.ContentType?.CharSet);
    }

    public static async Task<byte[]> GetBytesLimitedAsync(
        string url,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken ct = default,
        bool allowHttp = false,
        bool blockPrivateIp = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ParseUrl(url, allowHttp));
        return await SendLimitedAsync(req, maxBytes, timeout, ct, blockPrivateIp, allowHttp).ConfigureAwait(false);
    }

    public static async Task<byte[]> SendLimitedAsync(
        HttpRequestMessage req,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken ct = default,
        bool blockPrivateIp = false,
        bool allowHttp = false)
    {
        req.Options.Set(AllowHttpOption, allowHttp);
        req.Options.Set(BlockPrivateIpOption, blockPrivateIp);

        using var cts = CreateTimeoutCts(timeout, ct);
        using var response = await Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await ReadLimitedBytesAsync(response.Content, maxBytes, cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Отправляет запрос и возвращает код статуса вместе с телом (до <paramref name="maxBytes"/> байт),
    /// не выбрасывая исключение на неуспешных HTTP-статусах (например, 404).
    /// </summary>
    public static async Task<(HttpStatusCode StatusCode, byte[] Body)> SendStatusLimitedAsync(
        HttpRequestMessage req,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken ct = default,
        bool allowHttp = false,
        bool blockPrivateIp = false)
    {
        req.Options.Set(AllowHttpOption, allowHttp);
        req.Options.Set(BlockPrivateIpOption, blockPrivateIp);

        using var cts = CreateTimeoutCts(timeout, ct);
        using var response = await Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, []);

        var bytes = await ReadLimitedBytesAsync(response.Content, maxBytes, cts.Token).ConfigureAwait(false);
        return (response.StatusCode, bytes);
    }

    /// <summary>Потоковое скачивание в файл/поток с ограничением объёма и защитой редиректов.</summary>
    public static async Task<long> DownloadToStreamLimitedAsync(
        string url,
        Stream target,
        long maxBytes,
        TimeSpan timeout,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        bool allowHttp = false,
        bool blockPrivateIp = false)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        using var req = new HttpRequestMessage(HttpMethod.Get, ParseUrl(url, allowHttp));
        req.Options.Set(AllowHttpOption, allowHttp);
        req.Options.Set(BlockPrivateIpOption, blockPrivateIp);

        using var cts = CreateTimeoutCts(timeout, ct);
        using var response = await Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalHeader = response.Content.Headers.ContentLength;
        if (totalHeader is { } expected && expected > maxBytes)
            throw new InvalidOperationException($"Размер загрузки ({expected} байт) превышает предел ({maxBytes} байт).");

        await using var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
        {
            done += read;
            if (done > maxBytes)
                throw new InvalidOperationException($"Загрузка превысила предел в {maxBytes} байт.");

            await target.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
            if (totalHeader is > 0)
                progress?.Report(Math.Clamp(done / (double)totalHeader.Value, 0, 1));
        }

        return done;
    }

    /// <summary>
    /// Возвращает true, если адрес относится к loopback, link-local, RFC1918, ULA, 0.0.0.0,
    /// CGNAT, multicast/reserved или IPv4-mapped IPv6 для этих диапазонов.
    /// </summary>
    public static bool IsPrivateOrLocalIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!ip.TryWriteBytes(b, out _))
                return true;

            // 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10 (CGNAT), 127.0.0.0/8
            if (b[0] is 0 or 10 or 127)
                return true;
            if (b[0] == 100 && (b[1] & 0xC0) == 64)
                return true;
            // 169.254.0.0/16 (link-local / cloud metadata)
            if (b[0] == 169 && b[1] == 254)
                return true;
            // 172.16.0.0/12 (RFC 1918)
            if (b[0] == 172 && b[1] is >= 16 and <= 31)
                return true;
            // 192.168.0.0/16 (RFC 1918)
            if (b[0] == 192 && b[1] == 168)
                return true;
            // 224.0.0.0/4 (multicast) и 240.0.0.0/4 (reserved / broadcast)
            if (b[0] >= 224)
                return true;

            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any)
                || ip.Equals(IPAddress.IPv6None)
                || ip.IsIPv6LinkLocal
                || ip.IsIPv6SiteLocal
                || ip.IsIPv6Multicast
                || ip.IsIPv6UniqueLocal)
                return true;

            Span<byte> b = stackalloc byte[16];
            if (!ip.TryWriteBytes(b, out _))
                return true;

            // fc00::/7 (ULA) и fe80::/10 (link-local)
            if ((b[0] & 0xFE) == 0xFC)
                return true;
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)
                return true;

            // 64:ff9b::/96 (NAT64 well-known prefix со встроенным IPv4)
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B
                && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0
                && b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
            {
                return IsPrivateOrLocalIp(new IPAddress(b[12..16]));
            }

            // ::/96 (устаревшие IPv4-совместимые адреса)
            var zeroPrefix = true;
            for (var i = 0; i < 12; i++)
            {
                if (b[i] != 0)
                {
                    zeroPrefix = false;
                    break;
                }
            }

            if (zeroPrefix)
                return IsPrivateOrLocalIp(new IPAddress(b[12..16]));

            return false;
        }

        return true;
    }

    internal static string DecodeUtf8String(byte[] bytes) => DecodeString(bytes, null);

    private static Uri ParseUrl(string url, bool allowHttp)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new UriFormatException("Некорректный URL.");

        ValidateScheme(uri, allowHttp);
        return uri;
    }

    private static void ValidateScheme(Uri uri, bool allowHttp)
    {
        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !(allowHttp && isHttp))
            throw new InvalidOperationException("Разрешены только адреса по протоколу HTTPS.");
    }

    private static async Task ValidateHostNotPrivateAsync(Uri uri, CancellationToken ct)
    {
        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Обращение к локальному адресу запрещено.");
        }

        if (IPAddress.TryParse(host, out var literal))
        {
            if (IsPrivateOrLocalIp(literal))
                throw new InvalidOperationException("Обращение к локальному или частному IP-адресу запрещено.");
            return;
        }

        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new HttpRequestException($"Не удалось разрешить адрес хоста «{host}».");

        foreach (var address in addresses)
        {
            if (IsPrivateOrLocalIp(address))
                throw new InvalidOperationException("Обращение к локальному или частному IP-адресу запрещено.");
        }
    }

    private static CancellationTokenSource CreateTimeoutCts(TimeSpan timeout, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            cts.CancelAfter(timeout);
        return cts;
    }

    private static async Task<byte[]> ReadLimitedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        if (content.Headers.ContentLength is { } expected && expected > maxBytes)
            throw new InvalidOperationException($"Ответ ({expected} байт) превышает предел ({maxBytes} байт).");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var initialCapacity = content.Headers.ContentLength is > 0 and <= 65_536 ? (int)content.Headers.ContentLength.Value : 4096;
        using var memory = new MemoryStream(Math.Min(initialCapacity, maxBytes));
        var buffer = new byte[16_384];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"Ответ превысил предел в {maxBytes} байт.");

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    private static string DecodeString(byte[] bytes, string? charset)
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"', ' '));
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }

        var offset = 0;
        if (encoding.CodePage == Encoding.UTF8.CodePage
            && bytes.Length >= 3
            && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            offset = 3;
        }

        return encoding.GetString(bytes, offset, bytes.Length - offset);
    }

    /// <summary>
    /// Обработчик перенаправлений: до 5 переходов, запрет понижения HTTPS → HTTP
    /// и повторная проверка SSRF на каждом шаге.
    /// </summary>
    private sealed class SafeRedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var currentUri = request.RequestUri ?? throw new InvalidOperationException("URL запроса не задан.");
            var hasAllowHttp = request.Options.TryGetValue(AllowHttpOption, out var allowHttp);
            if (!hasAllowHttp)
                allowHttp = currentUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

            var blockPrivate = request.Options.TryGetValue(BlockPrivateIpOption, out var block) && block;
            ValidateScheme(currentUri, allowHttp);
            if (blockPrivate)
                await ValidateHostNotPrivateAsync(currentUri, cancellationToken).ConfigureAwait(false);

            var startedHttps = currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            var currentRequest = request;

            try
            {
                for (var hop = 0; ; hop++)
                {
                    var response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);
                    if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                        return response;

                    if (hop >= MaxRedirects)
                    {
                        response.Dispose();
                        throw new HttpRequestException("Превышено допустимое число перенаправлений.");
                    }

                    var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    var nextIsHttps = nextUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                    var nextIsHttp = nextUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
                    if (!nextIsHttps && !nextIsHttp)
                    {
                        response.Dispose();
                        throw new HttpRequestException("Перенаправление на неподдерживаемый протокол запрещено.");
                    }

                    if ((startedHttps || !allowHttp) && !nextIsHttps)
                    {
                        response.Dispose();
                        throw new HttpRequestException("Перенаправление с HTTPS на HTTP запрещено.");
                    }

                    if (nextIsHttps)
                        startedHttps = true;

                    if (blockPrivate)
                    {
                        try
                        {
                            await ValidateHostNotPrivateAsync(nextUri, cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            response.Dispose();
                            throw;
                        }
                    }

                    var nextMethod = currentRequest.Method;
                    var dropBody = response.StatusCode == HttpStatusCode.SeeOther
                        || (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found && nextMethod == HttpMethod.Post);
                    if (dropBody)
                        nextMethod = HttpMethod.Get;
                    else if (currentRequest.Content is not null)
                    {
                        // Повторная отправка тела при 307/308 не поддерживается — возвращаем ответ как есть.
                        return response;
                    }

                    var sameOrigin = Uri.Compare(currentUri, nextUri, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;
                    var nextRequest = new HttpRequestMessage(nextMethod, nextUri)
                    {
                        Version = currentRequest.Version,
                        VersionPolicy = currentRequest.VersionPolicy
                    };
                    nextRequest.Options.Set(AllowHttpOption, allowHttp && !startedHttps);
                    nextRequest.Options.Set(BlockPrivateIpOption, blockPrivate);

                    foreach (var header in currentRequest.Headers)
                    {
                        if (!sameOrigin && (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                            || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)))
                            continue;

                        nextRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }

                    response.Dispose();
                    if (!ReferenceEquals(currentRequest, request))
                        currentRequest.Dispose();

                    currentRequest = nextRequest;
                    currentUri = nextUri;
                }
            }
            finally
            {
                if (!ReferenceEquals(currentRequest, request))
                    currentRequest.Dispose();
            }
        }

        private static bool IsRedirect(HttpStatusCode status) => status is
            HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;
    }
}
