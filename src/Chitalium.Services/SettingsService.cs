using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

public static class SettingKeys
{
    public const string OrgName = "org.name";
    /// <summary>Помощникът при първо стартиране е преминат (или пропуснат).</summary>
    public const string SetupDone = "setup.done";
    /// <summary>Снимките и сканираните PDF са върнати за разпознаване след включване на OCR (1.7.0).</summary>
    public const string OcrQueued = "search.ocrQueued";
    public const string OrgAddress = "org.address";
    public const string OrgCity = "org.city";
    public const string OrgPhone = "org.phone";
    public const string OrgEmail = "org.email";
    public const string OrgEik = "org.eik";
    public const string OrgHead = "org.head";
    public const string OrgHeadTitle = "org.headTitle";
    public const string Theme = "ui.theme";
    public const string Accent = "ui.accent";
    /// <summary>Мащаб на интерфейса в проценти (100, 115, 130) – „Едър текст“.</summary>
    public const string TextScale = "ui.textScale";
    public const string ReducedMotion = "ui.reducedMotion";
    public const string DuesAmount = "members.duesAmount";
    /// <summary>"True" – вход с потребител и парола; "False" – изрично избран еднопотребителски режим. Липсва само преди първата подготовка.</summary>
    public const string RequireLogin = "security.requireLogin";
    /// <summary>Програмата е работила без парола от преди 2.6.0 и администраторът още не е потвърдил това.</summary>
    public const string LoginChoicePending = "security.loginChoicePending";
    /// <summary>Минути без работа, след които програмата се заключва (0 = изключено).</summary>
    public const string AutoLockMinutes = "security.autoLockMinutes";
    /// <summary>PBKDF2 хеш на кода за възстановяване на достъпа (самият код се показва само веднъж).</summary>
    public const string RecoveryCode = "security.recoveryCode";
    public const string DashboardWidgets = "ui.dashboard.widgets";
    public const string BackupAuto = "backup.auto";
    public const string BackupIntervalDays = "backup.intervalDays";
    public const string BackupKeep = "backup.keep";
    public const string BackupLastAuto = "backup.lastAuto";
    /// <summary>Последното пробно възстановяване (JSON).</summary>
    public const string BackupRestoreTest = "backup.restoreTest";
    /// <summary>Папка за копие извън компютъра (USB, мрежова папка, OneDrive).</summary>
    public const string BackupMirrorDir = "backup.mirror.dir";
    public const string BackupMirrorKeep = "backup.mirror.keep";
    public const string BackupMirrorLast = "backup.mirror.last";
    public const string BackupMirrorError = "backup.mirror.error";
    /// <summary>Паролата за криптиране на копието извън компютъра – само защитена с Windows DPAPI.</summary>
    public const string BackupMirrorPassword = "backup.mirror.password";
    public const string BackupMirrorSalt = "backup.mirror.salt";
    /// <summary>Паролата е сменена и файловете на носителя още не са криптирани наново.</summary>
    public const string BackupMirrorRekey = "backup.mirror.rekey";
    public const string UpdateOwner = "update.owner";
    public const string UpdateRepo = "update.repo";
    public const string UpdateChannel = "update.channel";
    public const string UpdateAutoCheck = "update.autoCheck";
    public const string UpdateIntervalHours = "update.intervalHours";
    public const string UpdateAutoDownload = "update.autoDownload";
    public const string UpdateAutoInstall = "update.autoInstall";
    public const string UpdateLastCheck = "update.lastCheck";
    public const string UpdateLastAvailable = "update.lastAvailable";
    public const string UpdateToken = "update.token";
    public const string UpdatePendingVersion = "update.pendingVersion";
    public const string UpdatePendingFrom = "update.pendingFrom";
    public const string UpdatePendingBackup = "update.pendingBackup";
}

/// <summary>
/// Настройките се пазят в базата данни и се запазват при обновяване на програмата.
/// <para>
/// Правата се проверяват тук, а не само в интерфейса: настройките, от които зависят сигурността, данните на
/// читалището, архивите, пощата и източникът на обновявания, се променят само от администратор. Когато няма вписан
/// потребител, пише самата програма (подготовка при стартиране, първо стартиране, код за възстановяване).
/// </para>
/// </summary>
public class SettingsService(IDbFactory dbFactory, ICurrentUser currentUser)
{
    private static readonly string[] AdminPrefixes = ["security.", "org.", "mail."];

    private static readonly HashSet<string> AdminKeys =
    [
        SettingKeys.BackupAuto, SettingKeys.BackupIntervalDays, SettingKeys.BackupKeep, SettingKeys.BackupMirrorDir, SettingKeys.BackupMirrorKeep,
        SettingKeys.BackupMirrorPassword, SettingKeys.BackupMirrorSalt,
        SettingKeys.UpdateOwner, SettingKeys.UpdateRepo, SettingKeys.UpdateChannel, SettingKeys.UpdateAutoCheck, SettingKeys.UpdateIntervalHours,
        SettingKeys.UpdateAutoDownload, SettingKeys.UpdateAutoInstall, SettingKeys.UpdateToken,
        MemberCardKeys.Enabled, MemberCardKeys.Url, MemberCardKeys.UploadKey, MemberCardKeys.Activation, MemberCardKeys.Iban,
        MemberCardKeys.Holder, MemberCardKeys.Bank, MemberCardKeys.Reason, MemberCardKeys.Verifiers
    ];

    /// <summary>Настройка, която само администратор може да променя.</summary>
    public static bool RequiresAdmin(string key) =>
        AdminKeys.Contains(key) || AdminPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal));

    public async Task<string?> GetAsync(string key)
    {
        await using var db = dbFactory.Create();
        return (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key))?.Value;
    }

    public async Task<string> GetAsync(string key, string fallback) => await GetAsync(key) is { Length: > 0 } v ? v : fallback;

    public async Task<bool> GetBoolAsync(string key, bool fallback) =>
        bool.TryParse(await GetAsync(key), out var v) ? v : fallback;

    public async Task<int> GetIntAsync(string key, int fallback) =>
        int.TryParse(await GetAsync(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public async Task<DateTime?> GetDateAsync(string key) =>
        DateTime.TryParse(await GetAsync(key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var v) ? v : null;

    public async Task SetAsync(string key, string? value)
    {
        if (currentUser is { User: not null, IsAdmin: false } && RequiresAdmin(key))
            throw new AccessDeniedException("Само администратор може да променя тази настройка.");
        await using var db = dbFactory.Create();
        var s = await db.Settings.FirstOrDefaultAsync(x => x.Key == key);
        if (s is null) db.Settings.Add(new Setting { Key = key, Value = value });
        else s.Value = value;
        await db.SaveChangesAsync();
    }

    public Task SetAsync(string key, bool value) => SetAsync(key, value.ToString());
    public Task SetAsync(string key, int value) => SetAsync(key, value.ToString(CultureInfo.InvariantCulture));
    public Task SetAsync(string key, DateTime value) => SetAsync(key, value.ToString("O", CultureInfo.InvariantCulture));

    public async Task<Dictionary<string, string?>> GetAllAsync(string prefix)
    {
        await using var db = dbFactory.Create();
        return await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(prefix)).ToDictionaryAsync(s => s.Key, s => s.Value);
    }
}

/// <summary>Данни за организацията, използвани в бланките на документите и справките.</summary>
public record OrganizationInfo(string Name, string Address, string City, string Phone, string Email, string Eik, string Head, string HeadTitle)
{
    public static async Task<OrganizationInfo> LoadAsync(SettingsService s)
    {
        var all = await s.GetAllAsync("org.");
        string G(string k, string d = "") => all.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : d;
        return new OrganizationInfo(G(SettingKeys.OrgName, "Народно читалище"), G(SettingKeys.OrgAddress), G(SettingKeys.OrgCity),
            G(SettingKeys.OrgPhone), G(SettingKeys.OrgEmail), G(SettingKeys.OrgEik), G(SettingKeys.OrgHead), G(SettingKeys.OrgHeadTitle, "Председател"));
    }

    public async Task SaveAsync(SettingsService s)
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new ValidationException("Въведете наименованието на читалището.");
        if (Eik.Trim() is { Length: > 0 } eik && !System.Text.RegularExpressions.Regex.IsMatch(eik, @"^\d{9}(\d{4})?$"))
            throw new ValidationException("ЕИК (БУЛСТАТ) трябва да е 9 или 13 цифри.");
        await s.SetAsync(SettingKeys.OrgName, Name.Trim());
        await s.SetAsync(SettingKeys.OrgAddress, Address.Trim());
        await s.SetAsync(SettingKeys.OrgCity, City.Trim());
        await s.SetAsync(SettingKeys.OrgPhone, Phone.Trim());
        await s.SetAsync(SettingKeys.OrgEmail, Email.Trim());
        await s.SetAsync(SettingKeys.OrgEik, Eik.Trim());
        await s.SetAsync(SettingKeys.OrgHead, Head.Trim());
        await s.SetAsync(SettingKeys.OrgHeadTitle, string.IsNullOrWhiteSpace(HeadTitle) ? "Председател" : HeadTitle.Trim());
    }
}
