using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using ClosedXML.Excel;

namespace Chitalium.Tests;

public class HallTests
{
    private static DateTime D(int month, int day, int hour) => new(2026, month, day, hour, 0, 0);

    private static async Task<(TestEnvironment Env, HallService Svc, Hall Salon)> SetupAsync()
    {
        var env = new TestEnvironment();
        var svc = env.Get<HallService>();
        var salon = await svc.SaveHallAsync(new Hall { Name = "Голям салон", Capacity = 150, HourlyRate = 20m });
        return (env, svc, salon);
    }

    private static HallBooking Rent(Hall h, DateTime start, int hours, decimal price = 60m) =>
        new() { HallId = h.Id, Start = start, End = start.AddHours(hours), Kind = BookingKind.Rental, Title = "Тържество", Organizer = "Иван Иванов", Price = price };

    [Fact]
    public async Task Booking_RejectsOverlapInSameHall_AllowsAdjacentAndOtherHall()
    {
        var (env, svc, salon) = await SetupAsync();
        using var _ = env;
        await svc.SaveBookingAsync(Rent(salon, D(12, 20, 18), 3));
        var ex = await Assert.ThrowsAsync<ValidationException>(() => svc.SaveBookingAsync(Rent(salon, D(12, 20, 20), 2)));
        Assert.Contains("заета", ex.Message);
        await svc.SaveBookingAsync(Rent(salon, D(12, 20, 21), 2)); // започва точно когато другата свършва
        var lib = await svc.SaveHallAsync(new Hall { Name = "Библиотека" });
        await svc.SaveBookingAsync(Rent(lib, D(12, 20, 19), 2));
        Assert.Equal(3, (await svc.BookingsAsync(new DateTime(2026, 12, 20), new DateTime(2026, 12, 20))).Count);
    }

    [Fact]
    public async Task Booking_Validation()
    {
        var (env, svc, salon) = await SetupAsync();
        using var _ = env;
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveBookingAsync(Rent(salon, D(12, 20, 18), 0)));
        var noOrganizer = Rent(salon, D(12, 20, 18), 2);
        noOrganizer.Organizer = " ";
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveBookingAsync(noOrganizer));
        var internalOne = Rent(salon, D(12, 21, 18), 2, 99m);
        internalOne.Kind = BookingKind.Internal;
        internalOne.Organizer = null;
        Assert.Equal(0m, (await svc.SaveBookingAsync(internalOne)).Price);
        Assert.Equal(50m, HallService.SuggestedPrice(salon, D(12, 1, 18), D(12, 1, 18).AddMinutes(150)));
        await Assert.ThrowsAsync<ValidationException>(() => svc.DeleteHallAsync(salon.Id));
    }

    [Fact]
    public async Task RepeatWeekly_SkipsBusyWeeks()
    {
        var (env, svc, salon) = await SetupAsync();
        using var _ = env;
        var first = await svc.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = D(12, 1, 18), End = D(12, 1, 20), Kind = BookingKind.Internal, Title = "Репетиция" });
        await svc.SaveBookingAsync(Rent(salon, D(12, 15, 19), 3));
        var (created, skipped) = await svc.RepeatWeeklyAsync(first.Id, new DateTime(2026, 12, 29));
        Assert.Equal(3, created); // 8, 22, 29 декември
        Assert.Equal([new DateTime(2026, 12, 15)], skipped.Select(d => d.Date));
        await Assert.ThrowsAsync<ValidationException>(() => svc.RepeatWeeklyAsync(first.Id, new DateTime(2028, 1, 1)));
    }

    [Fact]
    public async Task Pay_PostsToCashBook_CancelRemovesIt_LockedMonthBlocks()
    {
        var (env, svc, salon) = await SetupAsync();
        using var _ = env;
        var cash = env.Get<CashService>();
        var b = await svc.SaveBookingAsync(Rent(salon, D(11, 7, 12), 3, 75m));
        Assert.Single(await svc.UnpaidAsync());

        await svc.PayAsync(b.Id, new DateTime(2026, 11, 7), CashAccount.Cash, "ПКО-1");
        var entry = Assert.Single((await cash.MonthAsync(CashAccount.Cash, 2026, 11)).Entries);
        Assert.Equal(75m, entry.Amount);
        Assert.Equal(HallService.RentCategory, entry.Category);
        Assert.Equal(b.Id, entry.BookingId);
        Assert.Empty(await svc.UnpaidAsync());

        // платеният наем не се трие, цената не се променя, а касовият запис не се трие отделно
        await Assert.ThrowsAsync<ValidationException>(() => svc.DeleteBookingAsync(b.Id));
        var changed = (await svc.GetAsync(b.Id))!;
        changed.Price = 10m;
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveBookingAsync(changed));
        await Assert.ThrowsAsync<ValidationException>(() => cash.DeleteAsync(entry.Id));
        var renamed = (await svc.GetAsync(b.Id))!;
        renamed.Organizer = "Мария Иванова";
        await svc.SaveBookingAsync(renamed);
        Assert.Equal("Мария Иванова", (await cash.GetAsync(entry.Id))!.Counterparty);

        await cash.CloseMonthAsync(CashAccount.Cash, 2026, 11);
        await Assert.ThrowsAsync<ValidationException>(() => svc.CancelPaymentAsync(b.Id));
        await cash.ReopenMonthAsync(CashAccount.Cash, 2026, 11);
        await svc.CancelPaymentAsync(b.Id);
        Assert.Empty((await cash.MonthAsync(CashAccount.Cash, 2026, 11)).Entries);
        await svc.DeleteBookingAsync(b.Id);
    }

    [Fact]
    public async Task Pay_RejectsInternalAndFuture()
    {
        var (env, svc, salon) = await SetupAsync();
        using var _ = env;
        var own = await svc.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = D(12, 2, 18), End = D(12, 2, 19), Kind = BookingKind.Internal, Title = "Сбирка" });
        await Assert.ThrowsAsync<ValidationException>(() => svc.PayAsync(own.Id, new DateTime(2026, 12, 2), CashAccount.Cash, null));
        var rent = await svc.SaveBookingAsync(Rent(salon, D(12, 3, 18), 1));
        await Assert.ThrowsAsync<ValidationException>(() => svc.PayAsync(rent.Id, new DateTime(2026, 12, 30), CashAccount.Cash, null));
    }

    [Theory]
    [InlineData("18:00", 18, 0)]
    [InlineData("9", 9, 0)]
    [InlineData("18.30", 18, 30)]
    [InlineData("24:00", 24, 0)]
    public void TryTime_Parses(string text, int h, int m)
    {
        Assert.True(HallService.TryParseTime(text, out var t));
        Assert.Equal(TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m), t);
    }

    [Theory]
    [InlineData("25:00")]
    [InlineData("18:75")]
    [InlineData("утре")]
    [InlineData("")]
    public void TryTime_Rejects(string text) => Assert.False(HallService.TryParseTime(text, out _));
}

public class VolunteerTests
{
    [Fact]
    public async Task Save_ValidatesAndTotalsPerVolunteer()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<VolunteerService>();
        VolunteerWork W(string name, int month, int day, decimal hours) =>
            new() { VolunteerName = name, Date = new DateTime(2026, month, day), Hours = hours, Activity = "Подреждане на салона" };

        await svc.SaveAsync(W("Петя  Стоянова", 10, 1, 2));
        await svc.SaveAsync(W("петя стоянова", 11, 5, 1.25m));
        await svc.SaveAsync(W("Иван Петров", 11, 6, 6));
        await svc.SaveAsync(W("Иван Петров", 1, 6, 3)); // извън периода по-долу

        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(W("Иван", 12, 20, 2))); // бъдеще
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(W("Иван", 12, 1, 1.1m))); // не е през четвърт час
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(W("Иван", 12, 1, 0)));
        await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(W(" ", 12, 1, 1)));

        var totals = await svc.TotalsAsync(new DateTime(2026, 6, 1), new DateTime(2026, 12, 31));
        Assert.Equal(2, totals.Count);
        Assert.Equal(("Иван Петров", 6m), (totals[0].Name, totals[0].Hours));
        Assert.Equal((3.25m, 2), (totals[1].Hours, totals[1].Days));
        Assert.Equal(2, (await svc.ForVolunteerAsync("ПЕТЯ СТОЯНОВА", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))).Count);
        Assert.Contains("Петя Стоянова", await svc.NamesAsync());

        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.SaveAsync(W("Иван", 12, 1, 1)));
    }

    [Fact]
    public async Task CertificateAndExport_AreCreated()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<VolunteerService>();
        await svc.SaveAsync(new VolunteerWork { VolunteerName = "Мила Николова", Date = new DateTime(2026, 5, 3), Hours = 4, Activity = "Боядисване" });
        var from = new DateTime(2026, 1, 1);
        var to = new DateTime(2026, 12, 31);
        var work = await svc.ForVolunteerAsync("Мила Николова", from, to);
        var docx = await env.Get<ChitalishteDocuments>().VolunteerCertificateAsync("Мила Николова", work, from, to);
        Assert.True(File.Exists(docx));
        await Assert.ThrowsAsync<ValidationException>(() => env.Get<ChitalishteDocuments>().VolunteerCertificateAsync("Никой", [], from, to));

        var xlsx = Path.Combine(env.Root, "vol.xlsx");
        var org = await OrganizationInfo.LoadAsync(env.Get<SettingsService>());
        AnnualExports.Volunteers(await svc.TotalsAsync(from, to), await svc.SearchAsync(null, from, to), org, from, to, xlsx);
        using var wb = new XLWorkbook(xlsx);
        Assert.Equal("Мила Николова", wb.Worksheet(1).Cell(6, 1).GetString());
        Assert.Equal(4, wb.Worksheet(1).Cell(6, 3).GetDouble());
    }
}

public class NsiReportTests
{
    private static string Value(NsiReport r, string section, string label) =>
        r.Sections.Single(s => s.Title.StartsWith(section)).Rows.Single(x => x.Label == label).Value;

    [Fact]
    public async Task Build_CountsMembersGroupsEventsVolunteersAndMoney()
    {
        using var env = new TestEnvironment();
        var members = env.Get<MemberService>();
        await members.SaveAsync(new Member { FullName = "А", Kind = MemberKind.Regular, JoinedOn = new DateTime(2020, 1, 1) });
        await members.SaveAsync(new Member { FullName = "Б", Kind = MemberKind.Supporting, JoinedOn = new DateTime(2026, 3, 1) });
        await members.SaveAsync(new Member { FullName = "В", Kind = MemberKind.Regular, JoinedOn = new DateTime(2019, 1, 1), LeftOn = new DateTime(2026, 6, 1), LeftReason = "напуснал" });

        var act = env.Get<ActivityService>();
        var choir = await act.SaveGroupAsync(new ActivityGroup { Name = "Хор", Kind = GroupKind.Amateur, Participants = 12 });
        await act.SaveEventAsync(new CulturalEvent { Date = new DateTime(2026, 5, 24), Title = "Концерт", Kind = EventKind.Concert, GroupId = choir.Id, Audience = 100 });
        await act.SaveEventAsync(new CulturalEvent { Date = new DateTime(2025, 5, 24), Title = "Миналогодишен", Kind = EventKind.Concert, GroupId = choir.Id, Audience = 50 });

        await env.Get<VolunteerService>().SaveAsync(new VolunteerWork { VolunteerName = "Петя", Date = new DateTime(2026, 5, 24), Hours = 4.5m, Activity = "Озвучаване" });
        var halls = env.Get<HallService>();
        var salon = await halls.SaveHallAsync(new Hall { Name = "Салон", Capacity = 120 });
        var rent = await halls.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = new DateTime(2026, 6, 1, 10, 0, 0), End = new DateTime(2026, 6, 1, 12, 0, 0), Kind = BookingKind.Rental, Title = "Обучение", Organizer = "Фирма", Price = 40m });
        await halls.PayAsync(rent.Id, new DateTime(2026, 6, 1), CashAccount.Bank, null);

        var nsi = env.Get<NsiReportService>();
        await nsi.SaveManualValuesAsync(2026, new Dictionary<string, string> { ["libraryFund"] = "12 500", ["staff"] = "3" });
        await Assert.ThrowsAsync<ValidationException>(() => nsi.SaveManualValuesAsync(2026, new Dictionary<string, string> { ["staff"] = "-1" }));
        await Assert.ThrowsAsync<ValidationException>(() => nsi.SaveManualValuesAsync(2026, new Dictionary<string, string> { ["staff"] = "2,5" }));

        var r = await nsi.BuildAsync(2026);
        Assert.Equal("2", Value(r, "Членове", "Членове – общо"));
        Assert.Equal("1", Value(r, "Членове", "в т.ч. спомагателни"));
        Assert.Equal("1", Value(r, "Членове", "Отписани през годината"));
        Assert.Equal("1", Value(r, "Културни прояви", "Прояви – общо"));
        Assert.Equal("100", Value(r, "Културни прояви", "Посетители – общо"));
        Assert.Equal("12", Value(r, "Школи", "Участници – общо"));
        Assert.Equal("1", Value(r, "Доброволен труд", "Доброволци"));
        Assert.Equal("4,5", Value(r, "Доброволен труд", "Положени часове"));
        Assert.Equal("120", Value(r, "Общи данни", "Места в залите – общо"));
        Assert.Equal("12500", Value(r, "Библиотека", "Библиотечен фонд към 31.12 (библиотечни единици)"));
        Assert.Equal("—", Value(r, "Библиотека", "Регистрирани читатели"));
        Assert.Contains("40,00", Value(r, "Приходи", "Приходи – общо"));
        Assert.Equal("", (await nsi.ManualValuesAsync(2025))["staff"]);

        var file = Path.Combine(env.Root, "nsi.xlsx");
        AnnualExports.Nsi(r, await OrganizationInfo.LoadAsync(env.Get<SettingsService>()), file);
        using var wb = new XLWorkbook(file);
        Assert.Contains(wb.Worksheet(1).CellsUsed(), c => c.GetString() == "Доброволен труд");

        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => nsi.SaveManualValuesAsync(2026, new Dictionary<string, string>()));
    }
}

public class ReviewFixTests
{
    [Fact]
    public async Task Donation_ReduceAmount_UsesCombinedCheck_AndLinkedEntryKeepsAccount()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        var donations = env.Get<DonationService>();
        var d = await donations.SaveAsync(new Donation { Date = new DateTime(2026, 12, 1), DonorName = "Петя", Amount = 100m });
        await cash.SaveAsync(new CashEntry { Account = CashAccount.Cash, Date = new DateTime(2026, 12, 5), Direction = CashDirection.Expense, Amount = 60m, Category = "Материали и консумативи", Description = "Хартия" });
        d.Amount = 80m;
        await donations.SaveAsync(d); // 80 - 60 = 20 ≥ 0
        d.Amount = 50m;
        await Assert.ThrowsAsync<ValidationException>(() => donations.SaveAsync(d)); // 50 - 60 < 0

        var entry = (await cash.MonthAsync(CashAccount.Cash, 2026, 12)).Entries.Single(e => e.DonationId == d.Id);
        entry.Account = CashAccount.Bank;
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(entry));
        entry = (await cash.MonthAsync(CashAccount.Cash, 2026, 12)).Entries.Single(e => e.DonationId == d.Id);
        entry.Category = "Наеми";
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(entry));
    }

    [Fact]
    public async Task Donation_RenameInClosedMonth_DoesNotRewriteBook_AndIdChecksType()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        var donations = env.Get<DonationService>();
        var d = await donations.SaveAsync(new Donation { Date = new DateTime(2026, 11, 3), DonorName = "Петя", Amount = 10m });
        await cash.CloseMonthAsync(CashAccount.Cash, 2026, 11);
        d.DonorName = "Петя Стоянова";
        await donations.SaveAsync(d);
        Assert.Equal("Петя", (await cash.MonthAsync(CashAccount.Cash, 2026, 11)).Entries.Single().Counterparty);

        await Assert.ThrowsAsync<ValidationException>(() => donations.SaveAsync(new Donation { Date = new DateTime(2026, 12, 1), DonorName = "Фирма", DonorType = DonorType.Company, DonorId = "12345678901", Amount = 5m }));
        await Assert.ThrowsAsync<ValidationException>(() => donations.SaveAsync(new Donation { Date = new DateTime(2026, 12, 1), DonorName = "Лице", DonorId = "123456789", Amount = 5m }));
        await donations.SaveAsync(new Donation { Date = new DateTime(2026, 12, 1), DonorName = "Лице", DonorId = "8001010000", Amount = 5m });
    }

    [Fact]
    public async Task CashMonth_ListsIncomeBeforeExpenseWithinDay()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        await cash.SetOpeningBalanceAsync(CashAccount.Cash, 10m);
        var day = new DateTime(2026, 12, 2);
        // разходът е въведен първи, но приходът от същия ден го покрива
        await cash.SaveAsync(new CashEntry { Account = CashAccount.Cash, Date = day, Direction = CashDirection.Income, Amount = 50m, Category = "Наеми", Description = "Наем" });
        await cash.SaveAsync(new CashEntry { Account = CashAccount.Cash, Date = day, Direction = CashDirection.Expense, Amount = 40m, Category = "Материали и консумативи", Description = "Хартия" });
        var m = await cash.MonthAsync(CashAccount.Cash, 2026, 12);
        Assert.All(m.Entries, e => Assert.True(e.Balance >= 0));
        Assert.Equal(CashDirection.Income, m.Entries[0].Direction);
    }

    [Fact]
    public async Task LinkedPayment_RejectsAncientDate()
    {
        using var env = new TestEnvironment();
        var halls = env.Get<HallService>();
        var h = await halls.SaveHallAsync(new Hall { Name = "Салон" });
        var b = await halls.SaveBookingAsync(new HallBooking { HallId = h.Id, Start = new DateTime(2026, 12, 1, 10, 0, 0), End = new DateTime(2026, 12, 1, 11, 0, 0), Kind = BookingKind.Rental, Title = "X", Organizer = "Y", Price = 5m });
        await Assert.ThrowsAsync<ValidationException>(() => halls.PayAsync(b.Id, new DateTime(1990, 1, 1), CashAccount.Cash, null));
    }
}

public class AuditHashTests
{
    [Fact]
    public async Task Chain_VerifiesWithLocalClock()
    {
        using var env = new TestEnvironment();
        env.Clock.Now = DateTime.SpecifyKind(new DateTime(2026, 12, 12, 10, 0, 0), DateTimeKind.Local); // както SystemClock
        var audit = env.Get<AuditService>();
        await audit.LogAsync("Тест 1");
        await audit.LogAsync("Тест 2");
        Assert.Null(await audit.VerifyChainAsync());
    }
}
