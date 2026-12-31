using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Chitalium.Core;

/// <summary>Паролата е грешна, файлът е променен или е отрязан.</summary>
public class ArchiveDecryptionException(string message) : Exception(message);

/// <summary>
/// Ключ, изведен от парола (PBKDF2-SHA256). Един ключ се ползва за много файлове – извеждането е умишлено бавно,
/// а всеки файл получава собствен подключ (HKDF със случайна сол).
/// </summary>
public sealed class ArchiveKey : IDisposable
{
    public const int DefaultIterations = 600_000;
    internal const int SaltSize = 16;

    internal byte[] Salt { get; }
    internal int Iterations { get; }
    private readonly byte[] _master;

    private ArchiveKey(byte[] salt, int iterations, byte[] master) => (Salt, Iterations, _master) = (salt, iterations, master);

    /// <param name="salt">Солта на вече ползван ключ (от настройките); null – нова.</param>
    public static ArchiveKey Create(string password, byte[]? salt = null, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        salt ??= NewSalt();
        if (salt.Length != SaltSize) throw new ArgumentException("Невалидна сол.", nameof(salt));
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, Pbkdf2Hash.MinIterations);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, Pbkdf2Hash.MaxIterations);
        // Една и съща парола, въведена на различни клавиатури, трябва да дава едни и същи байтове.
        return new(salt, iterations, Rfc2898DeriveBytes.Pbkdf2(password.Normalize(NormalizationForm.FormC), salt, iterations, HashAlgorithmName.SHA256, 32));
    }

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    internal byte[] FileKey(ReadOnlySpan<byte> fileSalt)
    {
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _master, key, fileSalt, "CHITALIUM archive v1"u8);
        return key;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_master);
}

/// <summary>Парола за отваряне: пази изведените ключове, за да не се повтаря бавното извеждане за всеки файл.</summary>
public sealed class ArchivePassword(string password) : IDisposable
{
    private readonly Dictionary<string, ArchiveKey> _keys = [];

    internal ArchiveKey KeyFor(byte[] salt, int iterations)
    {
        var id = $"{iterations}:{Convert.ToHexString(salt)}";
        lock (_keys)
        {
            if (!_keys.TryGetValue(id, out var key)) _keys[id] = key = ArchiveKey.Create(password, salt, iterations);
            return key;
        }
    }

    public void Dispose()
    {
        lock (_keys)
        {
            foreach (var k in _keys.Values) k.Dispose();
            _keys.Clear();
        }
    }
}

/// <summary>
/// Криптиран файл (AES-256-GCM на части по 1 MB). Всяка част е с пореден номер и последната е означена, затова се открива
/// и промяна, и размяна, и отрязан край – а големите архиви не минават през паметта наведнъж.
/// <para>Заглавна част (48 байта): „CHITENC1“ (8) · итерации (4) · сол на паролата (16) · сол на файла (16) · размер на частта (4).</para>
/// </summary>
public static class EncryptedArchive
{
    public const string Extension = ".enc";
    private const int ChunkSize = 1024 * 1024;
    private const int TagSize = 16;
    private const int HeaderSize = 48;
    private static ReadOnlySpan<byte> Magic => "CHITENC1"u8;

    /// <summary>Размерът на криптирания файл – за да се познае недовършено копие, без да се чете.</summary>
    public static long EncryptedSize(long plainSize) => HeaderSize + plainSize + TagSize * Math.Max(1, (plainSize + ChunkSize - 1) / ChunkSize);

    public static bool IsEncrypted(string file)
    {
        try
        {
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[8];
            return s.ReadAtLeast(head, 8, throwOnEndOfStream: false) == 8 && head.SequenceEqual(Magic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Дали файлът е криптиран с този ключ (по солта; без да се проверява съдържанието).</summary>
    public static bool UsesKey(string file, ArchiveKey key)
    {
        using var s = File.OpenRead(file);
        var header = new byte[HeaderSize];
        return s.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) == HeaderSize && header.AsSpan(0, 8).SequenceEqual(Magic)
               && header.AsSpan(12, ArchiveKey.SaltSize).SequenceEqual(key.Salt);
    }

    public static async Task EncryptAsync(Stream input, Stream output, ArchiveKey key, CancellationToken ct = default)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), key.Iterations);
        key.Salt.CopyTo(header.AsSpan(12));
        RandomNumberGenerator.Fill(header.AsSpan(28, 16));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(44), ChunkSize);
        await output.WriteAsync(header, ct);

        var fileKey = key.FileKey(header.AsSpan(28, 16));
        try
        {
            using var aes = new AesGcm(fileKey, TagSize);
            var (current, next) = (new byte[ChunkSize], new byte[ChunkSize]);
            var cipher = new byte[ChunkSize + TagSize];
            var length = await input.ReadAtLeastAsync(current, ChunkSize, false, ct);
            for (uint index = 0; ; index = checked(index + 1))
            {
                // Чете се с една част напред, за да се знае коя е последната.
                var nextLength = length == ChunkSize ? await input.ReadAtLeastAsync(next, ChunkSize, false, ct) : 0;
                var last = nextLength == 0;
                aes.Encrypt(Nonce(index, last), current.AsSpan(0, length), cipher.AsSpan(0, length), cipher.AsSpan(length, TagSize), header);
                await output.WriteAsync(cipher.AsMemory(0, length + TagSize), ct);
                if (last) break;
                (current, next, length) = (next, current, nextLength);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    public static async Task DecryptAsync(Stream input, Stream output, ArchivePassword password, CancellationToken ct = default)
    {
        var header = new byte[HeaderSize];
        if (await input.ReadAtLeastAsync(header, HeaderSize, false, ct) < HeaderSize || !header.AsSpan(0, 8).SequenceEqual(Magic))
            throw new ArchiveDecryptionException("Файлът не е криптирано копие на CHITALIUM.");
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        var chunk = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(44));
        // Числата идват от файла: извън границите биха блокирали програмата или изчерпали паметта.
        if (iterations is < Pbkdf2Hash.MinIterations or > Pbkdf2Hash.MaxIterations || chunk is < 1024 or > 16 * ChunkSize)
            throw new ArchiveDecryptionException("Криптираното копие е повредено.");

        var fileKey = password.KeyFor(header[12..28], iterations).FileKey(header.AsSpan(28, 16));
        try
        {
            using var aes = new AesGcm(fileKey, TagSize);
            var (current, next) = (new byte[chunk + TagSize], new byte[chunk + TagSize]);
            var plain = new byte[chunk];
            var length = await input.ReadAtLeastAsync(current, current.Length, false, ct);
            for (uint index = 0; ; index = checked(index + 1))
            {
                var nextLength = length == current.Length ? await input.ReadAtLeastAsync(next, next.Length, false, ct) : 0;
                var last = nextLength == 0;
                if (length < TagSize) throw new ArchiveDecryptionException("Криптираното копие е непълно (файлът е отрязан).");
                var size = length - TagSize;
                try
                {
                    aes.Decrypt(Nonce(index, last), current.AsSpan(0, size), current.AsSpan(size, TagSize), plain.AsSpan(0, size), header);
                }
                catch (AuthenticationTagMismatchException)
                {
                    throw new ArchiveDecryptionException(index == 0
                        ? "Паролата е грешна или копието е повредено."
                        : "Криптираното копие е повредено или непълно.");
                }
                await output.WriteAsync(plain.AsMemory(0, size), ct);
                if (last) break;
                (current, next, length) = (next, current, nextLength);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    private static byte[] Nonce(uint index, bool last)
    {
        // Ключът е различен за всеки файл, затова е достатъчно номерата в него да не се повтарят.
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(7), index);
        nonce[11] = last ? (byte)1 : (byte)0;
        return nonce;
    }
}
