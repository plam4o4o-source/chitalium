using System.Globalization;
using System.Net;
using System.Text;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Reports;

public enum ReportKind
{
    IncomingRegister, OutgoingRegister, ByCaseFile, ByCorrespondent, Overdue, Receipts, Tasks, MonthlySummary, AuditLog,
    Inventory, InventoryByCategory, InventoryWrittenOff,
    Members, Dues, Decisions, Events
}

public record ReportDefinition(ReportKind Kind, string Title, string Description, bool UsesPeriod = true);

public class ReportTable
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Organization { get; init; } = "";
    public DateTime GeneratedAt { get; init; }
    public IReadOnlyList<string> Columns { get; init; } = [];
    public List<string[]> Rows { get; } = [];
}

/// <summary>Справки върху регистрите с експорт към Excel, HTML (за печат) и CSV.</summary>
public class ReportService(IDbFactory dbFactory, SettingsService settings, IClock clock)
{
    /// <summary>Суми във формата на <see cref="Money"/>: „1 234,56“ (не „1,5“ от свободен текст).</summary>
    private static readonly System.Text.RegularExpressions.Regex MoneyText = new(@"^-?\d{1,3}([ \u00A0\u202F]\d{3})*,\d{2}$");

    private static readonly CultureInfo Bg = CultureInfo.GetCultureInfo("bg-BG");

    public static readonly IReadOnlyList<ReportDefinition> Definitions =
    [
        new(ReportKind.IncomingRegister, "Входящ регистър", "Дневник на входящата кореспонденция за периода"),
        new(ReportKind.OutgoingRegister, "Изходящ регистър", "Дневник на изходящата кореспонденция за периода"),
        new(ReportKind.ByCaseFile, "Документи по дела", "Брой документи по позиции от номенклатурата на делата"),
        new(ReportKind.ByCorrespondent, "Документи по кореспонденти", "Брой входящи и изходящи документи по кореспондент"),
        new(ReportKind.Overdue, "Просрочени документи", "Неприключени документи с изтекъл срок", false),
        new(ReportKind.Receipts, "Обратни разписки", "Изпратени пратки и статус на връчването"),
        new(ReportKind.Tasks, "Резолюции и задачи", "Задачи, изпълнители, срокове и състояние"),
        new(ReportKind.MonthlySummary, "Обобщение по месеци", "Брой регистрирани документи по месеци"),
        new(ReportKind.AuditLog, "История на действията", "Журнал на действията на потребителите"),
        new(ReportKind.Inventory, "Инвентарна книга", "Всички активи на отчет с местонахождение, отговорно лице и стойност", false),
        new(ReportKind.InventoryByCategory, "Имущество по групи", "Брой и стойност на активите по групи", false),
        new(ReportKind.InventoryWrittenOff, "Бракувани активи", "Активи, бракувани през периода, с основанието"),
        new(ReportKind.Members, "Книга на членовете", "Членове към днешна дата и платен ли е членският внос за текущата година", false),
        new(ReportKind.Dues, "Членски внос", "Плащания на членски внос през периода"),
        new(ReportKind.Decisions, "Решения на органите", "Решения на общото събрание, настоятелството и проверителната комисия, взети през периода"),
        new(ReportKind.Events, "Културни прояви", "Прояви през периода с посетители и награди"),
    ];

    public async Task<ReportTable> BuildAsync(ReportKind kind, DateTime from, DateTime to)
    {
        await Background.Switch();
        from = from.Date;
        var toExclusive = to.Date.AddDays(1);
        var def = Definitions.First(d => d.Kind == kind);
        var org = await OrganizationInfo.LoadAsync(settings);
        var period = def.UsesPeriod ? $"за периода {D(from)} – {D(to)}" : $"към {D(clock.Today)}";
        await using var db = dbFactory.Create();

        ReportTable T(params string[] columns) => new()
        {
            Title = def.Title, Subtitle = period, Organization = org.Name, GeneratedAt = clock.Now, Columns = columns
        };

        switch (kind)
        {
            case ReportKind.IncomingRegister:
            case ReportKind.OutgoingRegister:
            {
                var dir = kind == ReportKind.IncomingRegister ? DocumentDirection.Incoming : DocumentDirection.Outgoing;
                var t = dir == DocumentDirection.Incoming
                    ? T("Рег. №", "Дата", "Подател", "Изх. № на подателя", "Относно", "Вид", "Дело", "Срок", "Статус")
                    : T("Рег. №", "Дата", "Получател", "Начин на изпращане", "Относно", "Вид", "Дело", "Срок", "Статус");
                var docs = await db.Documents.AsNoTracking().Include(d => d.CaseFile)
                    .Where(d => d.Direction == dir && d.RegDate >= from && d.RegDate < toExclusive)
                    .OrderBy(d => d.Year).ThenBy(d => d.Number).ToListAsync();
                foreach (var d in docs)
                    t.Rows.Add([
                        d.RegIndex, D(d.RegDate), d.Correspondent,
                        dir == DocumentDirection.Incoming ? Join(d.ExternalNumber, D(d.ExternalDate)) : d.DeliveryMethod.Text(),
                        d.Subject, d.DocumentType, d.CaseFile?.Index ?? "", D(d.DueDate), d.IsArchived ? "Архивиран" : d.Status.Text()
                    ]);
                return t;
            }
            case ReportKind.ByCaseFile:
            {
                var t = T("Индекс", "Наименование на делото", "Срок на съхранение", "Входящи", "Изходящи", "Общо");
                var docs = await db.Documents.AsNoTracking().Where(d => d.RegDate >= from && d.RegDate < toExclusive)
                    .Select(d => new { d.CaseFileId, d.Direction }).ToListAsync();
                foreach (var c in await db.CaseFiles.AsNoTracking().OrderBy(c => c.Index).ToListAsync())
                {
                    var mine = docs.Where(d => d.CaseFileId == c.Id).ToList();
                    var inc = mine.Count(d => d.Direction == DocumentDirection.Incoming);
                    t.Rows.Add([c.Index, c.Title, c.RetentionText, inc.ToString(), (mine.Count - inc).ToString(), mine.Count.ToString()]);
                }
                var none = docs.Where(d => d.CaseFileId == null).ToList();
                var noneInc = none.Count(d => d.Direction == DocumentDirection.Incoming);
                t.Rows.Add(["—", "Некласирани документи", "", noneInc.ToString(), (none.Count - noneInc).ToString(), none.Count.ToString()]);
                return t;
            }
            case ReportKind.ByCorrespondent:
            {
                var t = T("Кореспондент", "Входящи", "Изходящи", "Общо", "Последен документ");
                var docs = await db.Documents.AsNoTracking().Where(d => d.RegDate >= from && d.RegDate < toExclusive)
                    .Select(d => new { d.Correspondent, d.Direction, d.RegDate }).ToListAsync();
                foreach (var g in docs.GroupBy(d => d.Correspondent.Trim(), StringComparer.CurrentCultureIgnoreCase).OrderByDescending(g => g.Count()))
                {
                    var inc = g.Count(d => d.Direction == DocumentDirection.Incoming);
                    t.Rows.Add([g.Key, inc.ToString(), (g.Count() - inc).ToString(), g.Count().ToString(), D(g.Max(d => d.RegDate))]);
                }
                return t;
            }
            case ReportKind.Overdue:
            {
                var t = T("Рег. №", "Дата", "Кореспондент", "Относно", "Срок", "Просрочие (дни)", "Статус");
                var today = clock.Today;
                var docs = await db.Documents.AsNoTracking()
                    .Where(d => d.DueDate != null && d.DueDate < today && d.Status != DocumentStatus.Completed && !d.IsArchived)
                    .OrderBy(d => d.DueDate).ToListAsync();
                foreach (var d in docs)
                    t.Rows.Add([d.RegIndex, D(d.RegDate), d.Correspondent, d.Subject, D(d.DueDate), ((int)(today - d.DueDate!.Value.Date).TotalDays).ToString(), d.Status.Text()]);
                return t;
            }
            case ReportKind.Receipts:
            {
                var t = T("Изх. №", "Получател", "Баркод / № на пратка", "Изпратена", "Статус", "Връчена", "Получил");
                var list = await db.Receipts.AsNoTracking().Include(r => r.Document)
                    .Where(r => r.SentDate >= from && r.SentDate < toExclusive).OrderBy(r => r.SentDate).ToListAsync();
                foreach (var r in list)
                    t.Rows.Add([r.Document?.RegIndex ?? "", r.Recipient, r.TrackingNumber, D(r.SentDate), r.Status.Text(), D(r.ReceivedDate), r.ReceivedBy ?? ""]);
                return t;
            }
            case ReportKind.Tasks:
            {
                var t = T("Задача", "Резолюция", "Документ", "Изпълнител", "Срок", "Състояние", "Изпълнена на");
                var list = await db.Tasks.AsNoTracking().Include(x => x.Document).Include(x => x.Assignee)
                    .Where(x => x.CreatedAt >= from && x.CreatedAt < toExclusive).OrderBy(x => x.DueDate).ToListAsync();
                foreach (var x in list)
                    t.Rows.Add([x.Title, x.Resolution ?? "", x.Document?.RegIndex ?? "", x.Assignee?.FullName ?? "", D(x.DueDate), x.State.Text(), D(x.CompletedAt)]);
                return t;
            }
            case ReportKind.MonthlySummary:
            {
                var t = T("Месец", "Входящи", "Изходящи", "Общо");
                var docs = await db.Documents.AsNoTracking().Where(d => d.RegDate >= from && d.RegDate < toExclusive)
                    .Select(d => new { d.RegDate, d.Direction }).ToListAsync();
                foreach (var g in docs.GroupBy(d => new DateTime(d.RegDate.Year, d.RegDate.Month, 1)).OrderBy(g => g.Key))
                {
                    var inc = g.Count(d => d.Direction == DocumentDirection.Incoming);
                    t.Rows.Add([g.Key.ToString("MMMM yyyy", Bg), inc.ToString(), (g.Count() - inc).ToString(), g.Count().ToString()]);
                }
                var totalInc = docs.Count(d => d.Direction == DocumentDirection.Incoming);
                t.Rows.Add(["ОБЩО", totalInc.ToString(), (docs.Count - totalInc).ToString(), docs.Count.ToString()]);
                return t;
            }
            case ReportKind.Inventory:
            {
                var t = T("Инв. №", "Наименование", "Група", "Описание", "К-во", "Мярка", "Ед. стойност (€)", "Стойност (€)",
                    "Придобит", "Начин", "Документ", "Местонахождение", "МОЛ", "Състояние");
                var items = (await db.Inventory.AsNoTracking().Where(i => i.Status != InventoryStatus.WrittenOff).ToListAsync())
                    .OrderBy(i => InventoryService.NumberKey(i.InventoryNumber)).ThenBy(i => i.InventoryNumber, StringComparer.Ordinal).ToList();
                foreach (var i in items)
                    t.Rows.Add([i.InventoryNumber, i.Name, i.Category, i.Description ?? "", i.Quantity.ToString(CultureInfo.InvariantCulture), i.Unit,
                        Money(i.UnitPrice), Money(i.TotalValue), D(i.AcquiredOn), i.Source.Text(), i.AcquisitionDocument ?? "", i.Location ?? "",
                        i.ResponsiblePerson ?? "", i.Status.Text()]);
                t.Rows.Add(["ОБЩО", $"{items.Count} позиции", "", "", items.Sum(i => i.Quantity).ToString(CultureInfo.InvariantCulture), "", "",
                    Money(items.Sum(i => i.TotalValue)), "", "", "", "", "", ""]);
                return t;
            }
            case ReportKind.Members:
            {
                var year = clock.Today.Year;
                var t = T("№", "Име", "Вид", "Адрес", "Телефон", "Приет", $"Внос {year}");
                var paid = (await db.Dues.AsNoTracking().Where(d => d.Year == year).Select(d => d.MemberId).ToListAsync()).ToHashSet();
                var list = await db.Members.AsNoTracking().Where(m => m.LeftOn == null).OrderBy(m => m.Number).ToListAsync();
                foreach (var m in list)
                    t.Rows.Add([m.Number.ToString(CultureInfo.InvariantCulture), m.FullName, m.Kind.Text(), m.Address ?? "", m.Phone ?? "", D(m.JoinedOn),
                        paid.Contains(m.Id) ? "платен" : "неплатен"]);
                t.Rows.Add(["ОБЩО", $"{list.Count} членове", "", "", "", "", $"платили: {list.Count(m => paid.Contains(m.Id))}"]);
                return t;
            }
            case ReportKind.Dues:
            {
                var t = T("Дата", "Чл. №", "Член", "За година", "Сума (€)", "Квитанция");
                var list = await db.Dues.AsNoTracking().Include(d => d.Member)
                    .Where(d => d.PaidOn >= from && d.PaidOn < toExclusive).OrderBy(d => d.PaidOn).ToListAsync();
                foreach (var d in list)
                    t.Rows.Add([D(d.PaidOn), d.Member?.Number.ToString(CultureInfo.InvariantCulture) ?? "", d.Member?.FullName ?? "",
                        d.Year.ToString(CultureInfo.InvariantCulture), Money(d.Amount), d.Receipt ?? ""]);
                t.Rows.Add(["ОБЩО", "", $"{list.Count} плащания", "", Money(list.Sum(d => d.Amount)), ""]);
                return t;
            }
            case ReportKind.Decisions:
            {
                var t = T("Орган", "Протокол", "Решение №", "Текст", "Отговорник", "Срок", "Изпълнено");
                var list = await db.Decisions.AsNoTracking().Include(d => d.Meeting)
                    .Where(d => d.Meeting!.Date >= from && d.Meeting.Date < toExclusive).ToListAsync();
                foreach (var d in list.OrderBy(d => d.Meeting!.Date).ThenBy(d => d.Number))
                    t.Rows.Add([d.Meeting!.Body.Text(), d.Meeting.ProtocolText, d.Number.ToString(CultureInfo.InvariantCulture), d.Text, d.Responsible ?? "",
                        d.DueDate is { } due ? D(due) : "", d.IsDone ? "да" : "не"]);
                return t;
            }
            case ReportKind.Events:
            {
                var t = T("Дата", "Проява", "Вид", "Място", "Състав", "Участници", "Посетители", "Награди");
                var list = await db.Events.AsNoTracking().Include(e => e.Group)
                    .Where(e => e.Date >= from && e.Date < toExclusive).OrderBy(e => e.Date).ToListAsync();
                foreach (var e in list)
                    t.Rows.Add([D(e.Date), e.Title, e.Kind.Text(), e.Place ?? "", e.Group?.Name ?? "", e.Participants?.ToString(CultureInfo.InvariantCulture) ?? "",
                        e.Audience?.ToString(CultureInfo.InvariantCulture) ?? "", e.Awards ?? ""]);
                t.Rows.Add(["ОБЩО", $"{list.Count} прояви", "", "", "", "", list.Sum(e => e.Audience ?? 0).ToString(CultureInfo.InvariantCulture), ""]);
                return t;
            }
            case ReportKind.InventoryByCategory:
            {
                var t = T("Група", "Позиции", "Количество", "Стойност (€)");
                var items = await db.Inventory.AsNoTracking().Where(i => i.Status != InventoryStatus.WrittenOff).ToListAsync();
                foreach (var g in items.GroupBy(i => i.Category).OrderByDescending(g => g.Sum(i => i.TotalValue)))
                    t.Rows.Add([g.Key, g.Count().ToString(CultureInfo.InvariantCulture), g.Sum(i => i.Quantity).ToString(CultureInfo.InvariantCulture), Money(g.Sum(i => i.TotalValue))]);
                t.Rows.Add(["ОБЩО", items.Count.ToString(CultureInfo.InvariantCulture), items.Sum(i => i.Quantity).ToString(CultureInfo.InvariantCulture), Money(items.Sum(i => i.TotalValue))]);
                return t;
            }
            case ReportKind.InventoryWrittenOff:
            {
                var t = T("Инв. №", "Наименование", "Група", "К-во", "Стойност (€)", "Придобит", "Бракуван", "Основание");
                var items = (await db.Inventory.AsNoTracking().Where(i => i.Status == InventoryStatus.WrittenOff).ToListAsync())
                    .Where(i => i.WrittenOffOn >= from && i.WrittenOffOn < toExclusive).OrderBy(i => i.WrittenOffOn).ToList();
                foreach (var i in items)
                    t.Rows.Add([i.InventoryNumber, i.Name, i.Category, i.Quantity.ToString(CultureInfo.InvariantCulture), Money(i.TotalValue),
                        D(i.AcquiredOn), D(i.WrittenOffOn), i.WriteOffReason ?? ""]);
                return t;
            }
            default:
            {
                var t = T("Дата и час", "Потребител", "Действие", "Подробности");
                var list = await db.Audit.AsNoTracking().Where(a => a.Timestamp >= from && a.Timestamp < toExclusive).OrderBy(a => a.Id).ToListAsync();
                foreach (var a in list)
                    t.Rows.Add([a.Timestamp.ToString("dd.MM.yyyy HH:mm:ss"), a.UserName, a.Action, a.Details ?? ""]);
                return t;
            }
        }
    }

    public static void ExportXlsx(ReportTable table, string file)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Справка");
        var cols = table.Columns.Count;
        ws.Cell(1, 1).Value = table.Organization;
        ws.Cell(2, 1).Value = table.Title;
        ws.Cell(3, 1).Value = table.Subtitle;
        ws.Range(1, 1, 1, cols).Merge();
        ws.Range(2, 1, 2, cols).Merge().Style.Font.SetBold().Font.SetFontSize(14);
        ws.Range(3, 1, 3, cols).Merge();
        // Стилът се подготвя в една клетка и се прилага наведнъж: рамка по рамка за всяка клетка беше над половината от времето.
        var body = ws.Cell(5, 1).Style;
        body.Border.SetTopBorder(XLBorderStyleValues.Thin).Border.SetBottomBorder(XLBorderStyleValues.Thin)
            .Border.SetLeftBorder(XLBorderStyleValues.Thin).Border.SetRightBorder(XLBorderStyleValues.Thin)
            .Alignment.SetVertical(XLAlignmentVerticalValues.Top);
        ws.Range(5, 1, 5 + table.Rows.Count, cols).Style = body;
        for (var c = 0; c < cols; c++) ws.Cell(5, c + 1).Value = table.Columns[c];
        var header = ws.Range(5, 1, 5, cols);
        header.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#1F4E79")).Font.SetFontColor(XLColor.White);
        for (var r = 0; r < table.Rows.Count; r++)
        for (var c = 0; c < cols; c++)
        {
            var text = table.Rows[r][c];
            var cell = ws.Cell(6 + r, c + 1);
            // Цели числа без водеща нула (телефони, баркодове и номера с нули остават текст).
            if (text.Length is > 0 and <= 9 && (text == "0" || text[0] != '0') && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) cell.Value = n;
            else if (MoneyText.IsMatch(text) && decimal.TryParse(text, NumberStyles.Number, Bg, out var money))
            {
                // Суми („1 234,56“) – като числа, за да могат да се сумират в Excel.
                cell.Value = money;
                cell.Style.NumberFormat.Format = "#,##0.00";
            }
            else cell.Value = text;
        }
        // Ширината се смята по дължината на текста, за да не зависи от инсталираните шрифтове.
        for (var c = 0; c < cols; c++)
        {
            var max = Math.Max(table.Columns[c].Length, table.Rows.Count == 0 ? 0 : table.Rows.Max(r => r[c].Length));
            ws.Column(c + 1).Width = Math.Clamp(max + 3, 10, 60);
            ws.Column(c + 1).Style.Alignment.SetWrapText(max > 57);
        }
        ws.Cell(7 + table.Rows.Count, 1).Value = $"Изготвено на {table.GeneratedAt:dd.MM.yyyy HH:mm} ч. с CHITALIUM. Брой редове: {table.Rows.Count}";
        ws.SheetView.FreezeRows(5);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.FitToPages(1, 0);
        wb.SaveAs(file);
    }

    public static void ExportHtml(ReportTable table, string file)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"bg\"><head><meta charset=\"utf-8\"><title>").Append(E(table.Title)).Append("</title><style>")
            .Append("body{font-family:'Segoe UI',Arial,sans-serif;margin:24px;color:#1b1f24}h1{font-size:20px;margin:4px 0}")
            .Append(".org{font-size:14px;color:#555}.sub{color:#555;margin-bottom:16px}table{border-collapse:collapse;width:100%;font-size:12px}")
            .Append("th{background:#1f4e79;color:#fff;text-align:left}th,td{border:1px solid #c8ccd1;padding:5px 7px;vertical-align:top}")
            .Append("tr:nth-child(even) td{background:#f4f6f8}.foot{margin-top:14px;font-size:11px;color:#666}")
            .Append("@media print{body{margin:0}@page{size:A4 landscape;margin:12mm}}</style></head><body>")
            .Append("<div class=\"org\">").Append(E(table.Organization)).Append("</div><h1>").Append(E(table.Title)).Append("</h1><div class=\"sub\">")
            .Append(E(table.Subtitle)).Append("</div><table><thead><tr>");
        foreach (var c in table.Columns) sb.Append("<th>").Append(E(c)).Append("</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var r in table.Rows)
        {
            sb.Append("<tr>");
            foreach (var c in r) sb.Append("<td>").Append(E(c)).Append("</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table><div class=\"foot\">Изготвено на ").Append(table.GeneratedAt.ToString("dd.MM.yyyy HH:mm"))
            .Append(" ч. с CHITALIUM. Брой редове: ").Append(table.Rows.Count).Append("</div></body></html>");
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
    }

    public static void ExportCsv(ReportTable table, string file)
    {
        static string Q(string s)
        {
            // Excel изпълнява клетка, започваща с =, +, - или @. Темата на входящо писмо идва отвън, затова се обезврежда с апостроф;
            // числата и телефоните („-5,00“, „+359 88…“) остават без промяна.
            if (s.Length > 0 && (s[0] is '=' or '@' or '\t' or '\r' || s[0] is '+' or '-' && s.Skip(1).Any(c => !char.IsAsciiDigit(c) && !char.IsWhiteSpace(c) && c is not (',' or '.'))))
                s = "'" + s;
            return s.AsSpan().ContainsAny(";\"\n\r") ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(';', table.Columns.Select(Q)));
        foreach (var r in table.Rows) sb.AppendLine(string.Join(';', r.Select(Q)));
        // UTF-8 с BOM и разделител „;“ – отваря се директно в Excel с български настройки.
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
    }

    public static string Money(decimal v) => v.ToString("N2", Bg);

    private static string D(DateTime? d) => d?.ToString("dd.MM.yyyy") ?? "";
    private static string Join(string? a, string b) => string.Join(" / ", new[] { a, b }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
