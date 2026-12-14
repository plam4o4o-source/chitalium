using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class FollowUpFixTests
{
    [Fact]
    public async Task Meeting_MovedToAnotherYearOrBody_GetsNewProtocolNumber()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MeetingService>();
        var today = env.Clock.Today;
        Meeting Held(GoverningBody body, DateTime date) => new() { Body = body, Date = date, Status = MeetingStatus.Held, Agenda = "1. Отчет" };

        await svc.SaveAsync(Held(GoverningBody.Board, new DateTime(today.Year - 1, 3, 1)));
        await svc.SaveAsync(Held(GoverningBody.Board, new DateTime(today.Year - 1, 6, 1)));
        var m = await svc.SaveAsync(Held(GoverningBody.Board, today.AddDays(-3)));
        Assert.Equal(1, m.ProtocolNumber);

        // Датата е въведена грешно – заседанието е от миналата година: № 1 вече е зает там.
        m.Date = new DateTime(today.Year - 1, 12, 1);
        m = await svc.SaveAsync(m);
        Assert.Equal(3, m.ProtocolNumber);

        m.Body = GoverningBody.GeneralAssembly;
        m = await svc.SaveAsync(m);
        Assert.Equal(1, m.ProtocolNumber);
    }

    [Fact]
    public async Task Meeting_FailedSave_LeavesNoHalfWrittenRecord()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<MeetingService>();
        var m = await svc.SaveAsync(new Meeting { Body = GoverningBody.Board, Date = env.Clock.Today.AddDays(-1), Status = MeetingStatus.Held, Agenda = "1. Отчет",
            Decisions = [new MeetingDecision { Text = "Първо" }] });
        var other = await svc.SaveAsync(new Meeting { Body = GoverningBody.Board, Date = env.Clock.Today.AddDays(-2), Status = MeetingStatus.Held, Agenda = "1. Друго" });

        // Ръчно въведен зает номер: записът се отказва и решенията остават непокътнати.
        var edit = (await svc.GetAsync(m.Id))!;
        edit.ProtocolNumber = other.ProtocolNumber;
        edit.Decisions = [new MeetingDecision { Text = "Ново" }];
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(edit));
        var stored = (await svc.GetAsync(m.Id))!;
        Assert.Equal("Първо", Assert.Single(stored.Decisions).Text);
        Assert.Equal(m.ProtocolNumber, stored.ProtocolNumber);
    }

    [Fact]
    public async Task Booking_CanRunPastMidnight()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<HallService>();
        var salon = await svc.SaveHallAsync(new Hall { Name = "Салон" });
        var start = new DateTime(2026, 12, 31, 21, 0, 0);
        var b = await svc.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = start, End = start.AddHours(6), Kind = BookingKind.Rental, Title = "Нова година", Organizer = "Иван Иванов", Price = 100m });
        Assert.Equal("31.12.2026 21:00–01.01 03:00", b.TimeText);
        var ex = await Assert.ThrowsAsync<ValidationException>(() => svc.SaveBookingAsync(new HallBooking
            { HallId = salon.Id, Start = new DateTime(2027, 1, 1, 2, 0, 0), End = new DateTime(2027, 1, 1, 4, 0, 0), Kind = BookingKind.Internal, Title = "Почистване" }));
        Assert.Contains("заета", ex.Message);
        Assert.Equal("01.01.2027 09:00–24:00", new HallBooking { Start = new DateTime(2027, 1, 1, 9, 0, 0), End = new DateTime(2027, 1, 2) }.TimeText);
    }

    [Fact]
    public async Task Nsi_UndatedProject_IsCountedOnlyFromItsSubmission()
    {
        using var env = new TestEnvironment();
        var projects = env.Get<ProjectService>();
        await projects.SaveAsync(new Project { Name = "Без дати", Funder = "Община", Status = ProjectStatus.Approved, SubmittedOn = new DateTime(2026, 2, 1), Grant = 1000m });
        await projects.SaveAsync(new Project { Name = "Стар", Funder = "Фонд", Status = ProjectStatus.Completed,
            StartDate = new DateTime(2024, 1, 1), EndDate = new DateTime(2024, 12, 31), Grant = 500m });
        var nsi = env.Get<NsiReportService>();

        string Count(NsiReport r) => r.Sections.Single(s => s.Title.StartsWith("Проекти")).Rows.Single(x => x.Label == "Проекти в изпълнение през годината").Value;
        Assert.Equal("0", Count(await nsi.BuildAsync(2025)));
        var r2026 = await nsi.BuildAsync(2026);
        Assert.Equal("1", Count(r2026));
        Assert.Contains("Без въведен период", r2026.Sections.Single(s => s.Title.StartsWith("Проекти")).Rows[0].Note);
        Assert.Equal("1", Count(await nsi.BuildAsync(2024)));
    }
}
