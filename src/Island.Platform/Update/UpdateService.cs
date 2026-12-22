using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Island.Core.Updates;
using Island.Platform.Network;

namespace Island.Platform.Update;

public sealed record UpdateInfo(Version Version, string Url, string? Sha256, string? Signature, string Notes);

/// <summary>
/// Самообновление. Источник — либо манифест по HTTPS
/// {"version":"1.2.0","url":"https://…/Island.zip","sha256":"…","signature":"…","notes":"…"},
/// либо репозиторий GitHub «владелец/имя» (берётся последний релиз, подпись — файл «пакет.sig» рядом с пакетом).
/// Пакет скачивается в фоне и ставится при перезапуске. Подпись ECDSA P-256 и SHA-256 проверяются
/// как при скачивании, так и повторно непосредственно в <see cref="Apply"/> (защита от TOCTOU).
/// </summary>
public sealed partial class UpdateService
{
    private const int MaxMetadataBytes = 256 * 1024;
    private const long MaxPackageBytes = 250L * 1024 * 1024;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Пакет, не прошедший проверку подписи: до перезапуска он заново не скачивается.</summary>
    private string? _rejected;

    public static Version CurrentVersion => NormalizeVersion(
        (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly).GetName().Version ?? new Version(1, 0, 0));

    public async Task<UpdateInfo?> CheckAsync(string? feed, Version current, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(feed))
            return null;

        feed = feed.Trim();
        var normalizedCurrent = NormalizeVersion(current);
        var info = GitHubRepo().IsMatch(feed)
            ? await FromGitHubAsync(feed, normalizedCurrent, cancel).ConfigureAwait(false)
            : await FromManifestAsync(feed, cancel).ConfigureAwait(false);
        return info is not null && NormalizeVersion(info.Version) > normalizedCurrent ? info : null;
    }

    /// <summary>Скачивает пакет и проверяет его. Возвращает путь к файлу.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        if (!info.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Обновление принимается только по HTTPS.");

        // Без подписи пакет всё равно не будет установлен — незачем его и скачивать.
        if (string.IsNullOrWhiteSpace(info.Signature))
            throw new InvalidOperationException($"У обновления {info.Version} нет подписи, оно не будет установлено.");

        var identity = $"{NormalizeVersion(info.Version)}|{info.Url}";
        if (_rejected == identity)
            throw new InvalidOperationException($"Обновление {info.Version} не прошло проверку подписи.");

        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Island", "updates");
        Directory.CreateDirectory(folder);
        var extension = Path.GetExtension(new Uri(info.Url).AbsolutePath).ToLowerInvariant();
        if (extension is not (".zip" or ".exe" or ".msi"))
            extension = ".zip";
        var path = Path.Combine(folder, $"Island-{NormalizeVersion(info.Version)}{extension}");

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            return await DownloadVerifiedAsync(info, path, temp, identity, progress, cancel).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private async Task<string> DownloadVerifiedAsync(UpdateInfo info, string path, string temp, string identity, IProgress<double>? progress, CancellationToken cancel)
    {
        await using (var target = File.Create(temp))
        {
            await PlatformHttp.DownloadToStreamLimitedAsync(
                info.Url,
                target,
                MaxPackageBytes,
                DownloadTimeout,
                progress,
                cancel,
                allowHttp: false).ConfigureAwait(false);
        }

        string hash;
        await using (var input = File.OpenRead(temp))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancel).ConfigureAwait(false));

        if (!string.IsNullOrWhiteSpace(info.Sha256) && !hash.Equals(info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Контрольная сумма обновления не совпала. Файл удалён.");

        var normalizedVersion = NormalizeVersion(info.Version);
        if (!UpdateSignature.Verify(normalizedVersion, hash, info.Signature))
        {
            _rejected = identity;
            throw new InvalidOperationException("Подпись обновления недействительна. Файл удалён.");
        }

        File.Move(temp, path, overwrite: true);

        // Сохраняем проверенные метаданные рядом с пакетом для повторной криптопроверки перед установкой (защита от TOCTOU).
        var verifyPath = VerifyPathFor(path);
        var verifyTemp = verifyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var metadata = new VerifiedPackage(normalizedVersion.ToString(), hash, info.Signature!.Trim());
            File.WriteAllText(verifyTemp, JsonSerializer.Serialize(metadata));
            File.Move(verifyTemp, verifyPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(verifyTemp);
        }

        CleanupStalePackages(Path.GetDirectoryName(path)!, path, verifyPath);
        return path;
    }

    /// <summary>
    /// Ставит обновление: перед запуском заново проверяет SHA-256 и подпись ECDSA P-256,
    /// затем архив распаковывается поверх папки приложения после его выхода, а установщик запускается.
    /// После вызова приложение должно завершиться.
    /// </summary>
    public static bool Apply(string package)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || string.IsNullOrWhiteSpace(package) || !File.Exists(package))
            return false;

        var extension = Path.GetExtension(package).ToLowerInvariant();
        if (extension is not (".zip" or ".exe" or ".msi"))
            return false;

        if (!ReverifyPackage(package, out var verifiedSha256))
            return false;

        if (extension != ".zip")
        {
            using var installer = Process.Start(new ProcessStartInfo(package) { UseShellExecute = true });
            return installer is not null;
        }

        var script = Path.Combine(Path.GetDirectoryName(package)!, $"apply-{Guid.NewGuid():N}.ps1");
        using (var source = typeof(UpdateService).Assembly.GetManifestResourceStream("Island.ApplyUpdate.ps1")!)
        using (var output = File.Create(script))
            source.CopyTo(output);

        var powerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(powerShell) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var argument in new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", script,
            "-Package", package,
            "-Executable", exe,
            "-ParentProcessId", Environment.ProcessId.ToString(),
            "-ExpectedSha256", verifiedSha256
        })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
        return process is not null;
    }

    private static bool ReverifyPackage(string package, out string sha256)
    {
        sha256 = "";
        var verifyPath = VerifyPathFor(package);
        if (!File.Exists(verifyPath))
            return false;

        try
        {
            var info = new FileInfo(package);
            if (info.Length <= 0 || info.Length > MaxPackageBytes)
                return false;

            var metadata = JsonSerializer.Deserialize<VerifiedPackage>(File.ReadAllText(verifyPath));
            if (metadata is null
                || !UpdateSignature.TryVersion(metadata.Version, out var version)
                || string.IsNullOrWhiteSpace(metadata.Sha256)
                || string.IsNullOrWhiteSpace(metadata.Signature))
                return false;

            // Защита от отката на старую подписанную версию.
            if (NormalizeVersion(version) <= CurrentVersion)
                return false;

            using var stream = File.OpenRead(package);
            var actualHash = Convert.ToHexString(SHA256.HashData(stream));
            if (!actualHash.Equals(metadata.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            if (!UpdateSignature.Verify(version, actualHash, metadata.Signature))
                return false;

            sha256 = actualHash;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private async Task<UpdateInfo?> FromManifestAsync(string url, CancellationToken cancel)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        var json = await PlatformHttp.GetStringLimitedAsync(url, MaxMetadataBytes, MetadataTimeout, cancel, allowHttp: false).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("version", out var versionNode) || !UpdateSignature.TryVersion(versionNode.GetString(), out var version))
            return null;
        if (!root.TryGetProperty("url", out var urlNode) || urlNode.GetString() is not { Length: > 0 } package)
            return null;

        return new UpdateInfo(
            NormalizeVersion(version),
            package,
            root.TryGetProperty("sha256", out var sha) ? sha.GetString() : null,
            root.TryGetProperty("signature", out var signature) ? signature.GetString() : null,
            root.TryGetProperty("notes", out var notes) ? notes.GetString() ?? "" : "");
    }

    private async Task<UpdateInfo?> FromGitHubAsync(string repo, Version current, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        var (status, body) = await PlatformHttp.SendStatusLimitedAsync(request, MaxMetadataBytes, MetadataTimeout, cancel, allowHttp: false).ConfigureAwait(false);
        if ((int)status is < 200 or >= 300 || body.Length == 0)
            return null;

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty("tag_name", out var tagNode)
            || !UpdateSignature.TryVersion(tagNode.GetString(), out var version)
            || NormalizeVersion(version) <= current)
            return null;

        string? package = null;
        string? sha256 = null;
        string? signatureUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            // GitHub сам считает контрольную сумму файла релиза и отдаёт её в поле digest («sha256:…»).
            var files = assets.EnumerateArray()
                .Select(asset => (
                    Url: asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() ?? "" : "",
                    Digest: asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String ? digest.GetString() : null))
                .Where(file => file.Url.Length > 0)
                .ToList();
            var chosen = files.FirstOrDefault(file => file.Url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && file.Url.Contains("x64", StringComparison.OrdinalIgnoreCase));
            if (chosen.Url is null)
                chosen = files.FirstOrDefault(file => file.Url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (chosen.Url is null)
                chosen = files.FirstOrDefault(file => file.Url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

            package = chosen.Url;
            if (chosen.Digest is { } text && text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha256 = text[7..];

            // Подпись лежит в выпуске отдельным файлом: «Island-x64.zip.sig» рядом с «Island-x64.zip».
            if (package is not null)
                signatureUrl = files.FirstOrDefault(file => file.Url.Equals(package + ".sig", StringComparison.OrdinalIgnoreCase)).Url;
        }

        if (package is null)
            return null;

        string? signature = null;
        if (signatureUrl is not null && signatureUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var sigRequest = new HttpRequestMessage(HttpMethod.Get, signatureUrl);
            var (sigStatus, sigBytes) = await PlatformHttp.SendStatusLimitedAsync(sigRequest, MaxMetadataBytes, MetadataTimeout, cancel, allowHttp: false).ConfigureAwait(false);
            if (sigStatus == HttpStatusCode.OK && sigBytes.Length > 0)
            {
                signature = PlatformHttp.DecodeUtf8String(sigBytes).Trim();
                if (signature.Length is 0 or > 512)
                    signature = null;
            }
        }

        var notes = root.TryGetProperty("body", out var bodyNode) ? bodyNode.GetString() ?? "" : "";
        return new UpdateInfo(NormalizeVersion(version), package, sha256, signature, notes);
    }

    private static Version NormalizeVersion(Version version)
    {
        var build = Math.Max(0, version.Build);
        return version.Revision > 0
            ? new Version(version.Major, version.Minor, build, version.Revision)
            : new Version(version.Major, version.Minor, build);
    }

    private static string VerifyPathFor(string package) => package + ".verify";

    private static void CleanupStalePackages(string folder, string keepPackage, string keepVerify)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (file.Equals(keepPackage, StringComparison.OrdinalIgnoreCase)
                    || file.Equals(keepVerify, StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = Path.GetFileName(file);
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".verify", StringComparison.OrdinalIgnoreCase)
                    || (name.StartsWith("Island-", StringComparison.OrdinalIgnoreCase)
                        && (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            || name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))))
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record VerifiedPackage(string Version, string Sha256, string Signature);

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+$")]
    private static partial Regex GitHubRepo();
}
