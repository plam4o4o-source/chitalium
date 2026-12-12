using System.IO.Compression;
using System.Security.Cryptography;

namespace Chitalium.Updater;

/// <summary>
/// Проверка на целостта на изтегления пакет.
/// <para>
/// При пълно изтегляне файлът трябва да съвпада точно с публикуваната контролна сума.
/// При delta обновяване Velopack сглобява пълния пакет локално от предишната версия и delta файловете –
/// резултатът е със същото съдържание, но не е байт-по-байт същият файл (zip се компресира наново),
/// затова тогава се проверяват delta файловете (публикуваните контролни суми) и че сглобеният пакет е валиден.
/// </para>
/// </summary>
public static class PackageIntegrity
{
    public sealed record Part(string Path, string? Sha256, string? Sha1);

    public static async Task VerifyAsync(string package, Part full, IReadOnlyList<Part> deltas, CancellationToken ct = default)
    {
        if (await MatchesAsync(full, ct) is not false)
        {
            EnsureValidPackage(package);
            return;
        }

        // Не съвпада с пълния пакет – приема се само ако е сглобен от проверени delta пакети.
        if (deltas.Count == 0)
            throw new UpdateIntegrityException("SHA-256 на пакета не съвпада с публикуваната контролна сума.");
        foreach (var d in deltas)
        {
            if (!File.Exists(d.Path))
                throw new UpdateIntegrityException("SHA-256 на пакета не съвпада с публикуваната контролна сума, а delta пакетът липсва: " + System.IO.Path.GetFileName(d.Path));
            if (await MatchesAsync(d, ct) is not true)
                throw new UpdateIntegrityException("Контролната сума на delta пакета не съвпада: " + System.IO.Path.GetFileName(d.Path));
        }
        EnsureValidPackage(package);
    }

    /// <returns>true/false при съвпадение/разлика; null, ако няма публикувана контролна сума.</returns>
    private static async Task<bool?> MatchesAsync(Part part, CancellationToken ct)
    {
        await using var s = File.OpenRead(part.Path);
        if (!string.IsNullOrEmpty(part.Sha256))
            return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).Equals(part.Sha256, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(part.Sha1))
            return Convert.ToHexString(await SHA1.HashDataAsync(s, ct)).Equals(part.Sha1, StringComparison.OrdinalIgnoreCase);
        return null;
    }

    /// <summary>Пакетът трябва да е четим zip с файлове на програмата (lib/…).</summary>
    private static void EnsureValidPackage(string package)
    {
        try
        {
            using var zip = ZipFile.OpenRead(package);
            if (!zip.Entries.Any(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                throw new UpdateIntegrityException("Пакетът не съдържа файловете на програмата.");
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateIntegrityException("Изтегленият пакет е повреден: " + ex.Message);
        }
    }
}
