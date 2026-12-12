using System.Globalization;
using System.Net;
using System.Text;
using Chitalium.Core;

namespace Chitalium.Reports;

/// <summary>Формат на самозалепващ лист A4. Размерите са в милиметри.</summary>
public sealed record LabelLayout(string Name, int Columns, int Rows, double Width, double Height, double Left, double Top, double GapX = 0, double GapY = 0)
{
    public int PerPage => Columns * Rows;
    /// <summary>На малките етикети остават само номерът и баркодът.</summary>
    public bool Compact => Height < 25;
    public override string ToString() => Name;
}

/// <summary>Етикети с инвентарни номера и баркод за отпечатване на самозалепващи листове A4.</summary>
public static class InventoryLabels
{
    public static readonly IReadOnlyList<LabelLayout> Layouts =
    [
        new("A4 – 24 етикета, 70 × 37 мм (3 × 8)", 3, 8, 70, 37, 0, 0.5),
        new("A4 – 21 етикета, 70 × 42,3 мм (3 × 7)", 3, 7, 70, 42.3, 0, 0.45),
        new("A4 – 40 етикета, 48,5 × 25,4 мм (4 × 10)", 4, 10, 48.5, 25.4, 8, 21.5),
        new("A4 – 65 етикета, 38,1 × 21,2 мм (5 × 13)", 5, 13, 38.1, 21.2, 4.75, 10.7, 2.5),
    ];

    /// <summary>Етикетите за печат: по един на запис или по един за всяка бройка (напр. 20 стола с един номер).</summary>
    public static List<(InventoryItem Item, int Index)> Expand(IEnumerable<InventoryItem> items, bool perUnit) =>
        items.SelectMany(i => Enumerable.Range(1, perUnit ? Math.Max(1, i.Quantity) : 1).Select(n => (i, n))).ToList();

    /// <param name="startPosition">От коя клетка на първия лист да започне (1 = горе вляво) – за частично използвани листове.</param>
    public static string BuildHtml(IEnumerable<InventoryItem> items, string organization, LabelLayout layout, int startPosition = 1, bool perUnit = false)
    {
        var labels = Expand(items, perUnit);
        if (labels.Count == 0) throw new ValidationException("Няма избрани активи за етикети.");
        if (startPosition < 1 || startPosition > layout.PerPage)
            throw new ValidationException($"Началната позиция трябва да е между 1 и {layout.PerPage}.");

        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        sb.Append($$$"""
            <!doctype html><html lang="bg"><head><meta charset="utf-8"><title>Етикети – инвентарни номера</title>
            <style>
            @page{size:A4;margin:0}
            *{box-sizing:border-box}
            body{margin:0;font-family:'Segoe UI',Arial,sans-serif;background:#e9ecf2}
            .page{position:relative;width:210mm;height:297mm;background:#fff;margin:8mm auto;overflow:hidden;page-break-after:always;break-after:page}
            .page:last-child{page-break-after:auto;break-after:auto}
            .lbl{position:absolute;width:{{{N(layout.Width)}}}mm;height:{{{N(layout.Height)}}}mm;padding:{{{(layout.Compact ? "1mm 1.5mm" : "2.5mm 3mm")}}};display:flex;flex-direction:column;justify-content:space-between;outline:1px dashed #c9ced8;overflow:hidden}
            .org{font-size:6.5pt;color:#555;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
            .num{font-size:{{{(layout.Compact ? "8pt" : "12pt")}}};font-weight:700;letter-spacing:.3px;white-space:nowrap}
            .name{font-size:8pt;line-height:1.2;max-height:2.4em;overflow:hidden}
            .bc{height:{{{(layout.Compact ? "8mm" : "10mm")}}};width:100%}
            .bc svg{width:100%;height:100%;display:block}
            .hint{max-width:210mm;margin:8mm auto 0;padding:10px 14px;background:#fff8e1;border:1px solid #f0d58a;border-radius:8px;font-size:13px;line-height:1.5}
            @media print{body{background:#fff}.page{margin:0}.lbl{outline:none}.hint{display:none}}
            </style></head><body onload="window.print()">
            <div class="hint"><b>Преди печат:</b> в прозореца за печат изберете мащаб <b>100 %</b> (без „Побиране в страницата“) и полета <b>Няма</b>.
            Отпечатайте първо един лист на обикновена хартия и го сложете върху листа с етикети срещу светлината, за да проверите дали съвпадат.
            Пунктирните линии не се отпечатват. Етикети: {{{labels.Count}}}.</div>
            """);

        var cell = startPosition - 1;
        var pageOpen = false;
        foreach (var (item, index) in labels)
        {
            if (cell % layout.PerPage == 0 || !pageOpen)
            {
                if (pageOpen && cell % layout.PerPage == 0) sb.Append("</div>");
                if (!pageOpen || cell % layout.PerPage == 0) sb.Append("<div class=\"page\">");
                pageOpen = true;
            }
            var pos = cell % layout.PerPage;
            var col = pos % layout.Columns;
            var row = pos / layout.Columns;
            var x = layout.Left + col * (layout.Width + layout.GapX);
            var y = layout.Top + row * (layout.Height + layout.GapY);
            var count = perUnit && item.Quantity > 1 ? $" <span style=\"font-weight:400;font-size:7pt\">({index}/{item.Quantity})</span>" : "";
            var barcode = Code128.BarcodeValue(item.InventoryNumber);

            sb.Append(CultureInfo.InvariantCulture, $"<div class=\"lbl\" style=\"left:{N(x)}mm;top:{N(y)}mm\">");
            if (!layout.Compact) sb.Append($"<div class=\"org\">{E(organization)}</div>");
            sb.Append($"<div class=\"num\">{E(item.InventoryNumber)}{count}</div>");
            if (!layout.Compact) sb.Append($"<div class=\"name\">{E(item.Name)}</div>");
            if (barcode.Length > 0) sb.Append($"<div class=\"bc\" title=\"{E(barcode)}\">{Code128.Svg(barcode)}</div>");
            sb.Append("</div>");
            cell++;
        }
        sb.Append("</div></body></html>");
        return sb.ToString();
    }
}
