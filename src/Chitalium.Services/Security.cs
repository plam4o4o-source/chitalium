using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>Съхранение на пароли: PBKDF2-HMAC-SHA256 със случайна сол. Паролите никога не се пазят в явен вид.</summary>
public static class PasswordHasher
{
    private const int Iterations = 210_000;
    private const int SaltSize = 16;
    private const int KeySize = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string? ValidateStrength(string password)
    {
        if (password.Length < 8) return "Паролата трябва да е поне 8 знака.";
        if (!password.Any(char.IsDigit) || !password.Any(char.IsLetter)) return "Паролата трябва да съдържа букви и цифри.";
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

public class UserService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
{
    public const string DefaultAdminName = "admin";
    public const string DefaultAdminPassword = "admin";
    private const int MaxFailedLogins = 5;
    private static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5);

    /// <summary>При първо стартиране създава администратор, който е длъжен да смени паролата си.</summary>
    public async Task EnsureDefaultAdminAsync()
    {
        await using var db = dbFactory.Create();
        if (await db.Users.AnyAsync()) return;
        db.Users.Add(new User
        {
            UserName = DefaultAdminName,
            FullName = "Администратор",
            PasswordHash = PasswordHasher.Hash(DefaultAdminPassword),
            Role = UserRole.Administrator,
            MustChangePassword = true,
            CreatedAt = clock.Now
        });
        await db.SaveChangesAsync();
    }

    public async Task<(User? User, string? Error)> LoginAsync(string userName, string password)
    {
        await using var db = dbFactory.Create();
        var name = userName.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == name);
        if (user is null || !user.IsActive)
        {
            await audit.LogAsync("Неуспешен вход", "User", null, $"Потребител: {userName}", userName);
            return (null, "Грешно потребителско име или парола.");
        }
        if (user.LockedUntil is { } until && until > clock.Now)
            return (null, $"Профилът е временно заключен до {until:HH:mm} ч. поради многократни неуспешни опити.");

        if (!PasswordHasher.Verify(password, user.PasswordHash))
        {
            user.FailedLogins++;
            if (user.FailedLogins >= MaxFailedLogins)
            {
                user.LockedUntil = clock.Now.Add(LockDuration);
                user.FailedLogins = 0;
            }
            await db.SaveChangesAsync();
            await audit.LogAsync("Неуспешен вход", "User", user.Id, null, user.UserName);
            return (null, "Грешно потребителско име или парола.");
        }

        user.FailedLogins = 0;
        user.LockedUntil = null;
        user.LastLoginAt = clock.Now;
        await db.SaveChangesAsync();
        await audit.LogAsync("Вход в системата", "User", user.Id, null, user.UserName);
        return (user, null);
    }

    /// <summary>
    /// Стартиране без вход: влиза първият активен администратор. Връща null, ако няма такъв
    /// (тогава се показва прозорецът за вход).
    /// </summary>
    public async Task<User?> AutoLoginAsync()
    {
        await using var db = dbFactory.Create();
        var user = await db.Users.Where(u => u.IsActive && u.Role == UserRole.Administrator).OrderBy(u => u.Id).FirstOrDefaultAsync();
        if (user is null) return null;
        user.LastLoginAt = clock.Now;
        await db.SaveChangesAsync();
        await audit.LogAsync("Вход в системата (без парола)", "User", user.Id, null, user.UserName);
        return user;
    }

    public async Task<List<User>> GetAllAsync()
    {
        await using var db = dbFactory.Create();
        return await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync();
    }

    public async Task<User> SaveAsync(User user, string? newPassword)
    {
        RequireAdmin();
        user.UserName = user.UserName.Trim().ToLowerInvariant();
        if (user.UserName.Length < 3) throw new ValidationException("Потребителското име трябва да е поне 3 знака.");
        if (string.IsNullOrWhiteSpace(user.FullName)) throw new ValidationException("Въведете име на потребителя.");

        await using var db = dbFactory.Create();
        if (await db.Users.AnyAsync(u => u.UserName == user.UserName && u.Id != user.Id))
            throw new ValidationException("Вече съществува потребител с това потребителско име.");

        if (user.Id == 0)
        {
            if (string.IsNullOrEmpty(newPassword)) throw new ValidationException("Въведете парола за новия потребител.");
            if (PasswordHasher.ValidateStrength(newPassword) is { } err) throw new ValidationException(err);
            user.PasswordHash = PasswordHasher.Hash(newPassword);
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
            if (PasswordHasher.ValidateStrength(newPassword) is { } err) throw new ValidationException(err);
            existing.PasswordHash = PasswordHasher.Hash(newPassword);
            existing.MustChangePassword = true;
            existing.LockedUntil = null;
            existing.FailedLogins = 0;
        }
        await db.SaveChangesAsync();
        await audit.LogAsync("Променен потребител", "User", existing.Id, $"{existing.UserName} ({existing.Role.Text()})");
        return existing;
    }

    public async Task ChangePasswordAsync(int userId, string oldPassword, string newPassword)
    {
        await using var db = dbFactory.Create();
        var user = await db.Users.FirstAsync(u => u.Id == userId);
        if (!PasswordHasher.Verify(oldPassword, user.PasswordHash)) throw new ValidationException("Текущата парола е грешна.");
        if (oldPassword == newPassword) throw new ValidationException("Новата парола трябва да е различна от текущата.");
        if (PasswordHasher.ValidateStrength(newPassword) is { } err) throw new ValidationException(err);
        user.PasswordHash = PasswordHasher.Hash(newPassword);
        user.MustChangePassword = false;
        await db.SaveChangesAsync();
        if (currentUser.User is { } cu && cu.Id == userId) cu.MustChangePassword = false;
        await audit.LogAsync("Сменена парола", "User", userId, null, user.UserName);
    }

    private void RequireAdmin()
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да управлява потребителите.");
    }
}
