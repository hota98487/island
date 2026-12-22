using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Island.Core.Updates;

/// <summary>
/// Подпись пакета обновления: ECDSA P-256 над строкой «версия|SHA-256 файла».
/// Версия входит в подпись, поэтому старый подписанный пакет нельзя выдать за новый.
/// Закрытая половина ключа нужна только сборке выпусков (CI).
/// </summary>
public static partial class UpdateSignature
{
    /// <summary>Открытый ключ (SubjectPublicKeyInfo, Base64). Пара к tools/license/update-private.key.</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAELDK9sEpVrNiyzxbz5O30tOPq5o9CTun8vm++pkBtL8p2FEh+4Fswh7Jof2qb44KHXy482P0ypxxjkDQ5oe8wsA==";

    public static bool Verify(Version version, string sha256, string? signature) => Verify(version, sha256, signature, PublicKey);

    public static bool Verify(Version version, string sha256, string? signature, string publicKey)
    {
        if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrWhiteSpace(publicKey))
            return false;

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return ecdsa.VerifyData(Payload(version, sha256), Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Подписывает пакет. Нужен закрытый ключ в формате PKCS#8 (Base64).</summary>
    public static string Sign(string privateKeyBase64, Version version, string sha256)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyBase64), out _);
        return Convert.ToBase64String(ecdsa.SignData(Payload(version, sha256), HashAlgorithmName.SHA256));
    }

    /// <summary>Новая пара ключей: закрытый (PKCS#8) и открытый (SubjectPublicKeyInfo), оба в Base64.</summary>
    public static (string Private, string Public) CreateKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()), Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>Версия из метки вида «v2.1.0». Подписывающая и проверяющая стороны разбирают её одинаково.</summary>
    public static bool TryVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var match = VersionNumber().Match(text);
        return match.Success && Version.TryParse(match.Value, out version!);
    }

    private static string NormalizeVersion(Version version)
    {
        var build = Math.Max(0, version.Build);
        return version.Revision > 0
            ? $"{version.Major}.{version.Minor}.{build}.{version.Revision}"
            : $"{version.Major}.{version.Minor}.{build}";
    }

    private static byte[] Payload(Version version, string sha256) =>
        Encoding.UTF8.GetBytes($"{NormalizeVersion(version)}|{sha256.Trim().ToUpperInvariant()}");

    [GeneratedRegex(@"\d+(\.\d+){1,3}")]
    private static partial Regex VersionNumber();
}
