using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Reports;

/// <summary>Покани, протоколи и годишен доклад – редактируеми Word документи върху бланката на читалището.</summary>
public class ChitalishteDocuments(IDbFactory dbFactory, DocumentGenerator generator, SettingsService settings, IAppPaths paths, IClock clock)
{
    private static readonly CultureInfo Bg = CultureInfo.GetCultureInfo("bg-BG");

    private string Target(string name) =>
        Path.Combine(paths.GeneratedDir, $"{string.Concat(name.Split(Path.GetInvalidFileNameChars()))} {clock.Now:yyyy-MM-dd HHmmss}.docx");

    /// <summary>Покана за заседание с дневния ред.</summary>
    public async Task<string> InvitationAsync(Meeting m)
    {
        var org = await OrganizationInfo.LoadAsync(settings);
        var c = new List<OpenXmlElement>
        {
            WordText.Para("ПОКАНА", bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 400, spaceAfter: 300),
            WordText.Para((m.Body == GoverningBody.GeneralAssembly
                              ? $"Читалищното настоятелство на {org.Name} свиква {(m.IsExtraordinary ? "извънредно " : "")}общо събрание на членовете на читалището, което ще се проведе на "
                              : $"{Cap(org.HeadTitle)} на {org.Name} кани {Invitees(m.Body)} на {(m.IsExtraordinary ? "извънредно " : "")}{MeetingName(m.Body)}, което ще се проведе на ") +
                          $"{m.Date.ToString("d MMMM yyyy 'г.'", Bg)} от {m.Date:HH:mm} ч." + (m.Place.Length > 0 ? $" в {m.Place}" : "") + ",",
                align: JustificationValues.Both, firstLineIndent: true),
            WordText.Para("при следния", align: JustificationValues.Both, firstLineIndent: true),
            WordText.Para("ДНЕВЕН РЕД:", bold: true, align: JustificationValues.Center, spaceBefore: 200, spaceAfter: 160),
        };
        var i = 1;
        foreach (var point in AgendaPoints(m.Agenda)) c.Add(WordText.Para($"{i++}. {point}", align: JustificationValues.Both, indentLeft: 360));
        if (m.Body == GoverningBody.GeneralAssembly)
            c.Add(WordText.Para("При липса на кворум събранието се провежда по реда, предвиден в устава на читалището.",
                size: 22, align: JustificationValues.Both, firstLineIndent: true, spaceBefore: 240));
        c.Add(WordText.Para(org.HeadTitle.ToUpperInvariant() + ":  ……………………", bold: true, spaceBefore: 700));
        if (org.Head.Length > 0) c.Add(WordText.Para("/" + org.Head + "/", indentLeft: 2200));
        return await generator.WriteAsync(Target($"Покана {m.Body.Text()} {m.Date:dd.MM.yyyy}"), c, withNumber: true);
    }

    /// <summary>Удостоверение за получено дарение (за данъчните облекчения на дарителя по ЗДДФЛ/ЗКПО).</summary>
    public async Task<string> DonationCertificateAsync(Donation d)
    {
        if (d.Id == 0 || d.Number == 0) throw new ValidationException("Първо запазете дарението – удостоверението получава номер при записа.");
        var org = await OrganizationInfo.LoadAsync(settings);
        var orgLine = org.Name + (org.Eik.Length > 0 ? $", ЕИК {org.Eik}" : "") +
                      (org.Address.Length > 0 || org.City.Length > 0 ? ", със седалище и адрес на управление " + string.Join(", ", new[] { org.City, org.Address }.Where(x => x.Length > 0)) : "");
        var donor = d.DonorName + (d.DonorId is { Length: > 0 } id ? (d.DonorType == DonorType.Company ? $", ЕИК {id}" : $", ЕГН {id}") : "") +
                    (d.DonorAddress is { Length: > 0 } a ? $", адрес: {a}" : "");
        var what = d.Kind == DonationKind.Money
            ? $"парично дарение в размер на {d.Amount.ToString("N2", Bg)} € (словом: {MoneyWords.Euro(d.Amount)}), " +
              (d.Account == CashAccount.Bank ? "постъпило по банковата сметка на читалището" : "внесено в брой в касата на читалището")
            : $"дарение в натура: {d.Items}, на обща стойност {d.Amount.ToString("N2", Bg)} € (словом: {MoneyWords.Euro(d.Amount)})";
        var c = new List<OpenXmlElement>
        {
            WordText.Para("УДОСТОВЕРЕНИЕ", bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 400, spaceAfter: 60),
            WordText.Para($"за дарение № {d.CertificateNumber}", align: JustificationValues.Center, spaceAfter: 300),
            WordText.Para($"{orgLine}, удостоверява, че на {d.Date.ToString("d MMMM yyyy 'г.'", Bg)} получи от {donor} {what}.",
                align: JustificationValues.Both, firstLineIndent: true),
            WordText.Para($"Дарението е предназначено {d.Purpose.TrimEnd('.')}.", align: JustificationValues.Both, firstLineIndent: true),
            WordText.Para("Читалището е юридическо лице с нестопанска цел, учредено по Закона за народните читалища. " +
                          "Удостоверението се издава на дарителя, за да послужи пред Националната агенция за приходите.",
                size: 22, align: JustificationValues.Both, firstLineIndent: true, spaceBefore: 120),
            WordText.Para($"Дата: {clock.Today.ToString("dd.MM.yyyy 'г.'", Bg)}", spaceBefore: 400),
            WordText.Para(org.HeadTitle.ToUpperInvariant() + ":  ……………………", bold: true, spaceBefore: 400),
        };
        if (org.Head.Length > 0) c.Add(WordText.Para("/" + org.Head + "/", indentLeft: 2200));
        c.Add(WordText.Para("Печат", size: 20, spaceBefore: 200));
        return await generator.WriteAsync(Target($"Удостоверение за дарение {d.Number}-{d.Year} {d.DonorName}"), c);
    }

    private static string Days(int n) => n == 1 ? "1 ден" : $"{n} дни";

    /// <summary>Удостоверение за положен доброволен труд (напр. за ученици, кандидатстване, работодател).</summary>
    public async Task<string> VolunteerCertificateAsync(string name, IReadOnlyList<VolunteerWork> work, DateTime from, DateTime to)
    {
        if (work.Count == 0) throw new ValidationException($"За {name} няма въведен доброволен труд през периода.");
        var org = await OrganizationInfo.LoadAsync(settings);
        var hours = work.Sum(w => w.Hours);
        var c = new List<OpenXmlElement>
        {
            WordText.Para("УДОСТОВЕРЕНИЕ", bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 400, spaceAfter: 300),
            WordText.Para($"{org.Name}" + (org.Eik.Length > 0 ? $", ЕИК {org.Eik}," : "") + $" удостоверява, че {name} е положил(а) доброволен труд в читалището " +
                          $"в периода от {from.ToString("dd.MM.yyyy", Bg)} г. до {to.ToString("dd.MM.yyyy", Bg)} г. – общо {hours.ToString("0.##", Bg)} часа в {Days(work.Select(w => w.Date).Distinct().Count())}, както следва:",
                align: JustificationValues.Both, firstLineIndent: true, spaceAfter: 160),
        };
        foreach (var w in work.OrderBy(w => w.Date))
            c.Add(WordText.Para($"{w.Date.ToString("dd.MM.yyyy", Bg)} – {w.Hours.ToString("0.##", Bg)} ч. – {w.Activity}", size: 22, indentLeft: 360));
        c.Add(WordText.Para("Удостоверението се издава по искане на лицето, за да послужи пред когото е необходимо.",
            align: JustificationValues.Both, firstLineIndent: true, spaceBefore: 240));
        c.Add(WordText.Para($"Дата: {clock.Today.ToString("dd.MM.yyyy 'г.'", Bg)}", spaceBefore: 400));
        c.Add(WordText.Para(org.HeadTitle.ToUpperInvariant() + ":  ……………………", bold: true, spaceBefore: 400));
        if (org.Head.Length > 0) c.Add(WordText.Para("/" + org.Head + "/", indentLeft: 2200));
        return await generator.WriteAsync(Target($"Удостоверение за доброволен труд {name}"), c);
    }

    /// <summary>Протокол от проведено заседание с решенията.</summary>
    public async Task<string> ProtocolAsync(Meeting m)
    {
        if (m.Status != MeetingStatus.Held || m.ProtocolNumber is null)
            throw new ValidationException("Протокол се съставя за проведено заседание. Отбележете го като „Проведено“ и запазете.");
        var org = await OrganizationInfo.LoadAsync(settings);
        var c = new List<OpenXmlElement>
        {
            WordText.Para($"ПРОТОКОЛ № {m.ProtocolNumber}", bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 400, spaceAfter: 60),
            WordText.Para($"от {(m.IsExtraordinary ? "извънредно " : "")}{MeetingName(m.Body)} на {org.Name}", align: JustificationValues.Center, spaceAfter: 300),
            WordText.Para($"Днес, {m.Date.ToString("d MMMM yyyy 'г.'", Bg)}, от {m.Date:HH:mm} ч." + (m.Place.Length > 0 ? $" в {m.Place}" : "") +
                          $", се проведе {MeetingName(m.Body)}.", align: JustificationValues.Both, firstLineIndent: true),
        };
        if (m.Present is { } p)
            c.Add(WordText.Para($"Присъстваха {p}" + (m.Members is { } all ? $" от общо {all} членове." : " членове."),
                align: JustificationValues.Both, firstLineIndent: true));
        if (m.Chair is { Length: > 0 }) c.Add(WordText.Para($"Заседанието беше открито и ръководено от {m.Chair}.", align: JustificationValues.Both, firstLineIndent: true));
        c.Add(WordText.Para("ДНЕВЕН РЕД:", bold: true, align: JustificationValues.Center, spaceBefore: 200, spaceAfter: 160));
        var i = 1;
        foreach (var point in AgendaPoints(m.Agenda)) c.Add(WordText.Para($"{i++}. {point}", align: JustificationValues.Both, indentLeft: 360));
        c.Add(WordText.Para("РАЗИСКВАНИЯ И РЕШЕНИЯ:", bold: true, align: JustificationValues.Center, spaceBefore: 240, spaceAfter: 160));
        c.Add(WordText.Para("……………………………………………………………………………………………………", align: JustificationValues.Both));
        foreach (var d in m.Decisions.OrderBy(d => d.Number))
        {
            c.Add(WordText.Para($"РЕШЕНИЕ № {d.Number}", bold: true, spaceBefore: 200));
            c.Add(WordText.Para(d.Text, align: JustificationValues.Both, firstLineIndent: true));
            if (d.Vote is { Length: > 0 }) c.Add(WordText.Para("Гласували: " + d.Vote, size: 22, firstLineIndent: true));
            var extra = string.Join("; ", new[]
            {
                d.Responsible is { Length: > 0 } r ? "отговорник: " + r : "",
                d.DueDate is { } due ? "срок: " + due.ToString("dd.MM.yyyy 'г.'", Bg) : ""
            }.Where(s => s.Length > 0));
            if (extra.Length > 0) c.Add(WordText.Para(Cap(extra) + ".", size: 22, firstLineIndent: true));
        }
        c.Add(WordText.Para("Поради изчерпване на дневния ред заседанието беше закрито.", align: JustificationValues.Both, firstLineIndent: true, spaceBefore: 240));
        c.Add(WordText.Para("Председателстващ: ……………………" + (m.Chair is { Length: > 0 } ch ? $"  /{ch}/" : ""), spaceBefore: 500));
        c.Add(WordText.Para("Протоколчик: ……………………" + (m.Secretary is { Length: > 0 } s ? $"  /{s}/" : ""), spaceBefore: 300));
        return await generator.WriteAsync(Target($"Протокол {m.ProtocolNumber} {m.Body.Text()} {m.Date:dd.MM.yyyy}"), c);
    }

    /// <summary>
    /// Годишен доклад за читалищната дейност (чл. 26а от ЗНЧ) – сглобен от въведените членове, органи, заседания,
    /// състави, прояви и имущество. Финансовата част се попълва ръчно.
    /// </summary>
    public async Task<string> AnnualReportAsync(int year)
    {
        var org = await OrganizationInfo.LoadAsync(settings);
        var start = new DateTime(year, 1, 1);
        var end = new DateTime(year, 12, 31);
        var next = start.AddYears(1);
        await using var db = dbFactory.Create();

        var members = await db.Members.AsNoTracking().ToListAsync();
        var atEnd = members.Where(m => m.JoinedOn < next && (m.LeftOn is null || m.LeftOn >= next)).ToList();
        var joined = members.Count(m => m.JoinedOn >= start && m.JoinedOn < next);
        var left = members.Count(m => m.LeftOn >= start && m.LeftOn < next);
        var dues = await db.Dues.AsNoTracking().Where(d => d.Year == year).ToListAsync();
        var bodies = await db.BodyMembers.AsNoTracking().Where(b => b.MandateFrom < next && (b.MandateTo == null || b.MandateTo >= end)).ToListAsync();
        var meetings = await db.Meetings.AsNoTracking().Include(m => m.Decisions)
            .Where(m => m.Status == MeetingStatus.Held && m.Date >= start && m.Date < next).ToListAsync();
        var groups = (await db.Groups.AsNoTracking().ToListAsync()).Where(g => g.IsActive && (g.FoundedOn is null || g.FoundedOn < next)).ToList();
        var events = await db.Events.AsNoTracking().Include(e => e.Group).Where(e => e.Date >= start && e.Date < next).OrderBy(e => e.Date).ToListAsync();
        var inventory = await db.Inventory.AsNoTracking().ToListAsync();
        var acquired = inventory.Where(i => i.AcquiredOn >= start && i.AcquiredOn < next).ToList();
        var writtenOff = inventory.Where(i => i.WrittenOffOn >= start && i.WrittenOffOn < next).ToList();

        var c = new List<OpenXmlElement>
        {
            WordText.Para("ДОКЛАД", bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 300, spaceAfter: 60),
            WordText.Para($"за осъществените читалищни дейности и за изразходваните средства през {year} г.", bold: true, align: JustificationValues.Center),
            WordText.Para($"на {org.Name}" + (org.City.Length > 0 ? ", " + org.City : ""), align: JustificationValues.Center, spaceAfter: 300),
        };
        var n = 0;
        void H(string text) => c.Add(WordText.Para($"{++n}. {text}", bold: true, spaceBefore: 280, spaceAfter: 120));
        void P(string text) => c.Add(WordText.Para(text, align: JustificationValues.Both, firstLineIndent: true));

        H("Общи сведения");
        P($"{org.Name}" + (org.Eik.Length > 0 ? $", ЕИК {org.Eik}" : "") +
          (org.Address.Length > 0 || org.City.Length > 0 ? ", със седалище и адрес: " + string.Join(", ", new[] { org.City, org.Address }.Where(s => s.Length > 0)) : "") + ".");
        if (org.Head.Length > 0) P($"{Cap(org.HeadTitle)}: {org.Head}.");

        H("Членски състав");
        if (members.Count == 0) P("Няма въведени членове в програмата.");
        else
        {
            P($"Към 31.12.{year} г. читалището има {atEnd.Count} членове: " +
              string.Join(", ", Enum.GetValues<MemberKind>().Select(k => (k, atEnd.Count(m => m.Kind == k))).Where(x => x.Item2 > 0)
                  .Select(x => $"{x.k.Text().ToLower(Bg)} – {x.Item2}")) + ".");
            P($"През годината са приети {joined} и са отписани {left} членове. Членски внос за {year} г. са платили {dues.Count} членове, " +
              $"събраната сума е {Money(dues.Sum(d => d.Amount))} €.");
        }

        H("Ръководни органи и заседания");
        foreach (var body in new[] { GoverningBody.Board, GoverningBody.AuditCommittee })
        {
            var list = bodies.Where(b => b.Body == body).OrderBy(b => b.Position.StartsWith("Председател") ? 0 : 1).ThenBy(b => b.Name).ToList();
            if (list.Count > 0) P($"{body.Text()}: " + string.Join(", ", list.Select(b => $"{b.Name} ({b.Position.ToLower(Bg)})")) + ".");
        }
        foreach (var body in Enum.GetValues<GoverningBody>())
        {
            var held = meetings.Where(m => m.Body == body).ToList();
            if (held.Count > 0) P($"{body.Text()}: проведени заседания – {held.Count}, взети решения – {held.Sum(m => m.Decisions.Count)}.");
        }
        if (bodies.Count == 0 && meetings.Count == 0) P("Няма въведени данни за органите и заседанията.");

        H("Любителско художествено творчество, школи и клубове");
        if (groups.Count == 0) P("Няма въведени състави, школи и клубове.");
        else
        {
            P($"В читалището са действали {groups.Count} състава, школи и клуба с общо {groups.Sum(g => g.Participants)} участници.");
            c.Add(WordText.Table(["Наименование", "Вид", "Ръководител", "Участници", "Възраст"],
                groups.Select(g => new[] { g.Name, g.Kind.Text(), g.Leader ?? "", g.Participants.ToString(Bg), g.AgeGroup ?? "" })));
        }

        H("Културни прояви");
        if (events.Count == 0) P("Няма въведени прояви за годината.");
        else
        {
            P($"Осъществени са {events.Count} прояви" + (events.Any(e => e.Audience > 0) ? $" с общо {events.Sum(e => e.Audience ?? 0)} посетители" : "") + ": " +
              string.Join(", ", events.GroupBy(e => e.Kind).OrderByDescending(g => g.Count()).Select(g => $"{g.Key.Text().ToLower(Bg)} – {g.Count()}")) + ".");
            c.Add(WordText.Table(["Дата", "Проява", "Вид", "Място", "Състав", "Посетители"],
                events.Select(e => new[] { e.Date.ToString("dd.MM.yyyy", Bg), e.Title, e.Kind.Text(), e.Place ?? "", e.Group?.Name ?? "", e.Audience?.ToString(Bg) ?? "" })));
            var awards = events.Where(e => !string.IsNullOrWhiteSpace(e.Awards)).ToList();
            if (awards.Count > 0)
            {
                c.Add(WordText.Para("Награди и отличия:", bold: true, spaceBefore: 160));
                foreach (var e in awards) c.Add(WordText.Para($"• {e.Title} ({e.Date:dd.MM.yyyy}): {e.Awards}", align: JustificationValues.Both, indentLeft: 360));
            }
        }

        H("Материална база");
        P(acquired.Count == 0 ? "През годината не е заприходено ново имущество."
            : $"Заприходени са {acquired.Count} позиции ({acquired.Sum(i => i.Quantity)} бр.) на обща стойност {Money(acquired.Sum(i => i.TotalValue))} €, " +
              $"от тях чрез дарение – {acquired.Count(i => i.Source == InventorySource.Donation)}, по проекти – {acquired.Count(i => i.Source == InventorySource.Project)}.");
        if (writtenOff.Count > 0) P($"Бракувани са {writtenOff.Count} позиции на стойност {Money(writtenOff.Sum(i => i.TotalValue))} €.");

        H("Изразходвани средства");
        P("(Попълва се по данни от счетоводството: субсидия, собствени приходи, приходи от проекти и дарения, разходи по видове.)");
        c.Add(WordText.Para("……………………………………………………………………………………………………", align: JustificationValues.Both));

        c.Add(WordText.Para(org.HeadTitle.ToUpperInvariant() + ":  ……………………", bold: true, spaceBefore: 700));
        if (org.Head.Length > 0) c.Add(WordText.Para("/" + org.Head + "/", indentLeft: 2200));
        return await generator.WriteAsync(Target($"Доклад за дейността {year}"), c, withNumber: true);
    }

    public static IEnumerable<string> AgendaPoints(string agenda) =>
        agenda.Split('\n').Select(l => l.Trim().TrimStart('-', '•', '*').Trim())
            .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"^\d+[\.\)]\s*", ""))
            .Where(l => l.Length > 0);

    private static string MeetingName(GoverningBody b) => b switch
    {
        GoverningBody.GeneralAssembly => "общо събрание",
        GoverningBody.Board => "заседание на читалищното настоятелство",
        _ => "заседание на проверителната комисия",
    };

    private static string Invitees(GoverningBody b) => b switch
    {
        GoverningBody.GeneralAssembly => "членовете на читалището",
        GoverningBody.Board => "членовете на читалищното настоятелство",
        _ => "членовете на проверителната комисия",
    };

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0], Bg) + s[1..];
    private static string Money(decimal v) => v.ToString("N2", Bg);
}
