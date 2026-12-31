using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>Зали: график на ползването, наеми и плащането им в касовата книга.</summary>
public class HallService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock, CashService cash)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public const string RentCategory = "Наеми";

    // ---------------------------------------------------------------- зали

    public async Task<List<Hall>> HallsAsync(bool includeInactive = false)
    {
        await using var db = DbFactory.Create();
        var q = db.Halls.AsNoTracking().AsQueryable();
        if (!includeInactive) q = q.Where(h => h.IsActive);
        return (await q.ToListAsync()).OrderByDescending(h => h.IsActive).ThenBy(h => h.Name, StringComparer.CurrentCulture).ToList();
    }

    public async Task<Hall> SaveHallAsync(Hall h)
    {
        RequireEdit();
        h.Name = h.Name?.Trim() ?? "";
        h.Notes = string.IsNullOrWhiteSpace(h.Notes) ? null : h.Notes.Trim();
        if (h.Name.Length == 0) throw new ValidationException("Въведете наименованието на залата (напр. Голям салон, Библиотека).");
        if (h.HourlyRate < 0 || h.Capacity < 0) throw new ValidationException("Стойностите не могат да са отрицателни.");
        await using var db = DbFactory.Create();
        if (await db.Halls.AnyAsync(x => x.Name == h.Name && x.Id != h.Id)) throw new ValidationException($"Вече има зала „{h.Name}“.");
        var isNew = h.Id == 0;
        if (isNew) db.Halls.Add(h);
        else db.Halls.Update(h);
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Нова зала" : "Променена зала", "Hall", h.Id, h.Name);
        return h;
    }

    public async Task DeleteHallAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var h = await db.Halls.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Залата не е намерена.");
        if (await db.Bookings.AnyAsync(b => b.HallId == id))
            throw new ValidationException("Залата има резервации и не може да се изтрие. Отбележете я като неизползвана.");
        db.Halls.Remove(h);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрита зала", "Hall", id, h.Name);
    }

    // ---------------------------------------------------------------- резервации

    public async Task<List<HallBooking>> BookingsAsync(DateTime from, DateTime to, int? hallId = null, string? text = null)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var start = from.Date;
        var end = to.Date.AddDays(1);
        var q = db.Bookings.AsNoTracking().Include(b => b.Hall).Where(b => b.Start < end && b.End > start);
        if (hallId is { } h) q = q.Where(b => b.HallId == h);
        var list = await q.ToListAsync();
        var t = text?.Trim();
        if (!string.IsNullOrEmpty(t))
            list = list.Where(b => $"{b.Title} {b.Organizer} {b.Notes} {b.Hall?.Name}".Contains(t, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return list.OrderBy(b => b.Start).ThenBy(b => b.Hall?.Name).ToList();
    }

    public async Task<HallBooking?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        return await db.Bookings.AsNoTracking().Include(b => b.Hall).FirstOrDefaultAsync(b => b.Id == id);
    }

    /// <summary>Цена по часовата ставка на залата (закръглена до цент).</summary>
    public static decimal SuggestedPrice(Hall hall, DateTime start, DateTime end) =>
        end > start ? decimal.Round(hall.HourlyRate * (decimal)(end - start).TotalHours, 2) : 0;

    public async Task<HallBooking> SaveBookingAsync(HallBooking b)
    {
        RequireEdit();
        Normalize(b);
        // Проверката за заетост и записът са едно цяло – две резервации не могат да заемат едновременно един и същ час.
        await BookingGate.WaitAsync();
        try
        {
            return await SaveLockedAsync(b);
        }
        finally
        {
            BookingGate.Release();
        }
    }

    private static readonly SemaphoreSlim BookingGate = new(1, 1);

    private async Task<HallBooking> SaveLockedAsync(HallBooking b)
    {
        await using var db = DbFactory.Create();
        await using var tx = await db.Database.BeginTransactionAsync();
        var hall = await db.Halls.AsNoTracking().FirstOrDefaultAsync(h => h.Id == b.HallId) ?? throw new ValidationException("Изберете зала.");
        HallBooking? existing = null;
        if (b.Id != 0)
        {
            existing = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == b.Id) ?? throw new ValidationException("Резервацията не е намерена.");
            if (existing.IsPaid && (existing.Price != b.Price || existing.Kind != b.Kind))
                throw new ValidationException("Наемът е платен – цената не може да се промени. Първо анулирайте плащането.");
            b.PaidOn = existing.PaidOn;
            b.CreatedAt = existing.CreatedAt;
        }
        else b.PaidOn = null;
        if (!hall.IsActive && existing is null) throw new ValidationException($"Залата „{hall.Name}“ е отбелязана като неизползвана.");
        await EnsureFreeAsync(db, b, hall);

        b.Hall = null;
        b.UpdatedAt = clock.Now;
        if (existing is null)
        {
            b.CreatedAt = b.UpdatedAt;
            db.Bookings.Add(b);
        }
        else db.Bookings.Update(b);
        await db.SaveChangesAsync();
        // Основанието на касовия запис следва наемателя и повода.
        if (existing?.IsPaid == true && await db.Cash.FirstOrDefaultAsync(e => e.BookingId == b.Id) is { } entry && await cash.CanRewriteAsync(entry))
        {
            entry.Counterparty = b.Organizer;
            entry.Description = CashText(b, hall);
            await db.SaveChangesAsync();
        }
        await tx.CommitAsync();
        await Audit.LogAsync(existing is null ? "Резервирана зала" : "Променена резервация", "Booking", b.Id, $"{hall.Name}, {b.TimeText}: {b.Title}");
        b.Hall = hall;
        return b;
    }

    /// <summary>
    /// Повтаря резервацията всяка седмица до <paramref name="until"/> (за репетиции и школи).
    /// Заетите седмици се пропускат и се връщат, за да се покажат на потребителя.
    /// </summary>
    public async Task<(int Created, List<DateTime> Skipped)> RepeatWeeklyAsync(int bookingId, DateTime until)
    {
        RequireEdit();
        await BookingGate.WaitAsync();
        try
        {
            return await RepeatLockedAsync(bookingId, until);
        }
        finally
        {
            BookingGate.Release();
        }
    }

    private async Task<(int Created, List<DateTime> Skipped)> RepeatLockedAsync(int bookingId, DateTime until)
    {
        await using var db = DbFactory.Create();
        await using var tx = await db.Database.BeginTransactionAsync();
        var b = await db.Bookings.AsNoTracking().Include(x => x.Hall).FirstOrDefaultAsync(x => x.Id == bookingId) ?? throw new ValidationException("Резервацията не е намерена.");
        if (until.Date <= b.Start.Date) throw new ValidationException("Изберете крайна дата след датата на резервацията.");
        if (until.Date > b.Start.Date.AddYears(1)) throw new ValidationException("Повторението може да е най-много за една година.");
        var created = 0;
        var skipped = new List<DateTime>();
        for (var start = b.Start.AddDays(7); start.Date <= until.Date; start = start.AddDays(7))
        {
            var copy = new HallBooking
            {
                HallId = b.HallId, Start = start, End = start + (b.End - b.Start), Kind = b.Kind, Title = b.Title, Organizer = b.Organizer,
                Phone = b.Phone, Price = b.Price, Notes = b.Notes, CreatedAt = clock.Now, UpdatedAt = clock.Now
            };
            if (await ConflictAsync(db, copy) is not null)
            {
                skipped.Add(start);
                continue;
            }
            db.Bookings.Add(copy);
            await db.SaveChangesAsync();
            created++;
        }
        await tx.CommitAsync();
        await Audit.LogAsync("Седмично повторение на резервация", "Booking", bookingId, $"{b.Hall?.Name}: {b.Title} до {until:dd.MM.yyyy} – {created} резервации");
        return (created, skipped);
    }

    public async Task DeleteBookingAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var b = await db.Bookings.Include(x => x.Hall).FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Резервацията не е намерена.");
        if (b.IsPaid) throw new ValidationException("Наемът е платен. Първо анулирайте плащането (приходът в касовата книга).");
        db.Bookings.Remove(b);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрита резервация", "Booking", id, $"{b.Hall?.Name}, {b.TimeText}: {b.Title}");
    }

    /// <summary>Отбелязва наема като платен и го записва като приход в касовата книга.</summary>
    public async Task<HallBooking> PayAsync(int id, DateTime paidOn, CashAccount account, string? document)
    {
        RequireEdit();
        if (paidOn.Date > clock.Today) throw new ValidationException("Датата на плащане е в бъдещето.");
        await cash.EnsureCanPostAsync(account, paidOn);
        await using var db = DbFactory.Create();
        var b = await db.Bookings.Include(x => x.Hall).FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Резервацията не е намерена.");
        if (!b.IsRental) throw new ValidationException("Резервацията е за дейност на читалището – не се плаща.");
        if (b.Price <= 0) throw new ValidationException("Въведете и запазете цената на наема.");
        if (b.IsPaid) throw new ValidationException("Наемът вече е платен.");
        await using var tx = await db.Database.BeginTransactionAsync();
        b.PaidOn = paidOn.Date;
        b.UpdatedAt = clock.Now;
        var entry = cash.Linked(account, paidOn, b.Price, RentCategory, CashText(b, b.Hall!), b.Organizer, document);
        entry.BookingId = b.Id;
        db.Cash.Add(entry);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Audit.LogAsync("Платен наем", "Booking", id, $"{b.Hall?.Name}, {b.TimeText}: {b.Price:N2} € ({account.Text().ToLowerInvariant()})");
        return b;
    }

    /// <summary>Анулира плащането и прихода в касовата книга (ако месецът не е приключен).</summary>
    public async Task<HallBooking> CancelPaymentAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var b = await db.Bookings.Include(x => x.Hall).FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Резервацията не е намерена.");
        if (!b.IsPaid) throw new ValidationException("Наемът не е платен.");
        var entry = await db.Cash.FirstOrDefaultAsync(e => e.BookingId == id);
        if (entry is not null)
        {
            await cash.EnsureCanRemoveAsync(entry);
            db.Cash.Remove(entry);
        }
        b.PaidOn = null;
        b.UpdatedAt = clock.Now;
        await db.SaveChangesAsync();
        await Audit.LogAsync("Анулирано плащане на наем", "Booking", id, $"{b.Hall?.Name}, {b.TimeText}: {b.Price:N2} €");
        return b;
    }

    /// <summary>Неплатени наеми, които вече са се състояли.</summary>
    public async Task<List<HallBooking>> UnpaidAsync()
    {
        await using var db = DbFactory.Create();
        var now = clock.Now;
        return (await db.Bookings.AsNoTracking().Include(b => b.Hall)
                .Where(b => b.Kind == BookingKind.Rental && b.PaidOn == null && b.Price > 0 && b.Start < now).ToListAsync())
            .OrderBy(b => b.Start).ToList();
    }

    // ---------------------------------------------------------------- помощни

    /// <summary>Приема 18:00, 18.30, 9 и 24:00 (полунощ в края на деня).</summary>
    public static bool TryParseTime(string? text, out TimeSpan t)
    {
        t = default;
        text = (text ?? "").Trim().Replace('.', ':').Replace(',', ':');
        if (!text.Contains(':')) text += ":00";
        var parts = text.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m)) return false;
        if (h < 0 || m < 0 || m > 59 || h > 24 || (h == 24 && m > 0)) return false;
        t = new TimeSpan(h, m, 0);
        return true;
    }


    private static string CashText(HallBooking b, Hall hall) => $"Наем на {hall.Name} – {b.Title} ({b.Start:dd.MM.yyyy})";

    private void Normalize(HallBooking b)
    {
        b.Title = b.Title?.Trim() ?? "";
        b.Organizer = string.IsNullOrWhiteSpace(b.Organizer) ? null : b.Organizer.Trim();
        b.Phone = string.IsNullOrWhiteSpace(b.Phone) ? null : b.Phone.Trim();
        b.Notes = string.IsNullOrWhiteSpace(b.Notes) ? null : b.Notes.Trim();
        b.Start = new DateTime(b.Start.Year, b.Start.Month, b.Start.Day, b.Start.Hour, b.Start.Minute, 0);
        b.End = new DateTime(b.End.Year, b.End.Month, b.End.Day, b.End.Hour, b.End.Minute, 0);
        if (b.Title.Length == 0) throw new ValidationException("Въведете повода (репетиция, тържество, обучение…).");
        if (b.Start == default || b.End == default) throw new ValidationException("Въведете дата и час.");
        if (b.End <= b.Start) throw new ValidationException("Краят трябва да е след началото.");
        if ((b.End - b.Start).TotalHours > 24) throw new ValidationException("Една резервация може да е най-много 24 часа – за няколко дни въведете отделни.");
        if (b.Kind == BookingKind.Internal) b.Price = 0;
        if (b.Price < 0) throw new ValidationException("Цената не може да е отрицателна.");
        if (decimal.Round(b.Price, 2) != b.Price) throw new ValidationException("Цената може да е най-много с два знака след десетичната запетая.");
        if (b.Kind == BookingKind.Rental && b.Organizer is null) throw new ValidationException("Въведете наемателя.");
    }

    private static async Task<HallBooking?> ConflictAsync(ChitaliumDbContext db, HallBooking b) =>
        await db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.HallId == b.HallId && x.Id != b.Id && x.Start < b.End && x.End > b.Start);

    private static async Task EnsureFreeAsync(ChitaliumDbContext db, HallBooking b, Hall hall)
    {
        if (await ConflictAsync(db, b) is { } c)
            throw new ValidationException($"{hall.Name} е заета {c.TimeText} – „{c.Title}“" + (c.Organizer is { } o ? $" ({o})" : "") + ".");
    }
}

public sealed record VolunteerTotal(string Name, int Days, decimal Hours, DateTime First, DateTime Last);

/// <summary>Доброволен труд: кой, кога и колко часа е работил за читалището.</summary>
public class VolunteerService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public async Task<List<VolunteerWork>> SearchAsync(string? text, DateTime from, DateTime to)
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        var start = from.Date;
        var end = to.Date.AddDays(1);
        var q = db.Volunteering.AsNoTracking().Include(v => v.Event).Where(v => v.Date >= start && v.Date < end);
        foreach (var term in SearchNormalizer.Terms(text)) q = q.Where(v => v.SearchText.Contains(term));
        return (await q.ToListAsync()).OrderByDescending(v => v.Date).ThenBy(v => v.VolunteerName).ToList();
    }

    public async Task<VolunteerWork> SaveAsync(VolunteerWork w)
    {
        RequireEdit();
        w.VolunteerName = string.Join(' ', (w.VolunteerName ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        w.Activity = w.Activity?.Trim() ?? "";
        w.Notes = string.IsNullOrWhiteSpace(w.Notes) ? null : w.Notes.Trim();
        w.Date = w.Date.Date;
        if (w.VolunteerName.Length == 0) throw new ValidationException("Въведете името на доброволеца.");
        if (w.Activity.Length == 0) throw new ValidationException("Опишете накратко свършената работа.");
        if (w.Date == default) throw new ValidationException("Изберете дата.");
        if (w.Date > clock.Today) throw new ValidationException("Датата е в бъдещето – въвежда се вече положен труд.");
        if (w.Hours <= 0 || w.Hours > 24) throw new ValidationException("Часовете трябва да са между 0,25 и 24 за един ден.");
        if (w.Hours * 4 != decimal.Truncate(w.Hours * 4)) throw new ValidationException("Часовете се въвеждат през четвърт час (напр. 1,5 или 2,25).");
        w.Event = null;
        w.SearchText = SearchNormalizer.Normalize(w.VolunteerName, w.Activity, w.Notes);
        await using var db = DbFactory.Create();
        if (w.EventId is { } eid && !await db.Events.AnyAsync(e => e.Id == eid)) throw new ValidationException("Проявата не е намерена.");
        var isNew = w.Id == 0;
        if (isNew)
        {
            w.CreatedAt = clock.Now;
            db.Volunteering.Add(w);
        }
        else
        {
            var existing = await db.Volunteering.AsNoTracking().FirstOrDefaultAsync(x => x.Id == w.Id) ?? throw new ValidationException("Записът не е намерен.");
            w.CreatedAt = existing.CreatedAt;
            db.Volunteering.Update(w);
        }
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Доброволен труд" : "Променен доброволен труд", "Volunteer", w.Id, $"{w.VolunteerName}, {w.Date:dd.MM.yyyy}: {w.Hours:0.##} ч. – {w.Activity}");
        return w;
    }

    public async Task DeleteAsync(int id)
    {
        RequireEdit();
        await using var db = DbFactory.Create();
        var w = await db.Volunteering.FirstOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        db.Volunteering.Remove(w);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрит доброволен труд", "Volunteer", id, $"{w.VolunteerName}, {w.Date:dd.MM.yyyy}: {w.Hours:0.##} ч.");
    }

    /// <summary>Имената за подсказване: досегашните доброволци и членовете.</summary>
    public async Task<List<string>> NamesAsync()
    {
        await using var db = DbFactory.Create();
        var volunteers = await db.Volunteering.Select(v => v.VolunteerName).Distinct().ToListAsync();
        var members = await db.Members.Where(m => m.LeftOn == null).Select(m => m.FullName).ToListAsync();
        return volunteers.Concat(members).Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCulture).ToList();
    }

    /// <summary>Часове по доброволци за периода (за справката, удостоверенията и отчета към НСИ).</summary>
    public async Task<List<VolunteerTotal>> TotalsAsync(DateTime from, DateTime to)
    {
        await Background.Switch();
        var list = await SearchAsync(null, from, to);
        return list.GroupBy(v => v.VolunteerName, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new VolunteerTotal(g.First().VolunteerName, g.Select(v => v.Date.Date).Distinct().Count(), g.Sum(v => v.Hours), g.Min(v => v.Date), g.Max(v => v.Date)))
            .OrderByDescending(t => t.Hours).ThenBy(t => t.Name, StringComparer.CurrentCulture).ToList();
    }

    public async Task<List<VolunteerWork>> ForVolunteerAsync(string name, DateTime from, DateTime to) =>
        (await SearchAsync(null, from, to)).Where(v => v.VolunteerName.Equals(name.Trim(), StringComparison.CurrentCultureIgnoreCase))
        .OrderBy(v => v.Date).ToList();
}
