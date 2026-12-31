using System.IO.Compression;
using System.Security.Cryptography;

namespace Chitalium.Updater;

/// <summary>
/// Проверка на целостта на изтегления пакет. Липсваща контролна сума е отказ, а не пропусната проверка.
/// <para>
/// При пълно изтегляне файлът трябва да съвпада точно с публикуваната SHA-256.
/// При delta обновяване Velopack сглобява пълния пакет локално от предишната версия и delta файловете –
/// резултатът е със същото съдържание, но не е байт-по-байт същият файл (zip се компресира наново),
/// затова тогава се проверяват delta файловете, контролната сума (CRC-32) на всеки файл в сглобения пакет
/// и че е точно очакваната версия. Velopack проверява контролните суми на delta файловете преди да ги приложи
/// и след това ги изтрива – ако вече ги няма, тази проверка е направена от него.
/// </para>
/// </summary>
public static class PackageIntegrity
{
    public sealed record Part(string Path, string? Sha256);

    public static async Task VerifyAsync(string package, Part full, IReadOnlyList<Part> deltas, CancellationToken ct = default, string? expectedVersion = null)
    {
        if (await MatchesAsync(full, ct))
        {
            await EnsureValidPackageAsync(package, expectedVersion, checkContent: false, ct);
            return;
        }

        // Не съвпада с пълния пакет – приема се само ако е сглобен от проверени delta пакети.
        if (deltas.Count == 0)
            throw new UpdateIntegrityException("SHA-256 на пакета не съвпада с публикуваната контролна сума.");
        foreach (var d in deltas)
        {
            RequireHash(d);
            if (File.Exists(d.Path) && !await MatchesAsync(d, ct))
                throw new UpdateIntegrityException("Контролната сума на delta пакета не съвпада: " + System.IO.Path.GetFileName(d.Path));
        }
        await EnsureValidPackageAsync(package, expectedVersion, checkContent: true, ct);
    }

    private static string RequireHash(Part part) => part.Sha256 is { Length: 64 } h
        ? h
        : throw new UpdateIntegrityException($"За „{System.IO.Path.GetFileName(part.Path)}“ няма публикувана контролна сума SHA-256. Пакетът не може да бъде проверен и е отказан.");

    private static async Task<bool> MatchesAsync(Part part, CancellationToken ct)
    {
        var expected = RequireHash(part);
        await using var s = File.OpenRead(part.Path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Прочита всички файлове и сверява CRC-32 – .NET не го прави сам при разархивиране.</summary>
    private static async Task CheckContentAsync(ZipArchive zip, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        foreach (var e in zip.Entries)
        {
            await using var s = e.Open();
            uint crc = 0;
            long length = 0;
            int n;
            while ((n = await s.ReadAsync(buffer, ct)) > 0)
            {
                crc = Core.Crc32.Append(crc, buffer.AsSpan(0, n));
                length += n;
            }
            if (crc != e.Crc32 || length != e.Length)
                throw new UpdateIntegrityException($"Файлът „{e.FullName}“ в сглобения пакет е повреден.");
        }
    }

    /// <summary>Пакетът трябва да е четим zip с файлове на програмата (lib/…).</summary>
    private static async Task EnsureValidPackageAsync(string package, string? expectedVersion, bool checkContent, CancellationToken ct)
    {
        try
        {
            using var zip = ZipFile.OpenRead(package);
            if (!zip.Entries.Any(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                throw new UpdateIntegrityException("Пакетът не съдържа файловете на програмата.");
            if (checkContent) await CheckContentAsync(zip, ct);
            if (expectedVersion is null) return;
            var nuspec = zip.Entries.FirstOrDefault(e => !e.FullName.Contains('/') && e.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                         ?? throw new UpdateIntegrityException("Пакетът няма описание (.nuspec).");
            using var s = nuspec.Open();
            var version = System.Xml.Linq.XDocument.Load(s).Descendants().FirstOrDefault(x => x.Name.LocalName == "version")?.Value.Trim();
            if (!string.Equals(version, expectedVersion, StringComparison.OrdinalIgnoreCase))
                throw new UpdateIntegrityException($"Пакетът е с версия {version ?? "?"}, а се очаква {expectedVersion}.");
        }
        catch (System.Xml.XmlException ex)
        {
            throw new UpdateIntegrityException("Описанието на пакета е повредено: " + ex.Message);
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateIntegrityException("Изтегленият пакет е повреден: " + ex.Message);
        }
    }
}
