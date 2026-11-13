using System.Security.Cryptography;
using System.Text;

namespace Island.Core.Licensing;

public enum LicenseKind
{
    /// <summary>Идут первые 14 дней: открыто всё.</summary>
    Trial,

    /// <summary>Пробный срок вышел, ключа нет: работают только базовые функции.</summary>
    Free,

    /// <summary>Введён действующий ключ.</summary>
    Pro
}

/// <summary>Функции, которые после пробного срока требуют ключ. Остальное бесплатно всегда.</summary>
public enum ProFeature
{
    AiChat,
    ScreenRecording,
    Ocr,
    QrCode,
    SyncedLyrics,
    ExtraCharacters
}

public sealed record LicenseStatus(LicenseKind Kind, int TrialDaysLeft, string Owner, DateTime? ValidUntil)
{
    public const int TrialDays = 14;

    /// <summary>Истина, пока открыты все функции: идёт пробный срок или введён ключ.</summary>
    public bool Unlocked => Kind is LicenseKind.Trial or LicenseKind.Pro;

    public bool Allows(ProFeature feature) => Unlocked;

    public string Describe() => Kind switch
    {
        LicenseKind.Pro when ValidUntil is { } until => $"Pro до {until:dd.MM.yyyy}" + (Owner.Length > 0 ? $" · {Owner}" : ""),
        LicenseKind.Pro => "Pro" + (Owner.Length > 0 ? $" · {Owner}" : ""),
        LicenseKind.Trial => $"Pro trial · осталось {TrialDaysLeft} {Days(TrialDaysLeft)}",
        _ => "Пробный срок закончился"
    };

    /// <summary>
    /// Считает статус. <paramref name="lastSeenUtc"/> — самое позднее время, которое приложение
    /// видело раньше: перевод часов назад пробный срок не продлевает.
    /// </summary>
    public static LicenseStatus Evaluate(DateTime firstRunUtc, DateTime lastSeenUtc, DateTime nowUtc, string? key)
    {
        var effectiveNow = nowUtc > lastSeenUtc ? nowUtc : lastSeenUtc;
        if (LicenseKey.TryRead(key, out var payload) && (payload.ValidUntil is null || payload.ValidUntil >= effectiveNow.Date))
            return new LicenseStatus(LicenseKind.Pro, 0, payload.Owner, payload.ValidUntil);

        var used = (effectiveNow - firstRunUtc).TotalDays;
        var left = (int)Math.Ceiling(TrialDays - Math.Max(0, used));
        return left > 0
            ? new LicenseStatus(LicenseKind.Trial, Math.Min(TrialDays, left), "", null)
            : new LicenseStatus(LicenseKind.Free, 0, "", null);
    }

    private static string Days(int count)
    {
        var tail = count % 100 is >= 11 and <= 14 ? 5 : count % 10;
        return tail switch
        {
            1 => "день",
            2 or 3 or 4 => "дня",
            _ => "дней"
        };
    }
}

public readonly record struct LicensePayload(string Owner, DateTime? ValidUntil);

/// <summary>
/// Ключ вида «ISLAND-данные.подпись». Данные — «владелец|ггггммдд» (или «владелец|0» для бессрочного),
/// подпись — ECDSA P-256. В приложении лежит только открытый ключ, поэтому подделать ключ,
/// не имея закрытого, нельзя. Ключи выпускает утилита tools/Island.Keygen.
/// </summary>
public static class LicenseKey
{
    public const string Prefix = "ISLAND-";

    /// <summary>Открытый ключ (SubjectPublicKeyInfo, Base64). Пара к закрытому из tools/license.</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAErkR1dUTq8KmHSZ+r1XUh1wJutfMp+uLObes9Dx/dMKeb12s54UWpgnLimhSJ1VgBJ4j4mVSA+s8LdNNEwLFowA==";

    public static bool TryRead(string? key, out LicensePayload payload) => TryRead(key, PublicKey, out payload);

    public static bool TryRead(string? key, string publicKey, out LicensePayload payload)
    {
        payload = default;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var text = key.Trim();
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var body = text[Prefix.Length..];
        var dot = body.IndexOf('.');
        if (dot <= 0 || dot >= body.Length - 1)
            return false;

        try
        {
            var data = FromBase64Url(body[..dot]);
            var signature = FromBase64Url(body[(dot + 1)..]);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            if (!ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256))
                return false;

            var fields = Encoding.UTF8.GetString(data).Split('|');
            if (fields.Length != 2)
                return false;

            DateTime? until = null;
            if (fields[1] != "0")
            {
                if (!DateTime.TryParseExact(fields[1], "yyyyMMdd", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
                    return false;
                until = parsed;
            }

            payload = new LicensePayload(fields[0], until);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Выпускает ключ. Нужен закрытый ключ в формате PKCS#8 (Base64).</summary>
    public static string Issue(string privateKeyBase64, string owner, DateTime? validUntil)
    {
        var payload = $"{owner.Replace('|', ' ').Trim()}|{(validUntil is { } until ? until.ToString("yyyyMMdd") : "0")}";
        var data = Encoding.UTF8.GetBytes(payload);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyBase64), out _);
        var signature = ecdsa.SignData(data, HashAlgorithmName.SHA256);
        return Prefix + ToBase64Url(data) + "." + ToBase64Url(signature);
    }

    /// <summary>Новая пара ключей: закрытый (PKCS#8) и открытый (SubjectPublicKeyInfo), оба в Base64.</summary>
    public static (string Private, string Public) CreateKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()), Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
    }

    private static string ToBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }
}
