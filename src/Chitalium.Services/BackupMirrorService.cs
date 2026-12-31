using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chitalium.Services;

public sealed record MirrorStatus(string? Folder, DateTime? LastSuccess, string? LastError, int DaysSinceSuccess, bool Encrypted = false)
{
    public bool Configured => !string.IsNullOrWhiteSpace(Folder);
    /// <summary>Настроено е, но не е синхронизирано повече от седмица (напр. USB паметта не е включвана).</summary>
    public bool Overdue => Configured && DaysSinceSuccess >= 7;
}

/// <param name="OldPassword">Файлове на носителя, които са останали криптирани с предишната парола.</param>
public sealed record MirrorResult(int BackupsCopied, int AttachmentsCopied, int BackupsRemoved, string Folder, int OldPassword = 0);

public sealed record MirrorBackup(string FilePath, bool Encrypted, DateTime? CreatedAt)
{
    public string Text => (CreatedAt is { } d ? d.ToString("dd.MM.yyyy HH:mm") : Path.GetFileName(FilePath)) + (Encrypted ? " (криптирано)" : "");
}

/// <summary>Какво има на носителя: резервните копия (най-новите първи) и броят на прикачените файлове.</summary>
public sealed record MirrorContents(string Folder, IReadOnlyList<MirrorBackup> Backups, int Attachments);

/// <summary>
/// Копие извън компютъра: резервните копия и прикачените файлове се синхронизират в папка на друг носител
/// (USB памет, мрежова папка, OneDrive). Пази данните при повреда на диска, кражба или вирус.
/// <para>
/// Копират се само липсващите файлове. Прикачените файлове не се променят след добавяне (контролна сума SHA-256),
/// затова се копират еднократно – така и автоматичните копия (само база данни) са пълни заедно с огледалото.
/// </para>
/// <para>
/// С парола всичко на носителя е криптирано (<see cref="EncryptedArchive"/>): загубена USB памет не разкрива личните данни.
/// </para>
/// </summary>
public class BackupMirrorService(BackupService backups, SettingsService settings, IAppPaths paths, IClock clock, AuditService audit,
    ISecretProtector protector, ICurrentUser currentUser, IDbFactory dbFactory, ILogger<BackupMirrorService> log)
{
    public const string FolderName = "CHITALIUM-копие";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<MirrorStatus> GetStatusAsync()
    {
        var folder = await settings.GetAsync(SettingKeys.BackupMirrorDir);
        var last = await settings.GetDateAsync(SettingKeys.BackupMirrorLast);
        var error = await settings.GetAsync(SettingKeys.BackupMirrorError);
        var days = last is { } l ? (int)(clock.Now - l).TotalDays : int.MaxValue;
        var encrypted = !string.IsNullOrEmpty(await settings.GetAsync(SettingKeys.BackupMirrorPassword));
        return new MirrorStatus(folder, last, string.IsNullOrWhiteSpace(error) ? null : error, days, encrypted);
    }

    /// <summary>Предупреждение, ако избраната папка е на същия диск като данните.</summary>
    public string? Warning(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var target = Path.GetPathRoot(Path.GetFullPath(folder));
        var data = Path.GetPathRoot(Path.GetFullPath(paths.Root));
        return string.Equals(target, data, StringComparison.OrdinalIgnoreCase) && !folder.StartsWith(@"\\", StringComparison.Ordinal)
               && !folder.Contains("OneDrive", StringComparison.OrdinalIgnoreCase) && !folder.Contains("Google Drive", StringComparison.OrdinalIgnoreCase)
               && !folder.Contains("Dropbox", StringComparison.OrdinalIgnoreCase)
            ? "Папката е на същия диск като данните – тя няма да ги запази при повреда на диска. Изберете USB памет, външен диск, мрежова папка или папка на OneDrive."
            : null;
    }

    public async Task SetFolderAsync(string? folder, int keep)
    {
        if (!string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.GetFullPath(folder.Trim());
            var root = Path.GetFullPath(paths.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if ((folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("Изберете папка извън папката с данни на програмата.");
        }
        await settings.SetAsync(SettingKeys.BackupMirrorDir, string.IsNullOrWhiteSpace(folder) ? null : folder);
        await settings.SetAsync(SettingKeys.BackupMirrorKeep, Math.Clamp(keep, 3, 365));
        await audit.LogAsync(string.IsNullOrWhiteSpace(folder) ? "Изключено копие извън компютъра" : "Настроено копие извън компютъра", "Backup", null, folder);
    }

    /// <summary>
    /// Включва криптирането (или сменя паролата); null – изключва го. Вече копираните файлове не се изтриват:
    /// при нова парола се криптират наново от оригиналите, а некриптираните се премахват само изрично
    /// (<see cref="RemovePlainAsync"/>).
    /// </summary>
    public async Task SetPasswordAsync(string? password)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да променя паролата за копието извън компютъра.");
        if (password is not null && BackupService.ValidateArchivePassword(password) is { } error) throw new ValidationException(error);
        await Gate.WaitAsync();
        try
        {
            await settings.SetAsync(SettingKeys.BackupMirrorSalt, password is null ? null : Convert.ToBase64String(ArchiveKey.NewSalt()));
            await settings.SetAsync(SettingKeys.BackupMirrorPassword, password is null ? null : protector.Protect(password));
            await settings.SetAsync(SettingKeys.BackupMirrorRekey, password is not null);
        }
        finally
        {
            Gate.Release();
        }
        await audit.LogAsync(password is null ? "Изключено криптиране на копието извън компютъра" : "Зададена парола за копието извън компютъра", "Backup");
    }

    /// <summary>Ключът и паролата за проверка или null, ако криптирането не е включено.</summary>
    private async Task<(ArchiveKey Key, ArchivePassword Password)?> LoadKeyAsync()
    {
        var stored = await settings.GetAsync(SettingKeys.BackupMirrorPassword);
        if (string.IsNullOrEmpty(stored)) return null;
        // Нечетлива парола никога не води до некриптирано копие.
        if (protector.Unprotect(stored) is not { Length: > 0 } password)
            throw new MirrorUnavailableException("Паролата за копието извън компютъра не може да бъде прочетена (сменен е профилът в Windows). Въведете я отново в „Резервни копия“.");
        var salt = Convert.FromBase64String(await settings.GetAsync(SettingKeys.BackupMirrorSalt, ""));
        return (ArchiveKey.Create(password, salt), new ArchivePassword(password));
    }

    /// <summary>
    /// Синхронизира, ако е настроено. Не хвърля грешка, когато носителят не е включен –
    /// записва я, за да бъде показана; връща null, ако не е настроено.
    /// </summary>
    public async Task<MirrorResult?> SyncAsync(CancellationToken ct = default, IProgress<double>? progress = null)
    {
        var folder = await settings.GetAsync(SettingKeys.BackupMirrorDir);
        if (string.IsNullOrWhiteSpace(folder)) return null;
        await Gate.WaitAsync(ct);
        try
        {
            var keep = await settings.GetIntAsync(SettingKeys.BackupMirrorKeep, 10);
            var rekey = await settings.GetBoolAsync(SettingKeys.BackupMirrorRekey, false);
            var crypto = await LoadKeyAsync();
            MirrorResult result;
            try
            {
                var hashes = crypto is not null && rekey ? await AttachmentHashesAsync(ct) : null;
                result = await Task.Run(() => SyncCoreAsync(folder, keep, crypto, hashes, progress, ct), ct);
            }
            finally
            {
                crypto?.Key.Dispose();
                crypto?.Password.Dispose();
            }
            if (rekey) await settings.SetAsync(SettingKeys.BackupMirrorRekey, false);
            await settings.SetAsync(SettingKeys.BackupMirrorLast, clock.Now);
            await settings.SetAsync(SettingKeys.BackupMirrorError, null);
            log.LogInformation("Копие извън компютъра: {Backups} копия, {Files} файла → {Folder}", result.BackupsCopied, result.AttachmentsCopied, result.Folder);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MirrorUnavailableException)
        {
            var message = ex is MirrorUnavailableException ? ex.Message : $"Неуспешно копиране в {folder}: {ErrorMessage.Describe(ex)}";
            await settings.SetAsync(SettingKeys.BackupMirrorError, message);
            log.LogWarning(ex, "Копието извън компютъра не е обновено");
            throw new MirrorUnavailableException(message);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> AttachmentHashesAsync(CancellationToken ct)
    {
        await using var db = dbFactory.Create();
        return await db.Attachments.AsNoTracking().Select(a => new { a.StoredPath, a.Sha256 }).ToDictionaryAsync(a => a.StoredPath.Replace('\\', '/'), a => a.Sha256, ct);
    }

    /// <param name="rekeyHashes">При сменена парола: контролните суми на файловете от базата; иначе null.</param>
    private async Task<MirrorResult> SyncCoreAsync(string folder, int keep, (ArchiveKey Key, ArchivePassword Password)? crypto,
        IReadOnlyDictionary<string, string>? rekeyHashes, IProgress<double>? progress, CancellationToken ct)
    {
        // Ако носителят липсва (USB памет не е включена), корен на пътя не съществува – не създаваме папки „на празно“.
        var root = Path.GetPathRoot(folder);
        if (!Directory.Exists(folder) && (root is null || !Directory.Exists(root)))
            throw new MirrorUnavailableException($"Папката за копие не е достъпна: {folder}. Включете USB паметта или проверете мрежата.");

        var target = Path.Combine(folder, FolderName);
        var targetBackups = Path.Combine(target, "Backups");
        var targetFiles = Path.Combine(target, "Attachments");
        Directory.CreateDirectory(targetBackups);
        Directory.CreateDirectory(targetFiles);
        var suffix = crypto is null ? "" : EncryptedArchive.Extension;
        var oldPassword = 0;

        var local = backups.List(); // най-новите първи
        var wanted = local.Where(b => b.Manifest.Reason == BackupReasons.Manual).Concat(local.Where(b => b.Manifest.Reason != BackupReasons.Manual).Take(keep)).ToList();

        var copied = 0;
        var attachments = Directory.Exists(paths.AttachmentsDir)
            ? Directory.EnumerateFiles(paths.AttachmentsDir, "*", SearchOption.AllDirectories).Where(f => !SafeStorage.IsUnfinished(f)).ToList() : [];
        var step = 0;
        void Advance() => progress?.Report((double)++step / (wanted.Count + attachments.Count));
        foreach (var b in wanted)
        {
            ct.ThrowIfCancellationRequested();
            Advance();
            var dest = Path.Combine(targetBackups, b.FileName + suffix);
            if (IsComplete(dest, b.Size, crypto is not null) && !(rekeyHashes is not null && !EncryptedArchive.UsesKey(dest, crypto!.Value.Key))) continue;
            await CopyAsync(b.FilePath, dest, crypto, ct);
            copied++;
        }

        // Старите автоматични копия в огледалото се премахват; ръчните – никога. Решението се взима по копията
        // в самото огледало (най-новите „keep“ остават), а не по локалния списък – иначе при празна или повредена
        // локална папка (нов компютър, вирус) синхронизацията би изтрила и копията на USB паметта.
        var removed = 0;
        var wantedNames = wanted.Select(w => w.FileName + suffix).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mirrorAuto = Directory.EnumerateFiles(targetBackups, "chitalium-*.zip" + suffix)
            .Where(f => !Path.GetFileName(f).Contains("-" + BackupReasons.Manual, StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f)).OrderByDescending(f => DateFromName(f.Name) ?? f.LastWriteTime).ToList();
        foreach (var f in mirrorAuto.Skip(Math.Max(keep, 1)))
        {
            if (wantedNames.Contains(f.Name)) continue;
            f.Delete();
            removed++;
        }

        var files = 0;
        foreach (var f in attachments)
        {
            ct.ThrowIfCancellationRequested();
            Advance();
            var relative = Path.GetRelativePath(paths.AttachmentsDir, f);
            var dest = Path.Combine(targetFiles, relative + suffix);
            // Прикачените файлове не се променят след записа – вече копираният не се презаписва
            // (повреден или шифрован от вирус локален файл не бива да замени здравото копие).
            if (new FileInfo(dest) is { Exists: true, Length: > 0 })
            {
                if (rekeyHashes is null || EncryptedArchive.UsesKey(dest, crypto!.Value.Key)) continue;
                if (!rekeyHashes.TryGetValue(relative.Replace('\\', '/'), out var sha) || !string.Equals(await Hashing.Sha256FileAsync(f, ct), sha, StringComparison.OrdinalIgnoreCase))
                {
                    oldPassword++; // местният файл не е надежден – копието със старата парола остава
                    continue;
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await CopyAsync(f, dest, crypto, ct);
            files++;
        }

        await File.WriteAllTextAsync(Path.Combine(target, "ПРОЧЕТИ.txt"),
            "Копие на данните на CHITALIUM.\r\n\r\n" +
            "Backups – резервни копия на базата данни. Attachments – сканираните и прикачените файлове.\r\n\r\n" +
            "Възстановяване (и на нов компютър): CHITALIUM → Резервни копия → „Възстанови от копие извън компютъра…“ и изберете тази папка.\r\n" +
            (crypto is null ? "" : "\r\nФайловете са криптирани. За възстановяване е нужна паролата, зададена в „Резервни копия“. Без нея данните не могат да бъдат прочетени от никого.\r\n"), ct);
        if (oldPassword > 0) log.LogWarning("{Count} файла на носителя остават с предишната парола", oldPassword);
        return new MirrorResult(copied, files, removed, target, oldPassword);
    }

    private static bool IsComplete(string dest, long plainSize, bool encrypted) =>
        new FileInfo(dest) is { Exists: true } f && f.Length == (encrypted ? EncryptedArchive.EncryptedSize(plainSize) : plainSize);

    /// <summary>Копиране през временен файл и сравнение на съдържанието – повреденото копие не остава.</summary>
    internal static async Task CopyAsync(string source, string dest, (ArchiveKey Key, ArchivePassword Password)? crypto, CancellationToken ct)
    {
        SafeStorage.EnsureSpace(Path.GetDirectoryName(Path.GetFullPath(dest))!, new FileInfo(source).Length, "копието на другия носител");
        if (crypto is { } c)
        {
            await BackupService.EncryptFileAsync(source, dest, c.Key, c.Password, ct);
            return;
        }
        var partial = dest + ".partial";
        try
        {
            await using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            await using (var dst = File.Create(partial))
                await src.CopyToAsync(dst, ct);
            if (await Hashing.Sha256FileAsync(source, ct) != await Hashing.Sha256FileAsync(partial, ct))
                throw new IOException("Копираният файл се различава от оригинала: " + Path.GetFileName(source));
            SafeStorage.Commit(partial, dest, overwrite: true);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    /// <summary>Некриптираните файлове на носителя, които вече имат криптирано копие (останали отпреди включването на паролата).</summary>
    public async Task<IReadOnlyList<string>> FindPlainAsync()
    {
        var folder = await settings.GetAsync(SettingKeys.BackupMirrorDir);
        if (string.IsNullOrWhiteSpace(folder)) return [];
        var target = Path.Combine(folder, FolderName);
        return new[] { "Backups", "Attachments" }.Select(d => Path.Combine(target, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => !f.EndsWith(EncryptedArchive.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(f + EncryptedArchive.Extension)).ToList();
    }

    /// <summary>
    /// Премахва некриптираните файлове от носителя. Всеки се изтрива само ако криптираното му копие се отваря с текущата
    /// парола и съдържанието е същото; останалите се връщат като брой непремахнати.
    /// </summary>
    public async Task<(int Removed, int Kept)> RemovePlainAsync(CancellationToken ct = default)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да премахва копия.");
        var (removed, kept) = (0, 0);
        await Gate.WaitAsync(ct);
        try
        {
            if (await LoadKeyAsync() is not { } crypto) return (0, 0);
            using var key = crypto.Key;
            using var password = crypto.Password;
            foreach (var plain in await FindPlainAsync())
            {
                try
                {
                    using var hash = System.Security.Cryptography.SHA256.Create();
                    await using (var sink = new System.Security.Cryptography.CryptoStream(Stream.Null, hash, System.Security.Cryptography.CryptoStreamMode.Write))
                    await using (var input = File.OpenRead(plain + EncryptedArchive.Extension))
                        await EncryptedArchive.DecryptAsync(input, sink, password, ct);
                    if (Convert.ToHexString(hash.Hash!) != await Hashing.Sha256FileAsync(plain, ct))
                    {
                        kept++;
                        continue;
                    }
                    File.Delete(plain);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArchiveDecryptionException)
                {
                    log.LogWarning(ex, "Некриптираният файл остава: {File}", plain);
                    kept++;
                }
            }
        }
        finally
        {
            Gate.Release();
        }
        await audit.LogAsync("Премахнати некриптирани копия от носителя", "Backup", null, $"{removed} файла");
        return (removed, kept);
    }

    /// <summary>Какво има в избраната папка: самата „CHITALIUM-копие“ или папката/дискът, в който е тя.</summary>
    public static MirrorContents? Inspect(string folder)
    {
        var target = new[] { folder, Path.Combine(folder, FolderName) }.FirstOrDefault(f => Directory.Exists(Path.Combine(f, "Backups")));
        if (target is null) return null;
        var list = Directory.EnumerateFiles(Path.Combine(target, "Backups"))
            .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".zip" + EncryptedArchive.Extension, StringComparison.OrdinalIgnoreCase))
            .Select(f => new MirrorBackup(f, EncryptedArchive.IsEncrypted(f), DateFromName(Path.GetFileName(f))))
            .OrderByDescending(b => b.CreatedAt ?? DateTime.MinValue).ThenByDescending(b => b.Encrypted).ToList();
        var files = Path.Combine(target, "Attachments");
        return new MirrorContents(target, list, Directory.Exists(files) ? Directory.EnumerateFiles(files, "*", SearchOption.AllDirectories).Count(f => !SafeStorage.IsUnfinished(f)) : 0);
    }

    private static DateTime? DateFromName(string name) =>
        name.Length >= 25 && DateTime.TryParseExact(name.Substring(10, 15), "yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    /// <summary>
    /// Възстановяване от носителя, напр. на нов компютър: първо се връщат липсващите прикачени файлове (съществуващите
    /// никога не се презаписват), после се заявява възстановяване на базата при следващото стартиране.
    /// Прекъсването по средата не променя текущите данни. Връща броя на върнатите файлове.
    /// </summary>
    public async Task<int> RestoreAsync(MirrorContents contents, MirrorBackup backup, string? password, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да възстановява от резервно копие.");
        // Паролата и годността на копието се проверяват преди копирането на файловете, което може да отнеме много минути.
        await backups.ReadManifestAsync(backup.FilePath, password);
        var restored = 0;
        var source = Path.Combine(contents.Folder, "Attachments");
        if (Directory.Exists(source))
        {
            using var key = string.IsNullOrEmpty(password) ? null : new ArchivePassword(password);
            var root = Path.GetFullPath(paths.AttachmentsDir) + Path.DirectorySeparatorChar;
            var missing = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Where(f => !SafeStorage.IsUnfinished(f)).Select(f =>
            {
                var relative = Path.GetRelativePath(source, f);
                var encrypted = relative.EndsWith(EncryptedArchive.Extension, StringComparison.OrdinalIgnoreCase);
                if (encrypted) relative = relative[..^EncryptedArchive.Extension.Length];
                return (File: f, Encrypted: encrypted, Target: Path.GetFullPath(Path.Combine(paths.AttachmentsDir, relative)));
            }).Where(x => x.Target.StartsWith(root, StringComparison.Ordinal) && !File.Exists(x.Target))
              .OrderBy(x => x.Encrypted).DistinctBy(x => x.Target).ToList();
            SafeStorage.EnsureSpace(paths.Root, missing.Sum(x => new FileInfo(x.File).Length), "прикачените файлове");
            for (var i = 0; i < missing.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (file, encrypted, target) = missing[i];
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (!encrypted) await CopyAsync(file, target, null, ct);
                else await BackupService.DecryptFileAsync(file, target, key ?? throw new ArchiveDecryptionException("Прикачените файлове са криптирани. Въведете паролата."), ct);
                restored++;
                progress?.Report((double)restored / missing.Count);
            }
        }
        await backups.ScheduleRestoreAsync(backup.FilePath, password);
        return restored;
    }
}

public class MirrorUnavailableException(string message) : Exception(message);
