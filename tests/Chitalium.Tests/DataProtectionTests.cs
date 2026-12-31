using System.IO.Compression;
using System.Security.Cryptography;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Tests;

public class EncryptedArchiveTests
{
    private const int Mb = 1024 * 1024;
    private static readonly ArchiveKey Key = ArchiveKey.Create("три думи за архив 7", iterations: Pbkdf2Hash.MinIterations);

    private static async Task<byte[]> Encrypt(byte[] data)
    {
        using var output = new MemoryStream();
        await EncryptedArchive.EncryptAsync(new MemoryStream(data), output, Key);
        Assert.Equal(EncryptedArchive.EncryptedSize(data.Length), output.Length);
        return output.ToArray();
    }

    private static async Task<byte[]> Decrypt(byte[] data, string password = "три думи за архив 7")
    {
        using var output = new MemoryStream();
        using var p = new ArchivePassword(password);
        await EncryptedArchive.DecryptAsync(new MemoryStream(data), output, p);
        return output.ToArray();
    }

    private static Task Rejected(byte[] data) => Assert.ThrowsAsync<ArchiveDecryptionException>(() => Decrypt(data));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Mb - 1)]
    [InlineData(Mb)]
    [InlineData(Mb + 1)]
    [InlineData(3 * Mb)]
    public async Task RoundTrip_AtChunkBoundaries(int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        Assert.Equal(data, await Decrypt(await Encrypt(data)));
    }

    [Fact]
    public async Task SameContent_IsEncryptedDifferentlyEachTime()
    {
        var data = new byte[100];
        Assert.NotEqual(await Encrypt(data), await Encrypt(data));
    }

    [Fact]
    public async Task AnyChange_IsDetected()
    {
        var data = RandomNumberGenerator.GetBytes(2 * Mb + 500);
        var encrypted = await Encrypt(data);
        foreach (var position in new[] { 0, 8, 12, 30, 45, 48, 48 + Mb, encrypted.Length - 1 })
        {
            var changed = (byte[])encrypted.Clone();
            changed[position] ^= 0x01;
            await Rejected(changed);
        }
        // Отрязан край: в средата на част и точно на границата между две части.
        await Rejected(encrypted[..^100]);
        await Rejected(encrypted[..(48 + Mb + 16)]);
        await Rejected(encrypted[..48]);
        await Rejected(encrypted[..20]);
        await Rejected([]);
        // Разменени части.
        var swapped = (byte[])encrypted.Clone();
        encrypted.AsSpan(48, Mb + 16).CopyTo(swapped.AsSpan(48 + Mb + 16));
        encrypted.AsSpan(48 + Mb + 16, Mb + 16).CopyTo(swapped.AsSpan(48));
        await Rejected(swapped);
        // Дописани данни.
        await Rejected([.. encrypted, 1, 2, 3]);
    }

    [Fact]
    public async Task WrongPassword_IsRejected_AndEquivalentUnicodeIsAccepted()
    {
        var encrypted = await Encrypt([1, 2, 3]);
        var ex = await Assert.ThrowsAsync<ArchiveDecryptionException>(() => Decrypt(encrypted, "друга парола 7"));
        Assert.Contains("Паролата е грешна", ex.Message);
        // „й“, въведено като „и“ + знак – някои клавиатури го правят.
        using var key = ArchiveKey.Create("край1234567", iterations: Pbkdf2Hash.MinIterations);
        using var output = new MemoryStream();
        await EncryptedArchive.EncryptAsync(new MemoryStream([9]), output, key);
        Assert.Equal([9], await Decrypt(output.ToArray(), "кра\u0438\u03061234567"));
    }

    [Fact]
    public async Task HostileHeader_DoesNotHangOrAllocate()
    {
        var encrypted = await Encrypt([1, 2, 3]);
        foreach (var (offset, value) in new[] { (8, int.MaxValue), (8, 0), (8, -1), (44, int.MaxValue), (44, 0), (44, -5) })
        {
            var changed = (byte[])encrypted.Clone();
            BitConverter.GetBytes(value).CopyTo(changed, offset);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Rejected(changed);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        }
    }
}

/// <summary>Свободното място се подменя за целия процес, затова тези тестове вървят отделно от останалите.</summary>
[CollectionDefinition("disk", DisableParallelization = true)]
public class DiskCollection;

[Collection("disk")]
public class DiskSpaceTests : IDisposable
{
    private readonly Func<string, long?> _original = SafeStorage.FreeSpace;
    public void Dispose() => SafeStorage.FreeSpace = _original;

    [Fact]
    public async Task FullDisk_StopsBeforeWriting_AndKeepsEverything()
    {
        using var env = new TestEnvironment();
        var backups = env.Get<BackupService>();
        var good = await backups.CreateAsync(includeAttachments: false);
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));

        SafeStorage.FreeSpace = _ => 10 * 1024 * 1024;
        var ex = await Assert.ThrowsAsync<DiskSpaceException>(() => backups.CreateAsync(includeAttachments: true));
        Assert.Contains("свободно място", ex.Message);
        await Assert.ThrowsAsync<DiskSpaceException>(() => backups.RestoreAsync(good.FilePath));
        await Assert.ThrowsAsync<DiskSpaceException>(() => backups.ScheduleRestoreAsync(good.FilePath));
        await Assert.ThrowsAsync<DiskSpaceException>(() => env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("a.txt", "а")));

        Assert.Single(backups.List());
        Assert.Null(backups.ScheduledRestore());
        Assert.Empty(Directory.GetFiles(env.Root, "*.partial", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(env.Paths.AttachmentsDir, "*", SearchOption.AllDirectories));
        Assert.Single(await env.Get<DocumentService>().SearchAsync(new DocumentFilter()));
    }

    [Fact]
    public async Task FullDisk_BeforeMigration_StopsWithoutTouchingTheDatabase()
    {
        using var env = new TestEnvironment();
        await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        await using (var db = env.Get<IDbFactory>().Create())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM __EFMigrationsHistory");
        SafeStorage.FreeSpace = _ => 0;
        await Assert.ThrowsAsync<DiskSpaceException>(() => env.Get<DatabaseInitializer>().InitializeAsync());
        Assert.Single(await env.Get<DocumentService>().SearchAsync(new DocumentFilter()));
    }

    [Fact]
    public void NetworkFolder_IsNotBlocked()
    {
        SafeStorage.FreeSpace = _ => null;
        SafeStorage.EnsureSpace("/x", long.MaxValue / 2, "тест");
    }
}

public class DamagedDatabaseTests
{
    private static async Task<TestEnvironment> WithDataAsync()
    {
        var env = new TestEnvironment();
        for (var i = 0; i < 60; i++) await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming, $"Документ {i}"));
        await using var c = new SqliteConnection(env.Get<IDbFactory>().ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;";
        await cmd.ExecuteNonQueryAsync();
        return env;
    }

    private static void Overwrite(string file, long from, int count)
    {
        using var f = File.OpenWrite(file);
        f.Position = from;
        f.Write(RandomNumberGenerator.GetBytes(count));
    }

    [Fact]
    public async Task DestroyedFile_IsReported_AndRecoveredFromTheNewestGoodBackup()
    {
        using var env = await WithDataAsync();
        var backups = env.Get<BackupService>();
        var file = env.Get<IDbFactory>().DatabaseFile;
        env.Clock.Now = env.Clock.Now.AddMinutes(1);
        var good = await backups.CreateAsync(false);
        env.Clock.Now = env.Clock.Now.AddMinutes(1);
        var bad = await backups.CreateAsync(false);
        Overwrite(bad.FilePath, new FileInfo(bad.FilePath).Length / 3, 2000); // по-новото копие също е повредено
        Overwrite(file, 0, (int)new FileInfo(file).Length);
        var destroyed = File.ReadAllBytes(file);

        var ex = await Assert.ThrowsAsync<DatabaseDamagedException>(() => env.Get<DatabaseInitializer>().InitializeAsync());
        Assert.False(ex.Missing);
        Assert.Equal(destroyed, File.ReadAllBytes(file)); // само докладвана – нищо не е пипнато

        Assert.Null(await backups.TryRepairIndexesAsync());
        var (usable, rejected) = await backups.FindNewestUsableAsync();
        Assert.Equal(good.FilePath, usable!.FilePath);
        Assert.Equal(1, rejected);

        var kept = await backups.RecoverFromBackupAsync(usable.FilePath);
        Assert.Equal(destroyed, File.ReadAllBytes(Path.Combine(kept!, Path.GetFileName(file))));
        await env.Get<DatabaseInitializer>().InitializeAsync();
        Assert.Equal(60, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter { Take = 500 })).Count);
    }

    [Fact]
    public async Task DamagedIndexOnly_IsRepairedWithoutLosingRecords()
    {
        using var env = await WithDataAsync();
        var backups = env.Get<BackupService>();
        // Индексът остава без записи, а таблицата е цяла: така изглежда прекъснат запис в индекс.
        await using (var c = new SqliteConnection(env.Get<IDbFactory>().ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT rootpage FROM sqlite_master WHERE type='index' AND tbl_name='Documents' AND sql IS NOT NULL LIMIT 1";
            var page = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            cmd.CommandText = "PRAGMA page_size";
            var size = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            await c.CloseAsync();
            using var f = File.OpenWrite(env.Get<IDbFactory>().DatabaseFile);
            f.Position = (page - 1) * size;
            var empty = new byte[size];
            empty[0] = 0x0A; // празна страница на индекс
            (empty[5], empty[6]) = ((byte)(size >> 8), (byte)size);
            f.Write(empty);
        }
        Assert.NotNull(await backups.FindDamageAsync(quick: false));

        var kept = await backups.TryRepairIndexesAsync();
        Assert.NotNull(kept);
        Assert.True(File.Exists(Path.Combine(kept, Path.GetFileName(env.Get<IDbFactory>().DatabaseFile))));
        Assert.Null(await backups.FindDamageAsync(quick: false));
        await env.Get<DatabaseInitializer>().InitializeAsync();
        Assert.Equal(60, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter { Take = 500 })).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrEmptyFile_WithBackups_DoesNotSilentlyStartEmpty(bool empty)
    {
        using var env = await WithDataAsync();
        var backup = await env.Get<BackupService>().CreateAsync(false);
        var file = env.Get<IDbFactory>().DatabaseFile;
        if (empty) File.WriteAllBytes(file, []); // след токов удар
        else File.Delete(file);

        var ex = await Assert.ThrowsAsync<DatabaseDamagedException>(() => env.Get<DatabaseInitializer>().InitializeAsync());
        Assert.True(ex.Missing);
        await env.Get<BackupService>().RecoverFromBackupAsync(backup.FilePath);
        await env.Get<DatabaseInitializer>().InitializeAsync();
        Assert.Equal(60, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter { Take = 500 })).Count);
    }

    [Fact]
    public async Task MissingFile_CanStartEmpty_OnlyByExplicitChoice()
    {
        using var env = await WithDataAsync();
        await env.Get<BackupService>().CreateAsync(false);
        File.Delete(env.Get<IDbFactory>().DatabaseFile);
        Assert.True((await env.Get<DatabaseInitializer>().InitializeAsync(acceptDamaged: true)).Created);
        Assert.Single(env.Get<BackupService>().List()); // копията остават
    }

    [Fact]
    public async Task NewerDatabase_IsNotOpened_AndNewerBackupIsNotRestored()
    {
        using var env = await WithDataAsync();
        var backups = env.Get<BackupService>();
        await using (var db = env.Get<IDbFactory>().Create())
            await db.Database.ExecuteSqlRawAsync("INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29990101000000_Future', '99.0')");
        var newer = await backups.CreateInternalAsync(BackupReasons.Manual, false);
        await Assert.ThrowsAsync<DatabaseTooNewException>(() => env.Get<DatabaseInitializer>().InitializeAsync());
        Assert.Contains("по-нова версия", (await Assert.ThrowsAsync<InvalidDataException>(() => backups.ScheduleRestoreAsync(newer.FilePath))).Message);
    }

    [Fact]
    public async Task FailedMigration_AndFailedRestore_TellsWhereTheBackupIs()
    {
        using var env = await WithDataAsync();
        await using (var db = env.Get<IDbFactory>().Create())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM __EFMigrationsHistory");
        var init = new BreakingInitializer(env);
        var ex = await Assert.ThrowsAsync<DatabaseUpgradeException>(() => init.InitializeAsync());
        Assert.False(ex.Restored);
        Assert.Contains(Path.GetFileName(init.Backup!), ex.Message);
    }

    /// <summary>Миграцията се проваля и междувременно копието е станало нечетимо.</summary>
    private sealed class BreakingInitializer(TestEnvironment env) : DatabaseInitializer(env.Get<IDbFactory>(), env.Get<BackupService>(), env.Get<UserService>(),
        env.Get<AccessControlService>(), env.Get<CaseFileService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<DatabaseInitializer>.Instance)
    {
        public string? Backup { get; private set; }

        protected override Task ApplyMigrationsAsync(ChitaliumDbContext db)
        {
            Backup = Directory.GetFiles(env.Paths.BackupsDir, "*.zip").Single();
            File.WriteAllText(Backup, "повредено");
            throw new InvalidOperationException("Симулирана грешка");
        }
    }
}

public class EncryptedBackupTests : IDisposable
{
    private const string Password = "Планински поток 1922";
    private readonly string _usb = Path.Combine(Path.GetTempPath(), "chitalium-usb-" + Guid.NewGuid().ToString("N"));

    public EncryptedBackupTests() => Directory.CreateDirectory(_usb);
    public void Dispose() => Directory.Delete(_usb, true);

    private string[] Files(string sub) => Directory.GetFiles(Path.Combine(_usb, BackupMirrorService.FolderName, sub), "*", SearchOption.AllDirectories);

    [Fact]
    public async Task ExportedCopy_IsUnreadableWithoutPassword_AndRestores()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        var backups = env.Get<BackupService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Преди копието"));
        var plain = await backups.CreateAsync(true);
        var target = Path.Combine(_usb, plain.FileName + EncryptedArchive.Extension);
        await Assert.ThrowsAsync<ValidationException>(() => backups.ExportEncryptedAsync(plain.FilePath, target, "кратка1"));
        await backups.ExportEncryptedAsync(plain.FilePath, target, Password);

        Assert.True(EncryptedArchive.IsEncrypted(target));
        Assert.ThrowsAny<InvalidDataException>(() => ZipFile.OpenRead(target).Dispose());
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "След копието"));

        await Assert.ThrowsAsync<ArchiveDecryptionException>(() => backups.ScheduleRestoreAsync(target));
        await Assert.ThrowsAsync<ArchiveDecryptionException>(() => backups.ScheduleRestoreAsync(target, "Грешна парола 1"));
        Assert.Null(backups.ScheduledRestore());
        Assert.Equal(plain.Manifest.CreatedAt, (await backups.ReadManifestAsync(target, Password)).CreatedAt);
        await backups.ScheduleRestoreAsync(target, Password);
        Assert.True((await backups.ApplyScheduledRestoreAsync())!.Ok);
        Assert.Equal("Преди копието", Assert.Single(await docs.SearchAsync(new DocumentFilter())).Subject);
        Assert.Empty(Directory.GetFiles(env.Root, "*.tmp")); // разкриптираният временен файл не остава
    }

    [Fact]
    public async Task EncryptedMirror_HasNoReadableData_AndRestoresOnANewComputer()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Лични данни на член"));
        await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("декларация.txt", "Поверително съдържание"));
        await env.Get<BackupService>().CreateAsync(false);
        var mirror = env.Get<BackupMirrorService>();
        await mirror.SetFolderAsync(_usb, 10);
        await mirror.SetPasswordAsync(Password);
        Assert.True((await mirror.GetStatusAsync()).Encrypted);
        var r = await mirror.SyncAsync();
        Assert.Equal((1, 1), (r!.BackupsCopied, r.AttachmentsCopied));
        Assert.All(Files("Backups").Concat(Files("Attachments")), f => Assert.True(EncryptedArchive.IsEncrypted(f), f));
        Assert.Equal(0, (await mirror.SyncAsync())!.BackupsCopied); // второто синхронизиране не копира нищо

        // Паролата не е в открит текст нито в базата, нито на носителя.
        await using (var db = env.Get<IDbFactory>().Create())
            Assert.DoesNotContain(await db.Settings.Select(s => s.Value).ToListAsync(), v => v == Password);

        using var other = new TestEnvironment();
        var contents = BackupMirrorService.Inspect(_usb)!;
        Assert.Equal(1, contents.Attachments);
        var target = other.Get<BackupMirrorService>();
        await Assert.ThrowsAsync<ArchiveDecryptionException>(() => target.RestoreAsync(contents, contents.Backups[0], "Грешна парола 1"));
        Assert.Empty(Directory.GetFiles(other.Paths.AttachmentsDir, "*", SearchOption.AllDirectories));
        Assert.Equal(1, await target.RestoreAsync(contents, contents.Backups[0], Password));
        Assert.True((await other.Get<BackupService>().ApplyScheduledRestoreAsync())!.Ok);
        var (total, damaged) = await other.Get<AttachmentService>().VerifyAllAsync();
        Assert.Equal(1, total);
        Assert.Empty(damaged);
        Assert.Equal("Лични данни на член", Assert.Single(await other.Get<DocumentService>().SearchAsync(new DocumentFilter())).Subject);
    }

    [Fact]
    public async Task TurningEncryptionOn_KeepsPlainFiles_UntilExplicitlyRemoved()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("a.txt", "съдържание"));
        await env.Get<BackupService>().CreateAsync(false);
        var mirror = env.Get<BackupMirrorService>();
        await mirror.SetFolderAsync(_usb, 10);
        await mirror.SyncAsync();
        await mirror.SetPasswordAsync(Password);
        await mirror.SyncAsync();
        Assert.Equal(2, (await mirror.FindPlainAsync()).Count);

        // Ако криптираното копие е повредено, оригиналът на носителя остава.
        var broken = Files("Attachments").Single(f => f.EndsWith(EncryptedArchive.Extension));
        var bytes = File.ReadAllBytes(broken);
        bytes[^1] ^= 1;
        File.WriteAllBytes(broken, bytes);
        Assert.Equal((1, 1), await mirror.RemovePlainAsync());
        Assert.Single(await mirror.FindPlainAsync());

        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => mirror.RemovePlainAsync());
        await Assert.ThrowsAsync<AccessDeniedException>(() => mirror.SetPasswordAsync(null));
    }

    [Fact]
    public async Task ChangedPassword_ReencryptsFromGoodOriginals_AndKeepsTheRest()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("a.txt", "първи"));
        var second = await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("b.txt", "втори"));
        await env.Get<BackupService>().CreateAsync(false);
        var mirror = env.Get<BackupMirrorService>();
        await mirror.SetFolderAsync(_usb, 10);
        await mirror.SetPasswordAsync(Password);
        await mirror.SyncAsync();

        File.WriteAllText(env.Get<AttachmentService>().GetFullPath(second), "шифрован от вирус"); // местният оригинал е развален
        await mirror.SetPasswordAsync("Нова парола за USB 5");
        var r = await mirror.SyncAsync();
        Assert.Equal((1, 1, 1), (r!.BackupsCopied, r.AttachmentsCopied, r.OldPassword));

        async Task<string> Read(string file, string password)
        {
            using var output = new MemoryStream();
            using var p = new ArchivePassword(password);
            await using var input = File.OpenRead(file);
            await EncryptedArchive.DecryptAsync(input, output, p);
            return System.Text.Encoding.UTF8.GetString(output.ToArray());
        }
        var kept = Files("Attachments").Single(f => f.Contains(Path.GetFileName(second.StoredPath)));
        Assert.Equal("втори", await Read(kept, Password));
        Assert.Equal("първи", await Read(Files("Attachments").Single(f => f != kept), "Нова парола за USB 5"));
    }

    [Fact]
    public async Task UnreadableStoredPassword_NeverFallsBackToPlainCopies()
    {
        using var env = new TestEnvironment();
        await env.Get<BackupService>().CreateAsync(false);
        var mirror = env.Get<BackupMirrorService>();
        await mirror.SetFolderAsync(_usb, 10);
        await mirror.SetPasswordAsync(Password);
        await env.Get<SettingsService>().SetAsync(SettingKeys.BackupMirrorPassword, "от друг профил");
        await Assert.ThrowsAsync<MirrorUnavailableException>(() => mirror.SyncAsync());
        Assert.False(Directory.Exists(Path.Combine(_usb, BackupMirrorService.FolderName)));
        Assert.Contains("Въведете я отново", (await mirror.GetStatusAsync()).LastError);
    }

    [Fact]
    public async Task Cancelled_LeavesNoArchive()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("a.txt", "а"));
        await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("b.txt", "б"));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Get<BackupService>().CreateAsync(true, new Immediate(cts.Cancel), cts.Token));
        Assert.Empty(Directory.GetFiles(env.Paths.BackupsDir));
        await env.Get<BackupService>().CreateAsync(true); // следващото копие не е блокирано
    }

    private sealed class Immediate(Action action) : IProgress<double>
    {
        public void Report(double value) => action();
    }

    [Fact]
    public async Task BackgroundTasks_WorkWhileAClerkIsLoggedIn()
    {
        // Правата върху настройките не бива да спират автоматичните копия, когато е вписан служител.
        using var env = new TestEnvironment();
        await env.Get<BackupMirrorService>().SetFolderAsync(_usb, 10);
        foreach (var role in new[] { UserRole.Clerk, UserRole.Reader })
        {
            env.LoginAs(role);
            env.Clock.Now = env.Clock.Now.AddDays(40);
            Assert.NotNull(await env.Get<BackupService>().RunAutoBackupIfDueAsync());
            Assert.True((await env.Get<BackupService>().RunRestoreTestIfDueAsync())!.Ok);
            Assert.NotNull(await env.Get<BackupMirrorService>().SyncAsync());
            Assert.True((await env.Get<Updater.UpdateManager>().CheckAsync(false)).Success);
        }
    }
}
