using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Chitalium.Core;

/// <summary>Данни, записани в лицензионния ключ.</summary>
/// <param name="InstallationId">Идентификатор на инсталацията (9 байта), за която е издаден ключът.</param>
/// <param name="Serial">Сериен номер на лиценза (уникален в регистъра на издателя).</param>
/// <param name="IssuedOn">Дата на издаване.</param>
/// <param name="ExpiresOn">Краен срок; null = безсрочен лиценз.</param>
/// <param name="Customer">Наименование на клиента (лицензополучателя).</param>
public sealed record LicenseData(byte[] InstallationId, uint Serial, DateOnly IssuedOn, DateOnly? ExpiresOn, string Customer)
{
    public string InstallationCode => LicenseCodec.FormatInstallationCode(InstallationId);
    public string SerialText => $"CHT-{Serial:D6}";
}

/// <summary>
/// Формат на лицензионните ключове на CHITALIUM.
/// <para>
/// Ключът = полезни данни + цифров подпис ECDSA P-256/SHA-256 (64 байта, IEEE P1363), кодирани в Base32 (Crockford).
/// Подписът се създава само с тайния ключ на издателя (инструментът CHITALIUM KeyGen), а програмата съдържа
/// единствено публичния ключ – с него може да провери ключ, но не и да създаде нов.
/// Полезните данни съдържат идентификатора на инсталацията, затова ключът е валиден само за нея.
/// </para>
/// </summary>
public static class LicenseCodec
{
    public const string KeyPrefix = "CHT1";
    public const int InstallationIdLength = 9;
    public const int SignatureLength = 64;
    public const int MaxCustomerBytes = 160;
    private const byte FormatVersion = 1;
    private const int HeaderLength = 1 + InstallationIdLength + 4 + 2 + 2 + 1 + 1;
    private static readonly DateOnly Epoch = new(2024, 1, 1);
    private static readonly byte[] Domain = Encoding.ASCII.GetBytes("CHITALIUM-LICENSE-v1\n");
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    // ------------------------------------------------------------ Код на инсталацията

    /// <summary>Идентификатор на инсталацията от отпечатъка на компютъра (необратим хеш – не разкрива самия отпечатък).</summary>
    public static byte[] ComputeInstallationId(string machineFingerprint)
    {
        if (string.IsNullOrWhiteSpace(machineFingerprint)) throw new ArgumentException("Липсва отпечатък на компютъра.", nameof(machineFingerprint));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("CHITALIUM-INSTALL-v1|" + machineFingerprint.Trim().ToLowerInvariant()));
        return hash[..InstallationIdLength];
    }

    /// <summary>Код за показване на клиента: 16 знака в 4 групи, последният байт е контролна сума срещу грешки при преписване.</summary>
    public static string FormatInstallationCode(byte[] installationId)
    {
        if (installationId.Length != InstallationIdLength) throw new ArgumentException("Невалиден идентификатор на инсталация.");
        var raw = new byte[InstallationIdLength + 1];
        installationId.CopyTo(raw, 0);
        raw[^1] = SHA256.HashData(installationId)[0];
        return Group(Base32Encode(raw), 4);
    }

    /// <summary>Разчита код на инсталацията и проверява контролната сума.</summary>
    public static byte[] ParseInstallationCode(string code)
    {
        byte[] raw;
        try
        {
            raw = Base32Decode(code);
        }
        catch (FormatException)
        {
            throw new FormatException("Кодът на инсталацията съдържа непозволени знаци.");
        }
        if (raw.Length != InstallationIdLength + 1) throw new FormatException("Кодът на инсталацията трябва да е 16 знака (4 групи по 4).");
        var id = raw[..InstallationIdLength];
        if (SHA256.HashData(id)[0] != raw[^1]) throw new FormatException("Кодът на инсталацията е сгрешен (контролната сума не съвпада). Проверете за грешка при преписване.");
        return id;
    }

    // ------------------------------------------------------------ Ключ

    public static byte[] EncodePayload(LicenseData data)
    {
        if (data.InstallationId.Length != InstallationIdLength) throw new ArgumentException("Невалиден идентификатор на инсталация.");
        var customer = (data.Customer ?? "").Trim();
        if (customer.Length == 0) throw new ArgumentException("Липсва наименование на клиента.");
        var name = Encoding.UTF8.GetBytes(customer);
        if (name.Length > MaxCustomerBytes) throw new ArgumentException("Наименованието на клиента е твърде дълго.");
        if (data.ExpiresOn is { } e && e < data.IssuedOn) throw new ArgumentException("Крайният срок е преди датата на издаване.");

        var buf = new byte[HeaderLength + name.Length];
        var p = 0;
        buf[p++] = FormatVersion;
        data.InstallationId.CopyTo(buf, p);
        p += InstallationIdLength;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(p), data.Serial);
        p += 4;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p), ToDays(data.IssuedOn));
        p += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p), data.ExpiresOn is { } d ? ToDays(d) : (ushort)0);
        p += 2;
        buf[p++] = 0; // запазено (издание/функции)
        buf[p++] = (byte)name.Length;
        name.CopyTo(buf, p);
        return buf;
    }

    public static LicenseData DecodePayload(byte[] payload)
    {
        if (payload.Length < HeaderLength) throw new FormatException("Ключът е непълен.");
        if (payload[0] != FormatVersion) throw new FormatException("Ключът е за друга версия на програмата.");
        var p = 1;
        var id = payload[p..(p + InstallationIdLength)];
        p += InstallationIdLength;
        var serial = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(p));
        p += 4;
        var issued = FromDays(BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(p)));
        p += 2;
        var expRaw = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(p));
        p += 2;
        p++; // запазено
        int len = payload[p++];
        if (payload.Length != p + len) throw new FormatException("Ключът е повреден.");
        string customer;
        try
        {
            customer = new UTF8Encoding(false, true).GetString(payload, p, len);
        }
        catch (DecoderFallbackException)
        {
            throw new FormatException("Ключът е повреден.");
        }
        return new LicenseData(id, serial, issued, expRaw == 0 ? null : FromDays(expRaw), customer);
    }

    /// <summary>Байтовете, които се подписват: домейн-разделител + полезни данни (подпис за друг формат не може да се използва тук).</summary>
    public static byte[] SigningInput(byte[] payload) => [.. Domain, .. payload];

    public static string FormatKey(byte[] payload, byte[] signature)
    {
        if (signature.Length != SignatureLength) throw new ArgumentException("Невалиден подпис.");
        return KeyPrefix + "-" + Group(Base32Encode([.. payload, .. signature]), 5);
    }

    /// <summary>Разделя текста на ключа на данни и подпис. Приема и съдържание на .lic файл (редовете с # се пропускат).</summary>
    public static (byte[] Payload, byte[] Signature) SplitKey(string keyText)
    {
        var text = string.Concat((keyText ?? "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#')));
        text = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        if (text.Length == 0) throw new FormatException("Не е въведен лицензионен ключ.");
        if (!text.StartsWith(KeyPrefix, StringComparison.Ordinal)) throw new FormatException("Това не е лицензионен ключ за CHITALIUM (трябва да започва с „CHT1-“).");
        byte[] raw;
        try
        {
            raw = Base32Decode(text[KeyPrefix.Length..]);
        }
        catch (FormatException)
        {
            throw new FormatException("Ключът съдържа непозволени знаци. Копирайте го отново изцяло.");
        }
        if (raw.Length <= HeaderLength + SignatureLength) throw new FormatException("Ключът е непълен. Копирайте го отново изцяло.");
        return (raw[..^SignatureLength], raw[^SignatureLength..]);
    }

    // ------------------------------------------------------------ Помощни

    private static ushort ToDays(DateOnly d)
    {
        var days = d.DayNumber - Epoch.DayNumber;
        if (days is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(d), "Датата е извън допустимия период.");
        return (ushort)days;
    }

    private static DateOnly FromDays(ushort days) => DateOnly.FromDayNumber(Epoch.DayNumber + days);

    private static string Group(string s, int size) =>
        string.Join('-', Enumerable.Range(0, (s.Length + size - 1) / size).Select(i => s.Substring(i * size, Math.Min(size, s.Length - i * size))));

    public static string Base32Encode(byte[] data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>Декодиране (Crockford): без значение главни/малки букви, тиретата и интервалите се пропускат, O→0, I/L→1.</summary>
    public static byte[] Base32Decode(string text)
    {
        var output = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var ch in text)
        {
            if (ch is '-' || char.IsWhiteSpace(ch)) continue;
            var c = char.ToUpperInvariant(ch) switch { 'O' => '0', 'I' or 'L' => '1', var x => x };
            var v = Alphabet.IndexOf(c);
            if (v < 0) throw new FormatException($"Непозволен знак „{ch}“.");
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
            buffer &= (1 << bits) - 1;
        }
        return output.ToArray();
    }
}

/// <summary>Проверка на лицензионни ключове с публичния ключ на издателя.</summary>
public static class LicenseVerifier
{
    /// <summary>Проверява подписа и връща данните от ключа. Не проверява за коя инсталация е – това прави LicenseService.</summary>
    /// <exception cref="FormatException">Ключът е повреден или подписът е невалиден.</exception>
    public static LicenseData Verify(string keyText, string publicKeyBase64)
    {
        var (payload, signature) = LicenseCodec.SplitKey(keyText);
        using var ecdsa = ImportPublicKey(publicKeyBase64);
        if (!ecdsa.VerifyData(LicenseCodec.SigningInput(payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new FormatException("Ключът не е валиден – цифровият подпис не съвпада. Проверете дали е копиран изцяло и без промени.");
        return LicenseCodec.DecodePayload(payload);
    }

    public static ECDsa ImportPublicKey(string publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64)) throw new InvalidOperationException("Няма вграден публичен ключ за проверка на лицензи.");
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64.Trim()), out _);
            if (ecdsa.KeySize != 256) throw new CryptographicException("Публичният ключ трябва да е ECDSA P-256.");
            return ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    /// <summary>Отпечатък на публичния ключ (за сверяване, че програмата и KeyGen използват една и съща двойка ключове).</summary>
    public static string Fingerprint(string publicKeyBase64) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(publicKeyBase64.Trim())))[..16];
}

/// <summary>Източник на отпечатъка на компютъра (в Windows – MachineGuid от системния регистър).</summary>
public interface IMachineFingerprint
{
    string Get();
}
