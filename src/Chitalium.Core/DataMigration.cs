namespace Chitalium.Core;

public sealed record DataMigrationResult(bool Moved, IReadOnlyList<string> Items, string? Note = null);

/// <summary>
/// Преместване на данните от старата папка (до 1.3.0 – %LOCALAPPDATA%\Chitalium, която е и инсталационната папка
/// на Velopack) в отделна папка, до която инсталаторът няма досег.
/// <para>
/// Изпълнява се при стартиране, преди да се отворят базата данни и дневникът. Преместват се само известните
/// елементи с данни; файловете на програмата (current, packages, Update.exe) остават. Ако някое преместване
/// се провали, вече преместените елементи се връщат обратно и се хвърля изключение – данните остават на старото място.
/// </para>
/// </summary>
public static class DataMigration
{
    public const string NoticeFile = "ДАННИТЕ СА ПРЕМЕСТЕНИ.txt";

    /// <summary>Елементите с данни: файлове и папки в корена.</summary>
    public static readonly IReadOnlyList<string> DataItems =
    [
        "chitalium.db", "chitalium.db-wal", "chitalium.db-shm", "license.json",
        "Attachments", "Backups", "Generated", "Templates", "Logs"
    ];

    public static DataMigrationResult Run(string legacyRoot, string newRoot)
    {
        var legacyDb = Path.Combine(legacyRoot, "chitalium.db");
        if (!File.Exists(legacyDb)) return new(false, []);
        if (File.Exists(Path.Combine(newRoot, "chitalium.db")))
            return new(false, [], $"И в двете папки има база данни – използва се {newRoot}, старата остава непокътната в {legacyRoot}.");

        Directory.CreateDirectory(newRoot);
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var name in DataItems)
            {
                var from = Path.Combine(legacyRoot, name);
                var to = Path.Combine(newRoot, name);
                if (File.Exists(from))
                {
                    if (File.Exists(to)) File.Delete(to); // напр. празен дневник от предишен опит
                    File.Move(from, to);
                    moved.Add((from, to));
                }
                else if (Directory.Exists(from))
                {
                    if (Directory.Exists(to))
                    {
                        // Папката вече е създадена (напр. празни Logs) – премества се съдържанието.
                        MoveContents(from, to, moved);
                        TryDeleteEmpty(from);
                    }
                    else
                    {
                        Directory.Move(from, to);
                        moved.Add((from, to));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Rollback(moved);
            throw new IOException($"Данните не можаха да бъдат преместени от {legacyRoot} в {newRoot}: {ex.Message}. " +
                                  "Нищо не е изтрито – затворете всички програми, които ползват файловете (напр. Word, Excel), и стартирайте CHITALIUM отново.", ex);
        }

        File.WriteAllText(Path.Combine(legacyRoot, NoticeFile),
            $"Данните на CHITALIUM са преместени в:\r\n{newRoot}\r\n\r\n" +
            "Тази папка съдържа само файловете на програмата. Деинсталирането или преинсталирането вече не засяга данните.\r\n");
        return new(true, moved.Select(m => Path.GetFileName(m.To)).Distinct().ToList());
    }

    private static void MoveContents(string fromDir, string toDir, List<(string, string)> moved)
    {
        foreach (var f in Directory.EnumerateFiles(fromDir, "*", SearchOption.AllDirectories).ToList())
        {
            var to = Path.Combine(toDir, Path.GetRelativePath(fromDir, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (File.Exists(to)) continue; // не презаписваме съществуващ файл
            File.Move(f, to);
            moved.Add((f, to));
        }
    }

    private static void Rollback(List<(string From, string To)> moved)
    {
        for (var i = moved.Count - 1; i >= 0; i--)
        {
            var (from, to) = moved[i];
            try
            {
                if (File.Exists(to))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(from)!);
                    File.Move(to, from);
                }
                else if (Directory.Exists(to)) Directory.Move(to, from);
            }
            catch
            {
                // Остава в новата папка – по-добре там, отколкото изгубено; съобщението сочи и двете места.
            }
        }
    }

    private static void TryDeleteEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories).Any(File.Exists))
                Directory.Delete(dir, true);
        }
        catch
        {
            // празна папка – без значение
        }
    }
}
