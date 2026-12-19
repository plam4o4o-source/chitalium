using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Chitalium.Core;

/// <summary>
/// Криптография на електронната членска карта – съвместима с моста в chyavorec.org (api/_lib/members/service.js).
/// </summary>
public static class MemberCardCrypto
{
    public const int PinIterations = 600_000;
    public const string Feature = "members";

    /// <summary>Нов случаен 6-цифрен ПИН; без очевидни комбинации (еднакви или поредни цифри).</summary>
    public static string NewPin()
    {
        while (true)
        {
            var pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            if (!IsWeakPin(pin)) return pin;
        }
    }

    public static bool IsWeakPin(string pin)
    {
        if (pin.Distinct().Count() <= 2) return true;
        bool up = true, down = true;
        for (var i = 1; i < pin.Length; i++)
        {
            up &= pin[i] - pin[i - 1] == 1;
            down &= pin[i] - pin[i - 1] == -1;
        }
        return up || down;
    }

    /// <summary>Азбука на Crockford base32 – без I, L, O, U (не се бъркат с 1, 0 и V при преписване).</summary>
    public const string VerifierAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int VerifierCodeLength = 16;

    /// <summary>Нов код на проверяващ: 16 знака (80 бита), напр. „7K3M-Q9TX-2RWD-HB4P“ след <see cref="FormatVerifierCode"/>.</summary>
    public static string NewVerifierCode()
    {
        var chars = new char[VerifierCodeLength];
        for (var i = 0; i < chars.Length; i++) chars[i] = VerifierAlphabet[RandomNumberGenerator.GetInt32(VerifierAlphabet.Length)];
        return new string(chars);
    }

    /// <summary>Като моста (normCode): главни букви, само латински букви и цифри – тирета и интервали отпадат.</summary>
    public static string NormalizeVerifierCode(string? code) =>
        new string((code ?? "").ToUpperInvariant().Where(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z').ToArray());

    /// <summary>SHA-256 (малки hex букви) на нормализирания код – само това се изпраща на моста.</summary>
    public static string HashVerifierCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeVerifierCode(code)))).ToLowerInvariant();

    public static string FormatVerifierCode(string code)
    {
        var n = NormalizeVerifierCode(code);
        return string.Join("-", Enumerable.Range(0, (n.Length + 3) / 4).Select(i => n.Substring(i * 4, Math.Min(4, n.Length - i * 4))));
    }

    /// <summary>„pbkdf2-sha256$итерации$сол(base64)$хеш(base64)“.</summary>
    public static string HashPin(string pin, int iterations = PinIterations)
    {
        if (pin.Length != 6 || !pin.All(char.IsAsciiDigit)) throw new ArgumentException("ПИН-ът трябва да е 6 цифри.", nameof(pin));
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${iterations.ToString(CultureInfo.InvariantCulture)}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPin(string pin, string stored)
    {
        var parts = (stored ?? "").Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iter)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var got = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin ?? ""), salt, iter, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(got, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Код за активация: base64url(JSON {org, feature:"members", exp:"гггг-мм-дд"}) + "." + base64url(подпис ECDSA P-256/SHA-256, IEEE P1363).
    /// Подписва се с тайния ключ на лицензирането (Chitalium.KeyGen members).
    /// </summary>
    public static string CreateActivation(ECDsa key, string org, DateOnly expires)
    {
        var json = JsonSerializer.Serialize(new { org, feature = Feature, exp = expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        var data = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        var sig = key.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return data + "." + Base64Url.EncodeToString(sig);
    }

    /// <summary>
    /// Крайната дата от кода за активация, без проверка на подписа – само за напомнянето
    /// „изтича кодът“ (истинската проверка е <see cref="VerifyActivation"/>). null при повреден код.
    /// </summary>
    public static DateOnly? ReadExpiry(string? token)
    {
        token = (token ?? "").Trim();
        var dot = token.IndexOf('.');
        if (dot < 1) return null;
        try
        {
            using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(token.AsSpan(0, dot)));
            return doc.RootElement.TryGetProperty("exp", out var e) &&
                   DateOnly.TryParseExact(e.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static MemberCardActivation VerifyActivation(string? token, string publicKeyBase64, DateOnly today)
    {
        token = (token ?? "").Trim();
        var dot = token.IndexOf('.');
        if (dot < 1) return MemberCardActivation.Invalid("Кодът за активация е непълен.");
        var data = token[..dot];
        byte[] sig;
        try
        {
            sig = Base64Url.DecodeFromChars(token.AsSpan(dot + 1));
        }
        catch (FormatException)
        {
            return MemberCardActivation.Invalid("Кодът за активация е повреден.");
        }
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
        if (!ecdsa.VerifyData(Encoding.ASCII.GetBytes(data), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            return MemberCardActivation.Invalid("Кодът за активация не е издаден за CHITALIUM.");
        try
        {
            using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(data.AsSpan()));
            var root = doc.RootElement;
            var org = root.GetProperty("org").GetString() ?? "";
            if (root.GetProperty("feature").GetString() != Feature) return MemberCardActivation.Invalid("Кодът е за друга функция.");
            var exp = DateOnly.ParseExact(root.GetProperty("exp").GetString() ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (exp < today) return new MemberCardActivation(false, org, exp, $"Кодът за активация е изтекъл на {exp:dd.MM.yyyy}.");
            return new MemberCardActivation(true, org, exp, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return MemberCardActivation.Invalid("Кодът за активация е повреден.");
        }
    }
}

public sealed record MemberCardActivation(bool IsValid, string? Org, DateOnly? Expires, string? Problem)
{
    public static MemberCardActivation Invalid(string problem) => new(false, null, null, problem);
}
