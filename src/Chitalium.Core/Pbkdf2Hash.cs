using System.Globalization;
using System.Security.Cryptography;

namespace Chitalium.Core;

public enum HashCheck
{
    /// <summary>Паролата съвпада.</summary>
    Match,
    /// <summary>Паролата съвпада, но записът е с по-слаби параметри и трябва да се обнови.</summary>
    MatchOutdated,
    /// <summary>Паролата е грешна.</summary>
    Mismatch,
    /// <summary>Записът е повреден или с недопустими параметри – никоя парола не може да съвпадне.</summary>
    Damaged
}

/// <summary>
/// Запис „pbkdf2-sha256$итерации$сол(base64)$ключ(base64)“ – общ за паролите и за ПИН-овете на членските карти.
/// <para>
/// Параметрите идват от базата и не се приемат на доверие: празен ключ би „съвпаднал“ с всяка парола,
/// а огромен брой итерации би блокирал програмата. Извън границите записът се смята за повреден.
/// </para>
/// </summary>
public static class Pbkdf2Hash
{
    public const string Scheme = "pbkdf2-sha256";
    public const int MinIterations = 100_000;
    public const int MaxIterations = 5_000_000;
    public const int MinSaltSize = 16;
    public const int MaxSaltSize = 64;
    public const int MinKeySize = 32;
    public const int MaxKeySize = 64;
    public const int SaltSize = 16;
    public const int KeySize = 32;

    public static string Create(string secret, int iterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, MinIterations);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaxIterations);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        return string.Create(CultureInfo.InvariantCulture, $"{Scheme}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}");
    }

    /// <param name="currentIterations">Текущо изискваният брой итерации; записи с по-малко се отчитат като остарели.</param>
    public static HashCheck Check(string secret, string? stored, int currentIterations)
    {
        if (!TryParse(stored, out var iterations, out var salt, out var expected)) return HashCheck.Damaged;
        var actual = Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected)) return HashCheck.Mismatch;
        return iterations < currentIterations || salt.Length < SaltSize || expected.Length < KeySize ? HashCheck.MatchOutdated : HashCheck.Match;
    }

    public static bool TryParse(string? stored, out int iterations, out byte[] salt, out byte[] key)
    {
        iterations = 0;
        salt = key = [];
        var parts = (stored ?? "").Split('$');
        if (parts.Length != 4 || parts[0] != Scheme) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
            || iterations is < MinIterations or > MaxIterations) return false;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            key = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }
        return salt.Length is >= MinSaltSize and <= MaxSaltSize && key.Length is >= MinKeySize and <= MaxKeySize;
    }
}
