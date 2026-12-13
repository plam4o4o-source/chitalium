using Chitalium.Core;
using Chitalium.Services;
using ClosedXML.Excel;

namespace Chitalium.Reports;

/// <summary>Excel файлове за годишните отчети: данни за НСИ, доброволен труд, график на залите.</summary>
public static class AnnualExports
{
    private static void Header(IXLWorksheet ws, string org, string title, string subtitle)
    {
        ws.Cell(1, 1).Value = org;
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(2, 1).Value = title;
        ws.Cell(2, 1).Style.Font.SetBold().Font.FontSize = 14;
        ws.Cell(3, 1).Value = subtitle;
        ws.Cell(3, 1).Style.Font.Italic = true;
    }

    private static void Save(XLWorkbook wb, string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        wb.SaveAs(file);
    }

    public static void Nsi(NsiReport report, OrganizationInfo org, string file)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add($"НСИ {report.Year}");
        Header(ws, org.Name + (org.Eik.Length > 0 ? $", ЕИК {org.Eik}" : ""), $"Данни за годишния отчет към НСИ за {report.Year} г.",
            "Помощна справка от CHITALIUM за попълване на формуляра на НСИ. Проверете стойностите; „—“ означава, че показателят не е въведен.");
        var r = 5;
        foreach (var s in report.Sections)
        {
            ws.Cell(r, 1).Value = s.Title;
            ws.Range(r, 1, r, 3).Style.Font.Bold = true;
            ws.Range(r, 1, r, 3).Style.Fill.BackgroundColor = XLColor.FromHtml("#E8EEF7");
            r++;
            foreach (var row in s.Rows)
            {
                ws.Cell(r, 1).Value = row.Label;
                ws.Cell(r, 2).Value = row.Value;
                ws.Cell(r, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                ws.Cell(r, 3).Value = row.Note ?? "";
                ws.Cell(r, 3).Style.Font.FontColor = XLColor.Gray;
                r++;
            }
            r++;
        }
        ws.Column(1).Width = 52;
        ws.Column(2).Width = 34;
        ws.Column(3).Width = 70;
        ws.Column(3).Style.Alignment.WrapText = true;
        ws.PageSetup.FitToPages(1, 0);
        Save(wb, file);
    }

    public static void Volunteers(IReadOnlyList<VolunteerTotal> totals, IReadOnlyList<VolunteerWork> entries, OrganizationInfo org, DateTime from, DateTime to, string file)
    {
        using var wb = new XLWorkbook();
        var period = $"за периода {from:dd.MM.yyyy} – {to:dd.MM.yyyy} г.";
        var ws = wb.Worksheets.Add("По доброволци");
        Header(ws, org.Name, "Доброволен труд по доброволци", period);
        string[] head = ["Доброволец", "Брой дни", "Часове", "От", "До"];
        for (var c = 0; c < head.Length; c++) ws.Cell(5, c + 1).Value = head[c];
        ws.Range(5, 1, 5, head.Length).Style.Font.Bold = true;
        var r = 5;
        foreach (var t in totals)
        {
            r++;
            ws.Cell(r, 1).Value = t.Name;
            ws.Cell(r, 2).Value = t.Entries;
            ws.Cell(r, 3).Value = t.Hours;
            ws.Cell(r, 4).Value = t.First;
            ws.Cell(r, 5).Value = t.Last;
        }
        r++;
        ws.Cell(r, 1).Value = $"Общо: {totals.Count} доброволци";
        ws.Cell(r, 3).Value = totals.Sum(t => t.Hours);
        ws.Range(r, 1, r, 5).Style.Font.Bold = true;
        ws.Range(6, 4, r, 5).Style.DateFormat.Format = "dd.MM.yyyy";
        ws.Range(6, 3, r, 3).Style.NumberFormat.Format = "0.##";
        ws.Column(1).Width = 34;
        ws.Columns(2, 5).Width = 12;

        var d = wb.Worksheets.Add("Подробно");
        Header(d, org.Name, "Доброволен труд – подробно", period);
        string[] h2 = ["Дата", "Доброволец", "Часове", "Свършена работа", "Проява", "Бележки"];
        for (var c = 0; c < h2.Length; c++) d.Cell(5, c + 1).Value = h2[c];
        d.Range(5, 1, 5, h2.Length).Style.Font.Bold = true;
        r = 5;
        foreach (var e in entries.OrderBy(e => e.Date).ThenBy(e => e.VolunteerName))
        {
            r++;
            d.Cell(r, 1).Value = e.Date;
            d.Cell(r, 2).Value = e.VolunteerName;
            d.Cell(r, 3).Value = e.Hours;
            d.Cell(r, 4).Value = e.Activity;
            d.Cell(r, 5).Value = e.Event?.Title ?? "";
            d.Cell(r, 6).Value = e.Notes ?? "";
        }
        d.Range(6, 1, Math.Max(r, 6), 1).Style.DateFormat.Format = "dd.MM.yyyy";
        d.Column(1).Width = 12;
        d.Column(2).Width = 28;
        d.Column(3).Width = 8;
        d.Column(4).Width = 50;
        d.Column(5).Width = 30;
        d.Column(6).Width = 30;
        Save(wb, file);
    }

    public static void Bookings(IReadOnlyList<HallBooking> bookings, OrganizationInfo org, DateTime from, DateTime to, string file)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("График");
        Header(ws, org.Name, "График на залите", $"за периода {from:dd.MM.yyyy} – {to:dd.MM.yyyy} г.");
        string[] head = ["Дата", "От", "До", "Зала", "Повод", "Вид", "Наемател / отговорник", "Телефон", "Цена, €", "Платено на"];
        for (var c = 0; c < head.Length; c++) ws.Cell(5, c + 1).Value = head[c];
        ws.Range(5, 1, 5, head.Length).Style.Font.Bold = true;
        var r = 5;
        foreach (var b in bookings)
        {
            r++;
            ws.Cell(r, 1).Value = b.Start.Date;
            ws.Cell(r, 2).Value = b.Start.ToString("HH:mm");
            ws.Cell(r, 3).Value = b.End.ToString("HH:mm");
            ws.Cell(r, 4).Value = b.HallName;
            ws.Cell(r, 5).Value = b.Title;
            ws.Cell(r, 6).Value = b.Kind.Text();
            ws.Cell(r, 7).Value = b.Organizer ?? "";
            ws.Cell(r, 8).Value = b.Phone ?? "";
            if (b.IsRental) ws.Cell(r, 9).Value = b.Price;
            if (b.PaidOn is { } p) ws.Cell(r, 10).Value = p;
        }
        ws.Range(6, 1, Math.Max(r, 6), 1).Style.DateFormat.Format = "dd.MM.yyyy";
        ws.Range(6, 10, Math.Max(r, 6), 10).Style.DateFormat.Format = "dd.MM.yyyy";
        ws.Range(6, 9, Math.Max(r, 6), 9).Style.NumberFormat.Format = "#,##0.00";
        ws.Columns(1, 10).AdjustToContents();
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.FitToPages(1, 0);
        Save(wb, file);
    }
}
