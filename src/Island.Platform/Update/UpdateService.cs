using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Island.Core.Licensing;
using Island.Core.Settings;

namespace Island.Platform.Update;

public sealed record UpdateInfo(Version Version, string Url, string? Sha256, string? Signature, string Notes);

/// <summary>
/// Самообновление. Источник — либо манифест по HTTPS
/// {"version":"1.2.0","url":"https://…/Island.zip","sha256":"…","signature":"…","notes":"…"},
/// либо репозиторий GitHub «владелец/имя» (берётся последний релиз).
/// Пакет скачивается в фоне, сверяется по SHA-256 и подписи и ставится при перезапуске.
/// </summary>
public sealed partial class UpdateService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public UpdateService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Island-Updater/1.0");
    }

    public static Version CurrentVersion => (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly).GetName().Version ?? new Version(1, 0, 0);

    public async Task<UpdateInfo?> CheckAsync(string? feed, Version current, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(feed))
            return null;

        feed = feed.Trim();
        var info = GitHubRepo().IsMatch(feed) ? await FromGitHubAsync(feed, cancel) : await FromManifestAsync(feed, cancel);
        return info is not null && info.Version > current ? info : null;
    }

    /// <summary>Скачивает пакет и проверяет его. Возвращает путь к файлу.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        if (!info.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Обновление принимается только по HTTPS.");

        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Island", "updates");
        Directory.CreateDirectory(folder);
        var extension = Path.GetExtension(new Uri(info.Url).AbsolutePath).ToLowerInvariant();
        if (extension is not (".zip" or ".exe" or ".msi"))
            extension = ".zip";
        var path = Path.Combine(folder, $"Island-{info.Version}{extension}");

        using (var response = await _http.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, cancel))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(cancel);
            await using var target = File.Create(path);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancel)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                done += read;
                if (total > 0)
                    progress?.Report(done / (double)total);
            }
        }

        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, cancel)));
        if (!string.IsNullOrWhiteSpace(info.Sha256) && !hash.Equals(info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            throw new InvalidOperationException("Контрольная сумма обновления не совпала. Файл удалён.");
        }

        if (!string.IsNullOrWhiteSpace(info.Signature) && !VerifySignature(info.Version, hash, info.Signature))
        {
            File.Delete(path);
            throw new InvalidOperationException("Подпись обновления недействительна. Файл удалён.");
        }

        return path;
    }

    /// <summary>
    /// Ставит обновление: архив распаковывается поверх папки приложения после его выхода,
    /// установщик просто запускается. После вызова приложение должно завершиться.
    /// </summary>
    public static bool Apply(string package)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !File.Exists(package))
            return false;

        if (!package.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(package) { UseShellExecute = true });
            return true;
        }

        var folder = Path.GetDirectoryName(exe)!;
        var script = Path.Combine(Path.GetTempPath(), $"island-update-{Guid.NewGuid():N}.cmd");
        var pid = Environment.ProcessId;
        var text =
            $"""
            @echo off
            chcp 65001 >nul
            :wait
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 (
              timeout /t 1 /nobreak >nul
              goto wait
            )
            powershell -NoProfile -ExecutionPolicy Bypass -Command "Expand-Archive -LiteralPath '{package.Replace("'", "''")}' -DestinationPath '{folder.Replace("'", "''")}' -Force"
            start "" "{exe}"
            del "%~f0"
            """;
        File.WriteAllText(script, text, new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        return true;
    }

    /// <summary>Подпись манифеста: ECDSA над строкой «версия|sha256» тем же ключом, что и лицензии.</summary>
    public static bool VerifySignature(Version version, string sha256, string signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(LicenseKey.PublicKey), out _);
            var data = Encoding.UTF8.GetBytes($"{version}|{sha256.ToUpperInvariant()}");
            return ecdsa.VerifyData(data, Convert.FromBase64String(signature), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    public static string Sign(string privateKeyBase64, Version version, string sha256)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyBase64), out _);
        return Convert.ToBase64String(ecdsa.SignData(Encoding.UTF8.GetBytes($"{version}|{sha256.ToUpperInvariant()}"), HashAlgorithmName.SHA256));
    }

    private async Task<UpdateInfo?> FromManifestAsync(string url, CancellationToken cancel)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        using var document = JsonDocument.Parse(await _http.GetStringAsync(url, cancel));
        var root = document.RootElement;
        if (!root.TryGetProperty("version", out var versionNode) || !TryVersion(versionNode.GetString(), out var version))
            return null;
        if (!root.TryGetProperty("url", out var urlNode) || urlNode.GetString() is not { Length: > 0 } package)
            return null;

        return new UpdateInfo(
            version,
            package,
            root.TryGetProperty("sha256", out var sha) ? sha.GetString() : null,
            root.TryGetProperty("signature", out var signature) ? signature.GetString() : null,
            root.TryGetProperty("notes", out var notes) ? notes.GetString() ?? "" : "");
    }

    private async Task<UpdateInfo?> FromGitHubAsync(string repo, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await _http.SendAsync(request, cancel);
        if (!response.IsSuccessStatusCode)
            return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        var root = document.RootElement;
        if (!TryVersion(root.GetProperty("tag_name").GetString(), out var version))
            return null;

        string? package = null;
        string? sha256 = null;
        if (root.TryGetProperty("assets", out var assets))
        {
            // GitHub сам считает контрольную сумму файла релиза и отдаёт её в поле digest («sha256:…»).
            var files = assets.EnumerateArray()
                .Select(asset => (
                    Url: asset.GetProperty("browser_download_url").GetString() ?? "",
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
        }

        if (package is null)
            return null;

        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        return new UpdateInfo(version, package, sha256, null, notes);
    }

    private static bool TryVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var match = VersionNumber().Match(text);
        return match.Success && Version.TryParse(match.Value, out version!);
    }

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+$")]
    private static partial Regex GitHubRepo();

    [GeneratedRegex(@"\d+(\.\d+){1,3}")]
    private static partial Regex VersionNumber();
}

/// <summary>
/// Пробный срок и ключ. Дата первого запуска хранится в базе и в реестре — берётся более ранняя,
/// чтобы удаление папки с данными не начинало пробный срок заново.
/// </summary>
public sealed class LicenseService
{
    private const string RegistryKey = @"Software\Island";

    private readonly Storage.KeyValueStore _values;
    private readonly SettingsStore _settings;

    public LicenseService(Storage.KeyValueStore values, SettingsStore settings)
    {
        _values = values;
        _settings = settings;
        Status = Evaluate();
    }

    public LicenseStatus Status { get; private set; }

    public event Action? Changed;

    public bool Allows(ProFeature feature) => Status.Allows(feature);

    public void Refresh()
    {
        var before = Status;
        Status = Evaluate();
        if (before != Status)
            Changed?.Invoke();
    }

    /// <summary>Проверяет ключ и, если он подходит, сохраняет его в настройках.</summary>
    public bool Activate(string key)
    {
        if (!LicenseKey.TryRead(key, out var payload) || (payload.ValidUntil is { } until && until < DateTime.UtcNow.Date))
            return false;

        _settings.Current.LicenseKey = key.Trim();
        _settings.Save();
        Refresh();
        return Status.Kind == LicenseKind.Pro;
    }

    private LicenseStatus Evaluate()
    {
        var now = DateTime.UtcNow;
        var first = ReadTime(_values.Get("first_run"));
        var isolated = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ISLAND_DATA_DIR"));

        if (!isolated)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistryKey);
                var stored = ReadTime(key.GetValue("Since") as string);
                if (stored is not null && (first is null || stored < first))
                    first = stored;
                first ??= now;
                key.SetValue("Since", first.Value.Ticks.ToString());
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
            }
        }

        first ??= now;
        _values.Set("first_run", first.Value.Ticks.ToString());

        var seen = ReadTime(_values.Get("last_seen")) ?? now;
        if (now > seen)
        {
            seen = now;
            _values.Set("last_seen", now.Ticks.ToString());
        }

        return LicenseStatus.Evaluate(first.Value, seen, now, _settings.Current.LicenseKey);
    }

    private static DateTime? ReadTime(string? text)
    {
        return long.TryParse(text, out var ticks) && ticks > 0 && ticks < DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }
}
