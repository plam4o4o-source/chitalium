using System.Globalization;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

public sealed class InventoryFilter
{
    public string? Text { get; set; }
    public string? Category { get; set; }
    public InventoryStatus? Status { get; set; }
    /// <summary>По подразбиране бракуваните не се показват, освен ако не се търсят изрично.</summary>
    public bool IncludeWrittenOff { get; set; }
    public string? Location { get; set; }
}

public sealed record InventorySummary(int Items, int Quantity, decimal Value, int WrittenOff, IReadOnlyList<(string Category, int Items, decimal Value)> ByCategory);

/// <summary>Инвентарна книга на имуществото: заприхождаване, местонахождение, отговорни лица, бракуване.</summary>
public class InventoryService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
    : ServiceBase(dbFactory, currentUser, audit)
{
    public const string NumberPrefix = "ИНВ-";

    public static readonly IReadOnlyList<string> DefaultCategories =
    [
        "Техника", "Обзавеждане", "Музикални инструменти", "Носии и костюми", "Озвучаване и осветление", "Библиотечно оборудване", "Друго"
    ];

    public async Task<List<InventoryItem>> SearchAsync(InventoryFilter? filter = null)
    {
        await Background.Switch();
        filter ??= new InventoryFilter();
        await using var db = DbFactory.Create();
        var q = db.Inventory.AsNoTracking().AsQueryable();
        if (filter.Status is { } s) q = q.Where(i => i.Status == s);
        else if (!filter.IncludeWrittenOff) q = q.Where(i => i.Status != InventoryStatus.WrittenOff);
        if (!string.IsNullOrWhiteSpace(filter.Category)) q = q.Where(i => i.Category == filter.Category);
        if (!string.IsNullOrWhiteSpace(filter.Location)) q = q.Where(i => i.Location == filter.Location);
        var text = filter.Text?.Trim() ?? "";
        // Сканиран баркод („INV-0001“) – търси се по транслитерирания инвентарен номер.
        var scanned = text.Length > 0 && text.All(ch => ch is > ' ' and <= '~') && text.Any(char.IsLetter);
        var baseQuery = q;
        foreach (var term in SearchNormalizer.Terms(text)) q = q.Where(i => i.SearchText.Contains(term));
        var list = await q.ToListAsync();
        if (list.Count == 0 && scanned)
        {
            var code = BarcodeText.ToAscii(text);
            list = (await baseQuery.ToListAsync()).Where(i => BarcodeText.ToAscii(i.InventoryNumber) == code).ToList();
        }
        return list.OrderBy(i => NumberKey(i.InventoryNumber)).ThenBy(i => i.InventoryNumber, StringComparer.Ordinal).ToList();
    }

    public async Task<InventoryItem?> GetAsync(int id)
    {
        await using var db = DbFactory.Create();
        return await db.Inventory.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id);
    }

    /// <summary>Категориите по подразбиране и използваните досега.</summary>
    public async Task<List<string>> CategoriesAsync()
    {
        await using var db = DbFactory.Create();
        var used = await db.Inventory.Select(i => i.Category).Distinct().ToListAsync();
        return DefaultCategories.Concat(used.Where(c => c.Length > 0)).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<List<string>> LocationsAsync()
    {
        await using var db = DbFactory.Create();
        return (await db.Inventory.Where(i => i.Location != null && i.Location != "").Select(i => i.Location!).Distinct().ToListAsync())
            .Order(StringComparer.CurrentCulture).ToList();
    }

    /// <summary>Следващ свободен инвентарен номер: ИНВ-0001, ИНВ-0002…</summary>
    public async Task<string> NextNumberAsync()
    {
        await using var db = DbFactory.Create();
        var numbers = await db.Inventory.Select(i => i.InventoryNumber).ToListAsync();
        var max = numbers.Select(NumberKey).Where(n => n < int.MaxValue).DefaultIfEmpty(0).Max();
        return $"{NumberPrefix}{max + 1:D4}";
    }

    public async Task<InventoryItem> SaveAsync(InventoryItem item)
    {
        RequireEdit();
        item.Name = item.Name?.Trim() ?? "";
        item.InventoryNumber = item.InventoryNumber?.Trim() ?? "";
        item.Category = string.IsNullOrWhiteSpace(item.Category) ? "Друго" : item.Category.Trim();
        item.Unit = string.IsNullOrWhiteSpace(item.Unit) ? "бр." : item.Unit.Trim();
        if (item.Name.Length == 0) throw new ValidationException("Въведете наименование на актива.");
        if (item.Quantity < 1) throw new ValidationException("Количеството трябва да е поне 1.");
        if (item.UnitPrice < 0) throw new ValidationException("Стойността не може да е отрицателна.");
        if (item.AcquiredOn == default) item.AcquiredOn = clock.Today;
        if (item.AcquiredOn.Date > clock.Today) throw new ValidationException("Датата на придобиване е в бъдещето.");
        if (item.Status == InventoryStatus.WrittenOff && item.WrittenOffOn is null)
            throw new ValidationException("За бракуване използвайте бутона „Бракувай“ – той изисква дата и основание.");
        if (item.Status != InventoryStatus.WrittenOff)
        {
            item.WrittenOffOn = null;
            item.WriteOffReason = null;
        }

        await using var db = DbFactory.Create();
        if (item.Id != 0 && await db.Inventory.AsNoTracking().Where(i => i.Id == item.Id).Select(i => i.Status).FirstOrDefaultAsync() == InventoryStatus.WrittenOff
            && item.Status != InventoryStatus.WrittenOff)
            throw new ValidationException("Активът е бракуван. Връщането в употреба е само от администратор с бутона „Отмени бракуването“.");
        if (item.InventoryNumber.Length == 0) item.InventoryNumber = await NextNumberAsync();
        if (await db.Inventory.AnyAsync(i => i.InventoryNumber == item.InventoryNumber && i.Id != item.Id))
            throw new ValidationException($"Инвентарен номер {item.InventoryNumber} вече е използван.");

        item.SearchText = SearchNormalizer.Normalize(item.InventoryNumber, item.Name, item.Category, item.Description, item.Location,
            item.ResponsiblePerson, item.AcquisitionDocument, item.Notes);
        item.UpdatedAt = clock.Now;
        var isNew = item.Id == 0;
        if (isNew)
        {
            item.CreatedAt = item.UpdatedAt;
            db.Inventory.Add(item);
        }
        else
        {
            var existing = await db.Inventory.AsNoTracking().FirstOrDefaultAsync(i => i.Id == item.Id)
                           ?? throw new ValidationException("Записът не е намерен.");
            item.CreatedAt = existing.CreatedAt;
            db.Inventory.Update(item);
        }
        await db.SaveChangesAsync();
        await Audit.LogAsync(isNew ? "Заприходен актив" : "Променен актив", "Inventory", item.Id, $"{item.InventoryNumber} – {item.Name}");
        return item;
    }

    /// <summary>Бракуване: активът остава в книгата (за отчетност), но с дата и основание.</summary>
    public async Task<InventoryItem> WriteOffAsync(int id, DateTime date, string reason)
    {
        RequireEdit();
        if (string.IsNullOrWhiteSpace(reason)) throw new ValidationException("Въведете основание за бракуването (напр. № и дата на протокола и причина).");
        if (date.Date > clock.Today) throw new ValidationException("Датата на бракуване е в бъдещето.");
        await using var db = DbFactory.Create();
        var item = await db.Inventory.FirstOrDefaultAsync(i => i.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        if (item.IsWrittenOff) throw new ValidationException("Активът вече е бракуван.");
        if (date.Date < item.AcquiredOn.Date) throw new ValidationException("Датата на бракуване е преди датата на придобиване.");
        item.Status = InventoryStatus.WrittenOff;
        item.WrittenOffOn = date.Date;
        item.WriteOffReason = reason.Trim();
        item.UpdatedAt = clock.Now;
        await db.SaveChangesAsync();
        await Audit.LogAsync("Бракуван актив", "Inventory", id, $"{item.InventoryNumber} – {item.Name}: {item.WriteOffReason}");
        return item;
    }

    /// <summary>Отмяна на бракуване (при грешка). Само администратор.</summary>
    public async Task<InventoryItem> RestoreAsync(int id)
    {
        RequireAdmin();
        RequireEdit();
        await using var db = DbFactory.Create();
        var item = await db.Inventory.FirstOrDefaultAsync(i => i.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        item.Status = InventoryStatus.InUse;
        item.WrittenOffOn = null;
        item.WriteOffReason = null;
        item.UpdatedAt = clock.Now;
        await db.SaveChangesAsync();
        await Audit.LogAsync("Отменено бракуване", "Inventory", id, $"{item.InventoryNumber} – {item.Name}");
        return item;
    }

    /// <summary>Изтриване – само за грешно въведени записи и само от администратор. Иначе се използва бракуване.</summary>
    public async Task DeleteAsync(int id)
    {
        RequireAdmin();
        RequireEdit();
        await using var db = DbFactory.Create();
        var item = await db.Inventory.FirstOrDefaultAsync(i => i.Id == id) ?? throw new ValidationException("Записът не е намерен.");
        db.Inventory.Remove(item);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Изтрит актив", "Inventory", id, $"{item.InventoryNumber} – {item.Name}");
    }

    public async Task<InventorySummary> SummaryAsync()
    {
        await Background.Switch();
        await using var db = DbFactory.Create();
        // SQLite не сумира decimal – изчислява се в паметта (книгата е с хиляди, не милиони записи).
        var all = await db.Inventory.AsNoTracking().ToListAsync();
        var active = all.Where(i => !i.IsWrittenOff).ToList();
        var byCategory = active.GroupBy(i => i.Category)
            .Select(g => (g.Key, g.Count(), g.Sum(i => i.TotalValue)))
            .OrderByDescending(x => x.Item3).ToList();
        return new InventorySummary(active.Count, active.Sum(i => i.Quantity), active.Sum(i => i.TotalValue), all.Count - active.Count, byCategory);
    }

    /// <summary>Числовата част на номера за естествено подреждане (ИНВ-2 преди ИНВ-10).</summary>
    public static int NumberKey(string number)
    {
        var digits = new string(number.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return digits.Length is > 0 and < 10 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
    }
}
