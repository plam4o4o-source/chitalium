using System.IO.Compression;
using System.Text.Json;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chitalium.Services;

public static class BackupReasons
{
    public const string Manual = "manual";
    public const string Auto = "auto";
    public const string PreUpdate = "pre-update";
    public const string PreMigration = "pre-migration";
    public const string PreRestore = "pre-restore";

    public static string Text(string reason) => reason switch
    {
        Manual => "Ръчно",
        Auto => "Автоматично",
        PreUpdate => "Преди обновяване",
        PreMigration => "Преди миграция на базата",
        PreRestore => "Преди възстановяване",
        _ => reason
    };
}

public class BackupManifest
{
    public DateTime CreatedAt { get; set; }
    public string Reason { get; set; } = BackupReasons.Manual;
    public string AppVersion { get; set; } = "";
    public string DatabaseSha256 { get; set; } = "";
    public bool IncludesAttachments { get; set; }
    public int AttachmentCount { get; set; }
}

/// <summary>Резултат от пробно възстановяване: копието е разопаковано и проверено, без да се променят текущите данни.</summary>
/// <summary>Заявено възстановяване, което се прилага при следващото стартиране.</summary>
public record PendingRestore(string Source, DateTime BackupCreatedAt, string RequestedBy, DateTime RequestedAt, int ProcessId);

public record RestoreOutcome(bool Ok, string Message, PendingRestore Request, bool Keep = false);

public record RestoreTestResult(DateTime TestedAt, string BackupFile, DateTime BackupCreatedAt, bool Ok, int Documents, int Attachments,
    int FilesChecked, IReadOnlyList<string> Problems)
{
    public string Summary => Ok
        ? $"Копието от {BackupCreatedAt:dd.MM.yyyy HH:mm} се възстановява успешно: {Documents} документа, {Attachments} прикачени файла" +
          (FilesChecked > 0 ? $", проверени {FilesChecked} файла." : ".")
        : $"Копието от {BackupCreatedAt:dd.MM.yyyy HH:mm} има проблеми: " + string.Join(" ", Problems.Take(5)) +
          (Problems.Count > 5 ? $" (и още {Problems.Count - 5})" : "");
}

public record BackupInfo(string FilePath, BackupManifest Manifest, long Size)
{
    public string FileName => Path.GetFileName(FilePath);
    public string ReasonText => BackupReasons.Text(Manifest.Reason);
    public string SizeText => Size < 1024 * 1024 ? $"{Size / 1024.0:F0} KB" : $"{Size / 1024.0 / 1024.0:F1} MB";
    public string ContentText => Manifest.IncludesAttachments ? $"База + {Manifest.AttachmentCount} файла" : "Само база данни";
}

/// <summary>Резервни копия на базата данни (и по избор на прикачените файлове) като ZIP архиви с контролна сума.</summary>
public class BackupService(IDbFactory dbFactory, IAppPaths paths, ICurrentUser currentUser, AuditService audit,
    SettingsService settings, IClock clock, AppInfo appInfo, ILogger<BackupService> log)
{
    private const string DbEntry = "chitalium.db";
    private const string ManifestEntry = "manifest.json";
    private const string AttachmentsPrefix = "Attachments/";
    private const string TemplatesPrefix = "Templates/";

    /// <summary>Бланката и собствените шаблони на читалището.</summary>
    private string TemplatesDir => Path.Combine(paths.Root, "Templates");
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Създава резервно копие по заявка на потребителя.</summary>
    public async Task<BackupInfo> CreateAsync(bool includeAttachments)
    {
        // Резервните копия са разрешени и без активен лиценз – данните винаги трябва да могат да се запазят.
        if (currentUser.Role < UserRole.Clerk) throw new AccessDeniedException("Нямате права за създаване на резервни копия.");
        var info = await CreateInternalAsync(BackupReasons.Manual, includeAttachments);
        await audit.LogAsync("Създадено резервно копие", "Backup", null, info.FileName);
        return info;
    }

    /// <summary>Създава копие без проверка на правата – за автоматичните копия и тези преди обновяване/миграция.</summary>
    public async Task<BackupInfo> CreateInternalAsync(string reason, bool includeAttachments, string? targetDir = null)
    {
        await Gate.WaitAsync();
        var tempDb = Path.Combine(Path.GetTempPath(), $"chitalium-backup-{Guid.NewGuid():N}.db");
        string? partial = null;
        try
        {
            if (!File.Exists(dbFactory.DatabaseFile)) throw new FileNotFoundException("Базата данни не е намерена.", dbFactory.DatabaseFile);

            // Копие чрез SQLite Online Backup API – консистентно дори при отворена база.
            await using (var source = new SqliteConnection(dbFactory.ConnectionString))
            await using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tempDb, Pooling = false }.ToString()))
            {
                await source.OpenAsync();
                await dest.OpenAsync();
                source.BackupDatabase(dest);
            }

            var integrity = await CheckIntegrityAsync(tempDb);
            if (integrity != "ok") throw new InvalidDataException("Резервното копие не премина проверката за цялост: " + integrity);

            var now = clock.Now;
            var manifest = new BackupManifest
            {
                CreatedAt = now,
                Reason = reason,
                AppVersion = appInfo.Version,
                DatabaseSha256 = await Hashing.Sha256FileAsync(tempDb),
                IncludesAttachments = includeAttachments
            };

            var dir = targetDir ?? paths.BackupsDir;
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"chitalium-{now:yyyyMMdd-HHmmss}-{reason}.zip");
            for (var i = 2; File.Exists(file); i++)
                file = Path.Combine(dir, $"chitalium-{now:yyyyMMdd-HHmmss}-{reason}-{i}.zip");

            partial = file + ".partial";
            await using (var zipStream = File.Create(partial))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(tempDb, DbEntry, CompressionLevel.Optimal);
                if (includeAttachments && Directory.Exists(paths.AttachmentsDir))
                {
                    foreach (var f in Directory.EnumerateFiles(paths.AttachmentsDir, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(paths.AttachmentsDir, f).Replace('\\', '/');
                        await AddFileAsync(zip, f, AttachmentsPrefix + rel);
                        manifest.AttachmentCount++;
                    }
                }
                if (Directory.Exists(TemplatesDir))
                {
                    // „~$…“ са служебни файлове на Word, докато документът е отворен.
                    foreach (var f in Directory.EnumerateFiles(TemplatesDir, "*.docx", SearchOption.AllDirectories)
                                 .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal)))
                    {
                        try
                        {
                            await AddFileAsync(zip, f, TemplatesPrefix + Path.GetRelativePath(TemplatesDir, f).Replace('\\', '/'));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Зает шаблон не бива да спира копието на базата.
                            log.LogWarning(ex, "Шаблонът {File} е зает и не е включен в копието", f);
                        }
                    }
                }
                var entry = zip.CreateEntry(ManifestEntry);
                await using var es = entry.Open();
                await JsonSerializer.SerializeAsync(es, manifest, new JsonSerializerOptions { WriteIndented = true });
            }
            File.Move(partial, file);
            partial = null;
            log.LogInformation("Създадено резервно копие {File} ({Reason})", file, reason);
            return new BackupInfo(file, manifest, new FileInfo(file).Length);
        }
        finally
        {
            TryDelete(tempDb);
            if (partial is not null) TryDelete(partial);
            Gate.Release();
        }
    }

    /// <summary>Добавя файл в архива, дори когато е отворен в друга програма (Word, преглед на PDF).</summary>
    private static async Task AddFileAsync(ZipArchive zip, string file, string entryName)
    {
        // Файлът се отваря преди създаването на записа: при отказ в архива не остава празен файл.
        await using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        entry.LastWriteTime = File.GetLastWriteTime(file) is { Year: >= 1980 and < 2108 } t ? t : new DateTime(1980, 1, 1);
        await using var dst = entry.Open();
        await src.CopyToAsync(dst);
    }

    /// <summary>
    /// Пази текущото състояние преди възстановяване. Повредена база не може да се архивира по обичайния начин –
    /// тогава файловете ѝ се запазват както са, за да не спре точно възстановяването, което я поправя.
    /// Връща папката със запазената повредена база или null при обикновено копие.
    /// </summary>
    private async Task<string?> KeepCurrentStateAsync()
    {
        if (!File.Exists(dbFactory.DatabaseFile)) return null;
        try
        {
            await CreateInternalAsync(BackupReasons.PreRestore, false);
            return null;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException)
        {
            log.LogWarning(ex, "Текущата база е повредена – файловете ѝ се запазват без обработка");
            SqliteConnection.ClearAllPools();
            var dir = Path.Combine(paths.BackupsDir, $"povredena-baza-{clock.Now:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(dir);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(dbFactory.DatabaseFile + suffix))
                    File.Copy(dbFactory.DatabaseFile + suffix, Path.Combine(dir, Path.GetFileName(dbFactory.DatabaseFile) + suffix), true);
            return dir;
        }
    }

    public List<BackupInfo> List()
    {
        var result = new List<BackupInfo>();
        if (!Directory.Exists(paths.BackupsDir)) return result;
        foreach (var f in Directory.EnumerateFiles(paths.BackupsDir, "*.zip"))
        {
            try
            {
                result.Add(new BackupInfo(f, ReadManifest(f), new FileInfo(f).Length));
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Пропуснат е невалиден архив {File}", f);
            }
        }
        return result.OrderByDescending(b => b.Manifest.CreatedAt).ToList();
    }

    public static BackupManifest ReadManifest(string zipFile)
    {
        using var zip = ZipFile.OpenRead(zipFile);
        var entry = zip.GetEntry(ManifestEntry) ?? throw new InvalidDataException("Файлът не е резервно копие на CHITALIUM.");
        using var s = entry.Open();
        return JsonSerializer.Deserialize<BackupManifest>(s) ?? throw new InvalidDataException("Повреден манифест на копието.");
    }

    public const string PendingRestoreZip = "restore-pending.zip";
    public const string PendingRestoreInfo = "restore-pending.json";

    private string PendingZipPath => Path.Combine(paths.Root, PendingRestoreZip);
    private string PendingInfoPath => Path.Combine(paths.Root, PendingRestoreInfo);

    /// <summary>
    /// Заявява възстановяване при следващото стартиране. Копието се проверява веднага (контролна сума и цялост),
    /// а подмяната става, преди програмата да отвори базата – без фонови задачи (разпознаване на текст,
    /// обновявания), които да пишат в нея по същото време.
    /// </summary>
    public async Task<PendingRestore> ScheduleRestoreAsync(string zipFile)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да възстановява от резервно копие.");
        var tempDb = Path.Combine(Path.GetTempPath(), $"chitalium-check-{Guid.NewGuid():N}.db");
        BackupManifest manifest;
        try
        {
            manifest = await ExtractVerifiedAsync(zipFile, tempDb);
        }
        finally
        {
            TryDelete(tempDb);
        }
        var partial = PendingZipPath + ".partial";
        File.Copy(zipFile, partial, true);
        File.Move(partial, PendingZipPath, true);
        var info = new PendingRestore(Path.GetFileName(zipFile), manifest.CreatedAt, currentUser.Name, DateTime.Now, Environment.ProcessId);
        await File.WriteAllTextAsync(PendingInfoPath, JsonSerializer.Serialize(info));
        await audit.LogAsync("Заявено възстановяване от резервно копие", "Backup", null, $"{info.Source} (от {manifest.CreatedAt:dd.MM.yyyy HH:mm})");
        return info;
    }

    public PendingRestore? ScheduledRestore()
    {
        try
        {
            return File.Exists(PendingInfoPath) && File.Exists(PendingZipPath)
                ? JsonSerializer.Deserialize<PendingRestore>(File.ReadAllText(PendingInfoPath))
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    public void CancelScheduledRestore()
    {
        TryDelete(PendingInfoPath);
        TryDelete(PendingZipPath);
    }

    /// <summary>
    /// Извиква се при стартиране, преди първото отваряне на базата. Изчаква предишния процес да приключи,
    /// пази копие на текущото състояние и възстановява. Връща null, ако няма заявено възстановяване.
    /// </summary>
    public async Task<RestoreOutcome?> ApplyScheduledRestoreAsync(TimeSpan? waitForPrevious = null)
    {
        if (ScheduledRestore() is not { } info) return null;
        try
        {
            if (info.ProcessId != Environment.ProcessId && !WaitForExit(info.ProcessId, waitForPrevious ?? TimeSpan.FromSeconds(60)))
                return new RestoreOutcome(false, "Възстановяването е отложено: предишният прозорец на CHITALIUM още работи. " +
                                                 "Затворете всички прозорци на програмата и я стартирайте отново.", info, Keep: true);
            var damaged = await KeepCurrentStateAsync();
            var skipped = await RestoreInternalAsync(PendingZipPath);
            CancelScheduledRestore();
            return new RestoreOutcome(true, $"Данните са възстановени от копието от {info.BackupCreatedAt:dd.MM.yyyy HH:mm}. " +
                                            (damaged is null
                                                ? "Състоянието отпреди възстановяването е запазено като копие „Преди възстановяване“."
                                                : $"Предишната база беше повредена – файловете ѝ са запазени в „{damaged}“.") +
                                            (skipped.Count == 0 ? "" : "\n\nТези шаблони бяха заети и останаха непроменени: " + string.Join(", ", skipped)), info);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Възстановяването при стартиране е неуспешно");
            CancelScheduledRestore();
            return new RestoreOutcome(false, "Възстановяването е неуспешно и текущите данни не са променени: " + ex.Message, info);
        }
    }

    private static bool WaitForExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            if (!p.ProcessName.Contains("Chitalium", StringComparison.OrdinalIgnoreCase)) return true; // номерът е преизползван
            return p.WaitForExit(timeout);
        }
        catch (ArgumentException)
        {
            return true; // процесът вече е приключил
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>Възстановява базата от копие по заявка на администратор. Преди това пази текущото състояние.</summary>
    public async Task RestoreAsync(string zipFile)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да възстановява от резервно копие.");
        await KeepCurrentStateAsync();
        await RestoreInternalAsync(zipFile);
        await audit.LogAsync("Възстановяване от резервно копие", "Backup", null, Path.GetFileName(zipFile));
    }

    /// <summary>
    /// Настройки, които принадлежат на този компютър, а не на данните: откъде се обновява програмата (и ключът за достъп),
    /// пощата (и паролата) и папката за копие извън компютъра. При възстановяване остават както са – копие от друг
    /// компютър или от неизвестен източник не може да пренасочи обновяванията или пощата.
    /// </summary>
    public static readonly IReadOnlyList<string> LocalSettingPrefixes = ["update.", "mail.", "backup.mirror.", "memberscard."];

    /// <summary>Разопакова базата от копието във временен файл и проверява контролната сума и целостта ѝ.</summary>
    private async Task<BackupManifest> ExtractVerifiedAsync(string zipFile, string tempDb)
    {
        var manifest = ReadManifest(zipFile);
        using (var zip = ZipFile.OpenRead(zipFile))
        {
            var dbEntry = zip.GetEntry(DbEntry) ?? throw new InvalidDataException("В копието липсва базата данни.");
            dbEntry.ExtractToFile(tempDb, true);
        }
        if (!string.Equals(await Hashing.Sha256FileAsync(tempDb), manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контролната сума на копието не съвпада – архивът е повреден или променен.");
        var integrity = await CheckIntegrityAsync(tempDb);
        if (integrity != "ok") throw new InvalidDataException("Базата в копието е повредена: " + integrity);
        return manifest;
    }

    private static string LocalFilter(string column) => string.Join(" OR ", LocalSettingPrefixes.Select((_, i) => $"{column} LIKE $p{i}"));

    private static void AddPrefixes(SqliteCommand cmd)
    {
        for (var i = 0; i < LocalSettingPrefixes.Count; i++) cmd.Parameters.AddWithValue($"$p{i}", LocalSettingPrefixes[i] + "%");
    }

    private static async Task<List<(string Key, string? Value)>> ReadLocalSettingsAsync(string dbFile)
    {
        var list = new List<(string, string?)>();
        if (!File.Exists(dbFile)) return list;
        try
        {
            await ReadInto(list, dbFile);
        }
        catch (SqliteException)
        {
            // нова, празна или повредена база – няма какво да се пренесе
            list.Clear();
        }
        return list;
    }

    private static async Task ReadInto(List<(string, string?)> list, string dbFile)
    {
        await using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await con.OpenAsync();
        await using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT Key, Value FROM Settings WHERE {LocalFilter("Key")}";
        AddPrefixes(cmd);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
    }

    private static async Task WriteLocalSettingsAsync(string dbFile, IReadOnlyList<(string Key, string? Value)> values)
    {
        await using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Pooling = false }.ToString());
        await con.OpenAsync();
        await using (var check = con.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Settings'";
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) == 0) return;
        }
        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync();
        await using (var del = con.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM Settings WHERE {LocalFilter("Key")}";
            AddPrefixes(del);
            await del.ExecuteNonQueryAsync();
        }
        foreach (var (key, value) in values)
        {
            await using var ins = con.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO Settings (Key, Value) VALUES ($k, $v)";
            ins.Parameters.AddWithValue("$k", key);
            ins.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
            await ins.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    /// <summary>Членовете, които са оттеглили съгласието си за електронна карта след създаването на копието.</summary>
    private static async Task<List<long>> ReadWithdrawnConsentsAsync(string dbFile, DateTime since)
    {
        var list = new List<long>();
        if (!File.Exists(dbFile)) return list;
        try
        {
            await using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await con.OpenAsync();
            await using var cmd = con.CreateCommand();
            cmd.CommandText = """
                SELECT DISTINCT EntityId FROM Audit
                WHERE Action = $a AND EntityId IS NOT NULL AND Timestamp >= $t
                  AND EntityId NOT IN (SELECT MemberId FROM MemberAccess)
                """;
            cmd.Parameters.AddWithValue("$a", MemberCardService.WithdrawnAction);
            cmd.Parameters.AddWithValue("$t", since);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(r.GetInt64(0));
        }
        catch (SqliteException)
        {
            // по-стара или повредена база – няма откъде да се разбере
            list.Clear();
        }
        return list;
    }

    private static async Task RemoveConsentsAsync(string dbFile, IReadOnlyList<long> members)
    {
        if (members.Count == 0) return;
        await using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Pooling = false }.ToString());
        await con.OpenAsync();
        await using (var check = con.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'MemberAccess'";
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) == 0) return;
        }
        await using var del = con.CreateCommand();
        del.CommandText = $"DELETE FROM MemberAccess WHERE MemberId IN ({string.Join(",", members)})";
        await del.ExecuteNonQueryAsync();
    }

    private static async Task AskAgainIfLoginWasRequiredAsync(string restoredDb, string currentDb)
    {
        if (await ReadSettingAsync(currentDb, SettingKeys.RequireLogin) is not { } now || !bool.TryParse(now, out var required) || !required) return;
        if (await ReadSettingAsync(restoredDb, SettingKeys.RequireLogin) is not { } then || !bool.TryParse(then, out var wasRequired) || wasRequired) return;
        await using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = restoredDb, Pooling = false }.ToString());
        await con.OpenAsync();
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES ($k, 'True') ON CONFLICT (Key) DO UPDATE SET Value = 'True'";
        cmd.Parameters.AddWithValue("$k", SettingKeys.LoginChoicePending);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ReadSettingAsync(string dbFile, string key)
    {
        if (!File.Exists(dbFile)) return null;
        try
        {
            await using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await con.OpenAsync();
            await using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return await cmd.ExecuteScalarAsync() as string;
        }
        catch (SqliteException)
        {
            return null; // нова, празна или повредена база
        }
    }

    /// <summary>Разархивира файл през временен, така че прекъсване да не остави наполовина записан.</summary>
    private static void ExtractAtomic(ZipArchiveEntry e, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".restoring";
        try
        {
            e.ExtractToFile(temp, true);
            File.Move(temp, target, true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static async Task<bool> SameContentAsync(ZipArchiveEntry e, string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length != e.Length) return false;
        try
        {
            await using var a = e.Open();
            await using var b = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await Hashing.Sha256StreamAsync(a) == await Hashing.Sha256StreamAsync(b);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Проверява копието (контролна сума и цялост) и чак тогава заменя базата данни. Прикачените файлове се
    /// разархивират преди подмяната: ако някой е зает, базата остава непроменена. Връща шаблоните, които са били заети.
    /// </summary>
    public async Task<IReadOnlyList<string>> RestoreInternalAsync(string zipFile)
    {
        await Gate.WaitAsync();
        var tempDb = Path.Combine(Path.GetTempPath(), $"chitalium-restore-{Guid.NewGuid():N}.db");
        try
        {
            var manifest = await ExtractVerifiedAsync(zipFile, tempDb);
            // Местните настройки на този компютър се пренасят във възстановената база още преди подмяната.
            var local = await ReadLocalSettingsAsync(dbFactory.DatabaseFile);
            await WriteLocalSettingsAsync(tempDb, local);
            // Съгласие, оттеглено след копието, не се връща – иначе данните на члена пак биха заминали към сайта.
            await RemoveConsentsAsync(tempDb, await ReadWithdrawnConsentsAsync(dbFactory.DatabaseFile, manifest.CreatedAt));
            // Ако тук входът е с парола, а в копието – без, администраторът се пита отново: защитата не отпада незабелязано.
            await AskAgainIfLoginWasRequiredAsync(tempDb, dbFactory.DatabaseFile);

            if (manifest.IncludesAttachments)
            {
                using var zip = ZipFile.OpenRead(zipFile);
                var root = Path.GetFullPath(paths.AttachmentsDir) + Path.DirectorySeparatorChar;
                foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith(AttachmentsPrefix) && e.Name.Length > 0))
                {
                    var target = Path.GetFullPath(Path.Combine(paths.AttachmentsDir, e.FullName[AttachmentsPrefix.Length..]));
                    if (!target.StartsWith(root, StringComparison.Ordinal)) continue; // защита от „zip slip“
                    if (!await SameContentAsync(e, target)) ExtractAtomic(e, target);
                }
            }

            // Новата база се копира до старата и я заменя с едно преименуване – прекъсване или пълен диск не я повреждат.
            var next = dbFactory.DatabaseFile + ".new";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dbFactory.DatabaseFile)!);
                File.Copy(tempDb, next, true);
                SqliteConnection.ClearAllPools();
                TryDelete(dbFactory.DatabaseFile + "-wal");
                TryDelete(dbFactory.DatabaseFile + "-shm");
                TryDelete(dbFactory.DatabaseFile + "-journal");
                File.Move(next, dbFactory.DatabaseFile, true);
            }
            finally
            {
                TryDelete(next);
            }

            var skipped = new List<string>();
            using (var zip = ZipFile.OpenRead(zipFile))
            {
                var root = Path.GetFullPath(TemplatesDir) + Path.DirectorySeparatorChar;
                foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith(TemplatesPrefix) && e.Name.Length > 0))
                {
                    var target = Path.GetFullPath(Path.Combine(TemplatesDir, e.FullName[TemplatesPrefix.Length..]));
                    if (!target.StartsWith(root, StringComparison.Ordinal)) continue; // защита от „zip slip“
                    if (await SameContentAsync(e, target)) continue;
                    try
                    {
                        ExtractAtomic(e, target);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log.LogWarning(ex, "Шаблонът {File} е зает и не е възстановен", target);
                        skipped.Add(e.Name);
                    }
                }
            }
            log.LogInformation("Базата е възстановена от {File}", zipFile);
            return skipped;
        }
        finally
        {
            TryDelete(tempDb);
            Gate.Release();
        }
    }

    /// <summary>
    /// Пробно възстановяване: разопакова копието във временна папка и проверява контролната сума, целостта на базата,
    /// че базата се чете (брой документи и файлове) и че прикачените файлове са налице и непроменени –
    /// в самото копие (ако ги съдържа) или в папката с файлове. Текущите данни не се променят.
    /// </summary>
    public async Task<RestoreTestResult> TestRestoreAsync(string zipFile, CancellationToken ct = default)
    {
        var problems = new List<string>();
        var tempDb = Path.Combine(Path.GetTempPath(), $"chitalium-restoretest-{Guid.NewGuid():N}.db");
        int documents = 0, attachments = 0, checkedFiles = 0;
        var created = DateTime.MinValue;
        try
        {
            BackupManifest manifest;
            try
            {
                manifest = ReadManifest(zipFile);
                created = manifest.CreatedAt;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException)
            {
                return await SaveAsync(new RestoreTestResult(clock.Now, zipFile, created, false, 0, 0, 0, ["Копието не може да се отвори: " + ex.Message]));
            }

            using (var zip = ZipFile.OpenRead(zipFile))
            {
                var dbEntry = zip.GetEntry(DbEntry);
                if (dbEntry is null)
                    return await SaveAsync(new RestoreTestResult(clock.Now, zipFile, created, false, 0, 0, 0, ["В копието липсва базата данни."]));
                dbEntry.ExtractToFile(tempDb, true);
            }
            if (!string.Equals(await Hashing.Sha256FileAsync(tempDb), manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase))
                problems.Add("Контролната сума на базата не съвпада – архивът е повреден.");
            else if (await CheckIntegrityAsync(tempDb) is var integrity && integrity != "ok")
                problems.Add("Базата в копието е повредена: " + integrity);

            var files = new List<(string Path, string Sha, long Size)>();
            if (problems.Count == 0)
            {
                await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tempDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                await c.OpenAsync(ct);
                await using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM Documents";
                    documents = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
                }
                await using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT StoredPath, Sha256, Size FROM Attachments";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) files.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
                }
                attachments = files.Count;
            }

            if (problems.Count == 0 && files.Count > 0)
            {
                var missing = 0;
                var changed = 0;
                if (manifest.IncludesAttachments)
                {
                    // Файловете от копието – сверени по SHA-256 с базата от същото копие.
                    using var zip = ZipFile.OpenRead(zipFile);
                    foreach (var f in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = zip.GetEntry(AttachmentsPrefix + f.Path.Replace('\\', '/'));
                        if (entry is null)
                        {
                            missing++;
                            continue;
                        }
                        await using var s = entry.Open();
                        if (!string.Equals(await Hashing.Sha256StreamAsync(s), f.Sha, StringComparison.OrdinalIgnoreCase)) changed++;
                        checkedFiles++;
                    }
                    if (missing > 0) problems.Add($"В копието липсват {missing} прикачени файла.");
                    if (changed > 0) problems.Add($"{changed} файла в копието не съвпадат с контролната си сума.");
                }
                else
                {
                    // Копие само на базата: файловете трябва да са в папката с прикачени файлове.
                    foreach (var f in files)
                    {
                        var path = Path.Combine(paths.AttachmentsDir, f.Path.Replace('/', Path.DirectorySeparatorChar));
                        var info = new FileInfo(path);
                        if (!info.Exists) missing++;
                        else if (info.Length != f.Size) changed++;
                        checkedFiles++;
                    }
                    if (missing > 0) problems.Add($"{missing} прикачени файла от копието липсват в папката с файлове – възстановете ги от копие с файловете или от копието извън компютъра.");
                    if (changed > 0) problems.Add($"{changed} прикачени файла в папката са с различен размер от записания.");
                }
            }
            return await SaveAsync(new RestoreTestResult(clock.Now, zipFile, created, problems.Count == 0, documents, attachments, checkedFiles, problems));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(tempDb);
        }
    }

    /// <summary>Последното пробно възстановяване (или null, ако не е правено).</summary>
    public async Task<RestoreTestResult?> LastRestoreTestAsync()
    {
        var json = await settings.GetAsync(SettingKeys.BackupRestoreTest);
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<RestoreTestResult>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Веднъж месечно пробно възстановява най-новото копие. Връща резултата или null, ако още не е време.</summary>
    public async Task<RestoreTestResult?> RunRestoreTestIfDueAsync(int days = 30)
    {
        var last = await LastRestoreTestAsync();
        if (last is not null && last.TestedAt <= clock.Now && clock.Now - last.TestedAt < TimeSpan.FromDays(days)) return null;
        var newest = List().FirstOrDefault();
        if (newest is null) return null;
        return await TestRestoreAsync(newest.FilePath);
    }

    private async Task<RestoreTestResult> SaveAsync(RestoreTestResult r)
    {
        await settings.SetAsync(SettingKeys.BackupRestoreTest, JsonSerializer.Serialize(r));
        if (r.Ok) log.LogInformation("Пробно възстановяване: {Summary}", r.Summary);
        else log.LogWarning("Пробно възстановяване: {Summary}", r.Summary);
        return r;
    }

    /// <summary>Изпълнява PRAGMA integrity_check. Връща "ok" или описание на проблема.</summary>
    public async Task<string> CheckIntegrityAsync(string? databaseFile = null)
    {
        try
        {
            var cs = databaseFile is null
                ? dbFactory.ConnectionString
                : new SqliteConnectionStringBuilder { DataSource = databaseFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            await using var c = new SqliteConnection(cs);
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            var lines = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) lines.Add(r.GetString(0));
            return lines.Count == 1 && lines[0] == "ok" ? "ok" : string.Join("; ", lines);
        }
        catch (SqliteException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Прави автоматично копие, ако от последното е минал зададеният интервал.</summary>
    public async Task<BackupInfo?> RunAutoBackupIfDueAsync()
    {
        if (!await settings.GetBoolAsync(SettingKeys.BackupAuto, true)) return null;
        var interval = Math.Max(1, await settings.GetIntAsync(SettingKeys.BackupIntervalDays, 1));
        var last = await settings.GetDateAsync(SettingKeys.BackupLastAuto);
        if (last is { } l && l <= clock.Now && clock.Now - l < TimeSpan.FromDays(interval)) return null;
        var info = await CreateInternalAsync(BackupReasons.Auto, false);
        await settings.SetAsync(SettingKeys.BackupLastAuto, clock.Now);
        Prune(Math.Max(3, await settings.GetIntAsync(SettingKeys.BackupKeep, 30)));
        return info;
    }

    /// <summary>Изтрива най-старите автоматични копия над зададения брой. Ръчните копия никога не се изтриват автоматично.</summary>
    public int Prune(int keep)
    {
        var removed = 0;
        foreach (var b in List().Where(b => b.Manifest.Reason != BackupReasons.Manual).Skip(keep))
        {
            TryDelete(b.FilePath);
            removed++;
        }
        return removed;
    }

    public async Task DeleteAsync(string file)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да изтрива резервни копия.");
        File.Delete(file);
        await audit.LogAsync("Изтрито резервно копие", "Backup", null, Path.GetFileName(file));
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (IOException)
        {
        }
    }
}

public record DatabaseInitResult(bool Created, bool Migrated, string? BackupFile);

public class DatabaseUpgradeException(string message, bool restored, Exception inner) : Exception(message, inner)
{
    /// <summary>Дали базата е върната към състоянието преди неуспешната миграция.</summary>
    public bool Restored { get; } = restored;
}

/// <summary>
/// Подготвя базата при стартиране: при чакащи миграции (след обновяване на програмата) първо прави
/// резервно копие, изпълнява миграциите, проверява целостта и при проблем възстановява от копието.
/// </summary>
public class DatabaseInitializer(IDbFactory dbFactory, BackupService backups, UserService users, AccessControlService access,
    CaseFileService caseFiles, ILogger<DatabaseInitializer> log)
{
    public async Task<DatabaseInitResult> InitializeAsync()
    {
        var exists = File.Exists(dbFactory.DatabaseFile) && new FileInfo(dbFactory.DatabaseFile).Length > 0;
        BackupInfo? backup = null;
        var migrated = false;

        await using (var db = dbFactory.Create())
        {
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
            if (pending.Count > 0)
            {
                if (exists)
                {
                    backup = await backups.CreateInternalAsync(BackupReasons.PreMigration, false);
                    log.LogInformation("Чакащи миграции: {Migrations}. Копие: {Backup}", string.Join(", ", pending), backup.FilePath);
                }
                try
                {
                    await ApplyMigrationsAsync(db);
                    var integrity = await backups.CheckIntegrityAsync();
                    if (integrity != "ok") throw new InvalidDataException("Проверката за цялост след миграцията е неуспешна: " + integrity);
                    migrated = true;
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Миграцията на базата е неуспешна");
                    var restored = false;
                    if (backup is not null)
                    {
                        await db.DisposeAsync();
                        await backups.RestoreInternalAsync(backup.FilePath);
                        restored = true;
                    }
                    throw new DatabaseUpgradeException(
                        restored
                            ? "Обновяването на базата данни е неуспешно. Данните са възстановени от резервното копие, направено преди обновяването."
                            : "Създаването на базата данни е неуспешно.", restored, ex);
                }
            }
            else if (exists)
            {
                var integrity = await backups.CheckIntegrityAsync();
                if (integrity != "ok") log.LogError("Базата данни не преминава проверката за цялост: {Result}", integrity);
            }
        }

        await users.EnsureDefaultAdminAsync();
        await access.EnsureInitializedAsync();
        await caseFiles.SeedDefaultsAsync();
        return new DatabaseInitResult(!exists, migrated, backup?.FilePath);
    }

    protected virtual Task ApplyMigrationsAsync(ChitaliumDbContext db) => db.Database.MigrateAsync();
}
