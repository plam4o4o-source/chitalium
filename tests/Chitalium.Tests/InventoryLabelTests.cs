using System.Text.RegularExpressions;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;

namespace Chitalium.Tests;

public class InventoryLabelTests
{
    [Fact]
    public void Code128_MatchesReferenceEncoding()
    {
        // Еталон, изчислен независимо (python-barcode, набор B) за „INV-0001“.
        const string expected = "110100100001100010001010111000110111010110001001101110010011101100100111011001001110110010011100110110111010001100011101011";
        Assert.Equal(expected, Code128.Modules("INV-0001"));
    }

    [Fact]
    public void Code128_RejectsNonAscii() => Assert.Throws<ArgumentException>(() => Code128.Modules("ИНВ"));

    [Theory]
    [InlineData("ИНВ-0001", "INV-0001")]
    [InlineData("инв-12", "INV-12")]
    [InlineData("ЖЦЧ-5", "ZHTSCH-5")]
    [InlineData("A-7/2026", "A-7/2026")]
    public void BarcodeText_Transliterates(string input, string expected) => Assert.Equal(expected, BarcodeText.ToAscii(input));

    private static InventoryItem Item(string number, int qty = 1) => new() { InventoryNumber = number, Name = "Стол", Quantity = qty };

    [Fact]
    public void Labels_StartPosition_And_PageBreaks()
    {
        var layout = InventoryLabels.Layouts[0]; // 3 × 8 = 24
        var items = Enumerable.Range(1, 30).Select(i => Item($"ИНВ-{i:D4}"));
        var html = InventoryLabels.BuildHtml(items, "НЧ Тест", layout, startPosition: 5);

        Assert.Equal(30, Regex.Matches(html, "class=\"lbl\"").Count);
        Assert.Equal(2, Regex.Matches(html, "class=\"page\"").Count); // 24 - 4 = 20 на първия лист, 10 на втория
        Assert.Contains("INV-0001", html);
        Assert.Contains("ИНВ-0001", html);
        Assert.Contains("НЧ Тест", html);
        // Първият етикет е на позиция 5: втори ред, средна колона.
        Assert.Contains("left:70mm;top:37.5mm", html);
    }

    [Fact]
    public void Labels_PerUnit_RepeatsByQuantity_AndCompactLayoutOmitsName()
    {
        var html = InventoryLabels.BuildHtml([Item("ИНВ-0003", 20)], "НЧ Тест", InventoryLabels.Layouts[3], perUnit: true);
        Assert.Equal(20, Regex.Matches(html, "class=\"lbl\"").Count);
        Assert.Contains("(20/20)", html);
        Assert.DoesNotContain("class=\"name\"", html);
    }

    [Fact]
    public void Labels_Validation()
    {
        Assert.Throws<ValidationException>(() => InventoryLabels.BuildHtml([], "x", InventoryLabels.Layouts[0]));
        Assert.Throws<ValidationException>(() => InventoryLabels.BuildHtml([Item("1")], "x", InventoryLabels.Layouts[0], startPosition: 25));
    }

    [Fact]
    public async Task Search_FindsItem_ByScannedBarcode()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<InventoryService>();
        await svc.SaveAsync(new InventoryItem { Name = "Лаптоп", Category = "Техника" });
        await svc.SaveAsync(new InventoryItem { Name = "Стол", Category = "Обзавеждане" });

        var hit = Assert.Single(await svc.SearchAsync(new InventoryFilter { Text = "INV-0002" }));
        Assert.Equal("Стол", hit.Name);
        Assert.Empty(await svc.SearchAsync(new InventoryFilter { Text = "INV-0009" }));
    }
}
