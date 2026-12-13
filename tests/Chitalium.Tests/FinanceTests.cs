using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;

namespace Chitalium.Tests;

public class CashBookTests
{
    private static CashEntry Copy(CashEntry e, Action<CashEntry> change)
    {
        var c = new CashEntry
        {
            Id = e.Id, Account = e.Account, Date = e.Date, Direction = e.Direction, Amount = e.Amount, DocumentNumber = e.DocumentNumber,
            Description = e.Description, Counterparty = e.Counterparty, Category = e.Category, ProjectId = e.ProjectId
        };
        change(c);
        return c;
    }

    private static CashEntry In(DateTime d, decimal a, string cat = "Наеми", CashAccount acc = CashAccount.Cash) =>
        new() { Account = acc, Date = d, Direction = CashDirection.Income, Amount = a, Category = cat, Description = "Наем на салона" };

    private static CashEntry Out(DateTime d, decimal a, string cat = "Материали и консумативи", CashAccount acc = CashAccount.Cash) =>
        new() { Account = acc, Date = d, Direction = CashDirection.Expense, Amount = a, Category = cat, Description = "Хартия и тонер" };

    [Fact]
    public async Task Months_CarryBalanceForward()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        await cash.SetOpeningBalanceAsync(CashAccount.Cash, 100m);
        await cash.SaveAsync(In(new DateTime(2026, 10, 5), 50m));
        await cash.SaveAsync(Out(new DateTime(2026, 10, 20), 30.40m));
        await cash.SaveAsync(In(new DateTime(2026, 11, 2), 10m));
        await cash.SaveAsync(Out(new DateTime(2026, 10, 1), 20m)); // въведен по-късно, но е по-рано по дата

        var oct = await cash.MonthAsync(CashAccount.Cash, 2026, 10);
        Assert.Equal(100m, oct.Opening);
        Assert.Equal((50m, 50.40m, 99.60m), (oct.Income, oct.Expense, oct.Closing));
        Assert.Equal([1, 2, 3], oct.Entries.Select(e => e.RowNumber));
        Assert.Equal([80m, 130m, 99.60m], oct.Entries.Select(e => e.Balance)); // подредени по дата

        var nov = await cash.MonthAsync(CashAccount.Cash, 2026, 11);
        Assert.Equal(oct.Closing, nov.Opening);
        Assert.Equal(109.60m, nov.Closing);
        var dec = await cash.MonthAsync(CashAccount.Cash, 2026, 12);
        Assert.Equal(nov.Closing, dec.Opening);
        Assert.Empty(dec.Entries);
        Assert.Equal(109.60m, await cash.BalanceAsync(CashAccount.Cash));
        Assert.Equal(0m, await cash.BalanceAsync(CashAccount.Bank));
    }

    [Fact]
    public async Task Validation_AndCashNeverNegative()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        var d = new DateTime(2026, 11, 10);
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Out(d, 5m))); // празна каса
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(In(d, 0m)));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(In(d, 1.005m)));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(In(env.Clock.Today.AddDays(1), 5m)));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Copy(In(d, 5m), c => c.Description = " ")));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(In(d, 5m, CashService.TransferCategory)));

        var income = await cash.SaveAsync(In(d, 20m));
        await cash.SaveAsync(Out(d.AddDays(5), 15m));
        // Приходът не може да се премести след разхода, нито да се намали под него, нито да се изтрие.
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Copy(income, c => c.Date = d.AddDays(6))));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Copy(income, c => c.Amount = 10m)));
        await Assert.ThrowsAsync<ValidationException>(() => cash.DeleteAsync(income.Id));
        // Банката не проверява наличност (овърдрафт, такси).
        await cash.SaveAsync(Out(d, 3m, "Банкови такси", CashAccount.Bank));
    }

    [Fact]
    public async Task Transfer_MovesMoney_ExcludedFromCategories()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        var d = new DateTime(2026, 11, 3);
        await cash.SaveAsync(In(d, 500m, "Държавна субсидия"));
        await Assert.ThrowsAsync<ValidationException>(() => cash.TransferAsync(CashAccount.Cash, d, 600m, null, null));
        var (from, to) = await cash.TransferAsync(CashAccount.Cash, d.AddDays(1), 400m, "Вносна бележка 1", null);
        Assert.Equal(100m, await cash.BalanceAsync(CashAccount.Cash));
        Assert.Equal(400m, await cash.BalanceAsync(CashAccount.Bank));
        Assert.Equal(from.TransferId, to.TransferId);

        var year = await cash.YearAsync(2026);
        Assert.Equal(500m, year.TotalIncome);
        Assert.Equal(0m, year.TotalExpense);
        Assert.DoesNotContain(year.Categories, c => c.Category == CashService.TransferCategory);

        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Copy(from, c => c.Amount = 1m)));
        await cash.DeleteAsync(to.Id); // изтрива и двата записа
        Assert.Equal(500m, await cash.BalanceAsync(CashAccount.Cash));
        Assert.Equal(0m, await cash.BalanceAsync(CashAccount.Bank));
    }

    [Fact]
    public async Task ClosedMonth_IsLocked_AdminCanReopen()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        var oct = await cash.SaveAsync(In(new DateTime(2026, 10, 5), 50m));
        await cash.SaveAsync(In(new DateTime(2026, 11, 5), 5m));
        await cash.CloseMonthAsync(CashAccount.Cash, 2026, 10);
        await Assert.ThrowsAsync<ValidationException>(() => cash.CloseMonthAsync(CashAccount.Cash, 2027, 1)); // бъдещ месец

        Assert.True((await cash.MonthAsync(CashAccount.Cash, 2026, 10)).IsLocked);
        Assert.False((await cash.MonthAsync(CashAccount.Cash, 2026, 11)).IsLocked);
        Assert.False((await cash.MonthAsync(CashAccount.Bank, 2026, 10)).IsLocked);
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(In(new DateTime(2026, 10, 30), 1m)));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Copy(oct, c => c.Description = "Поправка")));
        await Assert.ThrowsAsync<ValidationException>(() => cash.DeleteAsync(oct.Id));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SetOpeningBalanceAsync(CashAccount.Cash, 10m));
        await cash.SaveAsync(In(new DateTime(2026, 11, 30), 1m)); // ноември е отворен

        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => cash.ReopenMonthAsync(CashAccount.Cash, 2026, 10));
        env.LoginAs(UserRole.Administrator);
        await cash.ReopenMonthAsync(CashAccount.Cash, 2026, 10);
        await cash.SaveAsync(Copy(oct, c => c.Description = "Поправка"));

        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => cash.SaveAsync(In(new DateTime(2026, 11, 30), 1m)));
    }

    [Fact]
    public async Task DuesPayment_PostsToCashBook_AndIsRemovedWithIt()
    {
        using var env = new TestEnvironment();
        var members = env.Get<MemberService>();
        var cash = env.Get<CashService>();
        var m = await members.SaveAsync(new Member { FullName = "Иван Петров", JoinedOn = env.Clock.Today });
        var p = await members.PayAsync(m.Id, 2026, 10m, new DateTime(2026, 12, 1), "К-15", CashAccount.Bank);

        var e = Assert.Single((await cash.MonthAsync(CashAccount.Bank, 2026, 12)).Entries);
        Assert.Equal((CashService.DuesCategory, 10m, "Иван Петров", "К-15", p.Id), (e.Category, e.Income, e.Counterparty, e.DocumentNumber, e.DuesPaymentId));
        await Assert.ThrowsAsync<ValidationException>(() => cash.DeleteAsync(e.Id));
        await Assert.ThrowsAsync<ValidationException>(() => cash.SaveAsync(Copy(e, c => c.Amount = 12m)));
        await cash.SaveAsync(Copy(e, c => c.Description = "Членски внос 2026 – Иван Петров")); // основанието може да се поправи

        await members.RemovePaymentAsync(p.Id);
        Assert.Empty((await cash.MonthAsync(CashAccount.Bank, 2026, 12)).Entries);

        // В приключен месец плащане не се записва.
        await cash.CloseMonthAsync(CashAccount.Cash, 2026, 11);
        await Assert.ThrowsAsync<ValidationException>(() => members.PayAsync(m.Id, 2026, 10m, new DateTime(2026, 11, 20), null));
        Assert.Empty(await members.PaymentsAsync(m.Id));
    }

    [Fact]
    public async Task SuggestDocumentNumber_IncrementsLastNumber()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        Assert.Equal("", await cash.SuggestDocumentNumberAsync(CashAccount.Cash, CashDirection.Income, 2026));
        await cash.SaveAsync(Copy(In(new DateTime(2026, 11, 1), 5m), c => c.DocumentNumber = "ПКО-0009"));
        await cash.SaveAsync(Copy(In(new DateTime(2026, 11, 2), 5m), c => c.DocumentNumber = "ПКО-0012"));
        Assert.Equal("ПКО-0013", await cash.SuggestDocumentNumberAsync(CashAccount.Cash, CashDirection.Income, 2026));
        await cash.SaveAsync(Copy(Out(new DateTime(2026, 11, 3), 1m), c => c.DocumentNumber = "7/2026"));
        Assert.Equal("8/2026", await cash.SuggestDocumentNumberAsync(CashAccount.Cash, CashDirection.Expense, 2026));
        Assert.Equal("", await cash.SuggestDocumentNumberAsync(CashAccount.Cash, CashDirection.Income, 2025));
    }

    [Fact]
    public async Task Export_ExcelAndPdf_HaveMonthsAndCarriedBalances()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        await cash.SetOpeningBalanceAsync(CashAccount.Cash, 100m);
        await cash.SaveAsync(In(new DateTime(2026, 10, 5), 50m));
        for (var i = 0; i < 60; i++) await cash.SaveAsync(Copy(Out(new DateTime(2026, 11, 1 + i % 28), 1m), c => c.Description = $"Разход {i} с много дълго основание, което се пренася на нов ред в PDF файла"));
        var year = await cash.YearAsync(2026);
        var org = new OrganizationInfo("НЧ „Пробуда – 1905“", "ул. Първа 1", "Яворец", "", "", "123456789", "Мария Иванова", "Председател");

        var xlsx = Path.Combine(env.Root, "каса.xlsx");
        CashBookExport.Xlsx(year.Cash, year, org, xlsx);
        using (var wb = new XLWorkbook(xlsx))
        {
            Assert.Equal(13, wb.Worksheets.Count);
            Assert.Equal("Обобщение", wb.Worksheet(1).Name);
            var nov = wb.Worksheet("11 Ноември");
            Assert.Equal(150m, nov.Cell(6, 9).GetValue<decimal>()); // пренесена от октомври
            Assert.Contains(nov.CellsUsed(), c => c.GetString().Contains("пренася се"));
        }

        var pdf = Path.Combine(env.Root, "каса.pdf");
        CashBookExport.Pdf([year.Cash[9], year.Cash[10]], null, org, pdf);
        if (Environment.GetEnvironmentVariable("CHITALIUM_KEEP_EXPORTS") is { Length: > 0 } keep)
        {
            CashBookExport.Pdf(year.Cash.Skip(9).Take(3).ToList(), year, org, Path.Combine(keep, "каса-година.pdf"));
            File.Copy(xlsx, Path.Combine(keep, "каса.xlsx"), true);
        }
        using (var doc = PdfDocument.Open(pdf))
        {
            Assert.True(doc.NumberOfPages >= 3); // ноември с 60 реда е на повече от една страница
            var text = string.Join("\n", doc.GetPages().Select(p => p.Text));
            Assert.Contains("Октомври 2026", text);
            Assert.Contains("продължение", text);
            Assert.Contains("150,00", text);
            Assert.Contains("90,00", text); // наличност в края на ноември
        }
    }
}

public class ProjectDonationTests
{
    [Fact]
    public async Task Project_TracksMoneyFromCashBook_AndDeadlines()
    {
        using var env = new TestEnvironment();
        var projects = env.Get<ProjectService>();
        var cash = env.Get<CashService>();
        await Assert.ThrowsAsync<ValidationException>(() => projects.SaveAsync(new Project { Name = "Библиотеки", Funder = "" }));
        await Assert.ThrowsAsync<ValidationException>(() => projects.SaveAsync(new Project { Name = "Х", Funder = "У", Budget = 100, Grant = 200 }));
        var p = await projects.SaveAsync(new Project
        {
            Name = "Българските библиотеки – съвременни центрове", Funder = "Министерство на културата", Status = ProjectStatus.InProgress,
            Budget = 5000, Grant = 4500, StartDate = new DateTime(2026, 6, 1), EndDate = new DateTime(2026, 11, 30), ReportDeadline = new DateTime(2026, 12, 20)
        });
        await cash.SaveAsync(new CashEntry { Account = CashAccount.Bank, Date = new DateTime(2026, 7, 1), Direction = CashDirection.Income, Amount = 4500, Category = "Проекти", Description = "Аванс", ProjectId = p.Id });
        await cash.SaveAsync(new CashEntry { Account = CashAccount.Bank, Date = new DateTime(2026, 8, 1), Direction = CashDirection.Expense, Amount = 1200.50m, Category = "Библиотечен фонд", Description = "Книги", ProjectId = p.Id });

        var loaded = Assert.Single(await projects.SearchAsync("библиотеки"));
        Assert.Equal((4500m, 1200.50m), (loaded.Received, loaded.Spent));
        Assert.Single(await projects.DueReportsAsync(env.Clock.Today.AddDays(30)));
        Assert.Empty(await projects.DueReportsAsync(env.Clock.Today));
        await Assert.ThrowsAsync<ValidationException>(() => projects.DeleteAsync(p.Id)); // има касови записи

        loaded.Status = ProjectStatus.Completed;
        await Assert.ThrowsAsync<ValidationException>(() => projects.SaveAsync(loaded)); // без дата на отчета
        loaded.ReportSubmittedOn = env.Clock.Today;
        await projects.SaveAsync(loaded);
        Assert.Empty(await projects.DueReportsAsync(env.Clock.Today.AddDays(30)));
    }

    [Fact]
    public async Task Donation_NumbersPerYear_PostsMoneyToCashBook()
    {
        using var env = new TestEnvironment();
        var donations = env.Get<DonationService>();
        var cash = env.Get<CashService>();
        var a = await donations.SaveAsync(new Donation { Date = new DateTime(2026, 3, 1), DonorName = "Строител ООД", DonorType = DonorType.Company, DonorId = "123456789", Amount = 250m });
        var b = await donations.SaveAsync(new Donation { Date = new DateTime(2026, 4, 1), DonorName = "Петър Петров", Kind = DonationKind.InKind, Items = "30 книги", Amount = 150m });
        Assert.Equal(("1/2026", "2/2026"), (a.CertificateNumber, b.CertificateNumber));
        Assert.Equal(DonationService.DefaultPurpose, a.Purpose);
        await Assert.ThrowsAsync<ValidationException>(() => donations.SaveAsync(new Donation { Date = new DateTime(2026, 4, 1), DonorName = "Х", Kind = DonationKind.InKind, Amount = 5m }));
        await Assert.ThrowsAsync<ValidationException>(() => donations.SaveAsync(new Donation { Date = new DateTime(2026, 4, 1), DonorName = "Х", DonorId = "12", Amount = 5m }));

        // Само паричното дарение е в касата.
        var march = await cash.MonthAsync(CashAccount.Cash, 2026, 3);
        var e = Assert.Single(march.Entries);
        Assert.Equal((CashService.DonationCategory, 250m, "Строител ООД", a.Id), (e.Category, e.Income, e.Counterparty, e.DonationId));
        Assert.Empty((await cash.MonthAsync(CashAccount.Cash, 2026, 4)).Entries);
        await Assert.ThrowsAsync<ValidationException>(() => cash.DeleteAsync(e.Id));

        // Промяна на сумата и сметката обновява касовия запис.
        a.Amount = 300m;
        a.Account = CashAccount.Bank;
        await donations.SaveAsync(a);
        Assert.Empty((await cash.MonthAsync(CashAccount.Cash, 2026, 3)).Entries);
        Assert.Equal(300m, Assert.Single((await cash.MonthAsync(CashAccount.Bank, 2026, 3)).Entries).Income);
        a.Date = new DateTime(2025, 12, 1);
        await Assert.ThrowsAsync<ValidationException>(() => donations.SaveAsync(a)); // друга година

        // Удостоверение със сумата словом.
        var file = await env.Get<ChitalishteDocuments>().DonationCertificateAsync(await donations.GetAsync(b.Id) ?? throw new Exception());
        using (var doc = WordprocessingDocument.Open(file, false))
        {
            var text = doc.MainDocumentPart!.Document.Body!.InnerText;
            Assert.Contains("УДОСТОВЕРЕНИЕ", text);
            Assert.Contains("№ 2/2026", text);
            Assert.Contains("30 книги", text);
            Assert.Contains("сто и петдесет евро", text);
        }

        await donations.DeleteAsync(a.Id);
        Assert.Empty((await cash.MonthAsync(CashAccount.Bank, 2026, 3)).Entries);
        var c = await donations.SaveAsync(new Donation { Date = new DateTime(2026, 5, 1), DonorName = "Анна", Amount = 20m });
        Assert.Equal(3, c.Number); // номерата не се използват повторно
    }

    [Theory]
    [InlineData(0, "нула евро")]
    [InlineData(1, "едно евро")]
    [InlineData(2, "две евро")]
    [InlineData(12, "дванадесет евро")]
    [InlineData(21, "двадесет и едно евро")]
    [InlineData(100, "сто евро")]
    [InlineData(105, "сто и пет евро")]
    [InlineData(120, "сто и двадесет евро")]
    [InlineData(125.5, "сто двадесет и пет евро и 50 евроцента")]
    [InlineData(1000, "хиляда евро")]
    [InlineData(1500, "хиляда и петстотин евро")]
    [InlineData(2003, "две хиляди и три евро")]
    [InlineData(2125, "две хиляди сто двадесет и пет евро")]
    [InlineData(21000, "двадесет и една хиляди евро")]
    [InlineData(1200300, "един милион двеста хиляди и триста евро")]
    [InlineData(0.01, "нула евро и 1 евроцент")]
    public void MoneyWords_Bulgarian(double amount, string expected) =>
        Assert.Equal(expected, MoneyWords.Euro((decimal)amount));
}
