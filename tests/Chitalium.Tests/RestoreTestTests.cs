using System.IO.Compression;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class RestoreTestTests
{
    private static async Task<(TestEnvironment Env, Attachment Att)> Setup()
    {
        var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var att = await env.Get<AttachmentService>().AddAsync(doc.Id, env.CreateFile("писмо.txt", "Съдържание на писмото"));
        return (env, att);
    }

    [Fact]
    public async Task BackupWithFiles_PassesAndDoesNotTouchData()
    {
        var (env, _) = await Setup();
        using var _env = env;
        var backups = env.Get<BackupService>();
        var b = await backups.CreateAsync(true);
        var att = (await env.Get<DocumentService>().SearchAsync(new DocumentFilter())).Single();

        var r = await backups.TestRestoreAsync(b.FilePath);
        Assert.True(r.Ok, r.Summary);
        Assert.Equal((1, 1, 1), (r.Documents, r.Attachments, r.FilesChecked));
        Assert.Single(await env.Get<DocumentService>().SearchAsync(new DocumentFilter())); // текущите данни са същите
        Assert.Equal(att.Id, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter())).Single().Id);
        Assert.Equal(r.TestedAt, (await backups.LastRestoreTestAsync())!.TestedAt);
    }

    [Fact]
    public async Task DatabaseOnlyBackup_ReportsMissingFiles()
    {
        var (env, att) = await Setup();
        using var _env = env;
        var backups = env.Get<BackupService>();
        var b = await backups.CreateAsync(false);
        File.Delete(env.Get<AttachmentService>().GetFullPath(att));

        var r = await backups.TestRestoreAsync(b.FilePath);
        Assert.False(r.Ok);
        Assert.Contains("липсват в папката", r.Summary);
    }

    [Fact]
    public async Task DamagedBackup_IsDetected()
    {
        var (env, _) = await Setup();
        using var _env = env;
        var backups = env.Get<BackupService>();
        var b = await backups.CreateAsync(true);
        using (var zip = ZipFile.Open(b.FilePath, ZipArchiveMode.Update))
        {
            zip.GetEntry("chitalium.db")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("chitalium.db").Open());
            w.Write("повредено");
        }
        var r = await backups.TestRestoreAsync(b.FilePath);
        Assert.False(r.Ok);
        Assert.Contains("Контролната сума", r.Summary);

        var notZip = env.CreateFile("не-е-копие.zip", "x");
        Assert.False((await backups.TestRestoreAsync(notZip)).Ok);
    }

    [Fact]
    public async Task MonthlyTest_RunsOnceIn30Days()
    {
        var (env, _) = await Setup();
        using var _env = env;
        var backups = env.Get<BackupService>();
        Assert.Null(await backups.RunRestoreTestIfDueAsync()); // няма копия
        await backups.CreateAsync(true);
        Assert.NotNull(await backups.RunRestoreTestIfDueAsync());
        Assert.Null(await backups.RunRestoreTestIfDueAsync());
        env.Clock.Now = env.Clock.Now.AddDays(31);
        Assert.NotNull(await backups.RunRestoreTestIfDueAsync());
    }
}
