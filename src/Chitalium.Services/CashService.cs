using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>Една страница (месец) от касовата книга за една сметка.</summary>
public sealed record CashMonth(CashAccount Account, int Year, int Month, decimal Opening, decimal Income, decimal Expense, bool IsLocked,
    IReadOnlyList<CashEntry> Entries)
{
    public decimal Closing => Opening + Income - Expense;
    public DateTime Start => new(Year, Month, 1);
    public string Title => $"{CashService.MonthName(Month)} {Year} г.";
}

public sealed record CashCategoryTotal(CashDirection Direction, string Category, decimal Amount);

/// <summary>Годишен преглед: месеците на двете сметки и сумите по видове приходи и разходи (без вътрешните трансфери).</summary>
public sealed record CashYear(int Year, IReadOnlyList<CashMonth> Cash, IReadOnlyList<CashMonth> Bank, IReadOnlyList<CashCategoryTotal> Categories)
{
    public IReadOnlyList<CashMonth> For(CashAccount a) => a == CashAccount.Cash ? Cash : Bank;
    public decimal TotalIncome => Categories.Where(c => c.Direction == CashDirection.Income).Sum(c => c.Amount);
    public decimal TotalExpense => Categories.Where(c => c.Direction == CashDirection.Expense).Sum(c => c.Amount);
}

/// <summary>
/// Касова книга по месеци за каса и банка: наличността в началото на всеки месец е пренесената от предходния,
/// приключените месеци не могат да се променят (администраторът може да ги отвори отново).
/// </summary>
public class CashService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock, SettingsService settings)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public const string DuesCategory = "Членски внос";
    public const string DonationCategory = "Дарения";
    public const string TransferCategory = "Вътрешен трансфер";

    public static readonly IReadOnlyList<string> IncomeCategories =
    [
        DuesCategory, "Държавна субсидия", "Общинска субсидия", "Наеми", DonationCategory, "Проекти", "Такси за школи и курсове",
        "Билети и прояви", "Библиотечни услуги", "Лихви", "Други приходи"
    ];

    public static readonly IReadOnlyList<string> ExpenseCategories =
    [
        "Заплати", "Осигуровки", "Хонорари", "Електроенергия, вода, отопление", "Телефон и интернет", "Материали и консумативи",
        "Библиотечен фонд", "Ремонт и поддръжка", "Външни услуги", "Командировки и транспорт", "Прояви и участия", "Банкови такси",
        "Данъци и такси", "Други разходи"
    ];

    private static readonly string[] Months =
        ["Януари", "Февруари", "Март", "Април", "Май", "Юни", "Юли", "Август", "Септември", "Октомври", "Ноември", "Декември"];

    public static string MonthName(int month) => Months[month - 1];

    private static string OpeningKey(CashAccount a) => $"cash.opening.{a.ToString().ToLowerInvariant()}";
    private static string LockKey(CashAccount a) => $"cash.lockedThrough.{a.ToString().ToLowerInvariant()}";

    // ---------------------------------------------------------------- начална наличност и приключване

    /// <summary>Наличност преди първия запис в книгата (при започване на работа с програмата).</summary>
    public async Task<decimal> OpeningBalanceAsync(CashAccount account) =>
        decimal.TryParse(await settings.GetAsync(OpeningKey(account)), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0m;

    public async Task SetOpeningBalanceAsync(CashAccount account, decimal amount)
    {
        RequireAdmin();
        RequireEdit();
        if (amount < 0) throw new ValidationException("Началната наличност не може да е отрицателна.");
        if (decimal.Round(amount, 2) != amount) throw new ValidationException("Сумата може да е най-много с два знака след десетичната запетая.");
        if (await LockedThroughAsync(account) is { } locked)
            throw new ValidationException($"Има приключени месеци ({account.Text()} до {locked:MM.yyyy}) – началната наличност не може да се променя.");
        var old = await OpeningBalanceAsync(account);
        if (account == CashAccount.Cash && amount < old) await EnsureCashNotNegativeAsync([], amount - old);
        await settings.SetAsync(OpeningKey(account), amount.ToString(CultureInfo.InvariantCulture));
        await Audit.LogAsync("Начална наличност", "Cash", null, $"{account.Text()}: {old:N2} € → {amount:N2} €");
    }

    /// <summary>Последният ден на последния приключен месец; null – няма приключени месеци.</summary>
    public async Task<DateTime?> LockedThroughAsync(CashAccount account) => await settings.GetDateAsync(LockKey(account));

    public async Task<bool> IsLockedAsync(CashAccount account, DateTime date) =>
        await LockedThroughAsync(account) is { } l && date.Date <= l;

    /// <summary>Приключва месеца (и всички преди него): записите в тях вече не могат да се добавят, променят или изтриват.</summary>
    public async Task CloseMonthAsync(CashAccount account, int year, int month)
    {
        RequireEdit();
        var start = new DateTime(year, month, 1);
        if (start > clock.Today) throw new ValidationException("Не може да се приключи бъдещ месец.");
        var end = start.AddMonths(1).AddDays(-1);
        if (await LockedThroughAsync(account) is { } l && l >= end) throw new ValidationException("Месецът вече е приключен.");
        await settings.SetAsync(LockKey(account), end);
        var m = await MonthAsync(account, year, month);
        await Audit.LogAsync("Приключен месец", "Cash", null, $"{account.Text()}, {m.Title}: наличност в края {m.Closing:N2} €");
    }

    /// <summary>Отваря отново месеца (и следващите го) за поправки. Само администратор.</summary>
    public async Task ReopenMonthAsync(CashAccount account, int year, int month)
    {
        RequireAdmin();
        RequireEdit();
        var start = new DateTime(year, month, 1);
        if (await LockedThroughAsync(account) is not { } l || l < start) throw new ValidationException("Месецът не е приключен.");
        var before = start.AddDays(-1);
        await settings.SetAsync(LockKey(account), before);
        await Audit.LogAsync("Отворен приключен месец", "Cash", null, $"{account.Text()}, {MonthName(month)} {year} г. и следващите");
    }

    private async Task EnsureOpenAsync(CashAccount account, DateTime date)
    {
        if (await LockedThroughAsync(account) is { } l && date.Date <= l)
            throw new ValidationException($"{MonthName(date.Month)} {date.Year} г. ({account.Text()}) е приключен и не може да се променя. " +
                                          "Администраторът може да го отвори отново от касовата книга.");
    }

    // ---------------------------------------------------------------- четене

    public async Task<decimal> BalanceBeforeAsync(CashAccount account, DateTime date)
    {
        await using var db = DbFactory.Create();
        var day = date.Date;
        var amounts = await db.Cash.AsNoTracking().Where(e => e.Account == account && e.Date < day)
            .Select(e => new { e.Direction, e.Amount }).ToListAsync();
        return await OpeningBalanceAsync(account) + amounts.Sum(a => a.Direction == CashDirection.Income ? a.Amount : -a.Amount);
    }

    public async Task<decimal> BalanceAsync(CashAccount account) => await BalanceBeforeAsync(account, DateTime.MaxValue.Date);

    public async Task<CashMonth> MonthAsync(CashAccount account, int year, int month)
    {
        await Background.Switch();
        var start = new DateTime(year, month, 1);
        var entries = await EntriesAsync(account, start, start.AddMonths(1));
        return BuildMonth(account, start, await BalanceBeforeAsync(account, start), await LockedThroughAsync(account), entries);
    }

    private async Task<List<CashEntry>> EntriesAsync(CashAccount account, DateTime from, DateTime to)
    {
        await using var db = DbFactory.Create();
        return await db.Cash.AsNoTracking().Include(e => e.Project).Where(e => e.Account == account && e.Date >= from && e.Date < to).ToListAsync();
    }

    private static CashMonth BuildMonth(CashAccount account, DateTime start, decimal opening, DateTime? lockedThrough, IEnumerable<CashEntry> monthEntries)
    {
        var entries = monthEntries.OrderBy(e => e.Date).ThenBy(e => e.Direction).ThenBy(e => e.Id).ToList(); // в рамките на деня приходите са първи
        var balance = opening;
        var n = 0;
        foreach (var e in entries)
        {
            balance += e.Income - e.Expense;
            e.Balance = balance;
            e.RowNumber = ++n;
        }
        return new CashMonth(account, start.Year, start.Month, opening, entries.Sum(e => e.Income), entries.Sum(e => e.Expense),
            lockedThrough is { } l && start.AddMonths(1).AddDays(-1) <= l, entries);
    }

    public async Task<CashYear> YearAsync(int year)
    {
        await Background.Switch();
        var cash = await MonthsAsync(CashAccount.Cash, year);
        var bank = await MonthsAsync(CashAccount.Bank, year);
        var categories = cash.Concat(bank).SelectMany(m => m.Entries).Where(e => !e.IsTransfer)
            .GroupBy(e => (e.Direction, e.Category))
            .Select(g => new CashCategoryTotal(g.Key.Direction, g.Key.Category, g.Sum(e => e.Amount)))
            .OrderBy(c => c.Direction).ThenByDescending(c => c.Amount).ToList();
        return new CashYear(year, cash, bank, categories);
    }

    /// <summary>Дванайсетте месеца наведнъж: наличността в края на месеца е началната за следващия.</summary>
    private async Task<List<CashMonth>> MonthsAsync(CashAccount account, int year)
    {
        var start = new DateTime(year, 1, 1);
        var opening = await BalanceBeforeAsync(account, start);
        var locked = await LockedThroughAsync(account);
        var byMonth = (await EntriesAsync(account, start, start.AddYears(1))).ToLookup(e => e.Date.Month);
        var months = new List<CashMonth>();
        for (var m = 1; m <= 12; m++)
        {
            months.Add(BuildMonth(account, new DateTime(year, m, 1), opening, locked, byMonth[m]));
            opening = months[^1].Closing;
        }
        return months;
    }

    /// <summary>Годините, за които има записи, плюс текущата.</summary>
    public async Task<List<int>> YearsAsync()
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var dates = await db.Cash.Select(e => e.Date).ToListAsync();
        return dates.Select(d => d.Year).Append(clock.Today.Year).Distinct().OrderDescending().ToList();
    }

    public async Task<CashEntry?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        return await db.Cash.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id);
    }

    public async Task<List<string>> CategoriesAsync(CashDirection direction)
    {
        await using var db = DbFactory.Create();
        var used = await db.Cash.Where(e => e.Direction == direction && e.TransferId == null).Select(e => e.Category).Distinct().ToListAsync();
        var defaults = direction == CashDirection.Income ? IncomeCategories : ExpenseCategories;
        return defaults.Concat(used.Where(c => c.Length > 0)).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Предложение за № на следващия документ: увеличава числото в последния използван номер за същата сметка,
    /// вид и година („ПКО 12“ → „ПКО 13“). Ако няма такъв, връща празно.
    /// </summary>
    public async Task<string> SuggestDocumentNumberAsync(CashAccount account, CashDirection direction, int year)
    {
        await using var db = DbFactory.Create();
        var from = new DateTime(year, 1, 1);
        var to = from.AddYears(1);
        var last = (await db.Cash.AsNoTracking()
                .Where(e => e.Account == account && e.Direction == direction && e.Date >= from && e.Date < to && e.DocumentNumber != null && e.TransferId == null)
                .Select(e => new { e.Id, e.DocumentNumber }).ToListAsync())
            .Select(e => (e.Id, Doc: e.DocumentNumber!, Split: SplitNumber(e.DocumentNumber!)))
            .Where(e => e.Split is not null)
            .OrderByDescending(e => e.Split!.Value.Number).ThenByDescending(e => e.Id)
            .FirstOrDefault();
        if (last.Split is not { } s) return "";
        var next = (s.Number + 1).ToString(CultureInfo.InvariantCulture).PadLeft(s.Digits, '0');
        return s.Prefix + next + s.Suffix;
    }

    private static (string Prefix, long Number, int Digits, string Suffix)? SplitNumber(string text)
    {
        // Последната група цифри: „ПКО-0012“, „12/2026“ (тогава се увеличава 12, а не годината).
        var t = text.Trim();
        var matches = System.Text.RegularExpressions.Regex.Matches(t, @"\d+");
        if (matches.Count == 0) return null;
        var m = matches.Count > 1 && System.Text.RegularExpressions.Regex.IsMatch(t, @"/\s*\d{4}$") ? matches[^2] : matches[^1];
        if (m.Length > 12 || !long.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        return (t[..m.Index], n, m.Value.StartsWith('0') ? m.Length : 1, t[(m.Index + m.Length)..]);
    }

    // ---------------------------------------------------------------- промени

    public async Task<CashEntry> SaveAsync(CashEntry entry)
    {
        RequireEdit();
        Normalize(entry);
        Validate(entry);

        await using var db = DbFactory.Create();
        CashEntry? existing = null;
        if (entry.Id != 0)
        {
            existing = await db.Cash.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entry.Id) ?? throw new ValidationException("Записът не е намерен.");
            if (existing.IsTransfer) throw new ValidationException("Вътрешният трансфер не се редактира – изтрийте го и въведете нов.");
            await EnsureOpenAsync(existing.Account, existing.Date);
            if (existing.IsLinked)
            {
                // Сумата, датата и видът се поддържат от плащането/дарението.
                if (existing.Amount != entry.Amount || existing.Date != entry.Date || existing.Direction != entry.Direction
                    || existing.Account != entry.Account || !string.Equals(existing.Category, entry.Category, StringComparison.CurrentCultureIgnoreCase))
                    throw new ValidationException(existing.DuesPaymentId is not null
                        ? "Записът е от членски внос – сумата, датата, сметката и видът се променят оттам (анулиране и ново плащане)."
                        : existing.BookingId is not null
                            ? "Записът е от наем на зала – сумата, датата, сметката и видът се променят от „Зали и наеми“ (анулиране и ново плащане)."
                            : "Записът е от дарение – сумата, датата и сметката се променят от „Дарения“.");
            }
            entry.DuesPaymentId = existing.DuesPaymentId;
            entry.DonationId = existing.DonationId;
            entry.BookingId = existing.BookingId;
            entry.TransferId = null;
            entry.CreatedAt = existing.CreatedAt;
        }
        else
        {
            entry.DuesPaymentId = null;
            entry.DonationId = null;
            entry.BookingId = null;
            entry.TransferId = null;
        }
        await EnsureOpenAsync(entry.Account, entry.Date);
        if (entry.ProjectId is { } pid && !await db.Projects.AnyAsync(p => p.Id == pid)) throw new ValidationException("Проектът не е намерен.");

        // Касата не може да остане с отрицателна наличност в нито един момент.
        var delta = new List<(CashAccount, DateTime, decimal)>();
        if (existing is not null) delta.Add((existing.Account, existing.Date, -Signed(existing)));
        delta.Add((entry.Account, entry.Date, Signed(entry)));
        await EnsureCashNotNegativeAsync(delta);

        entry.Project = null;
        entry.UpdatedAt = clock.Now;
        entry.SearchText = SearchText(entry);
        if (existing is null)
        {
            entry.CreatedAt = entry.UpdatedAt;
            db.Cash.Add(entry);
        }
        else db.Cash.Update(entry);
        await db.SaveChangesAsync();
        await Audit.LogAsync(existing is null ? "Касов запис" : "Променен касов запис", "Cash", entry.Id, Describe(entry));
        return entry;
    }

    /// <summary>Вътрешен трансфер: внасяне на пари от касата в банката или теглене от банката в касата.</summary>
    public async Task<(CashEntry From, CashEntry To)> TransferAsync(CashAccount from, DateTime date, decimal amount, string? documentNumber, string? description)
    {
        RequireEdit();
        var to = from == CashAccount.Cash ? CashAccount.Bank : CashAccount.Cash;
        if (amount <= 0) throw new ValidationException("Въведете сумата.");
        if (decimal.Round(amount, 2) != amount) throw new ValidationException("Сумата може да е най-много с два знака след десетичната запетая.");
        if (date == default) throw new ValidationException("Изберете дата.");
        if (date.Date > clock.Today) throw new ValidationException("Датата е в бъдещето.");
        await EnsureOpenAsync(from, date);
        await EnsureOpenAsync(to, date);
        var text = string.IsNullOrWhiteSpace(description)
            ? from == CashAccount.Cash ? "Внасяне на пари в банковата сметка" : "Теглене на пари от банковата сметка в касата"
            : description.Trim();
        var id = Guid.NewGuid();
        var doc = string.IsNullOrWhiteSpace(documentNumber) ? null : documentNumber.Trim();
        var a = new CashEntry { Account = from, Direction = CashDirection.Expense, Date = date.Date, Amount = amount, Description = text, Category = TransferCategory, DocumentNumber = doc, TransferId = id };
        var b = new CashEntry { Account = to, Direction = CashDirection.Income, Date = date.Date, Amount = amount, Description = text, Category = TransferCategory, DocumentNumber = doc, TransferId = id };
        await EnsureCashNotNegativeAsync([(a.Account, a.Date, Signed(a)), (b.Account, b.Date, Signed(b))]);
        await using var db = DbFactory.Create();
        foreach (var e in new[] { a, b })
        {
            e.CreatedAt = e.UpdatedAt = clock.Now;
            e.SearchText = SearchText(e);
            db.Cash.Add(e);
        }
        await db.SaveChangesAsync();
        await Audit.LogAsync("Вътрешен трансфер", "Cash", a.Id, $"{from.Text()} → {to.Text()}: {amount:N2} € на {date:dd.MM.yyyy}");
        return (a, b);
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var e = await db.Cash.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        if (e.DuesPaymentId is not null) throw new ValidationException("Записът е от членски внос – анулирайте плащането от „Членове и членски внос“.");
        if (e.DonationId is not null) throw new ValidationException("Записът е от дарение – изтрийте дарението от „Дарения“.");
        if (e.BookingId is not null) throw new ValidationException("Записът е от наем на зала – анулирайте плащането от „Зали и наеми“.");
        var all = e.TransferId is { } t ? await db.Cash.Where(x => x.TransferId == t).ToListAsync() : [e];
        foreach (var x in all) await EnsureOpenAsync(x.Account, x.Date);
        await EnsureCashNotNegativeAsync(all.Select(x => (x.Account, x.Date, -Signed(x))).ToList());
        db.Cash.RemoveRange(all);
        await db.SaveChangesAsync();
        await Audit.LogAsync(e.IsTransfer ? "Изтрит вътрешен трансфер" : "Изтрит касов запис", "Cash", id, Describe(e));
    }

    // ---------------------------------------------------------------- свързани записи (членски внос, дарения)

    /// <summary>Проверка преди свързан запис (членски внос, дарение): месецът да не е приключен.</summary>
    internal Task EnsureCanPostAsync(CashAccount account, DateTime date)
    {
        if (date == default || date.Year < 2000) throw new ValidationException("Невалидна дата.");
        if (date.Date > clock.Today) throw new ValidationException("Датата е в бъдещето.");
        return EnsureOpenAsync(account, date);
    }

    /// <summary>
    /// Замяна на свързан запис с нов (или премахване, ако <paramref name="newAccount"/> е null): двата месеца да са отворени
    /// и касата да не става отрицателна след общия ефект на промяната.
    /// </summary>
    internal async Task EnsureCanReplaceAsync(CashEntry? old, CashAccount? newAccount, DateTime newDate, decimal newAmount)
    {
        var changes = new List<(CashAccount, DateTime, decimal)>();
        if (old is not null)
        {
            await EnsureOpenAsync(old.Account, old.Date);
            changes.Add((old.Account, old.Date, -Signed(old)));
        }
        if (newAccount is { } acc)
        {
            await EnsureCanPostAsync(acc, newDate);
            changes.Add((acc, newDate.Date, newAmount));
        }
        await EnsureCashNotNegativeAsync(changes);
    }

    /// <summary>Може ли текстът на свързан запис да се обнови (месецът му не е приключен).</summary>
    internal async Task<bool> CanRewriteAsync(CashEntry e) => !await IsLockedAsync(e.Account, e.Date);

    internal async Task EnsureCanRemoveAsync(CashEntry e)
    {
        await EnsureOpenAsync(e.Account, e.Date);
        await EnsureCashNotNegativeAsync([(e.Account, e.Date, -Signed(e))]);
    }

    internal CashEntry Linked(CashAccount account, DateTime date, decimal amount, string category, string description, string? counterparty, string? document)
    {
        var e = new CashEntry
        {
            Account = account, Direction = CashDirection.Income, Date = date.Date, Amount = amount, Category = category,
            Description = description, Counterparty = counterparty, DocumentNumber = string.IsNullOrWhiteSpace(document) ? null : document.Trim(),
            CreatedAt = clock.Now, UpdatedAt = clock.Now
        };
        e.SearchText = SearchText(e);
        return e;
    }

    // ---------------------------------------------------------------- помощни

    private static decimal Signed(CashEntry e) => e.Direction == CashDirection.Income ? e.Amount : -e.Amount;

    /// <summary>Проверява, че след промените наличността в касата не става отрицателна в нито един ден.</summary>
    private async Task EnsureCashNotNegativeAsync(IReadOnlyList<(CashAccount Account, DateTime Date, decimal Delta)> changes, decimal openingDelta = 0)
    {
        var relevant = changes.Where(c => c.Account == CashAccount.Cash && c.Delta != 0).ToList();
        if (relevant.Count == 0 && openingDelta == 0) return;
        await using var db = DbFactory.Create();
        var rows = await db.Cash.AsNoTracking().Where(e => e.Account == CashAccount.Cash).Select(e => new { e.Date, e.Direction, e.Amount }).ToListAsync();
        var byDay = rows.GroupBy(r => r.Date.Date).ToDictionary(g => g.Key, g => g.Sum(r => r.Direction == CashDirection.Income ? r.Amount : -r.Amount));
        foreach (var c in relevant) byDay[c.Date.Date] = byDay.GetValueOrDefault(c.Date.Date) + c.Delta;
        var balance = await OpeningBalanceAsync(CashAccount.Cash) + openingDelta;
        foreach (var (day, delta) in byDay.OrderBy(d => d.Key))
        {
            balance += delta;
            if (balance < 0)
                throw new ValidationException($"Наличността в касата става отрицателна на {day:dd.MM.yyyy} г. ({balance:N2} €). " +
                                              "Проверете сумите и датите или първо въведете прихода/тегленето от банката.");
        }
    }

    private void Normalize(CashEntry e)
    {
        e.Description = e.Description?.Trim() ?? "";
        e.Category = e.Category?.Trim() ?? "";
        e.DocumentNumber = string.IsNullOrWhiteSpace(e.DocumentNumber) ? null : e.DocumentNumber.Trim();
        e.Counterparty = string.IsNullOrWhiteSpace(e.Counterparty) ? null : e.Counterparty.Trim();
        e.Date = e.Date.Date;
    }

    private void Validate(CashEntry e)
    {
        if (e.Date == default) throw new ValidationException("Изберете дата.");
        if (e.Date > clock.Today) throw new ValidationException("Датата е в бъдещето.");
        if (e.Date.Year < 2000) throw new ValidationException("Невалидна дата.");
        if (e.Amount <= 0) throw new ValidationException("Въведете сума, по-голяма от нула.");
        if (decimal.Round(e.Amount, 2) != e.Amount) throw new ValidationException("Сумата може да е най-много с два знака след десетичната запетая.");
        if (e.Amount > 100_000_000) throw new ValidationException("Сумата е твърде голяма.");
        if (e.Description.Length == 0) throw new ValidationException("Въведете основанието (за какво е приходът или разходът).");
        if (e.Category.Length == 0) throw new ValidationException("Изберете вида на прихода или разхода.");
        if (e.Category.Equals(TransferCategory, StringComparison.CurrentCultureIgnoreCase))
            throw new ValidationException("Вътрешните трансфери се въвеждат с бутона „Трансфер каса ↔ банка“.");
    }

    internal static string SearchText(CashEntry e) =>
        SearchNormalizer.Normalize(e.DocumentNumber, e.Description, e.Counterparty, e.Category);

    private static string Describe(CashEntry e) =>
        $"{e.Account.Text()}, {e.Date:dd.MM.yyyy}, {e.Direction.Text().ToLowerInvariant()} {e.Amount:N2} €: {e.Description}";
}
