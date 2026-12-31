using System.IO.Compression;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
namespace Chitalium.Tests;
/// <summary>Регресии от прегледа за 2.5.0: всеки тест е възпроизвеждал дефект.</summary>
public class ReviewRegressionTests
{
    [Fact]
    public async Task CorruptDb_ScheduledRestore()
    {
        using var e = new TestEnvironment();
        var b = e.Get<BackupService>();
        for (var i = 0; i < 200; i++) await e.Get<AuditService>().LogAsync("x" + i, details: new string('д', 300));
        var good = await b.CreateAsync(false);
        await b.ScheduleRestoreAsync(good.FilePath);
        SqliteConnection.ClearAllPools();
        using (var f = File.Open(e.Paths.DatabaseFile, FileMode.Open)) { f.Seek(f.Length - 4096 * 6, SeekOrigin.Begin); f.Write(Enumerable.Repeat((byte)0xAB, 4096 * 4).ToArray()); }
        var r = await b.ApplyScheduledRestoreAsync();
        Assert.True(r!.Ok, r.Message + " still pending: " + (b.ScheduledRestore() is not null));
    }
    [Fact]
    public async Task Donation_AmountFix_KeepsProject()
    {
        using var e = new TestEnvironment();
        var p = await e.Get<ProjectService>().SaveAsync(new Project { Name = "П", Funder = "Ф" });
        var ds = e.Get<DonationService>();
        var d = await ds.SaveAsync(new Donation { Date = e.Clock.Today, DonorName = "И", Amount = 50m, Account = CashAccount.Bank });
        var cash = e.Get<CashService>();
        var m = await cash.MonthAsync(CashAccount.Bank, 2026, 12);
        var c = m.Entries.Single(); c.ProjectId = p.Id; c.DocumentNumber = "ПКО-7"; await cash.SaveAsync(c);
        Assert.Equal(50m, (await e.Get<ProjectService>().GetAsync(p.Id))!.Received);
        d.Amount = 60m; await ds.SaveAsync(d);
        var n = (await cash.MonthAsync(CashAccount.Bank, 2026, 12)).Entries.Single();
        Assert.True(n.ProjectId == p.Id && n.DocumentNumber == "ПКО-7", $"project={n.ProjectId} doc={n.DocumentNumber}");
    }
    [Fact]
    public async Task DonationNumberReuse()
    {
        using var e = new TestEnvironment(); var ds = e.Get<DonationService>();
        await ds.SaveAsync(new Donation { Date = e.Clock.Today, DonorName = "А", Amount = 50m });
        var d = await ds.SaveAsync(new Donation { Date = e.Clock.Today, DonorName = "Б", Amount = 50m });
        await ds.DeleteAsync(d.Id);
        var x = await ds.SaveAsync(new Donation { Date = e.Clock.Today, DonorName = "В", Amount = 50m });
        Assert.NotEqual(d.CertificateNumber, x.CertificateNumber);
    }
    [Fact]
    public async Task Audit_SearchOlder()
    {
        using var e = new TestEnvironment(); var a = e.Get<AuditService>();
        await a.LogAsync("Изтрит член", details: "Петров");
        await using (var db = e.Get<IDbFactory>().Create()) { for (var i = 0; i < 2100; i++) db.Audit.Add(new AuditEntry { Action = "друго", Timestamp = e.Clock.Now }); await db.SaveChangesAsync(); }
        Assert.Single(await a.GetAsync(null, null, "Петров", 2000));
    }
    [Fact]
    public async Task Unpaid_PastYear_ExcludesLaterJoined()
    {
        using var e = new TestEnvironment(); var s = e.Get<MemberService>();
        await s.SaveAsync(new Member { FullName = "Нов", JoinedOn = new(2026, 5, 1) });
        var left = await s.SaveAsync(new Member { FullName = "Стар", JoinedOn = new(2020, 5, 1) });
        await s.PayAsync(left.Id, 2025, 5, new(2025, 5, 1), null);
        left.LeftOn = new(2026, 2, 1); await s.SaveAsync(left);
        var u = await s.SearchAsync(null, MemberFilter.Unpaid, 2025); var sum = await s.SummaryAsync(2025);
        Assert.True(u.Count == 0 && sum.Paid == 1, $"unpaid2025={u.Count} paid={sum.Paid} active={sum.Active} collected={sum.Collected}");
    }
    [Fact]
    public async Task FutureLastAuto()
    {
        using var e = new TestEnvironment(); var b = e.Get<BackupService>();
        var real = e.Clock.Now; e.Clock.Now = real.AddYears(3); Assert.NotNull(await b.RunAutoBackupIfDueAsync());
        e.Clock.Now = real.AddDays(40); Assert.NotNull(await b.RunAutoBackupIfDueAsync());
    }
    [Fact]
    public async Task RestoreAttachmentLocked_MessageTrue()
    {
        using var e = new TestEnvironment(); var b = e.Get<BackupService>(); var docs = e.Get<DocumentService>();
        var d = await docs.RegisterAsync(e.NewDoc(DocumentDirection.Incoming));
        var at = await e.Get<AttachmentService>().AddAsync(d.Id, e.CreateFile("a.txt", "х"));
        var z = await b.CreateAsync(true);
        await docs.RegisterAsync(e.NewDoc(DocumentDirection.Incoming));
        await b.ScheduleRestoreAsync(z.FilePath);
        RestoreOutcome? r;
        using (File.Open(e.Get<AttachmentService>().GetFullPath(at), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) r = await b.ApplyScheduledRestoreAsync();
        var n = (await docs.SearchAsync(new())).Count;
        Assert.True(r!.Ok || n == 2, $"ok={r.Ok} docs={n} msg={r.Message}");
    }
    [Fact]
    public async Task LockedTemplate_AutoBackup()
    {
        using var e = new TestEnvironment(); var b = e.Get<BackupService>();
        var t = Path.Combine(e.Root, "Templates"); Directory.CreateDirectory(t); var f = Path.Combine(t, "letterhead.docx"); File.WriteAllText(f, "x");
        using (File.Open(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        { var ex = await Record.ExceptionAsync(() => b.RunAutoBackupIfDueAsync()); Assert.True(ex is null, ex + "\nleft: " + string.Join(",", Directory.GetFiles(e.Paths.BackupsDir).Select(Path.GetFileName))); }
    }
    [Fact]
    public async Task IndexVsRemove()
    {
        using var e = new TestEnvironment(); var docs = e.Get<DocumentService>();
        var d = await docs.RegisterAsync(e.NewDoc(DocumentDirection.Incoming));
        var fs = e.Get<AttachmentService>();
        var a = await fs.AddAsync(d.Id, e.CreateFile("a.txt", "алфа")); var c = await fs.AddAsync(d.Id, e.CreateFile("b.txt", "бета"));
        await using (var db = e.Get<IDbFactory>().Create()) await db.Attachments.ExecuteUpdateAsync(s => s.SetProperty(x => x.ContentText, (string?)null));
        var slow = new AttachmentService(e.Get<IDbFactory>(), e.Paths, e.CurrentUser, e.Get<AuditService>(), e.Clock, new Hook(() => { if (!_done) { _done = true; fs.RemoveAsync(a.Id).Wait(); } }));
        var ex = await Record.ExceptionAsync(() => slow.IndexPendingAsync());
        Assert.True(ex is null, ex?.GetType().Name + " pending=" + await fs.PendingCountAsync());
    }
    private bool _done;
    sealed class Hook(Action act) : ITextExtractor { public bool CanOcr => false; public bool IsOcrCandidate(string f) => false; public string? Extract(string p, bool o = true, CancellationToken ct = default) { act(); return "т"; } }
    [Fact]
    public async Task WithdrawWhenLicenseExpired()
    {
        using var e = new TestEnvironment(); e.CurrentUser.LicenseAllowsEditing = false;
        await e.Get<MemberCardService>().WithdrawConsentAsync(1);
    }

    [Fact]
    public async Task License_FutureClockOnce_NewerKeyActivates()
    {
        using var e = new TestEnvironment(); using var iss = new TestIssuer(); var st = new MemoryLicenseStore();
        var svc = new LicenseService(new LicenseOptions(iss.PublicKey), st, new FakeMachine("m-1"), e.Clock, e.CurrentUser, e.Get<AuditService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LicenseService>.Instance);
        var real = e.Clock.Now; svc.Refresh(); e.Clock.Now = real.AddYears(4); svc.Refresh(); e.Clock.Now = real.AddDays(2);
        var t = svc.Refresh();
        var s = await svc.ActivateAsync(iss.Issue("m-1", expires: new DateOnly(2027, 12, 31), issued: new DateOnly(2026, 12, 14)));
        Assert.True(s.AllowsEditing, t.State + " -> " + s.State + ": " + s.Problem);
    }
    [Fact]
    public async Task Restore_DoesNotReviveWithdrawnConsent()
    {
        using var e = new TestEnvironment(); var c = e.Get<MemberCardService>(); var b = e.Get<BackupService>();
        var m = await e.Get<MemberService>().SaveAsync(new Member { FullName = "Иван", JoinedOn = new(2020, 1, 1) });
        await c.SaveSettingsAsync(new(true, "", "k", MemberCardCrypto.CreateActivation(TestEnvironment.CardKey, "o", new(2027, 12, 31)), "", "", "", ""));
        await c.RecordConsentAsync(m.Id, e.Clock.Today, null); await c.IssuePinAsync(m.Id);
        var z = await b.CreateAsync(false);
        await c.WithdrawConsentAsync(m.Id);
        await b.RestoreAsync(z.FilePath);
        var r = await c.SyncAsync();
        Assert.True(r.Members == 0, "sent members=" + r.Members + " " + r.Outcome);
    }

    [Fact]
    public async Task License_RolledBackClock_SameKeyDoesNotExtendTerm()
    {
        using var e = new TestEnvironment();
        using var iss = new TestIssuer();
        var svc = new LicenseService(new LicenseOptions(iss.PublicKey), new MemoryLicenseStore(), new FakeMachine("m-1"), e.Clock, e.CurrentUser,
            e.Get<AuditService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LicenseService>.Instance);
        var start = e.Clock.Now;
        svc.Refresh();
        var key = iss.Issue("m-1", expires: DateOnly.FromDateTime(start.AddDays(30)), issued: DateOnly.FromDateTime(start));
        Assert.True((await svc.ActivateAsync(key)).AllowsEditing);
        e.Clock.Now = start.AddDays(60);
        Assert.False(svc.Refresh().AllowsEditing);
        e.Clock.Now = start.AddDays(5);
        Assert.False((await svc.ActivateAsync(key)).AllowsEditing);
    }

    [Fact]
    public async Task Restore_MissingConsentWithoutWithdrawal_ComesBack()
    {
        using var e = new TestEnvironment();
        var c = e.Get<MemberCardService>();
        var b = e.Get<BackupService>();
        var m = await e.Get<MemberService>().SaveAsync(new Member { FullName = "Иван", JoinedOn = new(2020, 1, 1) });
        await c.SaveSettingsAsync(new(true, "", "k", MemberCardCrypto.CreateActivation(TestEnvironment.CardKey, "o", new(2027, 12, 31)), "", "", "", ""));
        await c.RecordConsentAsync(m.Id, e.Clock.Today, null);
        var z = await b.CreateAsync(false);
        await using (var db = e.Get<IDbFactory>().Create()) await db.MemberAccess.ExecuteDeleteAsync();
        await b.RestoreAsync(z.FilePath);
        await using (var db = e.Get<IDbFactory>().Create()) Assert.Equal(1, await db.MemberAccess.CountAsync());
    }

    [Fact]
    public async Task Backup_SkipsWordOwnerFiles_AndLeavesNoPartial()
    {
        using var e = new TestEnvironment();
        var dir = Path.Combine(e.Root, "Templates");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "letterhead.docx"), "x");
        File.WriteAllText(Path.Combine(dir, "~$tterhead.docx"), "x");
        var b = await e.Get<BackupService>().CreateAsync(false);
        using var zip = ZipFile.OpenRead(b.FilePath);
        Assert.Equal(["Templates/letterhead.docx"], zip.Entries.Select(x => x.FullName).Where(x => x.StartsWith("Templates/")));
        Assert.Empty(Directory.GetFiles(e.Paths.BackupsDir, "*.partial"));
    }
}
