using Chitalium.Core;
using Microsoft.Data.Sqlite;

namespace Chitalium.Services;

public class DiskSpaceException(string message) : IOException(message);

/// <summary>Запис, който издържа прекъсване на захранването и пълен диск.</summary>
public static class SafeStorage
{
    /// <summary>Подменя се само в тестовете.</summary>
    internal static Func<string, long?> FreeSpace { get; set; } = ReadFreeSpace;

    /// <summary>
    /// Записва файла докрай на диска. Без това след токов удар преименуваният файл може да е с правилното име,
    /// но празен – съдържанието още е било в паметта на Windows.
    /// </summary>
    public static void Flush(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        s.Flush(flushToDisk: true);
    }

    /// <summary>Поставя готовия временен файл на мястото му: съдържанието е на диска преди смяната на името.</summary>
    public static void Commit(string partial, string target, bool overwrite)
    {
        Flush(partial);
        File.Move(partial, target, overwrite);
    }

    /// <summary>Отказва предварително, вместо да спре по средата. Остават поне 50 MB и за самата база.</summary>
    public static void EnsureSpace(string folder, long needed, string what)
    {
        const long reserve = 50L * 1024 * 1024;
        if (FreeSpace(folder) is not { } free || free >= needed + reserve) return;
        throw new DiskSpaceException($"Няма достатъчно свободно място на {Path.GetPathRoot(Path.GetFullPath(folder))} за {what}: " +
                                     $"нужни са около {Megabytes(needed + reserve)}, а са свободни {Megabytes(free)}. Освободете място и опитайте отново.");
    }

    /// <summary>Недовършен файл от прекъснат запис – не се архивира и не се копира.</summary>
    public static bool IsUnfinished(string file) =>
        file.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".restoring", StringComparison.OrdinalIgnoreCase);

    private static string Megabytes(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024 / 1024:F1} GB" : $"{Math.Ceiling(bytes / 1024.0 / 1024):F0} MB";

    private static long? ReadFreeSpace(string folder)
    {
        try
        {
            // Най-близката съществуваща папка; за мрежови пътища (\\сървър\папка) размерът не е известен и не се проверява.
            var dir = new DirectoryInfo(Path.GetFullPath(folder));
            while (dir is { Exists: false }) dir = dir.Parent;
            return dir is null || dir.FullName.StartsWith(@"\\", StringComparison.Ordinal) ? null : new DriveInfo(dir.FullName).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static long SizeOf(string folder, string pattern = "*") =>
        Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles(pattern, SearchOption.AllDirectories).Sum(f => f.Length) : 0;

    /// <summary>Кодовете на SQLite за повреден файл: SQLITE_CORRUPT (11) и SQLITE_NOTADB (26).</summary>
    public static bool IsDamaged(SqliteException ex) => ex.SqliteErrorCode is 11 or 26;
}
