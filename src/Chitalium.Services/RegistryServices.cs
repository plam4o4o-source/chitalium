using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

public abstract class ServiceBase(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit)
{
    protected IDbFactory DbFactory { get; } = dbFactory;
    protected ICurrentUser CurrentUser { get; } = currentUser;
    protected AuditService Audit { get; } = audit;

    protected void RequireEdit()
    {
        if (!CurrentUser.CanEdit) throw new AccessDeniedException("Профилът ви е само за преглед и няма права за промени.");
    }

    protected void RequireAdmin()
    {
        if (!CurrentUser.IsAdmin) throw new AccessDeniedException("Това действие изисква администраторски права.");
    }
}

public class ContactService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<Contact>> SearchAsync(string? text = null, ContactType? type = null)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Contacts.AsNoTracking().AsQueryable();
        if (type is { } t) q = q.Where(c => c.Type == t);
        foreach (var term in SearchNormalizer.Terms(text)) q = q.Where(c => c.SearchText.Contains(term));
        return await q.OrderBy(c => c.Name).ToListAsync();
    }

    public async Task<Contact> SaveAsync(Contact c)
    {
        RequireEdit();
        if (string.IsNullOrWhiteSpace(c.Name)) throw new ValidationException("Въведете наименование на контакта.");
        if (!string.IsNullOrWhiteSpace(c.Email) && !c.Email.Contains('@')) throw new ValidationException("Имейл адресът е невалиден.");
        c.Name = c.Name.Trim();
        c.SearchText = SearchNormalizer.Normalize(c.Name, c.Eik, c.ContactPerson, c.City, c.Address, c.Phone, c.Email);
        await using var db = DbFactory.Create();
        var isNew = c.Id == 0;
        if (isNew)
        {
            c.CreatedAt = clock.Now;
            db.Contacts.Add(c);
        }
        else db.Contacts.Update(c);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Добавен контакт" : "Променен контакт", "Contact", c.Id, c.Name);
        return c;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var c = await db.Contacts.FirstAsync(x => x.Id == id);
        db.Contacts.Remove(c);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрит контакт", "Contact", id, c.Name);
    }

    public async Task<int> CountDocumentsAsync(int contactId)
    {
        await using var db = DbFactory.Create();
        return await db.Documents.CountAsync(d => d.ContactId == contactId);
    }
}

public class ReceiptService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<ReturnReceipt>> SearchAsync(string? text = null, ReceiptStatus? status = null)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Receipts.AsNoTracking().Include(r => r.Document).AsQueryable();
        if (status is { } s) q = q.Where(r => r.Status == s);
        var list = await q.OrderByDescending(r => r.SentDate).ThenByDescending(r => r.Id).ToListAsync();
        var terms = SearchNormalizer.Terms(text);
        return terms.Length == 0
            ? list
            : list.Where(r =>
            {
                var hay = SearchNormalizer.Normalize(r.TrackingNumber, r.Recipient, r.Document?.RegIndex, r.Document?.Subject, r.ReceivedBy);
                return terms.All(hay.Contains);
            }).ToList();
    }

    public async Task<ReturnReceipt> SaveAsync(ReturnReceipt r)
    {
        RequireEdit();
        if (r.DocumentId == 0) throw new ValidationException("Изберете изходящия документ, към който е разписката.");
        if (string.IsNullOrWhiteSpace(r.Recipient)) throw new ValidationException("Въведете получател.");
        if (r.Status == ReceiptStatus.Delivered && r.ReceivedDate is null) throw new ValidationException("Въведете дата на връчване.");
        if (r.ReceivedDate is { } rd && rd.Date < r.SentDate.Date) throw new ValidationException("Датата на връчване не може да е преди датата на изпращане.");
        await using var db = DbFactory.Create();
        var doc = await db.Documents.AsNoTracking().FirstAsync(d => d.Id == r.DocumentId);
        if (doc.Direction != DocumentDirection.Outgoing) throw new ValidationException("Обратна разписка се води само към изходящ документ.");
        r.Document = null;
        var isNew = r.Id == 0;
        if (isNew) db.Receipts.Add(r);
        else db.Receipts.Update(r);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Добавена обратна разписка" : "Променена обратна разписка", "Receipt", r.Id, $"{doc.RegIndex} → {r.Recipient} ({r.Status.Text()})");
        return r;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var r = await db.Receipts.FirstAsync(x => x.Id == id);
        db.Receipts.Remove(r);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрита обратна разписка", "Receipt", id, r.TrackingNumber);
    }
}

public class TaskService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<WorkTask>> SearchAsync(string? text = null, bool openOnly = false, int? assigneeId = null)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Tasks.AsNoTracking().Include(t => t.Document).Include(t => t.Assignee).AsQueryable();
        if (openOnly) q = q.Where(t => t.State == TaskState.New || t.State == TaskState.InProgress);
        if (assigneeId is { } a) q = q.Where(t => t.AssigneeId == a);
        var list = await q.OrderBy(t => t.State).ThenBy(t => t.DueDate == null).ThenBy(t => t.DueDate).ToListAsync();
        var terms = SearchNormalizer.Terms(text);
        return terms.Length == 0
            ? list
            : list.Where(t =>
            {
                var hay = SearchNormalizer.Normalize(t.Title, t.Resolution, t.Document?.RegIndex, t.Assignee?.FullName);
                return terms.All(hay.Contains);
            }).ToList();
    }

    public async Task<List<WorkTask>> ForDocumentAsync(int documentId)
    {
        await using var db = DbFactory.Create();
        return await db.Tasks.AsNoTracking().Include(t => t.Assignee).Where(t => t.DocumentId == documentId)
            .OrderBy(t => t.State).ThenBy(t => t.DueDate == null).ThenBy(t => t.DueDate).ToListAsync();
    }

    public async Task<WorkTask> SaveAsync(WorkTask t)
    {
        RequireEdit();
        if (string.IsNullOrWhiteSpace(t.Title)) throw new ValidationException("Въведете заглавие на задачата.");
        t.Document = null;
        t.Assignee = null;
        await using var db = DbFactory.Create();
        var isNew = t.Id == 0;
        if (isNew)
        {
            t.CreatedAt = clock.Now;
            t.Author ??= CurrentUser.Name;
            db.Tasks.Add(t);
        }
        else db.Tasks.Update(t);
        t.CompletedAt = t.State == TaskState.Done ? t.CompletedAt ?? clock.Now : null;
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Създадена задача" : "Променена задача", "Task", t.Id, $"{t.Title} ({t.State.Text()})");
        return t;
    }

    public async Task SetStateAsync(int id, TaskState state)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var t = await db.Tasks.FirstAsync(x => x.Id == id);
        t.State = state;
        t.CompletedAt = state == TaskState.Done ? clock.Now : null;
        await db.SaveChangesAsync();
        await Audit.LogAsync($"Задача: {state.Text()}", "Task", id, t.Title);
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var t = await db.Tasks.FirstAsync(x => x.Id == id);
        db.Tasks.Remove(t);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрита задача", "Task", id, t.Title);
    }
}

public enum DeadlineKind { Document, Task, Reminder, Statutory, Decision, Mandate, ProjectReport, MemberCard }

/// <summary>Обединен запис за срок – от документ, задача или свободно напомняне.</summary>
public record DeadlineItem(DeadlineKind Kind, int RefId, string Title, string? Details, DateTime DueDate, int DaysLeft, string? Code = null)
{
    public string KindText => Kind switch
    {
        DeadlineKind.Document => "Документ",
        DeadlineKind.Task => "Задача",
        DeadlineKind.Statutory => "Закон",
        DeadlineKind.Decision => "Решение",
        DeadlineKind.Mandate => "Мандат",
        DeadlineKind.ProjectReport => "Проект",
        DeadlineKind.MemberCard => "Членска карта",
        _ => "Напомняне"
    };
    /// <summary>Може да се отбележи като изпълнено направо от списъка със сроковете.</summary>
    public bool CanComplete => Kind is DeadlineKind.Reminder or DeadlineKind.Statutory or DeadlineKind.Decision;
    /// <summary>Има запис или раздел, който да се отвори (напомнянията и общите законови срокове живеят само в „Срокове“).</summary>
    public bool HasSource => Kind is not (DeadlineKind.Reminder or DeadlineKind.Statutory) || Code is "znch-report" or "znch-plan";
    public bool IsOverdue => DaysLeft < 0;
    public string DaysText => DaysLeft switch
    {
        -1 => "просрочено с 1 ден",
        < 0 => $"просрочено с {-DaysLeft} дни",
        0 => "днес",
        1 => "утре",
        _ => $"след {DaysLeft} дни"
    };
}

public class ReminderService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock, SettingsService settings)
    : ServiceBase(dbFactory, currentUser, audit)
{
    /// <summary>Колко дни преди изтичането на кода за членската карта започва напомнянето.</summary>
    public const int MemberCardRenewDays = 45;

    /// <summary>Всички неизпълнени срокове до <paramref name="daysAhead"/> дни напред, включително просрочените.</summary>
    public async Task<List<DeadlineItem>> GetDeadlinesAsync(int daysAhead = 30)
    {
        await Background.Switch();
        var today = clock.Today;
        var limit = today.AddDays(daysAhead + 1);
        await using var db = DbFactory.Create();
        var items = new List<DeadlineItem>();

        var docs = await db.Documents.AsNoTracking()
            .Where(d => d.DueDate != null && d.DueDate < limit && d.Status != DocumentStatus.Completed && !d.IsArchived).ToListAsync();
        items.AddRange(docs.Select(d => new DeadlineItem(DeadlineKind.Document, d.Id, d.RegIndex, d.Subject, d.DueDate!.Value, Days(d.DueDate.Value))));

        var tasks = await db.Tasks.AsNoTracking().Include(t => t.Assignee)
            .Where(t => t.DueDate != null && t.DueDate < limit && (t.State == TaskState.New || t.State == TaskState.InProgress)).ToListAsync();
        items.AddRange(tasks.Select(t => new DeadlineItem(DeadlineKind.Task, t.Id, t.Title, t.Assignee?.FullName, t.DueDate!.Value, Days(t.DueDate.Value))));

        var reminders = await db.Reminders.AsNoTracking().Where(r => !r.IsDone && r.DueAt < limit).ToListAsync();
        items.AddRange(reminders.Select(r => new DeadlineItem(DeadlineKind.Reminder, r.Id, r.Title, null, r.DueAt, Days(r.DueAt))));

        // Законови срокове (ЗНЧ и общите закони за ЮЛНЦ): показва се най-близкият неизпълнен (просроченият – до 60 дни след срока).
        foreach (var s in StatutoryDeadlines.All)
        {
            foreach (var year in new[] { today.Year - 1, today.Year, today.Year + 1 })
            {
                var due = new DateTime(year, s.Month, s.Day);
                if (due < today.AddDays(-60) || due >= limit) continue;
                if (await settings.GetBoolAsync(StatutoryDeadlines.SettingKey(s.Code, year), false)) continue;
                items.Add(new DeadlineItem(DeadlineKind.Statutory, year, s.Title, s.Details, due, Days(due), s.Code));
                break;
            }
        }

        // Неизпълнени решения на органите със срок.
        var decisions = await db.Decisions.AsNoTracking().Include(d => d.Meeting)
            .Where(d => !d.IsDone && d.DueDate != null && d.DueDate < limit).ToListAsync();
        items.AddRange(decisions.Select(d => new DeadlineItem(DeadlineKind.Decision, d.Id,
            $"Решение № {d.Number} ({d.Meeting!.Body.Text()}, {d.Meeting.Date:dd.MM.yyyy})", d.Text + (d.Responsible is { Length: > 0 } r ? " – отг. " + r : ""),
            d.DueDate!.Value, Days(d.DueDate.Value))));

        // Изтичащи мандати – 60 дни предварително, за да се насрочи общо събрание за избор.
        var mandateLimit = today.AddDays(Math.Max(daysAhead, 60) + 1);
        var mandates = await db.BodyMembers.AsNoTracking()
            .Where(b => b.MandateTo != null && b.MandateTo >= today.AddDays(-30) && b.MandateTo < mandateLimit).ToListAsync();
        foreach (var g in mandates.GroupBy(b => (b.Body, b.MandateTo!.Value.Date)))
            items.Add(new DeadlineItem(DeadlineKind.Mandate, (int)g.Key.Body, $"Изтича мандатът на {g.Key.Body.Genitive()}",
                string.Join(", ", g.Select(b => b.Name)), g.Key.Date, Days(g.Key.Date)));

        // Неподадени отчети по проекти.
        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.ReportDeadline != null && p.ReportDeadline < limit && p.ReportSubmittedOn == null
                        && p.Status != ProjectStatus.Rejected && p.Status != ProjectStatus.Completed).ToListAsync();
        items.AddRange(projects.Select(p => new DeadlineItem(DeadlineKind.ProjectReport, p.Id, $"Отчет по проект „{p.Name}“", p.Funder,
            p.ReportDeadline!.Value, Days(p.ReportDeadline.Value))));

        // Кодът за активация на електронната членска карта – напомня се поне 45 дни по-рано,
        // защото новият код се прави с KeyGen на компютъра на издателя.
        if (MemberCardCrypto.ReadExpiry(await settings.GetAsync(MemberCardKeys.Activation)) is { } cardExp)
        {
            var due = cardExp.ToDateTime(TimeOnly.MinValue);
            if (due < limit || Days(due) <= MemberCardRenewDays)
                items.Add(new DeadlineItem(DeadlineKind.MemberCard, 0, "Изтича кодът за активация на електронната членска карта",
                    "Нов код: Chitalium.KeyGen → 7; въвежда се в „Настройки“ → „Електронна членска карта“.", due, Days(due)));
        }

        // Оттеглено съгласие, което още не е изтрито от сървъра (няма връзка или кодът е изтекъл) – не бива да остане незабелязано.
        if (await MemberCardService.PendingRemovalsAsync(db, settings) is > 0 and var pending)
            items.Add(new DeadlineItem(DeadlineKind.MemberCard, 0, $"Оттеглен достъп до членската карта чака изтриване от сървъра ({pending})",
                await settings.GetAsync(MemberCardKeys.LastError) is { Length: > 0 } reason ? reason : "Изтрива се при следващата връзка със сървъра.", today, 0));

        return items.OrderBy(i => i.DueDate).ToList();

        int Days(DateTime due) => (int)(due.Date - today).TotalDays;
    }

    public async Task<Reminder> SaveAsync(Reminder r)
    {
        RequireEdit();
        if (string.IsNullOrWhiteSpace(r.Title)) throw new ValidationException("Въведете текст на напомнянето.");
        r.Document = null;
        await using var db = DbFactory.Create();
        if (r.Id == 0)
        {
            r.CreatedAt = clock.Now;
            db.Reminders.Add(r);
        }
        else db.Reminders.Update(r);
        await db.SaveChangesAsync();
        return r;
    }

    public async Task<Reminder?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        return await db.Reminders.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
    }

    /// <summary>Отбелязва законов срок за годината като изпълнен.</summary>
    public async Task CompleteStatutoryAsync(string code, int year)
    {
        RequireEdit();
        var s = StatutoryDeadlines.All.FirstOrDefault(x => x.Code == code) ?? throw new ValidationException("Непознат срок.");
        await settings.SetAsync(StatutoryDeadlines.SettingKey(code, year), true);
        await Audit.LogAsync("Изпълнен законов срок", "Statutory", year, $"{s.Title} ({year} г.)");
    }

    public async Task CompleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var r = await db.Reminders.FirstAsync(x => x.Id == id);
        r.IsDone = true;
        await db.SaveChangesAsync();
        await Audit.LogAsync("Приключено напомняне", "Reminder", id, r.Title);
    }
}

public class CaseFileService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<CaseFile>> GetAllAsync(bool activeOnly = false)
    {
        await using var db = DbFactory.Create();
        var q = db.CaseFiles.AsNoTracking().AsQueryable();
        if (activeOnly) q = q.Where(c => c.IsActive);
        return await q.OrderBy(c => c.Index).ToListAsync();
    }

    public async Task<CaseFile> SaveAsync(CaseFile c)
    {
        RequireEdit();
        c.Index = c.Index.Trim();
        c.Title = c.Title.Trim();
        if (c.Index.Length == 0) throw new ValidationException("Въведете индекс на делото.");
        if (c.Title.Length == 0) throw new ValidationException("Въведете наименование на делото.");
        if (c.RetentionYears < 0) throw new ValidationException("Срокът на съхранение не може да е отрицателен.");
        await using var db = DbFactory.Create();
        if (await db.CaseFiles.AnyAsync(x => x.Index == c.Index && x.Id != c.Id))
            throw new ValidationException($"Вече има дело с индекс {c.Index}.");
        var isNew = c.Id == 0;
        if (isNew) db.CaseFiles.Add(c);
        else db.CaseFiles.Update(c);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Добавено дело в номенклатурата" : "Променено дело в номенклатурата", "CaseFile", c.Id, c.Display);
        return c;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        if (await db.Documents.AnyAsync(d => d.CaseFileId == id))
            throw new ValidationException("Към делото има класирани документи. Направете го неактивно, вместо да го изтривате.");
        var c = await db.CaseFiles.FirstAsync(x => x.Id == id);
        db.CaseFiles.Remove(c);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрито дело от номенклатурата", "CaseFile", id, c.Display);
    }

    public async Task<Dictionary<int, int>> CountDocumentsAsync()
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        return await db.Documents.Where(d => d.CaseFileId != null).GroupBy(d => d.CaseFileId!.Value)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
    }

    /// <summary>Примерна номенклатура при първо стартиране – може да се редактира свободно.</summary>
    public async Task SeedDefaultsAsync()
    {
        await using var db = DbFactory.Create();
        if (await db.CaseFiles.AnyAsync()) return;
        (string Index, string Title, string Section, int Years)[] defaults =
        [
            ("01-01", "Устав и учредителни документи", "Управление", 0),
            ("01-02", "Протоколи от общи събрания", "Управление", 0),
            ("01-03", "Протоколи от заседания на настоятелството", "Управление", 0),
            ("01-04", "Заповеди на председателя", "Управление", 0),
            ("02-01", "Кореспонденция с Министерството на културата", "Кореспонденция", 5),
            ("02-02", "Кореспонденция с общината", "Кореспонденция", 5),
            ("02-03", "Кореспонденция с други организации и граждани", "Кореспонденция", 3),
            ("03-01", "Годишни отчети и доклади за дейността", "Дейност", 0),
            ("03-02", "Проекти и програми", "Дейност", 10),
            ("03-03", "Културен календар и събития", "Дейност", 5),
            ("04-01", "Договори", "Финанси", 10),
            ("04-02", "Финансови отчети и бюджет", "Финанси", 10),
            ("05-01", "Трудови досиета и ведомости", "Човешки ресурси", 50),
            ("06-01", "Библиотечна дейност", "Библиотека", 5),
        ];
        db.CaseFiles.AddRange(defaults.Select(d => new CaseFile { Index = d.Index, Title = d.Title, Section = d.Section, RetentionYears = d.Years }));
        await db.SaveChangesAsync();
    }
}

public record DashboardStats(
    int IncomingYear, int OutgoingYear, int IncomingMonth, int OutgoingMonth,
    int OpenDocuments, int OverdueDocuments, int OpenTasks, int OverdueTasks,
    int PendingReceipts, int Contacts, int Archived,
    IReadOnlyList<MonthCount> Monthly, IReadOnlyList<Document> Recent);

public record MonthCount(int Month, int Incoming, int Outgoing)
{
    public string Label => System.Globalization.CultureInfo.GetCultureInfo("bg-BG").DateTimeFormat.AbbreviatedMonthNames[Month - 1];
}

public record SearchHit(string Kind, int RefId, string Title, string? Subtitle, DocumentDirection? Direction = null);

public class DashboardService(IDbFactory dbFactory, IClock clock)
{
    public async Task<DashboardStats> GetStatsAsync()
    {
        await Background.Switch();
        var today = clock.Today;
        var monthStart = new DateTime(today.Year, today.Month, 1);
        await using var db = dbFactory.Create();
        var yearDocs = await db.Documents.AsNoTracking().Where(d => d.Year == today.Year)
            .Select(d => new { d.Direction, d.RegDate }).ToListAsync();
        var monthly = Enumerable.Range(1, 12).Select(m => new MonthCount(m,
            yearDocs.Count(d => d.RegDate.Month == m && d.Direction == DocumentDirection.Incoming),
            yearDocs.Count(d => d.RegDate.Month == m && d.Direction == DocumentDirection.Outgoing))).ToList();

        return new DashboardStats(
            yearDocs.Count(d => d.Direction == DocumentDirection.Incoming),
            yearDocs.Count(d => d.Direction == DocumentDirection.Outgoing),
            yearDocs.Count(d => d.Direction == DocumentDirection.Incoming && d.RegDate >= monthStart),
            yearDocs.Count(d => d.Direction == DocumentDirection.Outgoing && d.RegDate >= monthStart),
            await db.Documents.CountAsync(d => !d.IsArchived && d.Status != DocumentStatus.Completed && d.Direction == DocumentDirection.Incoming),
            await db.Documents.CountAsync(d => !d.IsArchived && d.Status != DocumentStatus.Completed && d.DueDate != null && d.DueDate < today),
            await db.Tasks.CountAsync(t => t.State == TaskState.New || t.State == TaskState.InProgress),
            await db.Tasks.CountAsync(t => (t.State == TaskState.New || t.State == TaskState.InProgress) && t.DueDate != null && t.DueDate < today),
            await db.Receipts.CountAsync(r => r.Status == ReceiptStatus.Sent),
            await db.Contacts.CountAsync(),
            await db.Documents.CountAsync(d => d.IsArchived),
            monthly,
            await db.Documents.AsNoTracking().OrderByDescending(d => d.CreatedAt).Take(8).ToListAsync());
    }

    /// <summary>Глобално търсене в документи, контакти и задачи.</summary>
    public async Task<List<SearchHit>> SearchAsync(string text, int takePerKind = 15)
    {
        await Background.Switch();
        var terms = SearchNormalizer.Terms(text);
        var hits = new List<SearchHit>();
        if (terms.Length == 0) return hits;
        await using var db = dbFactory.Create();

        var docs = db.Documents.AsNoTracking().AsQueryable();
        var contacts = db.Contacts.AsNoTracking().AsQueryable();
        foreach (var t in terms)
        {
            docs = docs.Where(d => d.SearchText.Contains(t) || db.Attachments.Any(a => a.DocumentId == d.Id && a.ContentText != null && a.ContentText.Contains(t)));
            contacts = contacts.Where(c => c.SearchText.Contains(t));
        }
        foreach (var d in await docs.OrderByDescending(d => d.RegDate).Take(takePerKind).ToListAsync())
            hits.Add(new SearchHit(d.IsArchived ? "Архив" : d.Direction.Text() + " документ", d.Id, $"{d.RegIndex} – {d.Subject}", d.Correspondent, d.Direction));
        foreach (var c in await contacts.OrderBy(c => c.Name).Take(takePerKind).ToListAsync())
            hits.Add(new SearchHit("Контакт", c.Id, c.Name, c.FullAddress));
        var tasks = await db.Tasks.AsNoTracking().ToListAsync();
        foreach (var t in tasks.Where(t => terms.All(SearchNormalizer.Normalize(t.Title, t.Resolution).Contains)).Take(takePerKind))
            hits.Add(new SearchHit("Задача", t.Id, t.Title, t.Resolution));
        return hits;
    }
}
