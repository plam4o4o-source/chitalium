using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>Ред от справката: показател, стойност и откъде идва.</summary>
public sealed record NsiRow(string Label, string Value, string? Note = null);

public sealed record NsiSection(string Title, IReadOnlyList<NsiRow> Rows);

/// <summary>Показател, който програмата не води и се въвежда ръчно (пази се по години).</summary>
public sealed record NsiManualField(string Key, string Section, string Label);

public sealed record NsiReport(int Year, IReadOnlyList<NsiSection> Sections);

/// <summary>
/// Помощна справка за годишното статистическо изследване на НСИ за дейността на читалищата: събира от програмата
/// данните, които формулярът пита (членове, зали, школи и състави с изявите им, прояви, доброволен труд, приходи и разходи),
/// а показателите, които програмата не води (библиотека, персонал), се въвеждат ръчно. Не е официалният формуляр.
/// </summary>
public class NsiReportService(IDbFactory dbFactory, SettingsService settings, CashService cash, VolunteerService volunteers, ICurrentUser currentUser)
{
    private static readonly CultureInfo Bg = CultureInfo.GetCultureInfo("bg-BG");

    public static readonly IReadOnlyList<NsiManualField> ManualFields =
    [
        new("branches", "Общи данни", "Брой клонове на читалището"),
        new("computers", "Общи данни", "Компютри за ползване от посетителите"),
        new("internet", "Общи данни", "Компютри с достъп до интернет за посетителите"),
        new("staff", "Персонал", "Персонал – общо (брой лица)"),
        new("staffHigher", "Персонал", "в т.ч. с висше образование"),
        new("libraryFund", "Библиотека", "Библиотечен фонд към 31.12 (библиотечни единици)"),
        new("libraryNew", "Библиотека", "Новопостъпили библиотечни единици през годината"),
        new("libraryReaders", "Библиотека", "Регистрирани читатели"),
        new("libraryVisits", "Библиотека", "Посещения"),
        new("libraryLoans", "Библиотека", "Заети библиотечни единици"),
    ];

    private static string Key(int year, string field) => $"nsi.{year}.{field}";

    public async Task<Dictionary<string, string>> ManualValuesAsync(int year)
    {
        var all = await settings.GetAllAsync($"nsi.{year}.");
        return ManualFields.ToDictionary(f => f.Key, f => all.GetValueOrDefault(Key(year, f.Key)) ?? "");
    }

    public async Task SaveManualValuesAsync(int year, IReadOnlyDictionary<string, string> values)
    {
        if (!currentUser.CanEdit) throw new AccessDeniedException("Профилът ви е само за преглед и няма права за промени.");
        foreach (var f in ManualFields)
        {
            var v = values.GetValueOrDefault(f.Key)?.Trim() ?? "";
            if (v.Length > 0 && (!int.TryParse(v.Replace(" ", ""), NumberStyles.None, Bg, out var n) || n < 0))
                throw new ValidationException($"„{f.Label}“: въведете цяло неотрицателно число.");
            await settings.SetAsync(Key(year, f.Key), v.Replace(" ", ""));
        }
    }

    public async Task<NsiReport> BuildAsync(int year)
    {
        await Background.Switch();
        var from = new DateTime(year, 1, 1);
        var to = new DateTime(year, 12, 31);
        var next = to.AddDays(1);
        var manual = await ManualValuesAsync(year);
        string M(string key) => manual.GetValueOrDefault(key) is { Length: > 0 } v ? v : "—";
        static string N(int n) => n.ToString("N0", Bg);
        static string E(decimal v) => v.ToString("N2", Bg) + " €";

        await using var db = dbFactory.Create();
        var sections = new List<NsiSection>();

        // Общи данни
        var halls = await db.Halls.AsNoTracking().Where(h => h.IsActive).ToListAsync();
        sections.Add(new("Общи данни",
        [
            new("Брой клонове на читалището", M("branches"), "ръчно"),
            new("Зали", N(halls.Count), halls.Count > 0 ? string.Join(", ", halls.Select(h => h.Name + (h.Capacity is { } c ? $" ({c} места)" : ""))) : "въведете залите в „Зали и наеми“"),
            new("Места в залите – общо", N(halls.Sum(h => h.Capacity ?? 0))),
            new("Компютри за ползване от посетителите", M("computers"), "ръчно"),
            new("в т.ч. с достъп до интернет", M("internet"), "ръчно"),
        ]));

        // Членове към 31.12
        var members = await db.Members.AsNoTracking().ToListAsync();
        var active = members.Where(m => m.JoinedOn < next && (m.LeftOn is null || m.LeftOn >= next)).ToList();
        sections.Add(new("Членове (към 31.12)",
        [
            new("Членове – общо", N(active.Count)),
            new("в т.ч. действителни", N(active.Count(m => m.Kind == MemberKind.Regular))),
            new("в т.ч. спомагателни", N(active.Count(m => m.Kind == MemberKind.Supporting))),
            new("в т.ч. колективни", N(active.Count(m => m.Kind == MemberKind.Collective))),
            new("Новоприети през годината", N(members.Count(m => m.JoinedOn >= from && m.JoinedOn < next))),
            new("Отписани през годината", N(members.Count(m => m.LeftOn >= from && m.LeftOn < next))),
            new("Платили членски внос за годината", N(await db.Dues.CountAsync(d => d.Year == year))),
        ]));

        // Школи, групи и състави с изявите им
        var groups = await db.Groups.AsNoTracking().Where(g => g.IsActive && (g.FoundedOn == null || g.FoundedOn < next)).ToListAsync();
        var events = await db.Events.AsNoTracking().Where(e => e.Date >= from && e.Date < next).ToListAsync();
        var groupRows = new List<NsiRow>();
        foreach (var kind in Enum.GetValues<GroupKind>())
        {
            var g = groups.Where(x => x.Kind == kind).ToList();
            if (g.Count == 0) continue;
            var ids = g.Select(x => x.Id).ToHashSet();
            groupRows.Add(new(kind.Text(), $"{N(g.Count)} бр. · {N(g.Sum(x => x.Participants))} участници · {N(events.Count(e => e.GroupId is { } id && ids.Contains(id)))} изяви",
                string.Join("; ", g.Select(x => x.Name))));
        }
        if (groupRows.Count == 0) groupRows.Add(new("Няма въведени школи, групи и състави", "—", "въведете ги в „Дейности и прояви“"));
        groupRows.Add(new("Участници – общо", N(groups.Sum(g => g.Participants))));
        sections.Add(new("Школи, групи и състави (действащи)", groupRows));

        // Културни прояви
        var eventRows = Enum.GetValues<EventKind>()
            .Select(k => (k, list: events.Where(e => e.Kind == k).ToList()))
            .Where(x => x.list.Count > 0)
            .Select(x => new NsiRow(x.k.Text(), $"{N(x.list.Count)} бр. · {N(x.list.Sum(e => e.Audience ?? 0))} посетители"))
            .ToList();
        eventRows.Add(new("Прояви – общо", N(events.Count)));
        eventRows.Add(new("Посетители – общо", N(events.Sum(e => e.Audience ?? 0))));
        eventRows.Add(new("Прояви с награди", N(events.Count(e => !string.IsNullOrWhiteSpace(e.Awards)))));
        sections.Add(new("Културни прояви", eventRows));

        // Библиотека и персонал – ръчно
        sections.Add(new("Библиотека", ManualFields.Where(f => f.Section == "Библиотека").Select(f => new NsiRow(f.Label, M(f.Key), "ръчно")).ToList()));
        sections.Add(new("Персонал", ManualFields.Where(f => f.Section == "Персонал").Select(f => new NsiRow(f.Label, M(f.Key), "ръчно")).ToList()));

        // Доброволен труд
        var totals = await volunteers.TotalsAsync(from, to);
        sections.Add(new("Доброволен труд",
        [
            new("Доброволци", N(totals.Count)),
            new("Положени часове", totals.Sum(t => t.Hours).ToString("N1", Bg)),
        ]));

        // Зали и наеми
        var bookings = await db.Bookings.AsNoTracking().Where(b => b.Start >= from && b.Start < next).ToListAsync();
        var rentals = bookings.Where(b => b.IsRental).ToList();
        sections.Add(new("Ползване на залите",
        [
            new("Резервации за дейността на читалището", $"{N(bookings.Count - rentals.Count)} · {bookings.Where(b => !b.IsRental).Sum(b => b.Hours).ToString("N1", Bg)} ч."),
            new("Отдаване под наем", $"{N(rentals.Count)} · {rentals.Sum(b => b.Hours).ToString("N1", Bg)} ч."),
        ]));

        // Финанси от касовата книга
        var y = await cash.YearAsync(year);
        var income = y.Categories.Where(c => c.Direction == CashDirection.Income).Select(c => new NsiRow(c.Category, E(c.Amount))).ToList();
        income.Add(new("Приходи – общо", E(y.TotalIncome), "от касовата книга, без трансферите каса ↔ банка"));
        sections.Add(new("Приходи", income));
        var expense = y.Categories.Where(c => c.Direction == CashDirection.Expense).Select(c => new NsiRow(c.Category, E(c.Amount))).ToList();
        expense.Add(new("Разходи – общо", E(y.TotalExpense), "от касовата книга"));
        sections.Add(new("Разходи", expense));

        // Проекти и дарения
        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.Status != ProjectStatus.Rejected && p.Status != ProjectStatus.Preparing && p.Status != ProjectStatus.Submitted).ToListAsync();
        // Проект без дати не се брои във всяка година: началото е датата на подаване (или въвеждане),
        // а краят – датата на отчета, на приключване, или „още тече“ за активните.
        static DateTime StartOf(Project p) => (p.StartDate ?? p.SubmittedOn ?? p.CreatedAt).Date;
        static DateTime? EndOf(Project p) => p.EndDate ?? p.ReportSubmittedOn ?? (p.Status == ProjectStatus.Completed ? p.UpdatedAt.Date : null);
        var yearProjects = projects.Where(p => StartOf(p) < next && (EndOf(p) ?? DateTime.MaxValue) >= from).ToList();
        var undated = yearProjects.Where(p => p.StartDate is null || p.EndDate is null).Select(p => p.Name).ToList();
        var donations = await db.Donations.AsNoTracking().Where(d => d.Year == year).ToListAsync();
        sections.Add(new("Проекти и дарения",
        [
            new("Проекти в изпълнение през годината", N(yearProjects.Count), string.Join("; ", yearProjects.Select(p => $"{p.Name} ({p.Funder})")) +
                (undated.Count > 0 ? $". Без въведен период (проверете): {string.Join("; ", undated)}" : "")),
            new("Одобрено финансиране по тях", E(yearProjects.Sum(p => p.Grant))),
            new("Дарения – брой", N(donations.Count)),
            new("Парични дарения", E(donations.Where(d => d.Kind == DonationKind.Money).Sum(d => d.Amount))),
            new("Дарения в натура (оценка)", E(donations.Where(d => d.Kind == DonationKind.InKind).Sum(d => d.Amount))),
        ]));

        return new NsiReport(year, sections);
    }
}
