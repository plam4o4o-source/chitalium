using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using ClosedXML.Excel;

namespace Chitalium.Tests;

public class InventoryTests
{
    private static InventoryItem Item(string name, decimal price = 100m, int qty = 1, string category = "Техника", string? number = null) =>
        new() { Name = name, UnitPrice = price, Quantity = qty, Category = category, InventoryNumber = number ?? "" };

    [Fact]
    public async Task Save_AssignsSequentialNumbers_AndAudits()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        var a = await svc.SaveAsync(Item("Лаптоп Lenovo"));
        var b = await svc.SaveAsync(Item("Маса заседателна", category: "Обзавеждане"));

        Assert.Equal("ИНВ-0001", a.InventoryNumber);
        Assert.Equal("ИНВ-0002", b.InventoryNumber);
        Assert.Equal(env.Clock.Today, a.AcquiredOn);
        Assert.Equal("бр.", a.Unit);
        Assert.Contains(await env.Get<AuditService>().GetAsync(), x => x.Action == "Заприходен актив" && x.EntityId == a.Id);
    }

    [Fact]
    public async Task NextNumber_FollowsHighestNumber_AndSortsNaturally()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        await svc.SaveAsync(Item("Стол", number: "ИНВ-0009"));
        await svc.SaveAsync(Item("Стол", number: "ИНВ-0010"));
        await svc.SaveAsync(Item("Стол", number: "ИНВ-2"));

        Assert.Equal("ИНВ-0011", await svc.NextNumberAsync());
        Assert.Equal(["ИНВ-2", "ИНВ-0009", "ИНВ-0010"], (await svc.SearchAsync()).Select(i => i.InventoryNumber));
    }

    [Fact]
    public async Task DuplicateNumber_IsRejected()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        await svc.SaveAsync(Item("Пиано", number: "ИНВ-0005"));
        var ex = await Assert.ThrowsAsync<ValidationException>(() => svc.SaveAsync(Item("Акордеон", number: "ИНВ-0005")));
        Assert.Contains("ИНВ-0005", ex.Message);
    }

    [Theory]
    [InlineData("", 1, 10)]
    [InlineData("Стол", 0, 10)]
    [InlineData("Стол", 1, -1)]
    public async Task Save_ValidatesInput(string name, int qty, decimal price)
    {
        using var env = new TestEnvironment();
        await Assert.ThrowsAsync<ValidationException>(() => env.Get<InventoryService>().SaveAsync(Item(name, price, qty)));
    }

    [Fact]
    public async Task Save_RejectsFutureAcquisitionDate()
    {
        using var env = new TestEnvironment();
        var item = Item("Проектор");
        item.AcquiredOn = env.Clock.Today.AddDays(1);
        await Assert.ThrowsAsync<ValidationException>(() => env.Get<InventoryService>().SaveAsync(item));
    }

    [Fact]
    public async Task WriteOff_RequiresReason_KeepsItemInBook_AndHidesFromActiveList()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        var item = await svc.SaveAsync(Item("Стар принтер", 250m));

        await Assert.ThrowsAsync<ValidationException>(() => svc.WriteOffAsync(item.Id, env.Clock.Today, " "));
        await Assert.ThrowsAsync<ValidationException>(() => svc.WriteOffAsync(item.Id, env.Clock.Today.AddDays(1), "Протокол 1"));

        var written = await svc.WriteOffAsync(item.Id, env.Clock.Today, "Протокол № 3/12.12.2026 г. – негоден");
        Assert.True(written.IsWrittenOff);
        Assert.Equal(env.Clock.Today, written.WrittenOffOn);

        Assert.Empty(await svc.SearchAsync());
        Assert.Single(await svc.SearchAsync(new InventoryFilter { IncludeWrittenOff = true }));
        Assert.Single(await svc.SearchAsync(new InventoryFilter { Status = InventoryStatus.WrittenOff }));
        await Assert.ThrowsAsync<ValidationException>(() => svc.WriteOffAsync(item.Id, env.Clock.Today, "отново"));

        var summary = await svc.SummaryAsync();
        Assert.Equal(0, summary.Items);
        Assert.Equal(1, summary.WrittenOff);
    }

    [Fact]
    public async Task Restore_And_Delete_AreAdminOnly()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        var item = await svc.SaveAsync(Item("Микрофон"));
        await svc.WriteOffAsync(item.Id, env.Clock.Today, "Протокол 1");

        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.RestoreAsync(item.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.DeleteAsync(item.Id));

        env.LoginAs(UserRole.Administrator);
        var restored = await svc.RestoreAsync(item.Id);
        Assert.Equal(InventoryStatus.InUse, restored.Status);
        Assert.Null(restored.WriteOffReason);
        await svc.DeleteAsync(item.Id);
        Assert.Null(await svc.GetAsync(item.Id));
    }

    [Fact]
    public async Task Reader_And_ExpiredLicense_CannotModify()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        var item = await svc.SaveAsync(Item("Стол"));

        env.LoginAs(UserRole.Reader);
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.SaveAsync(Item("Маса")));
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.WriteOffAsync(item.Id, env.Clock.Today, "x"));

        env.LoginAs(UserRole.Clerk);
        env.CurrentUser.LicenseAllowsEditing = false;
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.SaveAsync(Item("Маса")));
        Assert.Single(await svc.SearchAsync());
    }

    [Fact]
    public async Task Search_ByText_Category_AndSummary()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        await svc.SaveAsync(Item("Лаптоп Dell", 1200.50m));
        await svc.SaveAsync(Item("Стол тапициран", 45m, qty: 20, category: "Обзавеждане"));
        await svc.SaveAsync(new InventoryItem { Name = "Тъпан", Category = "Музикални инструменти", UnitPrice = 300m, Location = "Зала 2" });

        Assert.Single(await svc.SearchAsync(new InventoryFilter { Text = "лаптоп" }));
        Assert.Single(await svc.SearchAsync(new InventoryFilter { Text = "зала" }));
        Assert.Single(await svc.SearchAsync(new InventoryFilter { Category = "Обзавеждане" }));
        Assert.Contains("Зала 2", await svc.LocationsAsync());
        Assert.Contains("Носии и костюми", await svc.CategoriesAsync());

        var s = await svc.SummaryAsync();
        Assert.Equal(3, s.Items);
        Assert.Equal(22, s.Quantity);
        Assert.Equal(1200.50m + 900m + 300m, s.Value);
        Assert.Equal("Техника", s.ByCategory[0].Category);
    }

    [Fact]
    public async Task Reports_InventoryBook_ByCategory_WrittenOff_AndExcelNumbers()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        var reports = env.Get<ReportService>();
        await svc.SaveAsync(Item("Лаптоп", 1234.56m));
        await svc.SaveAsync(Item("Стол", 40m, qty: 10, category: "Обзавеждане"));
        var old = await svc.SaveAsync(Item("Касетофон", 80m));
        await svc.WriteOffAsync(old.Id, env.Clock.Today, "Протокол 2");

        var book = await reports.BuildAsync(ReportKind.Inventory, new DateTime(2000, 1, 1), env.Clock.Today);
        Assert.Equal(3, book.Rows.Count); // два актива + ред „Общо“
        Assert.Contains(book.Rows, r => r.Contains(ReportService.Money(1634.56m)));

        var byCat = await reports.BuildAsync(ReportKind.InventoryByCategory, new DateTime(2000, 1, 1), env.Clock.Today);
        Assert.Contains(byCat.Rows, r => r[0] == "Обзавеждане");

        var off = await reports.BuildAsync(ReportKind.InventoryWrittenOff, env.Clock.Today.AddDays(-1), env.Clock.Today);
        Assert.Contains(off.Rows, r => r.Contains("Касетофон"));

        var file = Path.Combine(env.Root, "inv.xlsx");
        ReportService.ExportXlsx(book, file);
        using var wb = new XLWorkbook(file);
        var cells = wb.Worksheets.First().CellsUsed().Where(c => c.DataType == XLDataType.Number).Select(c => c.GetValue<decimal>()).ToList();
        Assert.Contains(1234.56m, cells);
    }
}
