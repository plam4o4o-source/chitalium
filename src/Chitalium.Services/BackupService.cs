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

/// <summary>Заявено възстановяване, което се прилага при следващото стартиране.</summary>
public record PendingRestore(string Source, DateTime BackupCreatedAt, string RequestedBy, DateTime RequestedAt, int ProcessId);

public record RestoreOutcome(bool Ok, string Message, PendingRestore Request, bool Keep = false);

/// <summary>Резултат от пробно възстановяване: копието е разопаковано и проверено, без да се променят текущите данни.</summary>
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
    public async Task<BackupInfo> CreateAsync(bool includeAttachments, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        // Резервните копия са разрешени и без активен лиценз – данните винаги трябва да могат да се запазят.
        if (currentUser.Role < UserRole.Clerk) throw new AccessDeniedException("Нямате права за създаване на резервни копия.");
        var info = await CreateInternalAsync(BackupReasons.Manual, includeAttachments, progress: progress, ct: ct);
        await audit.LogAsync("Създадено резервно копие", "Backup", null, info.FileName);
        return info;
    }

    /// <summary>Създава копие без проверка на правата – за автоматичните копия и тези преди обновяване/миграция.</summary>
    public async Task<BackupInfo> CreateInternalAsync(string reason, bool includeAttachments, string? targetDir = null,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        var tempDb = Path.Combine(Path.GetTempPath(), $"chitalium-backup-{Guid.NewGuid():N}.db");
        string? partial = null;
        try
        {
            if (!File.Exists(dbFactory.DatabaseFile)) throw new FileNotFoundException("Базата данни не е намерена.", dbFactory.DatabaseFile);

            var dbSize = new FileInfo(dbFactory.DatabaseFile).Length + (File.Exists(dbFactory.DatabaseFile + "-wal") ? new FileInfo(dbFactory.DatabaseFile + "-wal").Length : 0);
            var filesSize = includeAttachments ? SafeStorage.SizeOf(paths.AttachmentsDir) : 0;
            SafeStorage.EnsureSpace(Path.GetTempPath(), dbSize, "подготовка на резервно копие");
            SafeStorage.EnsureSpace(targetDir ?? paths.BackupsDir, dbSize + filesSize + SafeStorage.SizeOf(TemplatesDir), "резервно копие");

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
                    long done = 0;
                    foreach (var f in Directory.EnumerateFiles(paths.AttachmentsDir, "*", SearchOption.AllDirectories).Where(f => !SafeStorage.IsUnfinished(f)))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(paths.AttachmentsDir, f).Replace('\\', '/');
                        await AddFileAsync(zip, f, AttachmentsPrefix + rel);
                        manifest.AttachmentCount++;
                        done += new FileInfo(f).Length;
                        progress?.Report(filesSize == 0 ? 0 : Math.Min(0.8, 0.8 * done / filesSize));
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
            // Готовият архив се прочита обратно от диска: копие, което не може да се възстанови, не бива да се брои за копие.
            await VerifyArchiveAsync(partial, manifest, ct);
            SafeStorage.Commit(partial, file, overwrite: false);
            partial = null;
            progress?.Report(1);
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

    /// <summary>Всеки файл в архива се чете без грешка и базата в него е същата като проверената.</summary>
    private static async Task VerifyArchiveAsync(string file, BackupManifest manifest, CancellationToken ct = default)
    {
        using var zip = ZipFile.OpenRead(file);
        if (await ZipIntegrity.FindDamagedAsync(zip, ct) is { } damaged)
            throw new InvalidDataException($"Резервното копие е записано с грешка („{damaged}“). Проверете диска и опитайте отново.");
        await using var db = (zip.GetEntry(DbEntry) ?? throw new InvalidDataException("В копието липсва базата данни.")).Open();
        if (!string.Equals(await Hashing.Sha256StreamAsync(db, ct), manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контролната сума на записаното копие не съвпада. Проверете диска и опитайте отново.");
    }

    /// <summary>Копира избраното копие на друго място; записаното се сравнява с оригинала, преди да получи името си.</summary>
    public async Task ExportAsync(string backupFile, string target, CancellationToken ct = default)
    {
        if (currentUser.Role < UserRole.Clerk) throw new AccessDeniedException("Нямате права за резервни копия.");
        await BackupMirrorService.CopyAsync(backupFile, target, null, ct);
        await audit.LogAsync("Записано резервно копие на друг носител", "Backup", null, Path.GetFileName(target));
    }

    /// <summary>Записва избраното копие на друго място, криптирано с парола. Готовият файл се отваря с паролата за проверка.</summary>
    public async Task ExportEncryptedAsync(string backupFile, string target, string password, CancellationToken ct = default)
    {
        if (currentUser.Role < UserRole.Clerk) throw new AccessDeniedException("Нямате права за резервни копия.");
        if (ValidateArchivePassword(password) is { } error) throw new ValidationException(error);
        SafeStorage.EnsureSpace(Path.GetDirectoryName(Path.GetFullPath(target))!, new FileInfo(backupFile).Length, "криптираното копие");
        using var key = ArchiveKey.Create(password);
        using var check = new ArchivePassword(password);
        await EncryptFileAsync(backupFile, target, key, check, ct);
        await audit.LogAsync("Записано криптирано резервно копие", "Backup", null, Path.GetFileName(target));
    }

    /// <summary>Изгубена парола на архив не може да се смени – затова изискванията са към дължината, а не към странни знаци.</summary>
    public static string? ValidateArchivePassword(string password) =>
        password.Trim().Length < 10 ? "Паролата за архивите трябва да е поне 10 знака. Подходящи са няколко думи, напр. три несвързани."
        : PasswordHasher.ValidateStrength(password);

    /// <summary>Криптира през временен файл и сравнява разкриптираното съдържание с оригинала, преди да го постави на мястото му.</summary>
    internal static async Task EncryptFileAsync(string source, string target, ArchiveKey key, ArchivePassword check, CancellationToken ct)
    {
        var partial = target + ".partial";
        try
        {
            string expected;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                expected = await Hashing.Sha256StreamAsync(input, ct);
                input.Position = 0;
                await using var output = File.Create(partial);
                await EncryptedArchive.EncryptAsync(input, output, key, ct);
            }
            await using (var written = File.OpenRead(partial))
            {
                using var hash = System.Security.Cryptography.SHA256.Create();
                await using (var sink = new System.Security.Cryptography.CryptoStream(Stream.Null, hash, System.Security.Cryptography.CryptoStreamMode.Write))
                    await EncryptedArchive.DecryptAsync(written, sink, check, ct);
                if (Convert.ToHexString(hash.Hash!) != expected) throw new IOException("Криптираният файл се различава от оригинала: " + Path.GetFileName(source));
            }
            SafeStorage.Commit(partial, target, overwrite: true);
        }
        finally
        {
            TryDelete(partial);
        }
    }

    internal static async Task DecryptFileAsync(string source, string target, ArchivePassword password, CancellationToken ct = default)
    {
        var partial = target + ".partial";
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = File.Create(partial))
                await EncryptedArchive.DecryptAsync(input, output, password, ct);
            SafeStorage.Commit(partial, target, overwrite: true);
        }
        finally
        {
            TryDelete(partial);
        }
    }

    /// <summary>
    /// Проверява избрано от потребителя копие (обикновено или криптирано) и връща данните му.
    /// При криптирано копие без вярна парола хвърля <see cref="ArchiveDecryptionException"/>.
    /// </summary>
    public async Task<BackupManifest> ReadManifestAsync(string file, string? password)
    {
        if (!EncryptedArchive.IsEncrypted(file)) return ReadManifest(file);
        var temp = await DecryptToTempAsync(file, password);
        try
        {
            return ReadManifest(temp);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task<string> DecryptToTempAsync(string file, string? password)
    {
        if (string.IsNullOrEmpty(password)) throw new ArchiveDecryptionException("Копието е криптирано. Въведете паролата му.");
        SafeStorage.EnsureSpace(paths.Root, new FileInfo(file).Length, "разкриптиране на копието");
        // В папката с данни, а не в общата временна папка: там така или иначе е и некриптираната база.
        var temp = Path.Combine(paths.Root, $"restore-{Guid.NewGuid():N}.tmp");
        using var key = new ArchivePassword(password);
        await DecryptFileAsync(file, temp, key);
        return temp;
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
            return KeepRawFiles();
        }
    }

    /// <summary>Копира файловете на базата, както са, в отделна папка при копията. Нищо не се изтрива.</summary>
    private string? KeepRawFiles()
    {
        if (!File.Exists(dbFactory.DatabaseFile)) return null;
        SqliteConnection.ClearAllPools();
        SafeStorage.EnsureSpace(paths.BackupsDir, new FileInfo(dbFactory.DatabaseFile).Length, "запазване на повредената база");
        var dir = Path.Combine(paths.BackupsDir, $"povredena-baza-{clock.Now:yyyyMMdd-HHmmss}");
        for (var i = 2; Directory.Exists(dir); i++) dir = Path.Combine(paths.BackupsDir, $"povredena-baza-{clock.Now:yyyyMMdd-HHmmss}-{i}");
        Directory.CreateDirectory(dir);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            if (!File.Exists(dbFactory.DatabaseFile + suffix)) continue;
            var copy = Path.Combine(dir, Path.GetFileName(dbFactory.DatabaseFile) + suffix);
            File.Copy(dbFactory.DatabaseFile + suffix, copy, true);
            SafeStorage.Flush(copy);
        }
        return dir;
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
    public async Task<PendingRestore> ScheduleRestoreAsync(string zipFile, string? password = null)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да възстановява от резервно копие.");
        var name = Path.GetFileName(zipFile);
        if (!EncryptedArchive.IsEncrypted(zipFile)) return await ScheduleAsync(zipFile, name);
        var decrypted = await DecryptToTempAsync(zipFile, password);
        try
        {
            return await ScheduleAsync(decrypted, name);
        }
        finally
        {
            TryDelete(decrypted);
        }
    }

    private async Task<PendingRestore> ScheduleAsync(string zipFile, string name)
    {
        SafeStorage.EnsureSpace(paths.Root, new FileInfo(zipFile).Length, "подготовка на възстановяването");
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
        SafeStorage.Commit(partial, PendingZipPath, overwrite: true);
        var info = new PendingRestore(name, manifest.CreatedAt, currentUser.Name, DateTime.Now, Environment.ProcessId);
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
        if (await FindNewerMigrationAsync(tempDb) is not null)
            throw new InvalidDataException($"Копието е от по-нова версия на CHITALIUM ({manifest.AppVersion}). Обновете програмата и опитайте отново.");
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
            long unpacked;
            using (var zip = ZipFile.OpenRead(zipFile)) unpacked = zip.Entries.Sum(e => e.Length);
            SafeStorage.EnsureSpace(Path.GetTempPath(), new FileInfo(zipFile).Length, "възстановяването");
            SafeStorage.EnsureSpace(paths.Root, unpacked, "възстановяването");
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

            ReplaceDatabase(tempDb);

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

    /// <summary>Новата база се копира до старата и я заменя с едно преименуване – прекъсване или пълен диск не я повреждат.</summary>
    private void ReplaceDatabase(string newDb)
    {
        var next = dbFactory.DatabaseFile + ".new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dbFactory.DatabaseFile)!);
            File.Copy(newDb, next, true);
            SafeStorage.Flush(next);
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                TryDelete(dbFactory.DatabaseFile + suffix);
                // Останал журнал на старата база би бил приложен върху новата и би я повредил.
                if (File.Exists(dbFactory.DatabaseFile + suffix))
                    throw new IOException("Базата данни се използва от друг прозорец на CHITALIUM. Затворете го и опитайте отново.");
            }
            File.Move(next, dbFactory.DatabaseFile, true);
        }
        finally
        {
            TryDelete(next);
        }
    }

    /// <summary>
    /// Промяна в структурата, която тази версия на програмата не познава – базата е от по-нова версия.
    /// </summary>
    public async Task<string?> FindNewerMigrationAsync(string? databaseFile = null)
    {
        await using var known = dbFactory.Create();
        var names = known.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        await using var c = new SqliteConnection(databaseFile is null
            ? dbFactory.ConnectionString
            : new SqliteConnectionStringBuilder { DataSource = databaseFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory'";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 0) return null;
        cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            if (!names.Contains(r.GetString(0))) return r.GetString(0);
        return null;
    }

    /// <summary>Описание на повредата или null. Грешки, които не значат повреда (заета база, няма достъп), се предават нататък.</summary>
    /// <param name="quick">Без сверяване на индексите – многократно по-бързо при голяма база.</param>
    public async Task<string?> FindDamageAsync(bool quick)
    {
        try
        {
            await using var c = new SqliteConnection(dbFactory.ConnectionString);
            await c.OpenAsync();
            var result = await RunCheckAsync(c, quick ? "quick_check" : "integrity_check");
            return result == "ok" ? null : result;
        }
        catch (SqliteException ex) when (SafeStorage.IsDamaged(ex))
        {
            return ex.Message;
        }
    }

    /// <summary>Най-новото локално копие, което се проверява успешно, и колко по-нови са били негодни.</summary>
    public async Task<(BackupInfo? Backup, int Rejected)> FindNewestUsableAsync()
    {
        var rejected = 0;
        foreach (var b in List())
        {
            var temp = Path.Combine(Path.GetTempPath(), $"chitalium-check-{Guid.NewGuid():N}.db");
            try
            {
                await ExtractVerifiedAsync(b.FilePath, temp);
                return (b, rejected);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException and not DiskSpaceException or SqliteException or JsonException)
            {
                log.LogWarning(ex, "Копието {File} не може да се използва", b.FileName);
                rejected++;
            }
            finally
            {
                TryDelete(temp);
            }
        }
        return (null, rejected);
    }

    /// <summary>
    /// При старт с повредена или липсваща база: пази файловете ѝ както са и възстановява от копието.
    /// Връща папката със запазената база (null, ако е липсвала).
    /// </summary>
    public async Task<string?> RecoverFromBackupAsync(string zipFile, string? password = null)
    {
        var decrypted = EncryptedArchive.IsEncrypted(zipFile) ? await DecryptToTempAsync(zipFile, password) : null;
        try
        {
            var kept = KeepRawFiles();
            await RestoreInternalAsync(decrypted ?? zipFile);
            return kept;
        }
        finally
        {
            if (decrypted is not null) TryDelete(decrypted);
        }
    }

    /// <summary>
    /// Повредени са само индексите (данните в таблиците са цели): изграждат се наново върху копие, което заменя базата
    /// само ако премине пълната проверка. Връща папката със запазената повредена база или null, ако поправката не е възможна.
    /// </summary>
    public async Task<string?> TryRepairIndexesAsync()
    {
        if (!File.Exists(dbFactory.DatabaseFile)) return null;
        await Gate.WaitAsync();
        var temp = Path.Combine(Path.GetTempPath(), $"chitalium-repair-{Guid.NewGuid():N}.db");
        try
        {
            SafeStorage.EnsureSpace(Path.GetTempPath(), 2 * new FileInfo(dbFactory.DatabaseFile).Length, "поправка на базата");
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal" })
                if (File.Exists(dbFactory.DatabaseFile + suffix)) File.Copy(dbFactory.DatabaseFile + suffix, temp + suffix, true);
            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false }.ToString()))
            {
                await c.OpenAsync();
                await using var cmd = c.CreateCommand();
                cmd.CommandText = "REINDEX; PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteNonQueryAsync();
            }
            if (await CheckIntegrityAsync(temp) != "ok") return null;
            var kept = KeepRawFiles();
            ReplaceDatabase(temp);
            log.LogWarning("Индексите на базата са изградени наново. Предишните файлове: {Dir}", kept);
            return kept;
        }
        catch (SqliteException ex)
        {
            log.LogWarning(ex, "Базата не може да се поправи с изграждане на индексите");
            return null;
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" }) TryDelete(temp + suffix);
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
            return await RunCheckAsync(c, "integrity_check");
        }
        catch (SqliteException ex)
        {
            return ex.Message;
        }
    }

    private static async Task<string> RunCheckAsync(SqliteConnection c, string pragma)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"PRAGMA {pragma}(20);";
        var lines = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) lines.Add(r.GetString(0));
        return lines.Count == 1 && lines[0] == "ok" ? "ok" : string.Join("; ", lines);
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

    /// <summary>Толкова от копията преди обновяване, миграция и възстановяване се пазят, независимо от броя на автоматичните.</summary>
    public const int KeepSafetyCopies = 10;

    /// <summary>
    /// Изтрива най-старите автоматични копия над зададения брой. Ръчните копия никога не се изтриват автоматично,
    /// а копията преди обновяване и възстановяване се броят отделно – иначе ежедневните биха ги изместили.
    /// </summary>
    public int Prune(int keep)
    {
        var removed = 0;
        var all = List();
        foreach (var b in all.Where(b => b.Manifest.Reason == BackupReasons.Auto).Skip(keep)
                     .Concat(all.Where(b => b.Manifest.Reason is not (BackupReasons.Manual or BackupReasons.Auto)).Skip(KeepSafetyCopies)))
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

/// <summary>Базата е създадена или променена от по-нова версия на програмата – отварянето ѝ би я повредило.</summary>
public class DatabaseTooNewException() : Exception(
    "Данните са от по-нова версия на CHITALIUM от инсталираната. Инсталирайте последната версия – данните не са променени.");

/// <summary>Базата е повредена, празна или липсва, а има резервни копия. Програмата пита какво да се направи.</summary>
public class DatabaseDamagedException(string problem, bool missing) : Exception(problem)
{
    /// <summary>Файлът липсва или е празен – няма какво да се отвори.</summary>
    public bool Missing { get; } = missing;
}

/// <summary>
/// Подготвя базата при стартиране: при чакащи миграции (след обновяване на програмата) първо прави
/// резервно копие, изпълнява миграциите, проверява целостта и при проблем възстановява от копието.
/// </summary>
public class DatabaseInitializer(IDbFactory dbFactory, BackupService backups, UserService users, AccessControlService access,
    CaseFileService caseFiles, ILogger<DatabaseInitializer> log)
{
    /// <param name="acceptDamaged">
    /// Потребителят изрично е избрал да отвори повредената база (или да започне с празна, ако липсва).
    /// </param>
    public async Task<DatabaseInitResult> InitializeAsync(bool acceptDamaged = false)
    {
        var exists = File.Exists(dbFactory.DatabaseFile) && new FileInfo(dbFactory.DatabaseFile).Length > 0;
        if (exists)
        {
            // Бързата проверка е при всяко стартиране; пълната – при всяко резервно копие, миграция и възстановяване.
            if (await backups.FindDamageAsync(quick: true) is { } damage)
            {
                log.LogError("Базата данни не преминава проверката за цялост: {Result}", damage);
                if (!acceptDamaged) throw new DatabaseDamagedException(damage, missing: false);
            }
            if (await backups.FindNewerMigrationAsync() is { } newer)
            {
                log.LogError("Базата е от по-нова версия (миграция {Migration})", newer);
                throw new DatabaseTooNewException();
            }
        }
        else if (!acceptDamaged && backups.List().Count > 0)
        {
            // Празна нова база на мястото на изчезнала би изглеждала като загуба на всички данни.
            throw new DatabaseDamagedException("Файлът на базата данни липсва или е празен, а има резервни копия.", missing: true);
        }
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
                        try
                        {
                            await backups.RestoreInternalAsync(backup.FilePath);
                            restored = true;
                        }
                        catch (Exception restoreError)
                        {
                            log.LogCritical(restoreError, "Връщането на базата след неуспешната миграция също е неуспешно");
                            throw new DatabaseUpgradeException(
                                "Обновяването на базата данни е неуспешно и автоматичното връщане също не успя: " + restoreError.Message +
                                $"\n\nДанните ви са в проверено копие, направено преди обновяването:\n{backup.FilePath}\nНе го изтривайте. Стартирайте програмата отново или потърсете поддръжка.",
                                false, new AggregateException(ex, restoreError));
                        }
                    }
                    throw new DatabaseUpgradeException(
                        restored
                            ? "Обновяването на базата данни е неуспешно. Данните са възстановени от резервното копие, направено преди обновяването."
                            : "Създаването на базата данни е неуспешно.", restored, ex);
                }
            }
        }

        await users.EnsureDefaultAdminAsync();
        await access.EnsureInitializedAsync();
        await caseFiles.SeedDefaultsAsync();
        return new DatabaseInitResult(!exists, migrated, backup?.FilePath);
    }

    protected virtual Task ApplyMigrationsAsync(ChitaliumDbContext db) => db.Database.MigrateAsync();
}
