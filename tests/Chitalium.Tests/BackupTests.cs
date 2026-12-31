using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chitalium.Tests;

public class BackupTests
{
    [Fact]
    public async Task Create_ProducesVerifiableArchive()
    {
        using var env = new TestEnvironment();
        await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var svc = env.Get<BackupService>();

        var info = await svc.CreateAsync(includeAttachments: false);

        Assert.True(File.Exists(info.FilePath));
        Assert.StartsWith(env.Paths.BackupsDir, info.FilePath);
        Assert.Equal(BackupReasons.Manual, info.Manifest.Reason);
        Assert.Equal("1.0.0", info.Manifest.AppVersion);
        Assert.Equal(64, info.Manifest.DatabaseSha256.Length);
        Assert.Equal(info.FilePath, Assert.Single(svc.List()).FilePath);
        Assert.Empty(Directory.GetFiles(env.Paths.BackupsDir, "*.partial"));
    }

    [Fact]
    public async Task Restore_BringsBackDeletedDataAndAttachments()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        var files = env.Get<AttachmentService>();
        var doc = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Преди копието"));
        var att = await files.AddAsync(doc.Id, env.CreateFile("scan.pdf", "важен файл"));
        var svc = env.Get<BackupService>();
        var backup = await svc.CreateAsync(includeAttachments: true);
        Assert.Equal(1, backup.Manifest.AttachmentCount);

        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "След копието"));
        File.Delete(files.GetFullPath(att));
        Assert.Equal(2, (await docs.SearchAsync(new DocumentFilter())).Count);

        await svc.RestoreAsync(backup.FilePath);

        var restored = Assert.Single(await docs.SearchAsync(new DocumentFilter()));
        Assert.Equal("Преди копието", restored.Subject);
        Assert.Equal("важен файл", File.ReadAllText(files.GetFullPath(att)));
        Assert.Contains(svc.List(), b => b.Manifest.Reason == BackupReasons.PreRestore);
        Assert.Equal("ok", await svc.CheckIntegrityAsync());

        // Номерацията продължава от състоянието в копието.
        var next = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        Assert.Equal(2, next.Number);
    }

    [Fact]
    public async Task Restore_RejectsTamperedArchive_AndLeavesDataUntouched()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var svc = env.Get<BackupService>();
        var backup = await svc.CreateAsync(false);
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));

        // Подменяме базата в архива, без да обновим контролната сума в манифеста.
        using (var zip = System.IO.Compression.ZipFile.Open(backup.FilePath, System.IO.Compression.ZipArchiveMode.Update))
        {
            zip.GetEntry("chitalium.db")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("chitalium.db").Open());
            w.Write("това не е база данни");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => svc.RestoreAsync(backup.FilePath));
        Assert.Equal(2, (await docs.SearchAsync(new DocumentFilter())).Count);

        var notABackup = env.CreateFile("random.zip", "PK");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.RestoreAsync(notABackup));
        Assert.Equal(2, (await docs.SearchAsync(new DocumentFilter())).Count);
    }

    [Fact]
    public async Task Restore_RequiresAdministrator()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<BackupService>();
        var backup = await svc.CreateAsync(false);
        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.RestoreAsync(backup.FilePath));
        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.CreateAsync(false));
    }

    [Fact]
    public async Task AutoBackup_RunsOncePerInterval_AndPrunesOldCopies()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<BackupService>();
        await env.Get<SettingsService>().SetAsync(SettingKeys.BackupKeep, 3);
        var manual = await svc.CreateAsync(false);

        Assert.NotNull(await svc.RunAutoBackupIfDueAsync());
        Assert.Null(await svc.RunAutoBackupIfDueAsync());
        for (var i = 0; i < 5; i++)
        {
            env.Clock.Now = env.Clock.Now.AddDays(1).AddMinutes(1);
            Assert.NotNull(await svc.RunAutoBackupIfDueAsync());
        }

        var all = svc.List();
        Assert.Equal(3, all.Count(b => b.Manifest.Reason == BackupReasons.Auto));
        Assert.Contains(all, b => b.FilePath == manual.FilePath); // ръчните копия не се изтриват автоматично

        await env.Get<SettingsService>().SetAsync(SettingKeys.BackupAuto, false);
        env.Clock.Now = env.Clock.Now.AddDays(10);
        Assert.Null(await svc.RunAutoBackupIfDueAsync());
    }
}

public class DatabaseUpgradeTests
{
    private sealed class FailingInitializer(IDbFactory f, BackupService b, UserService u, AccessControlService a, CaseFileService c)
        : DatabaseInitializer(f, b, u, a, c, NullLogger<DatabaseInitializer>.Instance)
    {
        protected override async Task ApplyMigrationsAsync(ChitaliumDbContext db)
        {
            // Симулира миграция, която поврежда данните и след това се проваля.
            await db.Database.ExecuteSqlRawAsync("DELETE FROM Documents;");
            throw new InvalidOperationException("Симулирана грешка при миграция");
        }
    }

    private static async Task MarkMigrationPendingAsync(TestEnvironment env)
    {
        await using var db = env.Get<IDbFactory>().Create();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM __EFMigrationsHistory;");
    }

    [Fact]
    public async Task FirstRun_CreatesDatabaseAdminAndNomenclature()
    {
        using var env = new TestEnvironment(initialize: false);
        var result = await env.Get<DatabaseInitializer>().InitializeAsync();

        Assert.True(result.Created);
        Assert.Null(result.BackupFile);
        var admin = Assert.Single(await env.Get<UserService>().GetAllAsync());
        Assert.Equal(UserRole.Administrator, admin.Role);
        Assert.True(admin.MustChangePassword);
        Assert.NotEmpty(await env.Get<CaseFileService>().GetAllAsync());

        var second = await env.Get<DatabaseInitializer>().InitializeAsync();
        Assert.False(second.Created);
        Assert.False(second.Migrated);
        Assert.Single(await env.Get<UserService>().GetAllAsync());
    }

    [Fact]
    public async Task FailedMigration_RestoresDatabaseFromPreMigrationBackup()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Трябва да оцелее"));
        await MarkMigrationPendingAsync(env);

        var failing = new FailingInitializer(env.Get<IDbFactory>(), env.Get<BackupService>(), env.Get<UserService>(), env.Get<AccessControlService>(), env.Get<CaseFileService>());
        var ex = await Assert.ThrowsAsync<DatabaseUpgradeException>(() => failing.InitializeAsync());

        Assert.True(ex.Restored);
        var survivor = Assert.Single(await docs.SearchAsync(new DocumentFilter()));
        Assert.Equal("Трябва да оцелее", survivor.Subject);
        Assert.Contains(env.Get<BackupService>().List(), b => b.Manifest.Reason == BackupReasons.PreMigration);
        Assert.Equal("ok", await env.Get<BackupService>().CheckIntegrityAsync());
    }

    [Fact]
    public async Task RealMigrationFailure_AlsoKeepsData()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing, "Данни преди обновяването"));
        // Историята на миграциите е изтрита, но таблиците съществуват – реалната миграция ще се провали.
        await MarkMigrationPendingAsync(env);

        var ex = await Assert.ThrowsAsync<DatabaseUpgradeException>(() => env.Get<DatabaseInitializer>().InitializeAsync());

        Assert.True(ex.Restored);
        Assert.Single(await docs.SearchAsync(new DocumentFilter()));
    }
}
