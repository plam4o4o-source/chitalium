using System.Globalization;
using Chitalium.Core;
using Chitalium.Services;
using ClosedXML.Excel;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Chitalium.Reports;

/// <summary>
/// Касовата книга в Excel и PDF: всеки месец на отделен лист/страница с пренесената наличност в началото,
/// оборотите за месеца и наличността в края, която се пренася в следващия месец. При годишен експорт се добавя обобщение.
/// </summary>
public static class CashBookExport
{
    private static readonly CultureInfo Bg = CultureInfo.GetCultureInfo("bg-BG");
    private static readonly string[] Columns = ["№", "Дата", "Документ", "Основание", "От / на кого", "Вид", "Приход, €", "Разход, €", "Наличност, €"];

    private static string M(decimal v) => v.ToString("N2", Bg);

    public static string Title(CashAccount account) => account == CashAccount.Cash ? "КАСОВА КНИГА – КАСА" : "КАСОВА КНИГА – БАНКОВА СМЕТКА";

    // ---------------------------------------------------------------- Excel

    public static void Xlsx(IReadOnlyList<CashMonth> months, CashYear? year, OrganizationInfo org, string file)
    {
        if (months.Count == 0) throw new ValidationException("Няма месеци за експорт.");
        using var wb = new XLWorkbook();
        if (year is not null) SummarySheet(wb, year, months, org);
        foreach (var m in months) MonthSheet(wb, m, org);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        wb.SaveAs(file);
    }

    private static void MonthSheet(XLWorkbook wb, CashMonth m, OrganizationInfo org)
    {
        var ws = wb.Worksheets.Add($"{m.Month:00} {CashService.MonthName(m.Month)}");
        ws.Cell(1, 1).Value = org.Name;
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(2, 1).Value = Title(m.Account);
        ws.Cell(2, 1).Style.Font.SetBold().Font.FontSize = 14;
        ws.Cell(3, 1).Value = $"Месец: {m.Title}" + (m.IsLocked ? " (приключен)" : "");
        const int header = 5;
        for (var c = 0; c < Columns.Length; c++) ws.Cell(header, c + 1).Value = Columns[c];
        var hr = ws.Range(header, 1, header, Columns.Length);
        hr.Style.Font.Bold = true;
        hr.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8EEF7");
        hr.Style.Alignment.WrapText = true;

        var r = header + 1;
        ws.Cell(r, 4).Value = "Наличност в началото на месеца (пренесена)";
        ws.Cell(r, 9).Value = m.Opening;
        ws.Range(r, 1, r, Columns.Length).Style.Font.Italic = true;
        foreach (var e in m.Entries)
        {
            r++;
            ws.Cell(r, 1).Value = e.RowNumber;
            ws.Cell(r, 2).Value = e.Date;
            ws.Cell(r, 2).Style.DateFormat.Format = "dd.MM.yyyy";
            ws.Cell(r, 3).Value = e.DocumentNumber ?? "";
            ws.Cell(r, 4).Value = e.Description + (e.Project is { } p ? $" (проект: {p.Name})" : "");
            ws.Cell(r, 5).Value = e.Counterparty ?? "";
            ws.Cell(r, 6).Value = e.Category;
            if (e.Income > 0) ws.Cell(r, 7).Value = e.Income;
            if (e.Expense > 0) ws.Cell(r, 8).Value = e.Expense;
            ws.Cell(r, 9).Value = e.Balance;
        }
        r++;
        ws.Cell(r, 4).Value = "Обороти за месеца";
        ws.Cell(r, 7).Value = m.Income;
        ws.Cell(r, 8).Value = m.Expense;
        ws.Range(r, 1, r, Columns.Length).Style.Font.Bold = true;
        ws.Range(r, 1, r, Columns.Length).Style.Border.TopBorder = XLBorderStyleValues.Thin;
        r++;
        ws.Cell(r, 4).Value = "Наличност в края на месеца (пренася се в следващия)";
        ws.Cell(r, 9).Value = m.Closing;
        ws.Range(r, 1, r, Columns.Length).Style.Font.Bold = true;
        ws.Range(header + 1, 7, r, 9).Style.NumberFormat.Format = "#,##0.00";
        ws.Range(header, 1, r, Columns.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(header, 1, r, Columns.Length).Style.Border.InsideBorder = XLBorderStyleValues.Hair;

        r += 3;
        ws.Cell(r, 2).Value = "Касиер: ...............................";
        ws.Cell(r, 6).Value = $"{(org.HeadTitle.Length > 0 ? org.HeadTitle : "Председател")}: ............................... {org.Head}";

        ws.Column(1).Width = 5;
        ws.Column(2).Width = 11;
        ws.Column(3).Width = 13;
        ws.Column(4).Width = 46;
        ws.Column(5).Width = 24;
        ws.Column(6).Width = 22;
        ws.Columns(7, 9).Width = 13;
        ws.Column(4).Style.Alignment.WrapText = true;
        ws.SheetView.FreezeRows(header);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.SetRowsToRepeatAtTop(header, header);
        ws.PageSetup.Footer.Center.AddText($"{Title(m.Account)} · {m.Title} · стр. ");
        ws.PageSetup.Footer.Center.AddText(XLHFPredefinedText.PageNumber);
    }

    private static void SummarySheet(XLWorkbook wb, CashYear year, IReadOnlyList<CashMonth> months, OrganizationInfo org)
    {
        var ws = wb.Worksheets.Add("Обобщение");
        ws.Cell(1, 1).Value = org.Name;
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(2, 1).Value = $"КАСОВА КНИГА – ОБОБЩЕНИЕ ЗА {year.Year} Г.";
        ws.Cell(2, 1).Style.Font.SetBold().Font.FontSize = 14;
        string[] head = ["Месец", "Каса: начало", "Приходи", "Разходи", "Каса: край", "Банка: начало", "Приходи", "Разходи", "Банка: край"];
        const int h = 4;
        for (var c = 0; c < head.Length; c++) ws.Cell(h, c + 1).Value = head[c];
        ws.Range(h, 1, h, head.Length).Style.Font.Bold = true;
        ws.Range(h, 1, h, head.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#E8EEF7");
        var r = h;
        var included = months.Select(m => m.Month).ToHashSet();
        for (var i = 0; i < 12; i++)
        {
            if (!included.Contains(i + 1)) continue;
            var c = year.Cash[i];
            var b = year.Bank[i];
            r++;
            ws.Cell(r, 1).Value = CashService.MonthName(i + 1);
            ws.Cell(r, 2).Value = c.Opening;
            ws.Cell(r, 3).Value = c.Income;
            ws.Cell(r, 4).Value = c.Expense;
            ws.Cell(r, 5).Value = c.Closing;
            ws.Cell(r, 6).Value = b.Opening;
            ws.Cell(r, 7).Value = b.Income;
            ws.Cell(r, 8).Value = b.Expense;
            ws.Cell(r, 9).Value = b.Closing;
        }
        r++;
        ws.Cell(r, 1).Value = "Общо";
        var cashMonths = year.Cash.Where(m => included.Contains(m.Month)).ToList();
        var bankMonths = year.Bank.Where(m => included.Contains(m.Month)).ToList();
        ws.Cell(r, 3).Value = cashMonths.Sum(m => m.Income);
        ws.Cell(r, 4).Value = cashMonths.Sum(m => m.Expense);
        ws.Cell(r, 7).Value = bankMonths.Sum(m => m.Income);
        ws.Cell(r, 8).Value = bankMonths.Sum(m => m.Expense);
        ws.Range(r, 1, r, head.Length).Style.Font.Bold = true;
        ws.Range(h + 1, 2, r, head.Length).Style.NumberFormat.Format = "#,##0.00";
        ws.Range(h, 1, r, head.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(h, 1, r, head.Length).Style.Border.InsideBorder = XLBorderStyleValues.Hair;

        r += 2;
        var categories = CategoriesFor([.. cashMonths, .. bankMonths]);
        foreach (var dir in new[] { CashDirection.Income, CashDirection.Expense })
        {
            ws.Cell(r, 1).Value = dir == CashDirection.Income ? "Приходи по видове (каса и банка, без вътрешните трансфери)" : "Разходи по видове (каса и банка, без вътрешните трансфери)";
            ws.Cell(r, 1).Style.Font.Bold = true;
            var start = r + 1;
            foreach (var c in categories.Where(c => c.Direction == dir))
            {
                r++;
                ws.Cell(r, 1).Value = c.Category;
                ws.Cell(r, 2).Value = c.Amount;
            }
            r++;
            ws.Cell(r, 1).Value = "Общо";
            ws.Cell(r, 2).Value = categories.Where(c => c.Direction == dir).Sum(c => c.Amount);
            ws.Range(r, 1, r, 2).Style.Font.Bold = true;
            ws.Range(start, 2, r, 2).Style.NumberFormat.Format = "#,##0.00";
            r += 2;
        }
        ws.Column(1).Width = 44;
        ws.Columns(2, 9).Width = 14;
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.FitToPages(1, 0);
    }

    /// <summary>Суми по видове за включените месеци (и двете сметки, без трансферите).</summary>
    private static List<CashCategoryTotal> CategoriesFor(IReadOnlyList<CashMonth> months) =>
        months.SelectMany(m => m.Entries).Where(e => !e.IsTransfer)
            .GroupBy(e => (e.Direction, e.Category))
            .Select(g => new CashCategoryTotal(g.Key.Direction, g.Key.Category, g.Sum(e => e.Amount)))
            .OrderBy(c => c.Direction).ThenByDescending(c => c.Amount).ToList();

    // ---------------------------------------------------------------- PDF

    private const double PageW = 841.89, PageH = 595.28, Margin = 34, Pad = 3;
    private static readonly double[] Widths = [26, 56, 70, 210, 112, 102, 64, 64, 70];

    public static void Pdf(IReadOnlyList<CashMonth> months, CashYear? year, OrganizationInfo org, string file)
    {
        if (months.Count == 0) throw new ValidationException("Няма месеци за експорт.");
        PdfFonts.EnsureResolver();
        using var pdf = new PdfDocument();
        pdf.Info.Title = $"{Title(months[0].Account)} {months[0].Year}";
        pdf.Info.Creator = "CHITALIUM";
        var fonts = new Fonts();
        foreach (var m in months) MonthPages(pdf, m, org, fonts);
        if (year is not null) SummaryPage(pdf, year, months, org, fonts);

        // Номерация на страниците.
        for (var i = 0; i < pdf.PageCount; i++)
        {
            using var g = XGraphics.FromPdfPage(pdf.Pages[i]);
            var text = $"{org.Name} · стр. {i + 1} от {pdf.PageCount}";
            g.DrawString(text, fonts.Small, XBrushes.Gray, new XRect(Margin, PageH - Margin + 10, PageW - 2 * Margin, 12), XStringFormats.TopCenter);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        pdf.Save(file);
    }

    private sealed class Fonts
    {
        public readonly XFont Title = new(PdfFonts.Family, 13, XFontStyleEx.Bold);
        public readonly XFont Bold = new(PdfFonts.Family, 8.5, XFontStyleEx.Bold);
        public readonly XFont Text = new(PdfFonts.Family, 8.5, XFontStyleEx.Regular);
        public readonly XFont Small = new(PdfFonts.Family, 7.5, XFontStyleEx.Regular);
    }

    private sealed class PageWriter(PdfDocument pdf, Fonts fonts)
    {
        public XGraphics G = null!;
        public double Y;
        private PdfPage? _page;

        public void NewPage()
        {
            G?.Dispose();
            _page = pdf.AddPage();
            _page.Width = XUnit.FromPoint(PageW);
            _page.Height = XUnit.FromPoint(PageH);
            G = XGraphics.FromPdfPage(_page);
            Y = Margin;
        }

        public bool Fits(double h) => Y + h <= PageH - Margin;

        public void Line(string text, XFont font, double gap = 2)
        {
            G.DrawString(text, font, XBrushes.Black, new XRect(Margin, Y, PageW - 2 * Margin, font.Size + 4), XStringFormats.TopLeft);
            Y += font.Size + 4 + gap;
        }

        public void Dispose() => G?.Dispose();

        /// <summary>Ред от таблицата; текстовете се пренасят на до 3 реда.</summary>
        public void Row(string[] cells, double[] widths, XFont font, bool[] right, XBrush? fill = null, bool measureOnly = false) =>
            Y += RowHeight(cells, widths, font, draw: !measureOnly, right, fill);

        public double RowHeight(string[] cells, double[] widths, XFont font, bool draw, bool[] right, XBrush? fill = null)
        {
            var lines = cells.Select((c, i) => Wrap(c, widths[i] - 2 * Pad, font)).ToList();
            var lh = font.Size + 2.5;
            var h = lines.Max(l => l.Count) * lh + 2 * Pad;
            if (!draw) return h;
            var x = Margin;
            for (var i = 0; i < cells.Length; i++)
            {
                var rect = new XRect(x, Y, widths[i], h);
                if (fill is not null) G.DrawRectangle(fill, rect);
                G.DrawRectangle(new XPen(XColors.Gray, 0.4), rect);
                for (var l = 0; l < lines[i].Count; l++)
                {
                    var tr = new XRect(x + Pad, Y + Pad + l * lh, widths[i] - 2 * Pad, lh);
                    G.DrawString(lines[i][l], font, XBrushes.Black, tr, right[i] ? XStringFormats.TopRight : XStringFormats.TopLeft);
                }
                x += widths[i];
            }
            return h;
        }

        private List<string> Wrap(string text, double width, XFont font)
        {
            var result = new List<string>();
            var line = "";
            foreach (var word in (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (G.MeasureString(candidate, font).Width <= width) line = candidate;
                else
                {
                    if (line.Length > 0) result.Add(line);
                    line = word;
                    while (G.MeasureString(line, font).Width > width && line.Length > 1)
                    {
                        var cut = line.Length - 1;
                        while (cut > 1 && G.MeasureString(line[..cut], font).Width > width) cut--;
                        result.Add(line[..cut]);
                        line = line[cut..];
                    }
                }
            }
            if (line.Length > 0 || result.Count == 0) result.Add(line);
            if (result.Count > 14) result = [.. result.Take(13), result[13].TrimEnd() + "…"]; // само срещу абсурдно дълъг текст – книгата се печата и пази
            return result;
        }
    }

    private static readonly bool[] RightAligned = [true, false, false, false, false, false, true, true, true];

    private static void MonthPages(PdfDocument pdf, CashMonth m, OrganizationInfo org, Fonts f)
    {
        var w = new PageWriter(pdf, f);
        void Header(bool continued)
        {
            w.NewPage();
            w.Line(org.Name, f.Bold);
            w.Line(Title(m.Account), f.Title);
            w.Line($"Месец: {m.Title}" + (m.IsLocked ? " (приключен)" : "") + (continued ? " – продължение" : ""), f.Text, 8);
            w.Row(Columns, Widths, f.Bold, RightAligned, new XSolidBrush(XColor.FromArgb(232, 238, 247)));
        }
        Header(false);
        w.Row(["", "", "", "Наличност в началото на месеца (пренесена)", "", "", "", "", M(m.Opening)], Widths, f.Bold, RightAligned);
        foreach (var e in m.Entries)
        {
            string[] cells =
            [
                e.RowNumber.ToString(Bg), e.Date.ToString("dd.MM.yyyy", Bg), e.DocumentNumber ?? "",
                e.Description + (e.Project is { } p ? $" (проект: {p.Name})" : ""), e.Counterparty ?? "", e.Category,
                e.Income > 0 ? M(e.Income) : "", e.Expense > 0 ? M(e.Expense) : "", M(e.Balance)
            ];
            if (!w.Fits(w.RowHeight(cells, Widths, f.Text, false, RightAligned) + 40)) Header(true);
            w.Row(cells, Widths, f.Text, RightAligned);
        }
        if (!w.Fits(120)) Header(true);
        var sum = new XSolidBrush(XColor.FromArgb(245, 245, 245));
        w.Row(["", "", "", "Обороти за месеца", "", "", M(m.Income), M(m.Expense), ""], Widths, f.Bold, RightAligned, sum);
        w.Row(["", "", "", "Наличност в края на месеца (пренася се в следващия)", "", "", "", "", M(m.Closing)], Widths, f.Bold, RightAligned, sum);
        w.Y += 36;
        var head = org.HeadTitle.Length > 0 ? org.HeadTitle : "Председател";
        w.G.DrawString("Касиер: ..................................", f.Text, XBrushes.Black, new XPoint(Margin + 30, w.Y));
        w.G.DrawString($"{head}: .................................. {org.Head}", f.Text, XBrushes.Black, new XPoint(PageW / 2 + 40, w.Y));
        w.Dispose();
    }

    private static void SummaryPage(PdfDocument pdf, CashYear year, IReadOnlyList<CashMonth> months, OrganizationInfo org, Fonts f)
    {
        var w = new PageWriter(pdf, f);
        w.NewPage();
        w.Line(org.Name, f.Bold);
        w.Line($"КАСОВА КНИГА – ОБОБЩЕНИЕ ЗА {year.Year} Г.", f.Title, 8);
        double[] widths = [110, 80, 80, 80, 80, 80, 80, 80, 80];
        bool[] right = [false, true, true, true, true, true, true, true, true];
        w.Row(["Месец", "Каса: начало", "Приходи", "Разходи", "Каса: край", "Банка: начало", "Приходи", "Разходи", "Банка: край"], widths, f.Bold, right,
            new XSolidBrush(XColor.FromArgb(232, 238, 247)));
        var included = months.Select(m => m.Month).ToHashSet();
        for (var i = 0; i < 12; i++)
        {
            if (!included.Contains(i + 1)) continue;
            var c = year.Cash[i];
            var b = year.Bank[i];
            w.Row([CashService.MonthName(i + 1), M(c.Opening), M(c.Income), M(c.Expense), M(c.Closing), M(b.Opening), M(b.Income), M(b.Expense), M(b.Closing)],
                widths, f.Text, right);
        }
        var cm = year.Cash.Where(m => included.Contains(m.Month)).ToList();
        var bm = year.Bank.Where(m => included.Contains(m.Month)).ToList();
        w.Row(["Общо", "", M(cm.Sum(m => m.Income)), M(cm.Sum(m => m.Expense)), "", "", M(bm.Sum(m => m.Income)), M(bm.Sum(m => m.Expense)), ""], widths, f.Bold, right);
        w.Y += 14;

        var categories = CategoriesFor([.. cm, .. bm]);
        double[] cw = [300, 90];
        bool[] cr = [false, true];
        foreach (var dir in new[] { CashDirection.Income, CashDirection.Expense })
        {
            var rows = categories.Where(c => c.Direction == dir).ToList();
            if (!w.Fits(40 + rows.Count * 14))
            {
                w.NewPage();
            }
            w.Line(dir == CashDirection.Income ? "Приходи по видове (каса и банка)" : "Разходи по видове (каса и банка)", f.Bold, 4);
            foreach (var c in rows)
            {
                if (!w.Fits(20)) w.NewPage();
                w.Row([c.Category, M(c.Amount)], cw, f.Text, cr);
            }
            w.Row(["Общо", M(rows.Sum(c => c.Amount))], cw, f.Bold, cr);
            w.Y += 12;
        }
        w.Line("Вътрешните трансфери между каса и банка не се включват в приходите и разходите по видове.", f.Small);
        w.Dispose();
    }
}
