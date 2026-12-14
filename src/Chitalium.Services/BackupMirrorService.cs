using Chitalium.Core;
using Microsoft.Extensions.Logging;

namespace Chitalium.Services;

public sealed record MirrorStatus(string? Folder, DateTime? LastSuccess, string? LastError, int DaysSinceSuccess)
{
    public bool Configured => !string.IsNullOrWhiteSpace(Folder);
    /// <summary>Настроено е, но не е синхронизирано повече от седмица (напр. USB паметта не е включвана).</summary>
    public bool Overdue => Configured && DaysSinceSuccess >= 7;
}

public sealed record MirrorResult(int BackupsCopied, int AttachmentsCopied, int BackupsRemoved, string Folder);

/// <summary>
/// Копие извън компютъра: резервните копия и прикачените файлове се синхронизират в папка на друг носител
/// (USB памет, мрежова папка, OneDrive). Пази данните при повреда на диска, кражба или вирус.
/// <para>
/// Копират се само липсващите файлове. Прикачените файлове не се променят след добавяне (контролна сума SHA-256),
/// затова се копират еднократно – така и автоматичните копия (само база данни) са пълни заедно с огледалото.
/// </para>
/// </summary>
public class BackupMirrorService(BackupService backups, SettingsService settings, IAppPaths paths, IClock clock, AuditService audit,
    ILogger<BackupMirrorService> log)
{
    public const string FolderName = "CHITALIUM-копие";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<MirrorStatus> GetStatusAsync()
    {
        var folder = await settings.GetAsync(SettingKeys.BackupMirrorDir);
        var last = await settings.GetDateAsync(SettingKeys.BackupMirrorLast);
        var error = await settings.GetAsync(SettingKeys.BackupMirrorError);
        var days = last is { } l ? (int)(clock.Now - l).TotalDays : int.MaxValue;
        return new MirrorStatus(folder, last, string.IsNullOrWhiteSpace(error) ? null : error, days);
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
    /// Синхронизира, ако е настроено. Не хвърля грешка, когато носителят не е включен –
    /// записва я, за да бъде показана; връща null, ако не е настроено.
    /// </summary>
    public async Task<MirrorResult?> SyncAsync(CancellationToken ct = default)
    {
        var folder = await settings.GetAsync(SettingKeys.BackupMirrorDir);
        if (string.IsNullOrWhiteSpace(folder)) return null;
        await Gate.WaitAsync(ct);
        try
        {
            var result = await Task.Run(() => SyncCore(folder, ct), ct);
            await settings.SetAsync(SettingKeys.BackupMirrorLast, clock.Now);
            await settings.SetAsync(SettingKeys.BackupMirrorError, null);
            log.LogInformation("Копие извън компютъра: {Backups} копия, {Files} файла → {Folder}", result.BackupsCopied, result.AttachmentsCopied, result.Folder);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MirrorUnavailableException)
        {
            var message = ex is MirrorUnavailableException ? ex.Message : $"Неуспешно копиране в {folder}: {ex.Message}";
            await settings.SetAsync(SettingKeys.BackupMirrorError, message);
            log.LogWarning(ex, "Копието извън компютъра не е обновено");
            throw new MirrorUnavailableException(message);
        }
        finally
        {
            Gate.Release();
        }
    }

    private MirrorResult SyncCore(string folder, CancellationToken ct)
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

        var keep = settings.GetIntAsync(SettingKeys.BackupMirrorKeep, 10).GetAwaiter().GetResult();
        var local = backups.List(); // най-новите първи
        var wanted = local.Where(b => b.Manifest.Reason == BackupReasons.Manual).Concat(local.Where(b => b.Manifest.Reason != BackupReasons.Manual).Take(keep)).ToList();

        var copied = 0;
        foreach (var b in wanted)
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(targetBackups, b.FileName);
            if (File.Exists(dest) && new FileInfo(dest).Length == b.Size) continue;
            CopyVerified(b.FilePath, dest);
            copied++;
        }

        // Старите автоматични копия в огледалото се премахват; ръчните – никога. Решението се взима по копията
        // в самото огледало (най-новите „keep“ остават), а не по локалния списък – иначе при празна или повредена
        // локална папка (нов компютър, вирус) синхронизацията би изтрила и копията на USB паметта.
        var removed = 0;
        var wantedNames = wanted.Select(w => w.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mirrorAuto = Directory.EnumerateFiles(targetBackups, "chitalium-*.zip")
            .Where(f => !Path.GetFileName(f).Contains("-" + BackupReasons.Manual, StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        foreach (var f in mirrorAuto.Skip(Math.Max(keep, 1)))
        {
            if (wantedNames.Contains(f.Name)) continue;
            f.Delete();
            removed++;
        }

        var files = 0;
        if (Directory.Exists(paths.AttachmentsDir))
        {
            foreach (var f in Directory.EnumerateFiles(paths.AttachmentsDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var dest = Path.Combine(targetFiles, Path.GetRelativePath(paths.AttachmentsDir, f));
                // Прикачените файлове не се променят след записа – вече копираният не се презаписва
                // (повреден или шифрован от вирус локален файл не бива да замени здравото копие).
                if (File.Exists(dest)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                CopyVerified(f, dest);
                files++;
            }
        }

        File.WriteAllText(Path.Combine(target, "ПРОЧЕТИ.txt"),
            "Копие на данните на CHITALIUM.\r\n\r\n" +
            "Backups – резервни копия на базата данни (.zip). Възстановяване: CHITALIUM → Резервни копия → Възстанови от файл.\r\n" +
            "Attachments – сканираните и прикачените файлове. При възстановяване на нов компютър копирайте папката в\r\n" +
            $"{paths.AttachmentsDir} (при затворена програма) или възстановете ръчно създадено копие „с прикачените файлове“.\r\n");
        return new MirrorResult(copied, files, removed, target);
    }

    /// <summary>Копиране през временен файл и сравнение на контролната сума – повреденото копие не остава.</summary>
    private static void CopyVerified(string source, string dest)
    {
        var partial = dest + ".partial";
        File.Copy(source, partial, true);
        if (!Hashing.Sha256File(source).Equals(Hashing.Sha256File(partial), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partial);
            throw new IOException("Копираният файл се различава от оригинала: " + Path.GetFileName(source));
        }
        File.Move(partial, dest, true);
    }
}

public class MirrorUnavailableException(string message) : Exception(message);
