using System.Diagnostics;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Tests;

public class PasswordHashTests
{
    private const string Password = "Планина-77";
    private static readonly string Salt = Convert.ToBase64String(new byte[16]);
    private static readonly string Key = Convert.ToBase64String(new byte[32]);

    /// <summary>Запис от версия 2.5.1 и по-стара (210 000 итерации), създаден със същата функция.</summary>
    internal static string LegacyHash(string password) => Pbkdf2Hash.Create(password, 210_000);

    [Fact]
    public void NewHash_UsesCurrentIterations_AndMatches()
    {
        var h = PasswordHasher.Hash(Password);
        Assert.StartsWith("pbkdf2-sha256$600000$", h);
        Assert.Equal(HashCheck.Match, PasswordHasher.Check(Password, h));
        Assert.Equal(HashCheck.Mismatch, PasswordHasher.Check("планина-77", h));
        Assert.Equal(HashCheck.Mismatch, PasswordHasher.Check("", h));
    }

    [Fact]
    public void OldHash_StillMatches_AndIsReportedAsOutdated()
    {
        var h = LegacyHash(Password);
        Assert.Equal(HashCheck.MatchOutdated, PasswordHasher.Check(Password, h));
        Assert.Equal(HashCheck.Mismatch, PasswordHasher.Check("друга-1234", h));
        Assert.True(PasswordHasher.Verify(Password, h));
    }

    /// <summary>
    /// Регресия: до 2.5.1 празният ключ „съвпадаше“ с всяка парола, 0 итерации хвърляше изключение,
    /// а огромен брой итерации блокираше програмата за минути.
    /// </summary>
    [Fact]
    public void DamagedHashes_AreRejectedQuickly_ForAnyPassword()
    {
        var damaged = new[]
        {
            null, "", "garbage", "$$$", "a$b$c$d",
            $"pbkdf2-sha256$210000${Salt}$",                     // празен ключ
            $"pbkdf2-sha256$210000$${Key}",                      // празна сол
            $"pbkdf2-sha256$210000${Salt}$AA==",                 // ключ от 1 байт
            $"pbkdf2-sha256$210000$AA==${Key}",                  // сол от 1 байт
            $"pbkdf2-sha256$0${Salt}${Key}",
            $"pbkdf2-sha256$-210000${Salt}${Key}",
            $"pbkdf2-sha256$1000${Salt}${Key}",                  // под допустимото
            $"pbkdf2-sha256$2147483647${Salt}${Key}",            // часове работа
            $"pbkdf2-sha256$99999999999999${Salt}${Key}",
            $"pbkdf2-sha256$ 210000${Salt}${Key}",
            $"pbkdf2-sha256$210000${Salt}$не-е-base64",
            $"pbkdf2-sha256$210000${Salt}${Convert.ToBase64String(new byte[1024])}",
            $"pbkdf2-sha512$210000${Salt}${Key}",                // непозната схема
            $"pbkdf2-sha256$210000${Salt}${Key}$още"
        };
        var watch = Stopwatch.StartNew();
        foreach (var h in damaged)
        {
            Assert.Equal(HashCheck.Damaged, PasswordHasher.Check(Password, h));
            Assert.Equal(HashCheck.Damaged, PasswordHasher.Check("", h));
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Повредените записи отнеха {watch.Elapsed}");
        Assert.False(MemberCardCrypto.VerifyPin("482915", $"pbkdf2-sha256$600000${Salt}$"));
    }

    [Fact]
    public void Create_RefusesUnsafeParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Pbkdf2Hash.Create(Password, 1000));
        Assert.Throws<ArgumentOutOfRangeException>(() => Pbkdf2Hash.Create(Password, int.MaxValue));
    }

    [Theory]
    [InlineData("кратка1", false)]
    [InlineData("самобукви", false)]
    [InlineData("1234567890", false)]
    [InlineData("Parola123", false)]
    [InlineData("парола123", false)]
    [InlineData("aaaaaaa1", false)]
    [InlineData("Maria2026!", false)] // съдържа потребителското име
    [InlineData("Планина-77", true)]
    public void PasswordRules(string password, bool ok) => Assert.Equal(ok, PasswordHasher.ValidateStrength(password, "maria") is null);

    [Fact]
    public void TooLongPassword_IsRefused()
    {
        var huge = new string('a', 10_000) + "1b2";
        Assert.NotNull(PasswordHasher.ValidateStrength(huge));
        Assert.Equal(HashCheck.Mismatch, PasswordHasher.Check(huge, PasswordHasher.Hash(Password)));
    }
}

public class LoginProtectionTests
{
    private const string Password = "Планина-77";

    private static async Task<User> AdminAsync(TestEnvironment env)
    {
        await using var db = env.Get<IDbFactory>().Create();
        return await db.Users.AsNoTracking().FirstAsync(u => u.UserName == "admin");
    }

    private static async Task SetHashAsync(TestEnvironment env, string hash)
    {
        await using var db = env.Get<IDbFactory>().Create();
        (await db.Users.FirstAsync(u => u.UserName == "admin")).PasswordHash = hash;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task OutdatedHash_IsUpgradedAfterSuccessfulLogin_Only()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        var old = PasswordHashTests.LegacyHash(Password);
        await SetHashAsync(env, old);

        Assert.Null((await users.LoginAsync("admin", "грешна-парола1")).User);
        Assert.Equal(old, (await AdminAsync(env)).PasswordHash);

        Assert.NotNull((await users.LoginAsync("admin", Password)).User);
        var upgraded = (await AdminAsync(env)).PasswordHash;
        Assert.StartsWith("pbkdf2-sha256$600000$", upgraded);
        Assert.NotNull((await users.LoginAsync("admin", Password)).User);
        Assert.Equal(upgraded, (await AdminAsync(env)).PasswordHash); // втори вход не го сменя отново
    }

    [Fact]
    public async Task DamagedHash_DeniesLogin_WithoutLockingTheAccount()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        await SetHashAsync(env, $"pbkdf2-sha256$210000${Convert.ToBase64String(new byte[16])}$");
        for (var i = 0; i < 7; i++)
        {
            var (user, error) = await users.LoginAsync("admin", "каквато и да е 1");
            Assert.Null(user);
            Assert.Contains("повреден", error);
        }
        var admin = await AdminAsync(env);
        Assert.Equal(0, admin.FailedLogins);
        Assert.Null(admin.LockedUntil);
    }

    [Fact]
    public async Task Lockout_GrowsButNeverExceedsAnHour()
    {
        Assert.Null(UserService.LockFor(4));
        Assert.Equal(5, UserService.LockFor(5)!.Value.TotalMinutes);
        Assert.Null(UserService.LockFor(6));
        Assert.Equal(10, UserService.LockFor(10)!.Value.TotalMinutes);
        Assert.Equal(20, UserService.LockFor(15)!.Value.TotalMinutes);
        Assert.Equal(60, UserService.LockFor(25)!.Value.TotalMinutes);
        Assert.Equal(60, UserService.LockFor(5_000_000)!.Value.TotalMinutes);

        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        for (var i = 0; i < 5; i++) await users.LoginAsync("admin", "грешна");
        env.Clock.Now = env.Clock.Now.AddMinutes(5).AddSeconds(1);
        for (var i = 0; i < 5; i++) await users.LoginAsync("admin", "грешна");
        env.Clock.Now = env.Clock.Now.AddMinutes(6); // второто заключване е 10 минути
        Assert.Contains("заключен", (await users.LoginAsync("admin", "admin")).Error);
        env.Clock.Now = env.Clock.Now.AddMinutes(5);
        Assert.NotNull((await users.LoginAsync("admin", "admin")).User);
        Assert.Equal(0, (await AdminAsync(env)).FailedLogins);
    }

    [Fact]
    public async Task OldFailures_AreForgottenAfterADay()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        for (var i = 0; i < 5; i++) await users.LoginAsync("admin", "грешна");
        env.Clock.Now = env.Clock.Now.AddHours(25);
        await users.LoginAsync("admin", "грешна");
        Assert.Equal(1, (await AdminAsync(env)).FailedLogins);
    }

    /// <summary>Часовникът е бил сгрешен напред, профилът е заключен „до 2031 г.“ – не бива да остане без достъп.</summary>
    [Fact]
    public async Task LockFromWrongClock_DoesNotBlockForever()
    {
        using var env = new TestEnvironment();
        await using (var db = env.Get<IDbFactory>().Create())
        {
            (await db.Users.FirstAsync()).LockedUntil = env.Clock.Now.AddYears(5);
            await db.SaveChangesAsync();
        }
        Assert.NotNull((await env.Get<UserService>().LoginAsync("admin", "admin")).User);
    }

    [Fact]
    public async Task ParallelAttempts_AreAllCounted()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => users.LoginAsync("admin", "грешна")));
        Assert.NotNull((await AdminAsync(env)).LockedUntil);
    }

    [Fact]
    public async Task PasswordTypedAsUserName_IsNotWrittenToTheAudit()
    {
        using var env = new TestEnvironment();
        await env.Get<UserService>().LoginAsync("МоятаТайнаПарола9", "x");
        var log = await env.Get<AuditService>().GetAsync();
        Assert.Contains(log, a => a.Action == "Неуспешен вход");
        Assert.DoesNotContain(log, a => $"{a.UserName}{a.Details}".Contains("ТайнаПарола", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ChangePassword_IsLimitedToOwnAccount_AndCountsFailures()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        var clerk = await users.SaveAsync(new User { UserName = "maria", FullName = "Мария", Role = UserRole.Clerk }, Password);

        env.CurrentUser.User = new User { Id = clerk.Id, UserName = "maria", Role = UserRole.Clerk };
        await Assert.ThrowsAsync<AccessDeniedException>(() => users.ChangePasswordAsync(1, "admin", "Чужда-9876"));
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<ValidationException>(() => users.ChangePasswordAsync(clerk.Id, "грешна-1", "Нова-9876x"));
        var ex = await Assert.ThrowsAsync<ValidationException>(() => users.ChangePasswordAsync(clerk.Id, Password, "Нова-9876x"));
        Assert.Contains("заключен", ex.Message);
    }

    [Fact]
    public async Task UserList_DoesNotExposePasswordHashes()
    {
        using var env = new TestEnvironment();
        Assert.All(await env.Get<UserService>().GetAllAsync(), u => Assert.Equal("", u.PasswordHash));
        // Записването на потребител от списъка не изтрива паролата му.
        var admin = (await env.Get<UserService>().GetAllAsync()).Single();
        admin.FullName = "Нова администраторка";
        await env.Get<UserService>().SaveAsync(admin, null);
        Assert.NotNull((await env.Get<UserService>().LoginAsync("admin", "admin")).User);
    }
}

public class AccessModeTests
{
    private const string Password = "Планина-77";

    /// <summary>База като от 2.5.1: програмата е използвана без парола и настройката никога не е записвана.</summary>
    private static async Task MakeLegacyAsync(TestEnvironment env, string? requireLogin)
    {
        await using var db = env.Get<IDbFactory>().Create();
        await db.Settings.Where(s => s.Key.StartsWith("security.")).ExecuteDeleteAsync();
        if (requireLogin is not null) db.Settings.Add(new Setting { Key = SettingKeys.RequireLogin, Value = requireLogin });
        (await db.Users.FirstAsync()).LastLoginAt = env.Clock.Now.AddDays(-1);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task NewInstallation_RequiresPassword_AndKnownPasswordIsReplaced()
    {
        using var env = new TestEnvironment();
        env.CurrentUser.User = null;
        var access = env.Get<AccessControlService>();
        Assert.Equal(AccessMode.Password, await access.GetModeAsync());
        Assert.False(await access.IsChoicePendingAsync());
        Assert.True(await access.IsFirstRunAsync());
        Assert.Null(await env.Get<UserService>().AutoLoginAsync());

        await Assert.ThrowsAsync<ValidationException>(() => access.CompleteFirstRunAsync("admin"));
        var code = await access.CompleteFirstRunAsync(Password);
        Assert.Matches("^([0-9A-Z]{5}-){4}[0-9A-Z]{5}$", code);
        Assert.False(await access.IsFirstRunAsync());
        var (user, _) = await env.Get<UserService>().LoginAsync("admin", Password);
        Assert.False(user!.MustChangePassword);
        Assert.Null((await env.Get<UserService>().LoginAsync("admin", "admin")).User);

        // Вратичката за първо стартиране се затваря – никой не може да смени паролата или да изключи входа без права.
        await Assert.ThrowsAsync<AccessDeniedException>(() => access.CompleteFirstRunAsync("Друга-12345"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => access.ChooseSingleUserAtFirstRunAsync());
        await Assert.ThrowsAsync<AccessDeniedException>(() => access.EnableSingleUserAsync());
    }

    /// <summary>Прекъснато първо стартиране (базата е създадена, но режимът не е записан) остава със задължителен вход.</summary>
    [Fact]
    public async Task InterruptedFirstStart_StaysProtected()
    {
        using var env = new TestEnvironment();
        await using (var db = env.Get<IDbFactory>().Create())
            await db.Settings.Where(s => s.Key == SettingKeys.RequireLogin).ExecuteDeleteAsync();
        Assert.Null(await env.Get<UserService>().AutoLoginAsync()); // липсваща настройка = задължителен вход
        await env.Get<DatabaseInitializer>().InitializeAsync();
        Assert.Equal(AccessMode.Password, await env.Get<AccessControlService>().GetModeAsync());
    }

    [Fact]
    public async Task SingleUser_CanBeChosenExplicitlyAtFirstRun()
    {
        using var env = new TestEnvironment();
        env.CurrentUser.User = null;
        var access = env.Get<AccessControlService>();
        await access.ChooseSingleUserAtFirstRunAsync();
        Assert.Equal(AccessMode.SingleUser, await access.GetModeAsync());
        Assert.False(await access.IsChoicePendingAsync());
        Assert.NotNull(await env.Get<UserService>().AutoLoginAsync());
    }

    [Fact]
    public async Task ExistingInstallation_KeepsWorkingWithoutPassword_AndIsAskedOnce()
    {
        using var env = new TestEnvironment();
        await MakeLegacyAsync(env, null);
        await env.Get<DatabaseInitializer>().InitializeAsync();

        var access = env.Get<AccessControlService>();
        Assert.Equal(AccessMode.SingleUser, await access.GetModeAsync());
        Assert.True(await access.IsChoicePendingAsync());
        var admin = await env.Get<UserService>().AutoLoginAsync();
        Assert.NotNull(admin); // никой не остава без достъп

        // Включването задава паролата веднага, а не разчита на забравена стара.
        env.CurrentUser.User = admin;
        await access.EnableLoginAsync(Password);
        Assert.False(await access.IsChoicePendingAsync());
        Assert.Null(await env.Get<UserService>().AutoLoginAsync());
        Assert.NotNull((await env.Get<UserService>().LoginAsync("admin", Password)).User);

        await env.Get<DatabaseInitializer>().InitializeAsync(); // следващо стартиране не променя избора
        Assert.Equal(AccessMode.Password, await access.GetModeAsync());
    }

    [Theory]
    [InlineData("True", AccessMode.Password)]
    [InlineData("False", AccessMode.SingleUser)]
    public async Task ExplicitChoiceFromOlderVersion_IsKept(string stored, AccessMode expected)
    {
        using var env = new TestEnvironment();
        await MakeLegacyAsync(env, stored);
        await env.Get<DatabaseInitializer>().InitializeAsync();
        Assert.Equal(expected, await env.Get<AccessControlService>().GetModeAsync());
        Assert.False(await env.Get<AccessControlService>().IsChoicePendingAsync());
    }

    [Fact]
    public async Task RestoringBackupWithoutLogin_AsksAgain()
    {
        using var env = new TestEnvironment();
        var access = env.Get<AccessControlService>();
        env.CurrentUser.User = (await env.Get<UserService>().LoginAsync("admin", "admin")).User;
        await access.EnableSingleUserAsync();
        var backup = await env.Get<BackupService>().CreateAsync(false);
        await access.EnableLoginAsync(Password);

        await env.Get<BackupService>().RestoreAsync(backup.FilePath);
        Assert.Equal(AccessMode.SingleUser, await access.GetModeAsync());
        Assert.True(await access.IsChoicePendingAsync());
    }

    [Fact]
    public async Task RecoveryCode_RestoresAccess_OnceOnly()
    {
        using var env = new TestEnvironment();
        var access = env.Get<AccessControlService>();
        Assert.False(await access.HasRecoveryCodeAsync());
        env.CurrentUser.User = (await env.Get<UserService>().LoginAsync("admin", "admin")).User;
        var code = await access.EnableLoginAsync(Password);
        Assert.True(await access.HasRecoveryCodeAsync());
        env.CurrentUser.User = null;
        for (var i = 0; i < 5; i++) await env.Get<UserService>().LoginAsync("admin", "грешна"); // заключен

        await Assert.ThrowsAsync<ValidationException>(() => access.ResetPasswordAsync("", "Нова-9876x"));
        await Assert.ThrowsAsync<ValidationException>(() => access.ResetPasswordAsync("AAAAA-AAAAA-AAAAA-AAAAA-AAAAA", "Нова-9876x"));
        // Преписан от хартия: малки букви, интервали, О вместо 0.
        var typed = code.Replace("-", " ").Replace('0', 'О').ToLowerInvariant();
        var (name, next) = await access.ResetPasswordAsync(typed, "Нова-9876x");
        Assert.Equal("admin", name);
        Assert.NotEqual(code, next);
        Assert.NotNull((await env.Get<UserService>().LoginAsync("admin", "Нова-9876x")).User);
        await Assert.ThrowsAsync<ValidationException>(() => access.ResetPasswordAsync(code, "Трета-9876x"));
        var stored = await env.Get<SettingsService>().GetAsync(SettingKeys.RecoveryCode);
        Assert.StartsWith("pbkdf2-sha256$", stored);
    }

    [Fact]
    public async Task AutoLock_IsConfigurable_AndOnlyWithPassword()
    {
        static bool Lock(AccessMode m, bool user, bool locked, int min, double idle) => AccessControlService.ShouldLock(m, user, locked, min, TimeSpan.FromMinutes(idle));
        Assert.True(Lock(AccessMode.Password, true, false, 15, 15));
        Assert.False(Lock(AccessMode.Password, true, false, 15, 14.9));
        Assert.False(Lock(AccessMode.Password, true, true, 15, 60));
        Assert.False(Lock(AccessMode.Password, false, false, 15, 60));
        Assert.False(Lock(AccessMode.Password, true, false, 0, 600));
        Assert.False(Lock(AccessMode.SingleUser, true, false, 15, 600));

        using var env = new TestEnvironment();
        var access = env.Get<AccessControlService>();
        Assert.Equal(15, await access.GetAutoLockMinutesAsync());
        await access.SetAutoLockMinutesAsync(30);
        Assert.Equal(30, await access.GetAutoLockMinutesAsync());
        await Assert.ThrowsAsync<ValidationException>(() => access.SetAutoLockMinutesAsync(-1));
    }

    [Fact]
    public async Task Unlock_ChecksTheCurrentUser_WithTheSameProtection()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        Assert.Null(await users.UnlockAsync("admin"));
        for (var i = 0; i < 5; i++) Assert.Equal("Грешна парола.", await users.UnlockAsync("грешна"));
        Assert.Contains("заключен", await users.UnlockAsync("admin"));
        env.CurrentUser.User = null;
        Assert.NotNull(await users.UnlockAsync("admin"));
    }
}

/// <summary>Правата се проверяват в услугите – скрит бутон в интерфейса не е защита.</summary>
public class ServiceAuthorizationTests
{
    /// <summary>Всяка операция, която променя данни, се отказва на „Само за преглед“; отказът е преди всякаква проверка на данните.</summary>
    [Fact]
    public async Task Reader_CannotChangeAnything()
    {
        using var env = new TestEnvironment();
        env.LoginAs(UserRole.Reader);
        var today = env.Clock.Today;
        var ops = new Dictionary<string, Func<Task>>
        {
            ["документ: регистриране"] = () => env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming)),
            ["документ: промяна"] = () => env.Get<DocumentService>().UpdateAsync(env.NewDoc(DocumentDirection.Incoming)),
            ["документ: статус"] = () => env.Get<DocumentService>().SetStatusAsync(1, DocumentStatus.Completed),
            ["документ: архив"] = () => env.Get<DocumentService>().SetArchivedAsync(1, true),
            ["документ: архивиране на година"] = () => env.Get<DocumentService>().ArchiveCompletedAsync(2025),
            ["файл: прикачване"] = () => env.Get<AttachmentService>().AddAsync(1, "няма.pdf"),
            ["файл: премахване"] = () => env.Get<AttachmentService>().RemoveAsync(1),
            ["контакт"] = () => env.Get<ContactService>().SaveAsync(new Contact { Name = "x" }),
            ["контакт: изтриване"] = () => env.Get<ContactService>().DeleteAsync(1),
            ["обратна разписка"] = () => env.Get<ReceiptService>().SaveAsync(new ReturnReceipt()),
            ["обратна разписка: изтриване"] = () => env.Get<ReceiptService>().DeleteAsync(1),
            ["задача"] = () => env.Get<TaskService>().SaveAsync(new WorkTask { Title = "x" }),
            ["задача: състояние"] = () => env.Get<TaskService>().SetStateAsync(1, TaskState.Done),
            ["задача: изтриване"] = () => env.Get<TaskService>().DeleteAsync(1),
            ["напомняне"] = () => env.Get<ReminderService>().SaveAsync(new Reminder { Title = "x" }),
            ["напомняне: край"] = () => env.Get<ReminderService>().CompleteAsync(1),
            ["законов срок"] = () => env.Get<ReminderService>().CompleteStatutoryAsync("x", 2026),
            ["номенклатура"] = () => env.Get<CaseFileService>().SaveAsync(new CaseFile { Index = "1", Title = "x" }),
            ["номенклатура: изтриване"] = () => env.Get<CaseFileService>().DeleteAsync(1),
            ["член"] = () => env.Get<MemberService>().SaveAsync(new Member { FullName = "x" }),
            ["член: изтриване"] = () => env.Get<MemberService>().DeleteAsync(1),
            ["членски внос"] = () => env.Get<MemberService>().PayAsync(1, 2026, 5, today, null),
            ["членски внос: премахване"] = () => env.Get<MemberService>().RemovePaymentAsync(1),
            ["размер на вноската"] = () => env.Get<MemberService>().SetDefaultDuesAsync(5),
            ["заседание"] = () => env.Get<MeetingService>().SaveAsync(new Meeting()),
            ["заседание: изтриване"] = () => env.Get<MeetingService>().DeleteAsync(1),
            ["решение"] = () => env.Get<MeetingService>().CompleteDecisionAsync(1),
            ["състав"] = () => env.Get<MeetingService>().SaveMemberAsync(new BodyMember()),
            ["състав: изтриване"] = () => env.Get<MeetingService>().DeleteMemberAsync(1),
            ["група"] = () => env.Get<ActivityService>().SaveGroupAsync(new ActivityGroup()),
            ["група: изтриване"] = () => env.Get<ActivityService>().DeleteGroupAsync(1),
            ["събитие"] = () => env.Get<ActivityService>().SaveEventAsync(new CulturalEvent()),
            ["събитие: изтриване"] = () => env.Get<ActivityService>().DeleteEventAsync(1),
            ["каса"] = () => env.Get<CashService>().SaveAsync(new CashEntry()),
            ["каса: изтриване"] = () => env.Get<CashService>().DeleteAsync(1),
            ["каса: прехвърляне"] = () => env.Get<CashService>().TransferAsync(CashAccount.Cash, today, 1, null, null),
            ["каса: приключване"] = () => env.Get<CashService>().CloseMonthAsync(CashAccount.Cash, 2026, 1),
            ["каса: отваряне"] = () => env.Get<CashService>().ReopenMonthAsync(CashAccount.Cash, 2026, 1),
            ["каса: начално салдо"] = () => env.Get<CashService>().SetOpeningBalanceAsync(CashAccount.Cash, 1),
            ["проект"] = () => env.Get<ProjectService>().SaveAsync(new Project()),
            ["проект: изтриване"] = () => env.Get<ProjectService>().DeleteAsync(1),
            ["дарение"] = () => env.Get<DonationService>().SaveAsync(new Donation()),
            ["дарение: изтриване"] = () => env.Get<DonationService>().DeleteAsync(1),
            ["зала"] = () => env.Get<HallService>().SaveHallAsync(new Hall()),
            ["зала: изтриване"] = () => env.Get<HallService>().DeleteHallAsync(1),
            ["резервация"] = () => env.Get<HallService>().SaveBookingAsync(new HallBooking()),
            ["резервация: повторение"] = () => env.Get<HallService>().RepeatWeeklyAsync(1, today),
            ["резервация: изтриване"] = () => env.Get<HallService>().DeleteBookingAsync(1),
            ["наем"] = () => env.Get<HallService>().PayAsync(1, today, CashAccount.Cash, null),
            ["наем: отказ"] = () => env.Get<HallService>().CancelPaymentAsync(1),
            ["доброволен труд"] = () => env.Get<VolunteerService>().SaveAsync(new VolunteerWork()),
            ["доброволен труд: изтриване"] = () => env.Get<VolunteerService>().DeleteAsync(1),
            ["НСИ"] = () => env.Get<NsiReportService>().SaveManualValuesAsync(2026, new Dictionary<string, string>()),
            ["инвентар"] = () => env.Get<InventoryService>().SaveAsync(new InventoryItem { Name = "x" }),
            ["инвентар: отписване"] = () => env.Get<InventoryService>().WriteOffAsync(1, today, "x"),
            ["членска карта: съгласие"] = () => env.Get<MemberCardService>().RecordConsentAsync(1, today, null),
            ["членска карта: оттегляне"] = () => env.Get<MemberCardService>().WithdrawConsentAsync(1),
            ["членска карта: ПИН"] = () => env.Get<MemberCardService>().IssuePinAsync(1),
            ["резервно копие"] = () => env.Get<BackupService>().CreateAsync(false)
        };
        await AssertDeniedAsync(ops);
    }

    [Theory]
    [InlineData(UserRole.Reader)]
    [InlineData(UserRole.Clerk)]
    public async Task OnlyAdministrator_ManagesSecurityBackupsAndSettings(UserRole role)
    {
        using var env = new TestEnvironment();
        var protector = env.Get<ISecretProtector>();
        env.LoginAs(role);
        var ops = new Dictionary<string, Func<Task>>
        {
            ["потребител"] = () => env.Get<UserService>().SaveAsync(new User { UserName = "nov", FullName = "Нов" }, "Планина-77"),
            ["история на действията"] = () => env.Get<AuditService>().GetAsync(),
            ["вход с парола"] = () => env.Get<AccessControlService>().EnableLoginAsync("Планина-77"),
            ["еднопотребителски режим"] = () => env.Get<AccessControlService>().EnableSingleUserAsync(),
            ["автоматично заключване"] = () => env.Get<AccessControlService>().SetAutoLockMinutesAsync(0),
            ["код за възстановяване"] = () => env.Get<AccessControlService>().CreateRecoveryCodeAsync(),
            ["настройка за вход пряко"] = () => env.Get<SettingsService>().SetAsync(SettingKeys.RequireLogin, false),
            ["данни на читалището"] = () => new OrganizationInfo("НЧ", "", "", "", "", "", "", "").SaveAsync(env.Get<SettingsService>()),
            ["източник на обновявания"] = () => env.Get<Chitalium.Updater.UpdateManager>().SaveSettingsAsync(new Chitalium.Updater.UpdateSettings { Owner = "чужд" }),
            ["автоматични копия"] = () => env.Get<SettingsService>().SetAsync(SettingKeys.BackupAuto, false),
            ["копие извън компютъра"] = () => env.Get<BackupMirrorService>().SetFolderAsync("/tmp/x", 5),
            ["възстановяване"] = () => env.Get<BackupService>().RestoreAsync("няма.zip"),
            ["заявено възстановяване"] = () => env.Get<BackupService>().ScheduleRestoreAsync("няма.zip"),
            ["изтриване на копие"] = () => env.Get<BackupService>().DeleteAsync("няма.zip"),
            ["поща"] = () => env.Get<Chitalium.Reports.EmailSender>().SaveSettingsAsync(new Chitalium.Reports.MailSettings("smtp.example.org", 587, Chitalium.Reports.MailSecurity.Auto, "", "", "a@example.org", "")),
            ["парола за пощата пряко"] = () => env.Get<SettingsService>().SetAsync("mail.password", protector.Protect("x")),
            ["членска карта: настройки"] = () => env.Get<MemberCardService>().SaveSettingsAsync(new MemberCardSettings(false, "", "", "", "", "", "", "")),
            ["членска карта: проверяващ"] = () => env.Get<MemberCardService>().AddVerifierAsync("Иван"),
            ["членска карта: спиране"] = () => env.Get<MemberCardService>().DisableAndClearAsync(),
            ["член: изтриване"] = () => env.Get<MemberService>().DeleteAsync(1),
            ["инвентар: изтриване"] = () => env.Get<InventoryService>().DeleteAsync(1),
            ["каса: отваряне на месец"] = () => env.Get<CashService>().ReopenMonthAsync(CashAccount.Cash, 2026, 1),
            ["каса: начално салдо"] = () => env.Get<CashService>().SetOpeningBalanceAsync(CashAccount.Cash, 1)
        };
        await AssertDeniedAsync(ops);

        // Собствените предпочитания и служебните записи остават позволени.
        await env.Get<SettingsService>().SetAsync(SettingKeys.Theme, "Dark");
        await env.Get<SettingsService>().SetAsync(SettingKeys.BackupLastAuto, env.Clock.Now);
        await env.Get<SettingsService>().SetAsync(SettingKeys.UpdateLastCheck, env.Clock.Now);
    }

    [Fact]
    public async Task ChangingOwnRole_TakesEffectImmediately()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        await users.SaveAsync(new User { UserName = "maria", FullName = "Мария", Role = UserRole.Administrator }, "Планина-77");
        var me = (await users.GetAllAsync()).First(u => u.UserName == "admin");
        env.CurrentUser.User = new User { Id = me.Id, UserName = "admin", Role = UserRole.Administrator };
        me.Role = UserRole.Reader;
        await users.SaveAsync(me, null);
        await Assert.ThrowsAsync<AccessDeniedException>(() => users.SaveAsync(me, null));
    }

    private static async Task AssertDeniedAsync(Dictionary<string, Func<Task>> ops)
    {
        var problems = new List<string>();
        foreach (var (name, op) in ops)
        {
            try
            {
                await op();
                problems.Add($"{name}: разрешено");
            }
            catch (AccessDeniedException)
            {
            }
            catch (Exception ex)
            {
                problems.Add($"{name}: {ex.GetType().Name} вместо отказ – {ex.Message}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
