using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class ScheduledRestoreTests
{
    [Fact]
    public async Task ScheduledRestore_IsAppliedAtNextStart_AndKeepsLocalSettings()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        var settings = env.Get<SettingsService>();
        var svc = env.Get<BackupService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Преди копието"));
        await settings.SetAsync("update.owner", "чужд-собственик");
        await settings.SetAsync("mail.host", "smtp.чужд.bg");
        await settings.SetAsync("cash.opening", "100,00");
        var backup = await svc.CreateAsync(false);

        // Настройки на този компютър, направени след копието.
        await settings.SetAsync("update.owner", "местен-собственик");
        await settings.SetAsync("mail.host", "smtp.местен.bg");
        await settings.SetAsync("backup.mirror.dir", @"E:\Копия");
        await settings.SetAsync("cash.opening", "999,00");
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "След копието"));

        var request = await svc.ScheduleRestoreAsync(backup.FilePath);
        Assert.NotNull(svc.ScheduledRestore());
        // Заявката сама по себе си не променя нищо.
        Assert.Equal(2, (await docs.SearchAsync(new DocumentFilter())).Count);

        var outcome = await svc.ApplyScheduledRestoreAsync();

        Assert.NotNull(outcome);
        Assert.True(outcome!.Ok, outcome.Message);
        Assert.Equal(request.Source, outcome.Request.Source);
        Assert.Null(svc.ScheduledRestore());
        Assert.Equal("Преди копието", Assert.Single(await docs.SearchAsync(new DocumentFilter())).Subject);
        Assert.Contains(svc.List(), b => b.Manifest.Reason == BackupReasons.PreRestore);
        // Данните идват от копието, настройките на компютъра остават.
        Assert.Equal("100,00", await settings.GetAsync("cash.opening"));
        Assert.Equal("местен-собственик", await settings.GetAsync("update.owner"));
        Assert.Equal("smtp.местен.bg", await settings.GetAsync("mail.host"));
        Assert.Equal(@"E:\Копия", await settings.GetAsync("backup.mirror.dir"));
        Assert.Null(await svc.ApplyScheduledRestoreAsync());
    }

    [Fact]
    public async Task ScheduleRestore_ValidatesNow_AndRequiresAdministrator()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<BackupService>();
        var backup = await svc.CreateAsync(false);
        using (var zip = System.IO.Compression.ZipFile.Open(backup.FilePath, System.IO.Compression.ZipArchiveMode.Update))
        {
            zip.GetEntry("chitalium.db")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("chitalium.db").Open());
            w.Write("повредено");
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.ScheduleRestoreAsync(backup.FilePath));
        Assert.Null(svc.ScheduledRestore());

        var good = await svc.CreateAsync(false);
        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.ScheduleRestoreAsync(good.FilePath));
        Assert.Null(svc.ScheduledRestore());
    }

    [Fact]
    public async Task ScheduledRestore_CanBeCancelled()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<BackupService>();
        var backup = await svc.CreateAsync(false);
        await svc.ScheduleRestoreAsync(backup.FilePath);
        svc.CancelScheduledRestore();
        Assert.Null(svc.ScheduledRestore());
        Assert.Null(await svc.ApplyScheduledRestoreAsync());
    }
}

public class ArchiveReadOnlyTests
{
    [Fact]
    public async Task ArchivedDocument_CannotBeChanged_UntilReturnedFromArchive()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        var files = env.Get<AttachmentService>();
        var doc = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Оригинал"));
        var att = await files.AddAsync(doc.Id, env.CreateFile("a.pdf", "съдържание"));
        await docs.SetArchivedAsync(doc.Id, true);

        var edited = (await docs.GetAsync(doc.Id))!;
        edited.Subject = "Променено";
        await Assert.ThrowsAsync<ValidationException>(() => docs.UpdateAsync(edited));
        await Assert.ThrowsAsync<ValidationException>(() => docs.SetStatusAsync(doc.Id, DocumentStatus.InProgress));
        await Assert.ThrowsAsync<ValidationException>(() => files.AddAsync(doc.Id, env.CreateFile("b.pdf", "още")));
        await Assert.ThrowsAsync<ValidationException>(() => files.RemoveAsync(att.Id));
        var stored = (await docs.GetAsync(doc.Id))!;
        Assert.Equal("Оригинал", stored.Subject);
        Assert.Single(stored.Attachments);
        Assert.True(File.Exists(files.GetFullPath(att)));

        await docs.SetArchivedAsync(doc.Id, false);
        await docs.UpdateAsync(edited);
        Assert.Equal("Променено", (await docs.GetAsync(doc.Id))!.Subject);
    }
}
