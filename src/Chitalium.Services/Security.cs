using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>
/// Съхранение на пароли: PBKDF2-HMAC-SHA256 със случайна сол. Паролите никога не се пазят в явен вид.
/// <para>
/// 600 000 итерации е препоръката на OWASP за PBKDF2 със SHA-256 (210 000 е за SHA-512). Измерено: около 0,15 s на
/// процесор 2,1 GHz. Старите записи (210 000) се приемат и се обновяват при първия успешен вход; по-старите версии
/// на програмата четат броя от самия запис, така че и след обновяването връщането към тях не заключва никого.
/// </para>
/// </summary>
public static class PasswordHasher
{
    public const int Iterations = 600_000;
    /// <summary>Над тази дължина няма смисъл – предпазва от случайно поставен цял документ в полето.</summary>
    public const int MaxLength = 256;

    public static string Hash(string password) => Pbkdf2Hash.Create(password, Iterations);

    public static HashCheck Check(string password, string? stored) =>
        password.Length > MaxLength ? HashCheck.Mismatch : Pbkdf2Hash.Check(password, stored, Iterations);

    public static bool Verify(string password, string stored) => Check(password, stored) is HashCheck.Match or HashCheck.MatchOutdated;

    /// <summary>Най-честите пароли, които покриват изискването за букви и цифри (на латиница и кирилица).</summary>
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "password1", "password12", "password123", "passw0rd", "qwerty12", "qwerty123", "qwertyui1", "abcd1234", "abc12345", "abc123456", "1q2w3e4r",
        "1q2w3e4r5t", "12345678a", "123456789a", "a12345678", "admin123", "admin1234", "administrator1", "welcome1", "welcome123", "iloveyou1",
        "parola12", "parola123", "parola1234", "парола12", "парола123", "парола1234", "админ123", "админ1234", "явор1234", "чит12345", "чит123456",
        "chitalium1", "chitalium123", "chitalishte1", "chitalishte123", "читалище1", "читалище123", "bulgaria1", "bulgaria123", "българия1", "българия123"
    };

    /// <param name="userName">Паролата не бива да съдържа потребителското име.</param>
    public static string? ValidateStrength(string password, string? userName = null)
    {
        if (password.Length < 8) return "Паролата трябва да е поне 8 знака.";
        if (password.Length > MaxLength) return $"Паролата трябва да е най-много {MaxLength} знака.";
        if (!password.Any(char.IsDigit) || !password.Any(char.IsLetter)) return "Паролата трябва да съдържа букви и цифри.";
        if (Common.Contains(password)) return "Тази парола е сред най-често използваните и се отгатва лесно. Изберете друга.";
        if (password.Distinct().Count() < 4) return "Паролата съдържа твърде малко различни знаци.";
        if (userName is { Length: >= 3 } && password.Contains(userName, StringComparison.OrdinalIgnoreCase))
            return "Паролата не трябва да съдържа потребителското име.";
        return null;
    }
}

public static class Hashing
{
    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string Sha256File(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    public static async Task<string> Sha256StreamAsync(Stream s, CancellationToken ct = default) =>
        Convert.ToHexString(await SHA256.HashDataAsync(s, ct));

    public static async Task<string> Sha256FileAsync(string path, CancellationToken ct = default)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct));
    }
}

/// <summary>
/// История на действията. Всеки запис съдържа хеш на предходния, така че
/// изтриване или промяна на запис директно в базата се открива при проверка.
/// </summary>
public class AuditService(IDbFactory dbFactory, ICurrentUser currentUser, IClock clock)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task LogAsync(string action, string? entityType = null, int? entityId = null, string? details = null, string? userName = null)
    {
        await Gate.WaitAsync();
        try
        {
            await using var db = dbFactory.Create();
            var prev = await db.Audit.OrderByDescending(a => a.Id).Select(a => a.Hash).FirstOrDefaultAsync() ?? "";
            var entry = new AuditEntry
            {
                Timestamp = clock.Now,
                UserName = userName ?? currentUser.Name,
                Action = action,
                EntityType = entityType,
                EntityId = entityId,
                Details = details,
                PrevHash = prev
            };
            entry.Hash = ComputeHash(entry);
            db.Audit.Add(entry);
            await db.SaveChangesAsync();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Хешът използва времето без часова зона: SQLite връща датата без вид (Unspecified),
    /// а при записа тя е местна – форматът „O“ би дал различен текст и фалшива „намеса“.
    /// </summary>
    public static string ComputeHash(AuditEntry e) => Hash(e, e.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));

    /// <summary>Хешът на записите отпреди 2.0.1 (време във формат „O“ с местното отместване).</summary>
    private static string LegacyHash(AuditEntry e) =>
        Hash(e, DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Local).ToString("O", CultureInfo.InvariantCulture));

    private static string Hash(AuditEntry e, string time) => Hashing.Sha256Hex(
        $"{e.PrevHash}|{time}|{e.UserName}|{e.Action}|{e.EntityType}|{e.EntityId}|{e.Details}");

    public async Task<List<AuditEntry>> GetAsync(DateTime? from = null, DateTime? to = null, string? text = null, int take = 1000)
    {
        await Background.Switch();
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Историята на действията е достъпна само за администратори.");
        await using var db = dbFactory.Create();
        var q = db.Audit.AsNoTracking().AsQueryable();
        if (from is { } f) q = q.Where(a => a.Timestamp >= f.Date);
        if (to is { } t) q = q.Where(a => a.Timestamp < t.Date.AddDays(1));
        q = q.OrderByDescending(a => a.Id);
        if (string.IsNullOrWhiteSpace(text)) return await q.Take(take).ToListAsync();

        // SQLite не сравнява кирилица без значение на регистъра – филтрира се тук, но в целия журнал, а не само в последните записи.
        var term = text.Trim();
        var list = new List<AuditEntry>();
        await foreach (var a in q.AsAsyncEnumerable())
        {
            if (!$"{a.UserName} {a.Action} {a.Details}".Contains(term, StringComparison.CurrentCultureIgnoreCase)) continue;
            list.Add(a);
            if (list.Count >= take) break;
        }
        return list;
    }

    /// <summary>Цялата история на един запис (напр. документ), най-новите първи.</summary>
    public async Task<List<AuditEntry>> ForEntityAsync(string entityType, int entityId)
    {
        await using var db = dbFactory.Create();
        return await db.Audit.AsNoTracking().Where(a => a.EntityType == entityType && a.EntityId == entityId).OrderByDescending(a => a.Id).ToListAsync();
    }

    /// <summary>Проверява веригата от хешове. Връща идентификатора на първия повреден запис или null.</summary>
    public async Task<int?> VerifyChainAsync()
    {
        await Background.Switch();
        await using var db = dbFactory.Create();
        var prev = "";
        await foreach (var e in db.Audit.AsNoTracking().OrderBy(a => a.Id).AsAsyncEnumerable())
        {
            if (e.PrevHash != prev || (e.Hash != ComputeHash(e) && e.Hash != LegacyHash(e))) return e.Id;
            prev = e.Hash;
        }
        return null;
    }
}

public class UserService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, SettingsService settings, IClock clock)
{
    public const string DefaultAdminName = "admin";
    public const string DefaultAdminPassword = "admin";
    public const int MaxFailedLogins = 5;
    private static readonly TimeSpan BaseLock = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxLock = TimeSpan.FromMinutes(60);
    /// <summary>След толкова време без нов опит броячът на грешките започва отначало.</summary>
    private static readonly TimeSpan ForgetFailures = TimeSpan.FromHours(24);
    private const string WrongLogin = "Грешно потребителско име или парола.";

    /// <summary>Опитите за вход се обработват един по един – паралелни опити не могат да изпреварят брояча.</summary>
    private readonly SemaphoreSlim _loginGate = new(1, 1);

    /// <summary>При първо стартиране създава администратор, който е длъжен да смени паролата си.</summary>
    public async Task EnsureDefaultAdminAsync()
    {
        await using var db = dbFactory.Create();
        if (await db.Users.AnyAsync()) return;
        db.Users.Add(new User
        {
            UserName = DefaultAdminName,
            FullName = "Администратор",
            PasswordHash = await Task.Run(() => PasswordHasher.Hash(DefaultAdminPassword)),
            Role = UserRole.Administrator,
            MustChangePassword = true,
            CreatedAt = clock.Now
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Единственият потребител още е първоначалният „admin“ с неговата парола.</summary>
    public async Task<bool> HasOnlyDefaultAdminAsync()
    {
        await using var db = dbFactory.Create();
        var all = await db.Users.AsNoTracking().Take(2).ToListAsync();
        return all is [{ UserName: DefaultAdminName, MustChangePassword: true, IsActive: true }];
    }

    /// <summary>
    /// Колко време се заключва профилът при <paramref name="failures"/> поредни грешки: 5, 10, 20, 40 и най-много 60 минути.
    /// Винаги има край – никой не остава без достъп завинаги заради чужди опити.
    /// </summary>
    public static TimeSpan? LockFor(int failures)
    {
        if (failures < MaxFailedLogins || failures % MaxFailedLogins != 0) return null;
        var minutes = BaseLock.TotalMinutes * Math.Pow(2, Math.Min(10, failures / MaxFailedLogins - 1));
        return TimeSpan.FromMinutes(Math.Min(MaxLock.TotalMinutes, minutes));
    }

    public async Task<(User? User, string? Error)> LoginAsync(string userName, string password)
    {
        await _loginGate.WaitAsync();
        try
        {
            await using var db = dbFactory.Create();
            var name = userName.Trim().ToLowerInvariant();
            var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == name);
            if (user is null || !user.IsActive)
            {
                // Същата работа както при съществуващ потребител – времето за отговор не издава кои имена съществуват.
                await Task.Run(() => PasswordHasher.Check(password, DummyHash.Value));
                await audit.LogAsync("Неуспешен вход", "User", user?.Id, user is null ? $"Непознат потребител „{MaskUnknown(userName)}“" : "Профилът не е активен", user?.UserName ?? "непознат");
                return (null, WrongLogin);
            }
            if (await VerifyAsync(db, user, password, "Неуспешен вход") is { } error) return (null, error);

            user.LastLoginAt = clock.Now;
            await db.SaveChangesAsync();
            await audit.LogAsync("Вход в системата", "User", user.Id, null, user.UserName);
            return (user, null);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>Отключване след неактивност: паролата на вписания потребител, със същата защита от налучкване.</summary>
    public async Task<string?> UnlockAsync(string password)
    {
        if (currentUser.User is not { } current) return "Няма вписан потребител.";
        await _loginGate.WaitAsync();
        try
        {
            await using var db = dbFactory.Create();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == current.Id);
            if (user is null || !user.IsActive) return "Профилът вече не е активен. Влезте с друг потребител.";
            if (await VerifyAsync(db, user, password, "Неуспешно отключване") is { } error)
                return error == WrongLogin ? "Грешна парола." : error;
            await audit.LogAsync("Отключване на програмата", "User", user.Id, null, user.UserName);
            return null;
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>
    /// Проверява паролата и води брояча на грешките. Връща null при успех или съобщение за потребителя.
    /// След успешна проверка остарелият запис (по-малко итерации) се заменя с нов.
    /// </summary>
    private async Task<string?> VerifyAsync(ChitaliumDbContext db, User user, string password, string failureAction)
    {
        var now = clock.Now;
        // Заключване по-дълго от възможното значи, че часовникът на компютъра е бил сгрешен напред – не се спазва.
        if (user.LockedUntil is { } until && until > now && until <= now + MaxLock)
        {
            await audit.LogAsync(failureAction, "User", user.Id, "Опит при заключен профил", user.UserName);
            return $"Профилът е временно заключен до {until:HH:mm} ч. поради многократни неуспешни опити.";
        }
        if (user.LockedUntil is { } last && last + ForgetFailures < now) user.FailedLogins = 0;

        var check = await Task.Run(() => PasswordHasher.Check(password, user.PasswordHash));
        if (check == HashCheck.Damaged)
        {
            // Не е грешка на потребителя – не се брои и не се заключва.
            await audit.LogAsync(failureAction, "User", user.Id, "Записът на паролата е повреден", user.UserName);
            return "Записът на паролата за този профил е повреден. Администратор трябва да зададе нова парола " +
                   "(или използвайте „Забравена парола“ с кода за възстановяване).";
        }
        if (check == HashCheck.Mismatch)
        {
            user.FailedLogins++;
            if (LockFor(user.FailedLogins) is { } duration) user.LockedUntil = now.Add(duration);
            await db.SaveChangesAsync();
            await audit.LogAsync(failureAction, "User", user.Id, user.LockedUntil > now ? $"Профилът е заключен до {user.LockedUntil:dd.MM.yyyy HH:mm}" : null, user.UserName);
            return WrongLogin;
        }

        user.FailedLogins = 0;
        user.LockedUntil = null;
        if (check == HashCheck.MatchOutdated)
        {
            user.PasswordHash = await Task.Run(() => PasswordHasher.Hash(password));
            await db.SaveChangesAsync();
            await audit.LogAsync("Обновена защита на паролата", "User", user.Id, null, user.UserName);
        }
        else await db.SaveChangesAsync();
        return null;
    }

    private static readonly Lazy<string> DummyHash = new(() => PasswordHasher.Hash(Guid.NewGuid().ToString("N")));

    /// <summary>
    /// В полето за име често по погрешка се въвежда паролата. Затова непознатото име не се записва изцяло в историята.
    /// </summary>
    private static string MaskUnknown(string userName)
    {
        var t = userName.Trim();
        return t.Length == 0 ? "" : $"{t[0]}***, {t.Length} знака";
    }

    /// <summary>
    /// Стартиране без вход – само в изрично избран еднопотребителски режим: влиза първият активен администратор.
    /// Връща null, когато входът е задължителен или няма такъв администратор (тогава се показва прозорецът за вход).
    /// </summary>
    public async Task<User?> AutoLoginAsync()
    {
        // Липсваща или нечетлива настройка значи задължителен вход.
        if (await settings.GetBoolAsync(SettingKeys.RequireLogin, true)) return null;
        await using var db = dbFactory.Create();
        var user = await db.Users.Where(u => u.IsActive && u.Role == UserRole.Administrator).OrderBy(u => u.Id).FirstOrDefaultAsync();
        if (user is null) return null;
        user.LastLoginAt = clock.Now;
        await db.SaveChangesAsync();
        await audit.LogAsync("Вход в системата (без парола)", "User", user.Id, null, user.UserName);
        return user;
    }

    /// <summary>Списък на потребителите (за избор на изпълнител и за управлението им). Записите на паролите не се връщат.</summary>
    public async Task<List<User>> GetAllAsync()
    {
        await using var db = dbFactory.Create();
        var all = await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync();
        foreach (var u in all) u.PasswordHash = "";
        return all;
    }

    public async Task<User> SaveAsync(User user, string? newPassword)
    {
        RequireAdmin();
        user.UserName = user.UserName.Trim().ToLowerInvariant();
        if (user.UserName.Length < 3) throw new ValidationException("Потребителското име трябва да е поне 3 знака.");
        if (string.IsNullOrWhiteSpace(user.FullName)) throw new ValidationException("Въведете име на потребителя.");
        if (!Enum.IsDefined(user.Role)) throw new ValidationException("Изберете роля на потребителя.");

        await using var db = dbFactory.Create();
        if (await db.Users.AnyAsync(u => u.UserName == user.UserName && u.Id != user.Id))
            throw new ValidationException("Вече съществува потребител с това потребителско име.");

        if (user.Id == 0)
        {
            if (string.IsNullOrEmpty(newPassword)) throw new ValidationException("Въведете парола за новия потребител.");
            if (PasswordHasher.ValidateStrength(newPassword, user.UserName) is { } err) throw new ValidationException(err);
            user.PasswordHash = await Task.Run(() => PasswordHasher.Hash(newPassword));
            user.MustChangePassword = true;
            user.CreatedAt = clock.Now;
            db.Users.Add(user);
            await db.SaveChangesAsync();
            await audit.LogAsync("Създаден потребител", "User", user.Id, $"{user.UserName} ({user.Role.Text()})");
            return user;
        }

        var existing = await db.Users.FirstAsync(u => u.Id == user.Id);
        var losingAdmin = existing.Role == UserRole.Administrator && existing.IsActive &&
                          (user.Role != UserRole.Administrator || !user.IsActive);
        if (losingAdmin && !await db.Users.AnyAsync(u => u.Id != user.Id && u.Role == UserRole.Administrator && u.IsActive))
            throw new ValidationException("Трябва да остане поне един активен администратор.");

        existing.UserName = user.UserName;
        existing.FullName = user.FullName.Trim();
        existing.Role = user.Role;
        existing.IsActive = user.IsActive;
        if (!string.IsNullOrEmpty(newPassword))
        {
            if (PasswordHasher.ValidateStrength(newPassword, existing.UserName) is { } err) throw new ValidationException(err);
            existing.PasswordHash = await Task.Run(() => PasswordHasher.Hash(newPassword));
            existing.MustChangePassword = true;
            existing.LockedUntil = null;
            existing.FailedLogins = 0;
        }
        await db.SaveChangesAsync();
        // Промяната на собствения профил важи веднага, а не след следващия вход.
        if (currentUser.User is { } cu && cu.Id == existing.Id)
        {
            cu.UserName = existing.UserName;
            cu.FullName = existing.FullName;
            cu.Role = existing.Role;
        }
        await audit.LogAsync("Променен потребител", "User", existing.Id, $"{existing.UserName} ({existing.Role.Text()})");
        return existing;
    }

    /// <summary>Смяна на собствената парола; администратор може и на друг потребител (със старата парола).</summary>
    public async Task ChangePasswordAsync(int userId, string oldPassword, string newPassword)
    {
        if (currentUser.User is { } caller && caller.Id != userId) RequireAdmin();
        await _loginGate.WaitAsync();
        try
        {
            await using var db = dbFactory.Create();
            var user = await db.Users.FirstAsync(u => u.Id == userId);
            if (oldPassword == newPassword) throw new ValidationException("Новата парола трябва да е различна от текущата.");
            if (PasswordHasher.ValidateStrength(newPassword, user.UserName) is { } err) throw new ValidationException(err);
            // Проверката минава през същия брояч: и тук паролата не може да се налучква неограничено.
            if (await VerifyAsync(db, user, oldPassword, "Неуспешна смяна на парола") is { } error)
                throw new ValidationException(error == WrongLogin ? "Текущата парола е грешна." : error);
            await SetPasswordAsync(db, user, newPassword);
            await audit.LogAsync("Сменена парола", "User", userId, null, user.UserName);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>
    /// Задава парола без проверка на старата. Не проверява права – викащият (<see cref="AccessControlService"/>)
    /// отговаря за това: първо стартиране, включване на входа от вписан администратор или код за възстановяване.
    /// </summary>
    internal async Task<User> ForcePasswordAsync(int userId, string newPassword)
    {
        await using var db = dbFactory.Create();
        var user = await db.Users.FirstAsync(u => u.Id == userId);
        if (PasswordHasher.ValidateStrength(newPassword, user.UserName) is { } err) throw new ValidationException(err);
        await SetPasswordAsync(db, user, newPassword);
        return user;
    }

    private async Task SetPasswordAsync(ChitaliumDbContext db, User user, string newPassword)
    {
        user.PasswordHash = await Task.Run(() => PasswordHasher.Hash(newPassword));
        user.MustChangePassword = false;
        user.FailedLogins = 0;
        user.LockedUntil = null;
        await db.SaveChangesAsync();
        if (currentUser.User is { } cu && cu.Id == user.Id) cu.MustChangePassword = false;
    }

    private void RequireAdmin()
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да управлява потребителите.");
    }
}
