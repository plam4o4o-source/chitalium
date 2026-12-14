using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class IncomingRegistrationTests
{
    [Fact]
    public async Task Register_AssignsNumberIndexAndAuditEntry()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));

        Assert.Equal(1, doc.Number);
        Assert.Equal(2026, doc.Year);
        Assert.Equal("ВХ-0001/12.12.2026 г.", doc.RegIndex);
        Assert.Equal("admin", doc.CreatedBy);

        var loaded = await env.Get<DocumentService>().GetAsync(doc.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Община Яворец", loaded.Correspondent);
        Assert.Contains(await env.Get<AuditService>().GetAsync(), a => a.EntityId == doc.Id && a.Action.Contains("Регистриран"));
    }

    [Fact]
    public async Task Register_RequiresSubjectAndSender()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        await Assert.ThrowsAsync<ValidationException>(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, subject: " ")));
        await Assert.ThrowsAsync<ValidationException>(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, correspondent: "")));
        Assert.Empty(await svc.SearchAsync(new DocumentFilter()));
    }

    [Fact]
    public async Task FailedRegistration_DoesNotConsumeNumber()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        await Assert.ThrowsAsync<ValidationException>(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, subject: "")));
        var doc = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        Assert.Equal(1, doc.Number);
    }

    [Fact]
    public async Task Update_KeepsNumberAndDate()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var doc = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        doc.Subject = "Променено относно";
        doc.Number = 99;
        doc.RegIndex = "ВХ-0099/01.01.2020 г.";
        doc.Status = DocumentStatus.InProgress;
        await svc.UpdateAsync(doc);

        var loaded = await svc.GetAsync(doc.Id);
        Assert.Equal("Променено относно", loaded!.Subject);
        Assert.Equal(1, loaded.Number);
        Assert.Equal("ВХ-0001/12.12.2026 г.", loaded.RegIndex);
        Assert.Equal(DocumentStatus.InProgress, loaded.Status);
    }

    [Fact]
    public async Task Reader_CannotRegisterOrModify()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var doc = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.UpdateAsync(doc));
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.SetArchivedAsync(doc.Id, true));
        Assert.Single(await svc.SearchAsync(new DocumentFilter()));
    }
}

public class OutgoingRegistrationTests
{
    [Fact]
    public async Task Register_UsesOutgoingPrefix()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Outgoing, "Отговор на писмо", "Министерство на културата"));
        Assert.Equal("ИЗХ-0001/12.12.2026 г.", doc.RegIndex);
    }

    [Fact]
    public async Task Reply_LinksToIncomingDocument()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var incoming = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var reply = env.NewDoc(DocumentDirection.Outgoing, "Отговор");
        reply.RelatedDocumentId = incoming.Id;
        reply = await svc.RegisterAsync(reply);

        var loaded = await svc.GetAsync(reply.Id);
        Assert.Equal(incoming.RegIndex, loaded!.RelatedDocument!.RegIndex);
    }

    [Fact]
    public async Task ReturnReceipt_OnlyForOutgoing_AndValidatesDelivery()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        var receipts = env.Get<ReceiptService>();
        var incoming = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var outgoing = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));

        await Assert.ThrowsAsync<ValidationException>(() => receipts.SaveAsync(new ReturnReceipt
            { DocumentId = incoming.Id, Recipient = "Община", SentDate = env.Clock.Today }));

        var r = await receipts.SaveAsync(new ReturnReceipt
            { DocumentId = outgoing.Id, Recipient = "Община Яворец", TrackingNumber = "PS1234567890BG", SentDate = env.Clock.Today });
        r.Status = ReceiptStatus.Delivered;
        await Assert.ThrowsAsync<ValidationException>(() => receipts.SaveAsync(r));
        r.ReceivedDate = env.Clock.Today.AddDays(2);
        r.ReceivedBy = "И. Петров";
        await receipts.SaveAsync(r);

        var found = Assert.Single(await receipts.SearchAsync("ps123"));
        Assert.Equal(ReceiptStatus.Delivered, found.Status);
        Assert.Equal(outgoing.RegIndex, found.Document!.RegIndex);
    }

    [Fact]
    public async Task Archive_MovesDocumentOutOfActiveRegister()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var doc = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));
        await svc.SetArchivedAsync(doc.Id, true);

        Assert.Empty(await svc.SearchAsync(new DocumentFilter()));
        var archived = Assert.Single(await svc.SearchAsync(new DocumentFilter { Archived = true }));
        Assert.Equal(DocumentStatus.Completed, archived.Status);

        await svc.SetArchivedAsync(doc.Id, false);
        Assert.Single(await svc.SearchAsync(new DocumentFilter()));
    }
}

public class NumberingTests
{
    [Theory]
    [InlineData(DocumentDirection.Incoming, 1, "ВХ-0001/12.12.2026 г.")]
    [InlineData(DocumentDirection.Outgoing, 1, "ИЗХ-0001/12.12.2026 г.")]
    [InlineData(DocumentDirection.Incoming, 345, "ВХ-0345/12.12.2026 г.")]
    [InlineData(DocumentDirection.Outgoing, 12345, "ИЗХ-12345/12.12.2026 г.")]
    public void Format_MatchesSpecification(DocumentDirection direction, int number, string expected) =>
        Assert.Equal(expected, RegistryIndex.Format(direction, number, new DateTime(2026, 12, 12)));

    [Fact]
    public void Format_DoesNotDependOnCurrentCulture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("ВХ-0007/05.01.2027 г.", RegistryIndex.Format(DocumentDirection.Incoming, 7, new DateTime(2027, 1, 5)));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Registers_AreNumberedIndependently()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var in1 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var in2 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var out1 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));
        var in3 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var out2 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));

        Assert.Equal([1, 2, 3], new[] { in1.Number, in2.Number, in3.Number });
        Assert.Equal([1, 2], new[] { out1.Number, out2.Number });
    }

    [Fact]
    public async Task Numbering_RestartsEveryCalendarYear()
    {
        using var env = new TestEnvironment();
        env.Clock.Now = new DateTime(2027, 1, 5, 10, 0, 0);
        var svc = env.Get<DocumentService>();
        await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2026, 12, 30)));
        var last2026 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2026, 12, 31)));
        var first2027 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2027, 1, 2)));
        var second2027 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2027, 1, 3)));
        var late2026 = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2026, 12, 31)));

        Assert.Equal("ВХ-0002/31.12.2026 г.", last2026.RegIndex);
        Assert.Equal("ВХ-0001/02.01.2027 г.", first2027.RegIndex);
        Assert.Equal("ВХ-0002/03.01.2027 г.", second2027.RegIndex);
        Assert.Equal(3, late2026.Number);
    }

    [Fact]
    public async Task Registration_RejectsFutureAndOutOfOrderDates()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        await Assert.ThrowsAsync<ValidationException>(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2027, 1, 5))));
        await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2026, 12, 10)));
        await Assert.ThrowsAsync<ValidationException>(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, date: new DateTime(2026, 12, 9))));
        await svc.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing, date: new DateTime(2026, 12, 1))); // другият регистър е отделен
    }

    [Fact]
    public async Task ConcurrentRegistration_ProducesUniqueConsecutiveNumbers()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var docs = await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
            Task.Run(() => svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, $"Документ {i}")))));
        Assert.Equal(Enumerable.Range(1, 25), docs.Select(d => d.Number).OrderBy(n => n));
    }

    [Fact]
    public async Task Preview_ShowsNextNumberWithoutConsumingIt()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        Assert.Equal("ВХ-0001/12.12.2026 г.", await svc.PreviewNextIndexAsync(DocumentDirection.Incoming, env.Clock.Today));
        Assert.Equal("ВХ-0001/12.12.2026 г.", await svc.PreviewNextIndexAsync(DocumentDirection.Incoming, env.Clock.Today));
        var doc = await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        Assert.Equal(1, doc.Number);
        Assert.Equal("ВХ-0002/12.12.2026 г.", await svc.PreviewNextIndexAsync(DocumentDirection.Incoming, env.Clock.Today));
    }
}

public class SearchTests
{
    private static async Task<TestEnvironment> SeedAsync()
    {
        var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Покана за общо събрание", "Община Яворец", new DateTime(2026, 3, 1)));
        await svc.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Заявление за членство", "Иван Петров", new DateTime(2026, 6, 15)));
        await svc.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing, "Отчет за дейността през 2025 г.", "Министерство на културата", new DateTime(2026, 6, 20)));
        return env;
    }

    [Theory]
    [InlineData("покана", 1)]
    [InlineData("ПОКАНА", 1)]
    [InlineData("яворец", 1)]
    [InlineData("МИНИСТЕРСТВО култура", 1)]
    [InlineData("ВХ-0002", 1)]
    [InlineData("за", 3)]
    [InlineData("несъществуващо", 0)]
    public async Task TextSearch_IsCaseInsensitiveForCyrillic(string text, int expected)
    {
        using var env = await SeedAsync();
        Assert.Equal(expected, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter { Text = text })).Count);
    }

    [Fact]
    public async Task Filters_ByDirectionPeriodAndStatus()
    {
        using var env = await SeedAsync();
        var svc = env.Get<DocumentService>();
        Assert.Equal(2, (await svc.SearchAsync(new DocumentFilter { Direction = DocumentDirection.Incoming })).Count);
        Assert.Equal(2, (await svc.SearchAsync(new DocumentFilter { From = new DateTime(2026, 6, 1), To = new DateTime(2026, 6, 20) })).Count);
        Assert.Single(await svc.SearchAsync(new DocumentFilter { From = new DateTime(2026, 6, 16) }));
        Assert.Empty(await svc.SearchAsync(new DocumentFilter { Status = DocumentStatus.Completed }));
    }

    [Fact]
    public async Task OverdueFilter_FindsOnlyOpenDocumentsPastDueDate()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<DocumentService>();
        var late = env.NewDoc(DocumentDirection.Incoming, "Просрочен");
        late.DueDate = env.Clock.Today.AddDays(-1);
        var done = env.NewDoc(DocumentDirection.Incoming, "Приключен");
        done.DueDate = env.Clock.Today.AddDays(-5);
        done.Status = DocumentStatus.Completed;
        var future = env.NewDoc(DocumentDirection.Incoming, "Бъдещ");
        future.DueDate = env.Clock.Today.AddDays(3);
        foreach (var d in new[] { late, done, future }) await svc.RegisterAsync(d);

        var overdue = Assert.Single(await svc.SearchAsync(new DocumentFilter { OverdueOnly = true }));
        Assert.Equal("Просрочен", overdue.Subject);

        var deadlines = (await env.Get<ReminderService>().GetDeadlinesAsync(7)).Where(d => d.Kind != DeadlineKind.Statutory).ToList();
        Assert.Equal(2, deadlines.Count);
        Assert.True(deadlines[0].IsOverdue);
    }

    [Fact]
    public async Task GlobalSearch_FindsDocumentsContactsAndTasks()
    {
        using var env = await SeedAsync();
        await env.Get<ContactService>().SaveAsync(new Contact { Name = "Община Яворец", City = "Яворец", Email = "obshtina@example.bg" });
        await env.Get<TaskService>().SaveAsync(new WorkTask { Title = "Подготовка на отговор до общината" });

        var hits = await env.Get<DashboardService>().SearchAsync("ОБЩИНА");
        Assert.Contains(hits, h => h.Kind.Contains("документ"));
        Assert.Contains(hits, h => h.Kind == "Контакт");
        Assert.Contains(hits, h => h.Kind == "Задача");
        Assert.Empty(await env.Get<DashboardService>().SearchAsync("   "));
    }

    [Fact]
    public async Task ContactSearch_MatchesAnyField()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<ContactService>();
        await svc.SaveAsync(new Contact { Name = "НЧ „Просвета“", City = "Габрово", Phone = "066 123456" });
        await svc.SaveAsync(new Contact { Name = "Мария Георгиева", Type = ContactType.Person, Email = "maria@example.bg" });

        Assert.Single(await svc.SearchAsync("габрово"));
        Assert.Single(await svc.SearchAsync("MARIA@"));
        Assert.Single(await svc.SearchAsync(null, ContactType.Person));
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(new Contact { Name = "Х", Email = "невалиден" }));
    }
}

public class FileStorageTests
{
    [Fact]
    public async Task Attach_CopiesFileIntoStoreWithChecksum()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var source = env.CreateFile("писмо.pdf", "съдържание на сканирания документ");
        var svc = env.Get<AttachmentService>();

        var att = await svc.AddAsync(doc.Id, source);

        var stored = svc.GetFullPath(att);
        Assert.True(File.Exists(stored));
        Assert.StartsWith(env.Paths.AttachmentsDir, stored);
        Assert.Equal("писмо.pdf", att.FileName);
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(stored));
        Assert.Equal(await Hashing.Sha256FileAsync(source), att.Sha256);
        Assert.True(await svc.VerifyAsync(att));

        File.Delete(source); // оригиналът вече не е нужен
        Assert.Single((await env.Get<DocumentService>().GetAsync(doc.Id))!.Attachments);
        Assert.True(await svc.VerifyAsync(att));
    }

    [Fact]
    public async Task SameFileNameTwice_DoesNotOverwrite()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var svc = env.Get<AttachmentService>();
        var a = await svc.AddAsync(doc.Id, env.CreateFile("scan.pdf", "първа версия"));
        var b = await svc.AddAsync(doc.Id, env.CreateFile("scan.pdf", "втора версия"));

        Assert.NotEqual(a.StoredPath, b.StoredPath);
        Assert.Equal("първа версия", File.ReadAllText(svc.GetFullPath(a)));
        Assert.Equal("втора версия", File.ReadAllText(svc.GetFullPath(b)));
    }

    [Fact]
    public async Task IntegrityCheck_DetectsModifiedAndMissingFiles()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var svc = env.Get<AttachmentService>();
        var ok = await svc.AddAsync(doc.Id, env.CreateFile("a.txt", "непроменен"));
        var modified = await svc.AddAsync(doc.Id, env.CreateFile("b.txt", "оригинал"));
        var missing = await svc.AddAsync(doc.Id, env.CreateFile("c.txt", "ще бъде изтрит"));

        File.WriteAllText(svc.GetFullPath(modified), "подменено съдържание");
        File.Delete(svc.GetFullPath(missing));

        var (total, damaged) = await svc.VerifyAllAsync();
        Assert.Equal(3, total);
        Assert.Equal(new[] { modified.Id, missing.Id }.Order(), damaged.Select(d => d.Id).Order());
        Assert.True(await svc.VerifyAsync(ok));
    }

    [Fact]
    public async Task Remove_DeletesRecordAndFile()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var svc = env.Get<AttachmentService>();
        var att = await svc.AddAsync(doc.Id, env.CreateFile("a.txt", "x"));
        var path = svc.GetFullPath(att);

        await svc.RemoveAsync(att.Id);

        Assert.False(File.Exists(path));
        Assert.Empty((await env.Get<DocumentService>().GetAsync(doc.Id))!.Attachments);
    }

    [Fact]
    public async Task Attach_RejectsMissingFileAndReadOnlyUser()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var svc = env.Get<AttachmentService>();
        await Assert.ThrowsAsync<ValidationException>(() => svc.AddAsync(doc.Id, Path.Combine(env.Root, "няма-такъв.pdf")));
        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.AddAsync(doc.Id, env.CreateFile("a.txt", "x")));
    }
}
