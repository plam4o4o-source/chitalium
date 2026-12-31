using System.Security.Cryptography;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chitalium.Services;

public enum AccessMode
{
    /// <summary>Вход с потребител и парола (по подразбиране).</summary>
    Password,
    /// <summary>Изрично избран режим без парола – програмата стартира като администратор.</summary>
    SingleUser
}

/// <summary>
/// Как се влиза в програмата: задължителен вход, изрично избран еднопотребителски режим, заключване при
/// неактивност и код за възстановяване при забравена парола.
/// <para>
/// Входът пази данните от човек, който седне на включения компютър. Той не шифрова базата: който има достъп до
/// профила в Windows, може да копира файловете. Затова паролата на Windows остава нужна.
/// </para>
/// </summary>
public class AccessControlService(IDbFactory dbFactory, SettingsService settings, UserService users, AuditService audit,
    ICurrentUser currentUser, ILogger<AccessControlService> log)
{
    public const int DefaultAutoLockMinutes = 15;
    public const int MaxAutoLockMinutes = 240;
    /// <summary>25 знака по 5 бита = 125 бита – не може да се налучка, затова кодът не се заключва.</summary>
    private const int RecoveryLength = 25;

    /// <summary>
    /// Еднократна подготовка при стартиране, след миграциите на базата:
    /// <list type="bullet">
    /// <item>нова инсталация (никой още не е влизал) – входът е задължителен;</item>
    /// <item>програма, която досега е стартирала без парола – продължава така, за да не остане никой без достъп,
    /// но режимът вече е записан изрично и администраторът се пита еднократно дали да включи вход с парола;</item>
    /// <item>вече направен избор – не се променя.</item>
    /// </list>
    /// </summary>
    public async Task EnsureInitializedAsync()
    {
        if (bool.TryParse(await settings.GetAsync(SettingKeys.RequireLogin), out _)) return;
        await using var db = dbFactory.Create();
        var usedBefore = await db.Users.AnyAsync(u => u.LastLoginAt != null);
        if (usedBefore) await settings.SetAsync(SettingKeys.LoginChoicePending, true);
        await settings.SetAsync(SettingKeys.RequireLogin, !usedBefore);
        log.LogInformation("Режим на достъп: {Mode}", usedBefore ? "без парола (запазен от предишна версия, предстои избор)" : "вход с парола (нова инсталация)");
    }

    /// <summary>Липсваща или нечетлива настройка значи задължителен вход.</summary>
    public async Task<AccessMode> GetModeAsync() =>
        await settings.GetBoolAsync(SettingKeys.RequireLogin, true) ? AccessMode.Password : AccessMode.SingleUser;

    /// <summary>
    /// Първо стартиране: входът е задължителен, а единственият потребител още е първоначалният и никога не е влизал.
    /// Тогава вместо познатата парола „admin“ се показва прозорец за задаване на истинска.
    /// </summary>
    public async Task<bool> IsFirstRunAsync()
    {
        if (await GetModeAsync() != AccessMode.Password || !await users.HasOnlyDefaultAdminAsync()) return false;
        await using var db = dbFactory.Create();
        return !await db.Users.AnyAsync(u => u.LastLoginAt != null);
    }

    /// <summary>Задава паролата на администратора при първо стартиране и връща кода за възстановяване.</summary>
    public async Task<string> CompleteFirstRunAsync(string password)
    {
        if (!await IsFirstRunAsync()) throw new AccessDeniedException("Паролата на администратора вече е зададена.");
        await using var db = dbFactory.Create();
        var id = await db.Users.Select(u => u.Id).SingleAsync();
        await users.ForcePasswordAsync(id, password);
        await audit.LogAsync("Зададена парола при първо стартиране", "User", id, null, UserService.DefaultAdminName);
        return await NewRecoveryCodeAsync();
    }

    /// <summary>При първо стартиране потребителят изрично избра работа без парола.</summary>
    public async Task ChooseSingleUserAtFirstRunAsync()
    {
        if (!await IsFirstRunAsync()) throw new AccessDeniedException("Режимът на достъп се променя от „Настройки“.");
        await SetSingleUserAsync("при първо стартиране", UserService.DefaultAdminName);
    }

    /// <summary>
    /// Включва задължителния вход. Паролата се задава сега – така администраторът, който досега е работил без нея,
    /// със сигурност я знае и не се заключва сам. Връща кода за възстановяване.
    /// </summary>
    public async Task<string> EnableLoginAsync(string newPassword)
    {
        RequireAdmin();
        var user = currentUser.User!;
        await users.ForcePasswordAsync(user.Id, newPassword);
        var code = await NewRecoveryCodeAsync();
        await settings.SetAsync(SettingKeys.RequireLogin, true);
        await settings.SetAsync(SettingKeys.LoginChoicePending, null);
        await audit.LogAsync("Включен вход с парола");
        return code;
    }

    public async Task EnableSingleUserAsync()
    {
        RequireAdmin();
        await SetSingleUserAsync(null, null);
    }

    private async Task SetSingleUserAsync(string? details, string? userName)
    {
        await settings.SetAsync(SettingKeys.RequireLogin, false);
        await settings.SetAsync(SettingKeys.LoginChoicePending, null);
        await audit.LogAsync("Избран еднопотребителски режим (без парола)", details: details, userName: userName);
    }

    /// <summary>Програмата е работила без парола от преди и администраторът още не е потвърдил режима.</summary>
    public async Task<bool> IsChoicePendingAsync() =>
        await GetModeAsync() == AccessMode.SingleUser && await settings.GetBoolAsync(SettingKeys.LoginChoicePending, false);

    // ---------------------------------------------------------------- заключване при неактивност

    /// <summary>Минути без работа, след които програмата се заключва; 0 = изключено.</summary>
    public async Task<int> GetAutoLockMinutesAsync() =>
        Math.Clamp(await settings.GetIntAsync(SettingKeys.AutoLockMinutes, DefaultAutoLockMinutes), 0, MaxAutoLockMinutes);

    public async Task SetAutoLockMinutesAsync(int minutes)
    {
        RequireAdmin();
        if (minutes is < 0 or > MaxAutoLockMinutes) throw new ValidationException($"Изберете между 0 и {MaxAutoLockMinutes} минути.");
        await settings.SetAsync(SettingKeys.AutoLockMinutes, minutes);
        await audit.LogAsync("Променено заключване при неактивност", details: minutes == 0 ? "изключено" : $"{minutes} мин.");
    }

    public static bool ShouldLock(AccessMode mode, bool loggedIn, bool alreadyLocked, int minutes, TimeSpan idle) =>
        mode == AccessMode.Password && loggedIn && !alreadyLocked && minutes > 0 && idle >= TimeSpan.FromMinutes(minutes);

    // ---------------------------------------------------------------- код за възстановяване

    public async Task<bool> HasRecoveryCodeAsync() =>
        Pbkdf2Hash.TryParse(await settings.GetAsync(SettingKeys.RecoveryCode), out _, out _, out _);

    /// <summary>Нов код за възстановяване; предишният спира да важи. Показва се само веднъж – пази се само хешът му.</summary>
    public async Task<string> CreateRecoveryCodeAsync()
    {
        RequireAdmin();
        var code = await NewRecoveryCodeAsync();
        await audit.LogAsync("Създаден код за възстановяване на достъпа");
        return code;
    }

    /// <summary>
    /// Забравена парола: с кода за възстановяване се задава нова парола на администратор и заключването му отпада.
    /// Кодът е еднократен – връща се нов.
    /// </summary>
    /// <param name="userName">Предпочитан администратор (от полето за вход); иначе – първият активен.</param>
    public async Task<(string UserName, string NewCode)> ResetPasswordAsync(string code, string newPassword, string? userName = null)
    {
        var stored = await settings.GetAsync(SettingKeys.RecoveryCode);
        var normalized = NormalizeRecoveryCode(code);
        var ok = normalized.Length == RecoveryLength
                 && await Task.Run(() => PasswordHasher.Check(normalized, stored)) is HashCheck.Match or HashCheck.MatchOutdated;
        if (!ok)
        {
            await audit.LogAsync("Неуспешно възстановяване на достъпа", "User", null, "Грешен код за възстановяване", "непознат");
            throw new ValidationException("Кодът за възстановяване е грешен.");
        }
        await using var db = dbFactory.Create();
        var name = (userName ?? "").Trim().ToLowerInvariant();
        var admins = await db.Users.AsNoTracking().Where(u => u.IsActive && u.Role == UserRole.Administrator).OrderBy(u => u.Id).ToListAsync();
        var admin = admins.FirstOrDefault(u => u.UserName == name) ?? admins.FirstOrDefault()
            ?? throw new ValidationException("Няма активен администратор.");
        await users.ForcePasswordAsync(admin.Id, newPassword);
        await audit.LogAsync("Сменена парола с код за възстановяване", "User", admin.Id, null, admin.UserName);
        return (admin.UserName, await NewRecoveryCodeAsync());
    }

    private async Task<string> NewRecoveryCodeAsync()
    {
        var chars = new char[RecoveryLength];
        for (var i = 0; i < chars.Length; i++) chars[i] = MemberCardCrypto.VerifierAlphabet[RandomNumberGenerator.GetInt32(MemberCardCrypto.VerifierAlphabet.Length)];
        var code = new string(chars);
        await settings.SetAsync(SettingKeys.RecoveryCode, await Task.Run(() => PasswordHasher.Hash(code)));
        return string.Join("-", Enumerable.Range(0, RecoveryLength / 5).Select(i => code.Substring(i * 5, 5)));
    }

    /// <summary>Кодът се преписва от хартия: приемат се малки букви, интервали, кирилица със същия вид и О/0, I/1.</summary>
    public static string NormalizeRecoveryCode(string? code)
    {
        var result = new System.Text.StringBuilder();
        foreach (var ch in (code ?? "").ToUpperInvariant())
        {
            var c = ch switch
            {
                'А' => 'A', 'В' => 'B', 'С' => 'C', 'Е' => 'E', 'Н' => 'H', 'К' => 'K', 'М' => 'M', 'Р' => 'P', 'Т' => 'T', 'Х' => 'X',
                'О' or 'O' => '0', 'І' or 'I' or 'L' => '1',
                _ => ch
            };
            if (MemberCardCrypto.VerifierAlphabet.Contains(c)) result.Append(c);
        }
        return result.ToString();
    }

    private void RequireAdmin()
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да променя начина на вход.");
    }
}
