using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

public enum MemberFilter { Active, Unpaid, Paid, Left, All }

public sealed record DuesSummary(int Year, int Active, int Paid, decimal Collected)
{
    public int Unpaid => Active - Paid;
}

/// <summary>Книга на членовете и членски внос.</summary>
public class MemberService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock, SettingsService settings, CashService cash)
    : ServiceBase(dbFactory, currentUser, audit)
{
    /// <summary>Членовете според филтъра; <see cref="Member.PaidForYear"/> се отнася за <paramref name="year"/>.</summary>
    public async Task<List<Member>> SearchAsync(string? text, MemberFilter filter, int year, MemberKind? kind = null)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Members.AsNoTracking().AsQueryable();
        if (kind is { } k) q = q.Where(m => m.Kind == k);
        q = filter switch
        {
            MemberFilter.Left => q.Where(m => m.LeftOn != null),
            MemberFilter.All => q,
            MemberFilter.Paid or MemberFilter.Unpaid => MembersIn(q, year),
            _ => q.Where(m => m.LeftOn == null),
        };
        foreach (var term in SearchNormalizer.Terms(text)) q = q.Where(m => m.SearchText.Contains(term));
        var list = await q.OrderBy(m => m.Number).ToListAsync();
        var paid = (await db.Dues.AsNoTracking().Where(d => d.Year == year).Select(d => d.MemberId).ToListAsync()).ToHashSet();
        foreach (var m in list) m.PaidForYear = paid.Contains(m.Id);
        return filter switch
        {
            MemberFilter.Unpaid => list.Where(m => !m.PaidForYear).ToList(),
            MemberFilter.Paid => list.Where(m => m.PaidForYear).ToList(),
            _ => list,
        };
    }

    /// <summary>
    /// Които дължат внос за годината. За минала година – членовете през нея (и отписаните след това, но не и приетите по-късно);
    /// за текущата – само неотписаните.
    /// </summary>
    private IQueryable<Member> MembersIn(IQueryable<Member> q, int year)
    {
        if (year >= clock.Today.Year) return q.Where(m => m.LeftOn == null);
        DateTime from = new(year, 1, 1), to = new(year + 1, 1, 1);
        return q.Where(m => m.JoinedOn < to && (m.LeftOn == null || m.LeftOn >= from));
    }

    public async Task<int> NextNumberAsync()
    {
        await using var db = DbFactory.Create();
        return (await db.Members.MaxAsync(m => (int?)m.Number) ?? 0) + 1;
    }

    public async Task<Member> SaveAsync(Member m)
    {
        RequireEdit();
        m.FullName = (m.FullName ?? "").Trim();
        if (m.FullName.Length == 0) throw new ValidationException("Въведете име на члена.");
        if (m.LeftOn is { } left && left.Date < m.JoinedOn.Date) throw new ValidationException("Датата на отписване е преди датата на приемане.");
        if (m.LeftOn is null) m.LeftReason = null;
        m.Payments = [];

        await using var db = DbFactory.Create();
        if (m.Number <= 0) m.Number = (await db.Members.MaxAsync(x => (int?)x.Number) ?? 0) + 1;
        if (await db.Members.AnyAsync(x => x.Number == m.Number && x.Id != m.Id))
            throw new ValidationException($"Членски № {m.Number} вече е използван.");
        m.SearchText = SearchNormalizer.Normalize(m.Number.ToString(), m.FullName, m.Address, m.Phone, m.Email, m.Notes);
        m.UpdatedAt = clock.Now;
        var isNew = m.Id == 0;
        if (isNew)
        {
            m.CreatedAt = m.UpdatedAt;
            db.Members.Add(m);
        }
        else
        {
            var existing = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == m.Id) ?? throw new ValidationException("Записът не е намерен.");
            m.CreatedAt = existing.CreatedAt;
            db.Members.Update(m);
        }
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Приет член" : "Променени данни на член", "Member", m.Id, $"№ {m.Number} {m.FullName}");
        return m;
    }

    /// <summary>Изтриване – само за грешно въведени записи (администратор). Напусналите се отписват с дата.</summary>
    public async Task DeleteAsync(int id)
    {
        RequireAdmin();
        RequireEdit();
        await using var db = DbFactory.Create();
        var m = await db.Members.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        if (await db.Dues.AnyAsync(d => d.MemberId == id))
            throw new ValidationException("Членът има платен членски внос и не може да бъде изтрит. Отпишете го с дата на отписване.");
        db.Members.Remove(m);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрит член", "Member", id, $"№ {m.Number} {m.FullName}");
    }

    public async Task<List<DuesPayment>> PaymentsAsync(int memberId)
    {
        await using var db = DbFactory.Create();
        return await db.Dues.AsNoTracking().Where(d => d.MemberId == memberId).OrderByDescending(d => d.Year).ToListAsync();
    }

    public async Task<decimal> DefaultDuesAsync() =>
        decimal.TryParse(await settings.GetAsync(SettingKeys.DuesAmount), System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0m;

    public async Task SetDefaultDuesAsync(decimal amount)
    {
        RequireEdit();
        if (amount < 0) throw new ValidationException("Сумата не може да е отрицателна.");
        await settings.SetAsync(SettingKeys.DuesAmount, amount.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Отбелязва платен членски внос и го записва като приход в касовата книга (в брой или по банка).</summary>
    public async Task<DuesPayment> PayAsync(int memberId, int year, decimal amount, DateTime paidOn, string? receipt, CashAccount account = CashAccount.Cash)
    {
        RequireEdit();
        if (year < 1900 || year > clock.Today.Year + 1) throw new ValidationException("Невалидна година.");
        if (amount <= 0) throw new ValidationException("Въведете платената сума.");
        if (decimal.Round(amount, 2) != amount) throw new ValidationException("Сумата може да е най-много с два знака след десетичната запетая.");
        if (paidOn.Date > clock.Today) throw new ValidationException("Датата на плащане е в бъдещето.");
        await cash.EnsureCanPostAsync(account, paidOn);
        await using var db = DbFactory.Create();
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == memberId) ?? throw new ValidationException("Членът не е намерен.");
        if (await db.Dues.AnyAsync(d => d.MemberId == memberId && d.Year == year))
            throw new ValidationException($"Членският внос на {m.FullName} за {year} г. вече е отбелязан.");
        var p = new DuesPayment
        {
            MemberId = memberId, Year = year, Amount = amount, PaidOn = paidOn.Date,
            Receipt = string.IsNullOrWhiteSpace(receipt) ? null : receipt.Trim(), CreatedAt = clock.Now
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Dues.Add(p);
        await db.SaveChangesAsync();
        var entry = cash.Linked(account, p.PaidOn, amount, CashService.DuesCategory, $"Членски внос за {year} г. – № {m.Number}", m.FullName, p.Receipt);
        entry.DuesPaymentId = p.Id;
        db.Cash.Add(entry);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Audit.LogAsync("Платен членски внос", "Member", memberId, $"№ {m.Number} {m.FullName}: {year} г., {amount:N2} € ({account.Text().ToLowerInvariant()})");
        return p;
    }

    /// <summary>Анулира плащането и съответния приход в касовата книга (ако месецът не е приключен).</summary>
    public async Task RemovePaymentAsync(int paymentId)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var p = await db.Dues.Include(d => d.Member).FirstOrDefaultAsync(d => d.Id == paymentId) ?? throw new ValidationException("Плащането не е намерено.");
        var entry = await db.Cash.FirstOrDefaultAsync(e => e.DuesPaymentId == paymentId);
        if (entry is not null)
        {
            await cash.EnsureCanRemoveAsync(entry);
            db.Cash.Remove(entry);
        }
        db.Dues.Remove(p);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Анулиран членски внос", "Member", p.MemberId, $"{p.Member?.FullName}: {p.Year} г., {p.Amount:N2} €");
    }

    public async Task<DuesSummary> SummaryAsync(int year)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var activeIds = await MembersIn(db.Members.AsNoTracking(), year).Select(m => m.Id).ToListAsync();
        var dues = await db.Dues.AsNoTracking().Where(d => d.Year == year).ToListAsync();
        var set = activeIds.ToHashSet();
        return new DuesSummary(year, activeIds.Count, dues.Count(d => set.Contains(d.MemberId)), dues.Sum(d => d.Amount));
    }
}

/// <summary>Ръководни органи: състав и мандати, заседания, протоколи и решения.</summary>
public class MeetingService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
    : ServiceBase(dbFactory, currentUser, audit)
{
    private static readonly SemaphoreSlim NumberGate = new(1, 1);

    public async Task<List<Meeting>> SearchAsync(GoverningBody? body, int? year, string? text = null)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var q = db.Meetings.AsNoTracking().Include(m => m.Decisions).AsQueryable();
        if (body is { } b) q = q.Where(m => m.Body == b);
        if (year is { } y) q = q.Where(m => m.Date >= new DateTime(y, 1, 1) && m.Date < new DateTime(y + 1, 1, 1));
        var list = await q.OrderByDescending(m => m.Date).ToListAsync();
        var terms = SearchNormalizer.Terms(text);
        if (terms.Length > 0)
            list = list.Where(m => terms.All(SearchNormalizer.Normalize(m.Agenda, m.Place, m.Notes,
                string.Join(" ", m.Decisions.Select(d => d.Text))).Contains)).ToList();
        foreach (var m in list) m.Decisions = m.Decisions.OrderBy(d => d.Number).ToList();
        return list;
    }

    public async Task<Meeting?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        var m = await db.Meetings.AsNoTracking().Include(x => x.Decisions).FirstOrDefaultAsync(x => x.Id == id);
        if (m is not null) m.Decisions = m.Decisions.OrderBy(d => d.Number).ToList();
        return m;
    }

    /// <summary>
    /// Записва заседанието заедно с решенията му. Решенията се номерират последователно.
    /// При отбелязване като „Проведено“ протоколът получава следващия номер за органа в годината.
    /// </summary>
    public async Task<Meeting> SaveAsync(Meeting m)
    {
        RequireEdit();
        if (string.IsNullOrWhiteSpace(m.Agenda)) throw new ValidationException("Въведете дневния ред (по една точка на ред).");
        if (m.Status != MeetingStatus.Held && m.Decisions.Any(d => !string.IsNullOrWhiteSpace(d.Text)))
            throw new ValidationException("Решения се въвеждат само за проведено заседание. Отбележете го като „Проведено“.");
        if (m.Status == MeetingStatus.Held && m.Date.Date > clock.Today)
            throw new ValidationException("Заседание с бъдеща дата не може да е проведено.");
        if (m.Present is < 0 || m.Members is < 0 || (m.Present is { } p && m.Members is { } all && p > all))
            throw new ValidationException("Броят на присъстващите не може да е по-голям от броя на членовете.");
        m.Place = (m.Place ?? "").Trim();
        m.Agenda = m.Agenda.Trim();

        var decisions = m.Decisions.Where(d => !string.IsNullOrWhiteSpace(d.Text)).ToList();
        for (var i = 0; i < decisions.Count; i++)
        {
            decisions[i].Number = i + 1;
            decisions[i].Text = decisions[i].Text.Trim();
            decisions[i].Meeting = null;
        }

        await NumberGate.WaitAsync();
        var isNew = m.Id == 0;
        try
        {
            await using var db = DbFactory.Create();
            await using var tx = await db.Database.BeginTransactionAsync();
            Meeting? existing = null;
            if (!isNew)
            {
                existing = await db.Meetings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == m.Id) ?? throw new ValidationException("Записът не е намерен.");
                // Протоколите се номерират за органа в рамките на годината: при смяна на органа или годината
                // старият номер не важи и заседанието получава следващия свободен номер.
                if (existing.Body != m.Body || existing.Date.Year != m.Date.Year) m.ProtocolNumber = null;
            }
            if (m.Status == MeetingStatus.Held)
            {
                var from = new DateTime(m.Date.Year, 1, 1);
                var to = from.AddYears(1);
                if (m.ProtocolNumber is null)
                {
                    var max = await db.Meetings.Where(x => x.Body == m.Body && x.Id != m.Id && x.ProtocolNumber != null && x.Date >= from && x.Date < to)
                        .MaxAsync(x => x.ProtocolNumber);
                    m.ProtocolNumber = (max ?? 0) + 1;
                }
                else if (await db.Meetings.AnyAsync(x => x.Body == m.Body && x.Id != m.Id && x.ProtocolNumber == m.ProtocolNumber && x.Date >= from && x.Date < to))
                    throw new ValidationException($"Протокол № {m.ProtocolNumber} за {m.Date.Year} г. вече съществува за този орган.");
            }
            else m.ProtocolNumber = null;

            m.UpdatedAt = clock.Now;
            m.Decisions = [];
            if (existing is null)
            {
                m.CreatedAt = m.UpdatedAt;
                db.Meetings.Add(m);
            }
            else
            {
                m.CreatedAt = existing.CreatedAt;
                db.Meetings.Update(m);
                db.Decisions.RemoveRange(db.Decisions.Where(d => d.MeetingId == m.Id));
            }
            await db.SaveChangesAsync();
            foreach (var d in decisions)
            {
                d.Id = 0;
                d.MeetingId = m.Id;
                db.Decisions.Add(d);
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch
        {
            if (isNew) m.Id = 0;
            m.Decisions = decisions;
            throw;
        }
        finally
        {
            NumberGate.Release();
        }
        m.Decisions = decisions;
        await Audit.LogAsync(isNew ? "Насрочено заседание" : "Променено заседание", "Meeting", m.Id, Describe(m));
        return m;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var m = await db.Meetings.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        if (m.Status == MeetingStatus.Held) RequireAdmin();
        db.Meetings.Remove(m);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрито заседание", "Meeting", id, Describe(m));
    }

    public async Task CompleteDecisionAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var d = await db.Decisions.Include(x => x.Meeting).FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Решението не е намерено.");
        d.IsDone = true;
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изпълнено решение", "Meeting", d.MeetingId, $"Решение № {d.Number}: {d.Text}");
    }

    public static string Describe(Meeting m) =>
        $"{m.Body.Text()} {m.Date:dd.MM.yyyy}" + (m.ProtocolNumber is { } n ? $", протокол № {n}" : "");

    // ---------- Състав на органите

    public async Task<List<BodyMember>> CompositionAsync(GoverningBody? body = null, bool currentOnly = false)
    {
        await using var db = DbFactory.Create();
        var q = db.BodyMembers.AsNoTracking().AsQueryable();
        if (body is { } b) q = q.Where(x => x.Body == b);
        var today = clock.Today;
        if (currentOnly) q = q.Where(x => x.MandateTo == null || x.MandateTo >= today);
        return (await q.ToListAsync())
            .OrderBy(x => x.Body).ThenBy(x => x.MandateTo is { } t && t < today).ThenBy(x => PositionOrder(x.Position)).ThenBy(x => x.Name)
            .ToList();
    }

    private static int PositionOrder(string p) =>
        p.StartsWith("Председател", StringComparison.CurrentCultureIgnoreCase) ? 0 :
        p.Contains("заместник", StringComparison.CurrentCultureIgnoreCase) ? 1 : 2;

    public async Task<BodyMember> SaveMemberAsync(BodyMember b)
    {
        RequireEdit();
        b.Name = (b.Name ?? "").Trim();
        b.Position = string.IsNullOrWhiteSpace(b.Position) ? "Член" : b.Position.Trim();
        if (b.Name.Length == 0) throw new ValidationException("Въведете име.");
        if (b.Body == GoverningBody.GeneralAssembly) throw new ValidationException("Съставът се води за настоятелството и проверителната комисия.");
        if (b.MandateTo is { } to && to.Date < b.MandateFrom.Date) throw new ValidationException("Краят на мандата е преди началото му.");
        await using var db = DbFactory.Create();
        var isNew = b.Id == 0;
        if (isNew) db.BodyMembers.Add(b);
        else db.BodyMembers.Update(b);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Добавен член на орган" : "Променен член на орган", "BodyMember", b.Id, $"{b.Body.Text()}: {b.Position} {b.Name}");
        return b;
    }

    public async Task DeleteMemberAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var b = await db.BodyMembers.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        db.BodyMembers.Remove(b);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Премахнат член на орган", "BodyMember", id, $"{b.Body.Text()}: {b.Position} {b.Name}");
    }
}

/// <summary>Любителски състави, школи, клубове и културни прояви.</summary>
public class ActivityService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<ActivityGroup>> GroupsAsync(bool includeInactive = true)
    {
        await using var db = DbFactory.Create();
        var q = db.Groups.AsNoTracking().AsQueryable();
        if (!includeInactive) q = q.Where(g => g.IsActive);
        return await q.OrderByDescending(g => g.IsActive).ThenBy(g => g.Kind).ThenBy(g => g.Name).ToListAsync();
    }

    public async Task<ActivityGroup> SaveGroupAsync(ActivityGroup g)
    {
        RequireEdit();
        g.Name = (g.Name ?? "").Trim();
        if (g.Name.Length == 0) throw new ValidationException("Въведете наименование на състава, школата или клуба.");
        if (g.Participants < 0) throw new ValidationException("Броят на участниците не може да е отрицателен.");
        await using var db = DbFactory.Create();
        var isNew = g.Id == 0;
        if (isNew) db.Groups.Add(g);
        else db.Groups.Update(g);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Добавен състав/школа/клуб" : "Променен състав/школа/клуб", "Group", g.Id, g.Name);
        return g;
    }

    public async Task DeleteGroupAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var g = await db.Groups.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        if (await db.Events.AnyAsync(e => e.GroupId == id))
            throw new ValidationException("Съставът има записани прояви. Вместо да го изтривате, отбележете го като неактивен.");
        db.Groups.Remove(g);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрит състав/школа/клуб", "Group", id, g.Name);
    }

    public async Task<List<CulturalEvent>> EventsAsync(int? year, string? text = null)
    {
        await using var db = DbFactory.Create();
        var q = db.Events.AsNoTracking().Include(e => e.Group).AsQueryable();
        if (year is { } y) q = q.Where(e => e.Date >= new DateTime(y, 1, 1) && e.Date < new DateTime(y + 1, 1, 1));
        var list = await q.OrderByDescending(e => e.Date).ToListAsync();
        var terms = SearchNormalizer.Terms(text);
        return terms.Length == 0 ? list
            : list.Where(e => terms.All(SearchNormalizer.Normalize(e.Title, e.Place, e.Group?.Name, e.Awards, e.Partners, e.Notes).Contains)).ToList();
    }

    public async Task<CulturalEvent> SaveEventAsync(CulturalEvent e)
    {
        RequireEdit();
        e.Title = (e.Title ?? "").Trim();
        if (e.Title.Length == 0) throw new ValidationException("Въведете наименование на проявата.");
        if (e.Audience is < 0 || e.Participants is < 0) throw new ValidationException("Броят не може да е отрицателен.");
        e.Group = null;
        await using var db = DbFactory.Create();
        var isNew = e.Id == 0;
        if (isNew) db.Events.Add(e);
        else db.Events.Update(e);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Добавена проява" : "Променена проява", "Event", e.Id, $"{e.Date:dd.MM.yyyy} {e.Title}");
        return e;
    }

    public async Task DeleteEventAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var e = await db.Events.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        db.Events.Remove(e);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрита проява", "Event", id, $"{e.Date:dd.MM.yyyy} {e.Title}");
    }
}

/// <summary>
/// Законови срокове, които се повтарят всяка година – по Закона за народните читалища и по общите закони за
/// юридическите лица с нестопанска цел. Тук влизат само срокове с точна календарна дата, сверени с текста на закона.
/// Срокове, които текат от събитие (покана за събрание, вписване на промени, трудови договори), и месечните
/// задължения по заплатите не са календарни и не се показват тук.
/// </summary>
public sealed record StatutoryDeadline(string Code, int Month, int Day, string Title, string Details);

public static class StatutoryDeadlines
{
    public static readonly IReadOnlyList<StatutoryDeadline> All =
    [
        new("zddfl-73", 2, 28, "Справки за изплатените доходи към НАП",
            "Чл. 73, ал. 1 и ал. 6 от ЗДДФЛ – до 28 февруари работодателят и платецът на доходи подават в НАП справки за изплатените през предходната година " +
            "доходи (заплати, граждански договори, наеми на физически лица). Ако читалището не е изплащало доходи – отбележете като изпълнено."),
        new("znch-annual", 3, 30, "Общо събрание – приемане на годишния отчет",
            "Чл. 14, ал. 1, т. 8 от ЗНЧ – общото събрание приема годишния отчет до 30 март на следващата година. " +
            "Поканата се връчва срещу подпис и се залепва на вратата на читалището най-късно 7 дни преди събранието (чл. 15 от ЗНЧ)."),
        new("znch-report", 3, 31, "Доклад за дейността и изразходваните средства",
            "Чл. 26а от ЗНЧ – председателят представя до 31 март доклад пред кмета и общинския съвет за предходната година."),
        new("zkpo-92", 6, 30, "Годишна данъчна декларация към НАП",
            "Чл. 92 от ЗКПО – от 1 март до 30 юни се подава годишната данъчна декларация за предходната година (за стопанската дейност – наеми, такси, продажби) " +
            "и се внася данъкът. Ако читалището няма облагаема дейност – уточнете със счетоводителя и отбележете като изпълнено."),
        new("nsi-annual", 6, 30, "Годишен отчет за дейността към НСИ",
            "Годишният отчет за дейността на нестопанските организации за предходната година се подава в НСИ до 30 юни " +
            "(чл. 20 от Закона за статистиката; с годишната декларация по чл. 92 от ЗКПО или отделно в системата на НСИ)."),
        new("zsch-38", 9, 30, "Годишен финансов отчет – обявяване в регистъра на ЮЛНЦ",
            "Чл. 38 от Закона за счетоводството – годишният финансов отчет за предходната година се заявява за обявяване в регистъра на юридическите лица " +
            "с нестопанска цел към Агенцията по вписванията до 30 септември."),
        new("znch-plan", 11, 10, "Предложения за дейността през следващата година до кмета",
            "Чл. 26а от ЗНЧ – предложенията се внасят до 10 ноември за включване в годишната програма за развитие на читалищната дейност.")
    ];

    public static string SettingKey(string code, int year) => $"znch.done.{code}.{year}";
}
