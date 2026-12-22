using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using DocumentFormat.OpenXml.Packaging;

namespace Chitalium.Tests;

public class MemberTests
{
    [Fact]
    public async Task Save_AssignsNumbers_RejectsDuplicates()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MemberService>();
        var a = await svc.SaveAsync(new Member { FullName = "Иван Петров", JoinedOn = env.Clock.Today });
        var b = await svc.SaveAsync(new Member { FullName = "Мария Георгиева", JoinedOn = env.Clock.Today });
        Assert.Equal(1, a.Number);
        Assert.Equal(2, b.Number);
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(new Member { Number = 2, FullName = "Друг", JoinedOn = env.Clock.Today }));
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(new Member { FullName = " ", JoinedOn = env.Clock.Today }));
    }

    [Fact]
    public async Task Dues_PayOncePerYear_FiltersAndSummary()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MemberService>();
        var a = await svc.SaveAsync(new Member { FullName = "Иван Петров", JoinedOn = env.Clock.Today });
        var b = await svc.SaveAsync(new Member { FullName = "Мария Георгиева", JoinedOn = env.Clock.Today });
        var year = env.Clock.Today.Year;

        await svc.PayAsync(a.Id, year, 10m, env.Clock.Today, "К-15");
        await Assert.ThrowsAsync<ValidationException>(() => svc.PayAsync(a.Id, year, 10m, env.Clock.Today, null));
        await Assert.ThrowsAsync<ValidationException>(() => svc.PayAsync(b.Id, year, 0m, env.Clock.Today, null));

        Assert.Equal([b.Id], (await svc.SearchAsync(null, MemberFilter.Unpaid, year)).Select(m => m.Id));
        Assert.Equal([a.Id], (await svc.SearchAsync(null, MemberFilter.Paid, year)).Select(m => m.Id));
        var s = await svc.SummaryAsync(year);
        Assert.Equal((2, 1, 1, 10m), (s.Active, s.Paid, s.Unpaid, s.Collected));

        // Член с платен внос не се изтрива – отписва се.
        await Assert.ThrowsAsync<ValidationException>(() => svc.DeleteAsync(a.Id));
        a.LeftOn = env.Clock.Today;
        await svc.SaveAsync(a);
        Assert.Equal([b.Id], (await svc.SearchAsync(null, MemberFilter.Active, year)).Select(m => m.Id));
        Assert.Equal([a.Id], (await svc.SearchAsync(null, MemberFilter.Left, year)).Select(m => m.Id));
    }

    [Fact]
    public async Task DefaultDues_RoundTrips()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MemberService>();
        await svc.SetDefaultDuesAsync(12.5m);
        Assert.Equal(12.5m, await svc.DefaultDuesAsync());
    }
}

public class MeetingTests
{
    private static Meeting Held(TestEnvironment env, GoverningBody body, DateTime date, params string[] decisions) => new()
    {
        Body = body, Date = date, Status = MeetingStatus.Held, Agenda = "1. Отчет\n2. Разни", Place = "салона",
        Decisions = decisions.Select(t => new MeetingDecision { Text = t }).ToList()
    };

    [Fact]
    public async Task Protocols_NumberedPerBodyAndYear_DecisionsNumbered()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MeetingService>();
        var day = env.Clock.Today;
        var m1 = await svc.SaveAsync(Held(env, GoverningBody.Board, day.AddDays(-30), "Приема отчета", "", "Насрочва общо събрание"));
        var m2 = await svc.SaveAsync(Held(env, GoverningBody.Board, day.AddDays(-10), "Решение"));
        var ga = await svc.SaveAsync(Held(env, GoverningBody.GeneralAssembly, day.AddDays(-5), "Избира настоятелство"));
        var last = await svc.SaveAsync(Held(env, GoverningBody.Board, new DateTime(day.Year - 1, 12, 1), "Миналогодишно"));

        Assert.Equal(1, m1.ProtocolNumber);
        Assert.Equal(2, m2.ProtocolNumber);
        Assert.Equal(1, ga.ProtocolNumber);
        Assert.Equal(1, last.ProtocolNumber);
        var loaded = (await svc.GetAsync(m1.Id))!;
        Assert.Equal([1, 2], loaded.Decisions.Select(d => d.Number));
        Assert.Equal("Насрочва общо събрание", loaded.Decisions[1].Text);

        // Повторното записване не сменя номера.
        loaded.Notes = "бележка";
        Assert.Equal(1, (await svc.SaveAsync(loaded)).ProtocolNumber);
        Assert.Equal(2, (await svc.GetAsync(m1.Id))!.Decisions.Count);
    }

    [Fact]
    public async Task Validation_DecisionsOnlyForHeld_NoFutureHeld_ClerkCannotDeleteHeld()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MeetingService>();
        var planned = new Meeting { Body = GoverningBody.Board, Date = env.Clock.Today.AddDays(5), Agenda = "1. Бюджет", Decisions = [new() { Text = "x" }] };
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(planned));
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(Held(env, GoverningBody.Board, env.Clock.Today.AddDays(3))));

        var held = await svc.SaveAsync(Held(env, GoverningBody.Board, env.Clock.Today.AddDays(-1), "Решение"));
        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.DeleteAsync(held.Id));
    }

    [Fact]
    public async Task Deadlines_IncludeDecisionsMandatesAndStatutory()
    {
        using var env = new TestEnvironment();
        var meetings = env.Get<MeetingService>();
        var reminders = env.Get<ReminderService>();
        var today = env.Clock.Today; // 12.12.2026

        var m = Held(env, GoverningBody.Board, today.AddDays(-3), "Ремонт на покрива");
        m.Decisions[0].DueDate = today.AddDays(10);
        m.Decisions[0].Responsible = "Председателят";
        await meetings.SaveAsync(m);
        await meetings.SaveMemberAsync(new BodyMember { Body = GoverningBody.Board, Name = "Иван Петров", Position = "Председател", MandateFrom = today.AddYears(-3), MandateTo = today.AddDays(45) });

        var items = await reminders.GetDeadlinesAsync(30);
        var decision = Assert.Single(items, i => i.Kind == DeadlineKind.Decision);
        Assert.Contains("Ремонт на покрива", decision.Details);
        Assert.Single(items, i => i.Kind == DeadlineKind.Mandate && i.Details == "Иван Петров");
        // 10 ноември е минал преди 32 дни и не е отбелязан – показва се като просрочен.
        var plan = Assert.Single(items, i => i.Kind == DeadlineKind.Statutory);
        Assert.Equal(new DateTime(2026, 11, 10), plan.DueDate);
        Assert.True(plan.IsOverdue);

        await meetings.CompleteDecisionAsync(decision.RefId);
        await reminders.CompleteStatutoryAsync(plan.Code!, plan.RefId);
        items = await reminders.GetDeadlinesAsync(30);
        Assert.DoesNotContain(items, i => i.Kind is DeadlineKind.Decision or DeadlineKind.Statutory);

        // По-нататък (до 11.04.2027): справките към НАП, годишният отчет пред общото събрание и докладът до кмета.
        var next = (await reminders.GetDeadlinesAsync(120)).Where(i => i.Kind == DeadlineKind.Statutory).OrderBy(i => i.DueDate).ToList();
        Assert.Equal(["zddfl-73", "znch-annual", "znch-report"], next.Select(i => i.Code));
        Assert.Equal([new DateTime(2027, 2, 28), new DateTime(2027, 3, 30), new DateTime(2027, 3, 31)], next.Select(i => i.DueDate));

        // Целият календар: 7 срока, с различни кодове, всеки с правно основание и валидна дата.
        Assert.Equal(7, StatutoryDeadlines.All.Count);
        Assert.Equal(7, StatutoryDeadlines.All.Select(d => d.Code).Distinct().Count());
        Assert.All(StatutoryDeadlines.All, d =>
        {
            Assert.Contains("чл.", d.Details, StringComparison.OrdinalIgnoreCase);
            _ = new DateTime(2027, d.Month, d.Day);
        });
        var year = (await reminders.GetDeadlinesAsync(366)).Where(i => i.Kind == DeadlineKind.Statutory).ToList();
        Assert.Equal(7, year.Count);
    }
}

public class ChitalishteDocumentTests
{
    private static string Text(string file)
    {
        using var doc = WordprocessingDocument.Open(file, false);
        return doc.MainDocumentPart!.Document!.Body!.InnerText;
    }

    [Fact]
    public async Task InvitationProtocolAndAnnualReport_AreAssembledFromData()
    {
        using var env = new TestEnvironment();
        var today = env.Clock.Today;
        var meetings = env.Get<MeetingService>();
        var docs = env.Get<ChitalishteDocuments>();

        var planned = await meetings.SaveAsync(new Meeting
        {
            Body = GoverningBody.GeneralAssembly, Date = today.AddDays(20).AddHours(17.5), Place = "салона на читалището",
            Agenda = "1. Отчет за дейността\n2) Избор на настоятелство\n- Разни"
        });
        var invitation = Text(await docs.InvitationAsync(planned));
        Assert.Contains("ПОКАНА", invitation);
        Assert.Contains("свиква общо събрание", invitation);
        Assert.Contains("1. Отчет за дейността", invitation);
        Assert.Contains("2. Избор на настоятелство", invitation);
        Assert.Contains("3. Разни", invitation);
        Assert.Contains("17:30", invitation);
        await Assert.ThrowsAsync<ValidationException>(() => docs.ProtocolAsync(planned));

        var held = await meetings.SaveAsync(new Meeting
        {
            Body = GoverningBody.Board, Date = today.AddDays(-2).AddHours(18), Status = MeetingStatus.Held, Agenda = "Бюджет", Present = 5, Members = 7,
            Chair = "Иван Петров", Decisions = [new() { Text = "Приема бюджета", Vote = "за – 5" }]
        });
        var protocol = Text(await docs.ProtocolAsync(held));
        Assert.Contains("ПРОТОКОЛ № 1", protocol);
        Assert.Contains("Присъстваха 5 от общо 7 членове.", protocol);
        Assert.Contains("РЕШЕНИЕ № 1", protocol);
        Assert.Contains("Приема бюджета", protocol);

        var members = env.Get<MemberService>();
        var a = await members.SaveAsync(new Member { FullName = "Иван Петров", JoinedOn = today.AddYears(-5) });
        await members.SaveAsync(new Member { FullName = "Нов член", JoinedOn = today.AddDays(-40), Kind = MemberKind.Supporting });
        await members.PayAsync(a.Id, today.Year, 10m, today, null);
        var activities = env.Get<ActivityService>();
        var group = await activities.SaveGroupAsync(new ActivityGroup { Name = "Танцов състав „Изворче“", Leader = "Г. Иванова", Participants = 18 });
        await activities.SaveEventAsync(new CulturalEvent { Title = "Коледен концерт", Date = today.AddDays(-1), Kind = EventKind.Concert, GroupId = group.Id, Audience = 120, Awards = "Грамота" });
        await activities.SaveEventAsync(new CulturalEvent { Title = "Миналогодишна изложба", Date = today.AddYears(-1), Kind = EventKind.Exhibition });

        var report = Text(await docs.AnnualReportAsync(today.Year));
        Assert.Contains($"през {today.Year} г.", report);
        Assert.Contains("читалището има 2 членове", report);
        Assert.Contains("приети 1", report);
        Assert.Contains("платили 1 членове", report);
        Assert.Contains("Танцов състав „Изворче“", report);
        Assert.Contains("Осъществени са 1 прояви с общо 120 посетители", report);
        Assert.Contains("Коледен концерт", report);
        Assert.DoesNotContain("Миналогодишна изложба", report);
        Assert.Contains("Настоятелство: проведени заседания – 1, взети решения – 1.", report);
        Assert.Contains("Изразходвани средства", report);
    }

    [Fact]
    public async Task NewReports_Build()
    {
        using var env = new TestEnvironment();
        var members = env.Get<MemberService>();
        var m = await members.SaveAsync(new Member { FullName = "Иван Петров", JoinedOn = env.Clock.Today });
        await members.PayAsync(m.Id, env.Clock.Today.Year, 10m, env.Clock.Today, "15");
        var reports = env.Get<ReportService>();
        var from = new DateTime(env.Clock.Today.Year, 1, 1);
        foreach (var kind in new[] { ReportKind.Members, ReportKind.Dues, ReportKind.Decisions, ReportKind.Events })
            Assert.NotNull(await reports.BuildAsync(kind, from, env.Clock.Today));
        var members2 = await reports.BuildAsync(ReportKind.Members, from, env.Clock.Today);
        Assert.Equal("платен", members2.Rows[0][6]);
        var dues = await reports.BuildAsync(ReportKind.Dues, from, env.Clock.Today);
        Assert.Equal("10,00", dues.Rows[^1][4]);
    }
}
