using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>Проекти: кандидатстване, изпълнение, срокове за отчет и средства от касовата книга.</summary>
public class ProjectService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<Project>> SearchAsync(string? text = null, bool openOnly = false)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Projects.AsNoTracking().AsQueryable();
        if (openOnly) q = q.Where(p => p.Status != ProjectStatus.Rejected && p.Status != ProjectStatus.Completed);
        foreach (var term in SearchNormalizer.Terms(text)) q = q.Where(p => p.SearchText.Contains(term));
        var list = await q.ToListAsync();
        await FillMoneyAsync(db, list);
        return list.OrderBy(p => p.IsOpen ? 0 : 1).ThenByDescending(p => p.StartDate ?? p.SubmittedOn ?? p.CreatedAt).ToList();
    }

    public async Task<Project?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        var p = await db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (p is not null) await FillMoneyAsync(db, [p]);
        return p;
    }

    /// <summary>Касовите записи по проекта (за отчета пред финансиращата организация).</summary>
    public async Task<List<CashEntry>> EntriesAsync(int projectId)
    {
        await using var db = DbFactory.Create();
        return (await db.Cash.AsNoTracking().Where(e => e.ProjectId == projectId).ToListAsync()).OrderBy(e => e.Date).ThenBy(e => e.Id).ToList();
    }

    private static async Task FillMoneyAsync(ChitaliumDbContext db, List<Project> list)
    {
        if (list.Count == 0) return;
        var ids = list.Select(p => p.Id).ToList();
        var rows = await db.Cash.AsNoTracking().Where(e => e.ProjectId != null && ids.Contains(e.ProjectId.Value))
            .Select(e => new { e.ProjectId, e.Direction, e.Amount }).ToListAsync();
        foreach (var p in list)
        {
            p.Received = rows.Where(r => r.ProjectId == p.Id && r.Direction == CashDirection.Income).Sum(r => r.Amount);
            p.Spent = rows.Where(r => r.ProjectId == p.Id && r.Direction == CashDirection.Expense).Sum(r => r.Amount);
        }
    }

    public async Task<Project> SaveAsync(Project p)
    {
        RequireEdit();
        p.Name = p.Name?.Trim() ?? "";
        p.Funder = p.Funder?.Trim() ?? "";
        p.ContractNumber = Clean(p.ContractNumber);
        p.Responsible = Clean(p.Responsible);
        p.Notes = Clean(p.Notes);
        if (p.Name.Length == 0) throw new ValidationException("Въведете наименованието на проекта.");
        if (p.Funder.Length == 0) throw new ValidationException("Въведете финансиращата организация или програма.");
        if (p.Budget < 0 || p.Grant < 0) throw new ValidationException("Сумите не могат да са отрицателни.");
        if (p.Budget > 0 && p.Grant > p.Budget) throw new ValidationException("Одобреното финансиране е по-голямо от общия бюджет.");
        if (p.StartDate is { } s && p.EndDate is { } e && e < s) throw new ValidationException("Краят на проекта е преди началото му.");
        if (p.EndDate is { } end && p.ReportDeadline is { } rd && rd < end.AddDays(-366))
            throw new ValidationException("Срокът за отчет изглежда грешен – проверете годината.");
        if (p.Status == ProjectStatus.Completed && p.ReportDeadline is not null && p.ReportSubmittedOn is null)
            throw new ValidationException("За приключен проект попълнете датата на подаване на отчета.");
        p.SearchText = SearchNormalizer.Normalize(p.Name, p.Funder, p.ContractNumber, p.Responsible, p.Notes);
        p.UpdatedAt = clock.Now;

        await using var db = DbFactory.Create();
        var isNew = p.Id == 0;
        if (isNew)
        {
            p.CreatedAt = p.UpdatedAt;
            db.Projects.Add(p);
        }
        else
        {
            var existing = await db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == p.Id) ?? throw new ValidationException("Проектът не е намерен.");
            p.CreatedAt = existing.CreatedAt;
            db.Projects.Update(p);
        }
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Нов проект" : "Променен проект", "Project", p.Id, $"{p.Name} ({p.Funder}) – {p.Status.Text()}");
        await FillMoneyAsync(db, [p]);
        return p;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var p = await db.Projects.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Проектът не е намерен.");
        var n = await db.Cash.CountAsync(e => e.ProjectId == id);
        if (n > 0) throw new ValidationException($"Към проекта има {n} записа в касовата книга. Махнете проекта от тях, ако е въведен по грешка.");
        db.Projects.Remove(p);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрит проект", "Project", id, p.Name);
    }

    /// <summary>Неподадените отчети по проекти със срок до <paramref name="until"/> (за таблото и сроковете).</summary>
    public async Task<List<Project>> DueReportsAsync(DateTime until)
    {
        await using var db = DbFactory.Create();
        var day = until.Date;
        return await db.Projects.AsNoTracking()
            .Where(p => p.ReportDeadline != null && p.ReportDeadline <= day && p.ReportSubmittedOn == null
                        && p.Status != ProjectStatus.Rejected && p.Status != ProjectStatus.Completed)
            .OrderBy(p => p.ReportDeadline).ToListAsync();
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>Регистър на даренията с удостоверения; паричните дарения влизат автоматично в касовата книга.</summary>
public class DonationService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock, CashService cash)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public const string DefaultPurpose = "за общополезната дейност на читалището";

    public async Task<List<Donation>> SearchAsync(string? text, int? year)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Donations.AsNoTracking().AsQueryable();
        if (year is { } y) q = q.Where(d => d.Year == y);
        foreach (var term in SearchNormalizer.Terms(text)) q = q.Where(d => d.SearchText.Contains(term));
        return (await q.ToListAsync()).OrderByDescending(d => d.Year).ThenByDescending(d => d.Number).ToList();
    }

    public async Task<Donation?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        return await db.Donations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id);
    }

    public async Task<List<int>> YearsAsync()
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        return (await db.Donations.Select(d => d.Year).Distinct().ToListAsync()).Append(clock.Today.Year).Distinct().OrderDescending().ToList();
    }

    public async Task<Donation> SaveAsync(Donation d)
    {
        RequireEdit();
        d.DonorName = d.DonorName?.Trim() ?? "";
        d.DonorId = string.IsNullOrWhiteSpace(d.DonorId) ? null : d.DonorId.Trim();
        d.DonorAddress = string.IsNullOrWhiteSpace(d.DonorAddress) ? null : d.DonorAddress.Trim();
        d.Items = string.IsNullOrWhiteSpace(d.Items) ? null : d.Items.Trim();
        d.Purpose = string.IsNullOrWhiteSpace(d.Purpose) ? DefaultPurpose : d.Purpose.Trim();
        d.Notes = string.IsNullOrWhiteSpace(d.Notes) ? null : d.Notes.Trim();
        d.Date = d.Date.Date;
        if (d.DonorName.Length == 0) throw new ValidationException("Въведете името на дарителя.");
        if (d.Date == default) throw new ValidationException("Изберете дата на дарението.");
        if (d.Date > clock.Today) throw new ValidationException("Датата е в бъдещето.");
        if (d.Amount <= 0) throw new ValidationException(d.Kind == DonationKind.Money ? "Въведете сумата на дарението." : "Въведете оценката на дарените вещи.");
        if (decimal.Round(d.Amount, 2) != d.Amount) throw new ValidationException("Сумата може да е най-много с два знака след десетичната запетая.");
        if (d.Kind == DonationKind.InKind && d.Items is null) throw new ValidationException("Опишете дарените вещи.");
        if (d.DonorId is { } id)
        {
            var ok = d.DonorType == DonorType.Company
                ? System.Text.RegularExpressions.Regex.IsMatch(id, @"^(\d{9}|\d{13})$")
                : System.Text.RegularExpressions.Regex.IsMatch(id, @"^\d{10}$");
            if (!ok) throw new ValidationException(d.DonorType == DonorType.Company ? "ЕИК трябва да е 9 или 13 цифри." : "ЕГН трябва да е 10 цифри.");
        }
        if (d.Kind == DonationKind.InKind) d.Account = CashAccount.Cash;

        await using var db = DbFactory.Create();
        Donation? existing = null;
        CashEntry? oldEntry = null;
        if (d.Id != 0)
        {
            existing = await db.Donations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == d.Id) ?? throw new ValidationException("Дарението не е намерено.");
            oldEntry = await db.Cash.FirstOrDefaultAsync(e => e.DonationId == d.Id);
            if (existing.Date.Year != d.Date.Year)
                throw new ValidationException("Годината на дарението не може да се промени – удостоверението е номерирано в нея. Изтрийте и въведете дарението отново.");
            d.Year = existing.Year;
            d.Number = existing.Number;
            d.CreatedAt = existing.CreatedAt;
        }
        else d.Year = d.Date.Year;

        // Касовата книга: паричното дарение е приход по избраната сметка.
        var hadMoney = oldEntry is not null;
        var hasMoney = d.Kind == DonationKind.Money;
        var moneyChanged = hadMoney != hasMoney
                           || oldEntry is not null && (oldEntry.Amount != d.Amount || oldEntry.Date != d.Date || oldEntry.Account != d.Account);
        if (moneyChanged) await cash.EnsureCanReplaceAsync(oldEntry, hasMoney ? d.Account : null, d.Date, d.Amount);
        // В приключен месец текстът на касовия запис не се променя – книгата е подписана.
        var rewrite = !moneyChanged && oldEntry is not null && await cash.CanRewriteAsync(oldEntry);

        await using var tx = await db.Database.BeginTransactionAsync();
        if (existing is null)
            d.Number = Math.Max(await db.Donations.Where(x => x.Year == d.Year).Select(x => (int?)x.Number).MaxAsync() ?? 0,
                await LastDeletedNumberAsync(db, d.Year)) + 1;

        d.SearchText = SearchNormalizer.Normalize(d.CertificateNumber, d.DonorName, d.DonorId, d.Items, d.Purpose, d.Notes);
        d.UpdatedAt = clock.Now;
        if (existing is null)
        {
            d.CreatedAt = d.UpdatedAt;
            db.Donations.Add(d);
        }
        else db.Donations.Update(d);
        await db.SaveChangesAsync();

        var description = $"Дарение № {d.CertificateNumber} {d.Purpose}";
        if (moneyChanged)
        {
            if (oldEntry is not null && !hasMoney) db.Cash.Remove(oldEntry);
            else if (oldEntry is not null)
            {
                // Записът се поправя на място: проектът и номерът на касовия ордер, въведени в касовата книга, остават.
                oldEntry.Account = d.Account;
                oldEntry.Date = d.Date.Date;
                oldEntry.Amount = d.Amount;
                oldEntry.Counterparty = d.DonorName;
                oldEntry.Description = description;
                oldEntry.UpdatedAt = clock.Now;
                oldEntry.SearchText = CashService.SearchText(oldEntry);
            }
            else if (hasMoney)
            {
                var e = cash.Linked(d.Account, d.Date, d.Amount, CashService.DonationCategory, description, d.DonorName, null);
                e.DonationId = d.Id;
                db.Cash.Add(e);
            }
        }
        else if (oldEntry is not null && rewrite)
        {
            oldEntry.Counterparty = d.DonorName;
            oldEntry.Description = description;
            oldEntry.UpdatedAt = clock.Now;
            oldEntry.SearchText = CashService.SearchText(oldEntry);
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Audit.LogAsync(existing is null ? "Ново дарение" : "Променено дарение", "Donation", d.Id,
            $"№ {d.CertificateNumber} от {d.DonorName}: {d.Amount:N2} € ({d.Kind.Text().ToLowerInvariant()})");
        return d;
    }

    private static string LastNumberKey(int year) => $"donations.lastNumber.{year}";

    private static async Task<int> LastDeletedNumberAsync(ChitaliumDbContext db, int year)
    {
        var key = LastNumberKey(year);
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync();
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var d = await db.Donations.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Дарението не е намерено.");
        var entry = await db.Cash.FirstOrDefaultAsync(e => e.DonationId == id);
        if (entry is not null)
        {
            await cash.EnsureCanRemoveAsync(entry);
            db.Cash.Remove(entry);
        }
        db.Donations.Remove(d);
        // Удостоверението може вече да е връчено – номерът му не се дава на друг дарител.
        if (d.Number > await LastDeletedNumberAsync(db, d.Year))
        {
            var key = LastNumberKey(d.Year);
            if (await db.Settings.FirstOrDefaultAsync(s => s.Key == key) is { } saved) saved.Value = d.Number.ToString(CultureInfo.InvariantCulture);
            else db.Settings.Add(new Setting { Key = key, Value = d.Number.ToString(CultureInfo.InvariantCulture) });
        }
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрито дарение", "Donation", id, $"№ {d.CertificateNumber} от {d.DonorName}: {d.Amount:N2} €");
    }
}
