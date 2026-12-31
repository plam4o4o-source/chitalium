using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using DocumentFormat.OpenXml.Packaging;

namespace Chitalium.Tests;

public class UserAndSecurityTests
{
    [Fact]
    public void PasswordHash_IsSaltedAndVerifiable()
    {
        var a = PasswordHasher.Hash("Parola123");
        var b = PasswordHasher.Hash("Parola123");
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("Parola123", a);
        Assert.True(PasswordHasher.Verify("Parola123", a));
        Assert.False(PasswordHasher.Verify("parola123", a));
        Assert.False(PasswordHasher.Verify("x", "garbage"));
    }

    [Fact]
    public async Task Login_LocksAfterRepeatedFailures()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        Assert.NotNull((await users.LoginAsync("admin", "admin")).User);
        for (var i = 0; i < 5; i++) Assert.Null((await users.LoginAsync("admin", "грешна")).User);

        var (locked, error) = await users.LoginAsync("admin", "admin");
        Assert.Null(locked);
        Assert.Contains("заключен", error);

        env.Clock.Now = env.Clock.Now.AddMinutes(6);
        Assert.NotNull((await users.LoginAsync("ADMIN", "admin")).User);
    }

    [Fact]
    public async Task UserManagement_EnforcesRulesAndLastAdmin()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        var clerk = await users.SaveAsync(new User { UserName = "Maria", FullName = "Мария", Role = UserRole.Clerk }, "Planina-77");
        Assert.Equal("maria", clerk.UserName);
        Assert.True(clerk.MustChangePassword);
        await Assert.ThrowsAsync<ValidationException>(() => users.SaveAsync(new User { UserName = "maria", FullName = "Друга" }, "Planina-77"));
        await Assert.ThrowsAsync<ValidationException>(() => users.SaveAsync(new User { UserName = "ivan", FullName = "Иван" }, "short"));

        var admin = (await users.GetAllAsync()).First(u => u.UserName == "admin");
        admin.Role = UserRole.Clerk;
        await Assert.ThrowsAsync<ValidationException>(() => users.SaveAsync(admin, null));

        await users.ChangePasswordAsync(clerk.Id, "Planina-77", "NovaParola456");
        Assert.NotNull((await users.LoginAsync("maria", "NovaParola456")).User);

        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => users.SaveAsync(new User { UserName = "x12", FullName = "X" }, "Planina-77"));
    }

    [Fact]
    public async Task AuditChain_DetectsTampering()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));
        var audit = env.Get<AuditService>();
        Assert.Null(await audit.VerifyChainAsync());

        await using (var db = env.Get<Chitalium.Data.IDbFactory>().Create())
        {
            var e = db.Audit.OrderBy(a => a.Id).Skip(1).First();
            e.Details = "подправено";
            await db.SaveChangesAsync();
        }
        Assert.NotNull(await audit.VerifyChainAsync());
    }
}

public class AutoLoginTests
{
    [Fact]
    public async Task AutoLogin_UsesFirstActiveAdministrator_AndAudits()
    {
        using var env = new TestEnvironment();
        var users = env.Get<UserService>();
        await users.SaveAsync(new User { UserName = "maria", FullName = "Мария", Role = UserRole.Clerk }, "Planina-77");
        await env.Get<AccessControlService>().EnableSingleUserAsync();

        var user = await users.AutoLoginAsync();
        Assert.NotNull(user);
        Assert.Equal("admin", user.UserName);
        Assert.Equal(env.Clock.Now, user.LastLoginAt);
        Assert.Contains(await env.Get<AuditService>().GetAsync(), a => a.Action == "Вход в системата (без парола)");
    }

    [Fact]
    public async Task RequireLogin_IsOnByDefault_AndBlocksAutoLogin()
    {
        using var env = new TestEnvironment();
        Assert.True(await env.Get<SettingsService>().GetBoolAsync(SettingKeys.RequireLogin, false));
        Assert.Null(await env.Get<UserService>().AutoLoginAsync());
    }
}

public class ModuleServiceTests
{
    [Fact]
    public async Task Tasks_DeadlinesAndDashboard()
    {
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var tasks = env.Get<TaskService>();
        var t = await tasks.SaveAsync(new WorkTask { Title = "Да се подготви отговор", Resolution = "За изпълнение", DocumentId = doc.Id, AssigneeId = 1, DueDate = env.Clock.Today.AddDays(-2) });
        await env.Get<ReminderService>().SaveAsync(new Reminder { Title = "Отчет към общината", DueAt = env.Clock.Today.AddDays(5) });

        var deadlines = (await env.Get<ReminderService>().GetDeadlinesAsync(30)).Where(d => d.Kind != DeadlineKind.Statutory).ToList();
        Assert.Equal(2, deadlines.Count);
        Assert.Equal(DeadlineKind.Task, deadlines[0].Kind);
        Assert.Contains("просрочено", deadlines[0].DaysText);

        var stats = await env.Get<DashboardService>().GetStatsAsync();
        Assert.Equal(1, stats.IncomingYear);
        Assert.Equal(1, stats.OverdueTasks);
        Assert.Equal(12, stats.Monthly.Count);
        Assert.Equal(1, stats.Monthly[11].Incoming);

        await tasks.SetStateAsync(t.Id, TaskState.Done);
        Assert.Single(await env.Get<ReminderService>().GetDeadlinesAsync(30), d => d.Kind != DeadlineKind.Statutory);
        Assert.Equal(0, (await env.Get<DashboardService>().GetStatsAsync()).OpenTasks);
    }

    [Fact]
    public async Task Nomenclature_PreventsDuplicateIndexAndDeletingUsedFile()
    {
        using var env = new TestEnvironment();
        var cases = env.Get<CaseFileService>();
        var first = (await cases.GetAllAsync()).First();
        await Assert.ThrowsAsync<ValidationException>(() => cases.SaveAsync(new CaseFile { Index = first.Index, Title = "Дубликат" }));

        var doc = env.NewDoc(DocumentDirection.Incoming);
        doc.CaseFileId = first.Id;
        await env.Get<DocumentService>().RegisterAsync(doc);
        await Assert.ThrowsAsync<ValidationException>(() => cases.DeleteAsync(first.Id));
        Assert.Equal(1, (await cases.CountDocumentsAsync())[first.Id]);
    }
}

public class ReportAndGeneratorTests
{
    [Fact]
    public async Task Reports_BuildAndExportInAllFormats()
    {
        using var env = new TestEnvironment();
        await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Писмо; с кавички \"x\""));
        await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));
        var svc = env.Get<ReportService>();

        foreach (var def in ReportService.Definitions)
        {
            var table = await svc.BuildAsync(def.Kind, new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
            Assert.Equal(def.Title, table.Title);
            Assert.All(table.Rows, r => Assert.Equal(table.Columns.Count, r.Length));
        }

        var incoming = await svc.BuildAsync(ReportKind.IncomingRegister, new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        Assert.Equal("ВХ-0001/12.12.2026 г.", Assert.Single(incoming.Rows)[0]);

        var dir = Path.Combine(env.Root, "out");
        Directory.CreateDirectory(dir);
        ReportService.ExportXlsx(incoming, Path.Combine(dir, "r.xlsx"));
        ReportService.ExportHtml(incoming, Path.Combine(dir, "r.html"));
        ReportService.ExportCsv(incoming, Path.Combine(dir, "r.csv"));
        Assert.True(new FileInfo(Path.Combine(dir, "r.xlsx")).Length > 1000);
        Assert.Contains("ВХ-0001", File.ReadAllText(Path.Combine(dir, "r.html")));
        Assert.Contains("\"Писмо; с кавички \"\"x\"\"\"", File.ReadAllText(Path.Combine(dir, "r.csv")));
    }

    /// <summary>Темата на писмо от непознат подател не бива да стане формула в Excel, а числата и телефоните остават същите.</summary>
    [Theory]
    [InlineData("=HYPERLINK(\"http://x\";\"Виж\")", "\"'=HYPERLINK(\"\"http://x\"\";\"\"Виж\"\")\"")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("+cmd|' /C calc'!A0", "'+cmd|' /C calc'!A0")]
    [InlineData("- точка от дневния ред", "'- точка от дневния ред")]
    [InlineData("-1 250,00", "-1 250,00")]
    [InlineData("+359 88 123 4567", "+359 88 123 4567")]
    [InlineData("-", "-")]
    [InlineData("", "")]
    [InlineData("ред\rнов", "\"ред\rнов\"")]
    public void Csv_CellsAreNeverFormulas(string cell, string expected)
    {
        using var env = new TestEnvironment();
        var file = Path.Combine(env.Root, "x.csv");
        ReportService.ExportCsv(new ReportTable { Columns = ["Тема"], Rows = { new[] { cell } } }, file);
        Assert.Equal("Тема" + Environment.NewLine + expected + Environment.NewLine, File.ReadAllText(file));
    }

    [Fact]
    public async Task Generator_CreatesWordDocumentWithLetterhead()
    {
        using var env = new TestEnvironment();
        await env.Get<SettingsService>().SetAsync(SettingKeys.OrgName, "НЧ „Васил Левски – 1922“");
        await env.Get<SettingsService>().SetAsync(SettingKeys.OrgHead, "Иван Иванов");
        var gen = env.Get<DocumentGenerator>();
        var template = DocumentGenerator.Templates.First(t => t.Id == "letter");

        await Assert.ThrowsAsync<ValidationException>(() => gen.GenerateAsync(template, new Dictionary<string, string>(), null));

        var file = await gen.GenerateAsync(template, new Dictionary<string, string>
        {
            ["recipient"] = "Кмета на Община Яворец",
            ["subject"] = "Предоставяне на зала",
            ["text"] = "Моля да ни бъде предоставена зала."
        }, "ИЗХ-0005/12.12.2026 г.");

        Assert.StartsWith(env.Paths.GeneratedDir, file);
        using var doc = WordprocessingDocument.Open(file, false);
        var text = doc.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("НЧ „ВАСИЛ ЛЕВСКИ – 1922“", text);
        Assert.Contains("Изх. № 0005/12.12.2026 г.", text);
        Assert.Contains("ОТНОСНО: Предоставяне на зала", text);
        Assert.Contains("/Иван Иванов/", text);
    }

    [Fact]
    public async Task AllTemplates_GenerateWithSampleValues()
    {
        using var env = new TestEnvironment();
        var gen = env.Get<DocumentGenerator>();
        foreach (var t in DocumentGenerator.Templates)
        {
            var values = t.Fields.ToDictionary(f => f.Key, f => "стойност " + f.Key);
            var file = await gen.GenerateAsync(t, values, null, Path.Combine(env.Paths.GeneratedDir, t.Id + ".docx"));
            using var doc = WordprocessingDocument.Open(file, false);
            Assert.DoesNotContain("{", doc.MainDocumentPart!.Document!.Body!.InnerText);
        }
    }
}
