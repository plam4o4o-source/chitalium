using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

public static class SearchNormalizer
{
    public static string Normalize(params string?[] parts) =>
        string.Join(' ', parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim())).ToLowerInvariant();

    public static string[] Terms(string? text) =>
        (text ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public class DocumentFilter
{
    public DocumentDirection? Direction { get; set; }
    public string? Text { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public DocumentStatus? Status { get; set; }
    public int? CaseFileId { get; set; }
    public int? ContactId { get; set; }
    public int? Year { get; set; }
    /// <summary>false – само текущи; true – само архивирани; null – всички.</summary>
    public bool? Archived { get; set; } = false;
    /// <summary>Само неприключени документи (регистрирани или в обработка).</summary>
    public bool OpenOnly { get; set; }
    public bool OverdueOnly { get; set; }
    /// <summary>Търси и в текста на прикачените файлове.</summary>
    public bool SearchContent { get; set; } = true;
    public int Take { get; set; } = 2000;
    /// <summary>false – без прикачените файлове, когато списъкът не ги показва.</summary>
    public bool IncludeFiles { get; set; } = true;
}

/// <summary>Брой архивирани документи по година, посока и дело – за дървото на архива.</summary>
public sealed record ArchiveGroup(int Year, DocumentDirection Direction, int? CaseFileId, string? CaseFileIndex, string? CaseFileTitle, int Count);

/// <summary>Автоматична номерация – независима за двата регистъра и подновявана всяка календарна година.</summary>
public static class NumberingService
{
    /// <summary>Заема следващия номер. Трябва да се извиква в транзакцията, в която се записва документът.</summary>
    public static async Task<int> NextAsync(ChitaliumDbContext db, DocumentDirection direction, int year)
    {
        var counter = await db.Counters.FirstOrDefaultAsync(c => c.Direction == direction && c.Year == year);
        if (counter is null)
        {
            counter = new NumberCounter { Direction = direction, Year = year };
            db.Counters.Add(counter);
        }
        counter.LastNumber++;
        return counter.LastNumber;
    }

    public static async Task<int> PeekAsync(ChitaliumDbContext db, DocumentDirection direction, int year) =>
        (await db.Counters.AsNoTracking().FirstOrDefaultAsync(c => c.Direction == direction && c.Year == year))?.LastNumber + 1 ?? 1;
}

public class DocumentService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock)
{
    private static readonly SemaphoreSlim RegisterGate = new(1, 1);

    /// <summary>Номерът, който ще получи следващият документ в регистъра (за показване във формата).</summary>
    public async Task<string> PreviewNextIndexAsync(DocumentDirection direction, DateTime date)
    {
        await using var db = dbFactory.Create();
        return RegistryIndex.Format(direction, await NumberingService.PeekAsync(db, direction, date.Year), date);
    }

    /// <summary>Завежда нов документ и му присвоява пореден номер.</summary>
    public async Task<Document> RegisterAsync(Document doc)
    {
        RequireEdit();
        Validate(doc);
        await RegisterGate.WaitAsync();
        try
        {
            await using var db = dbFactory.Create();
            await using var tx = await db.Database.BeginTransactionAsync();
            var now = clock.Now;
            if (doc.RegDate == default) doc.RegDate = now.Date;
            doc.RegDate = doc.RegDate.Date;
            // Номерата вървят по дата: без бъдещи дати (започват брояча на следващата година)
            // и без дата преди последния регистриран документ в същия регистър.
            if (doc.RegDate > now.Date) throw new ValidationException("Датата на регистрация е в бъдещето.");
            doc.Year = doc.RegDate.Year;
            var lastDate = await db.Documents.Where(d => d.Direction == doc.Direction && d.Year == doc.Year)
                .OrderByDescending(d => d.Number).Select(d => (DateTime?)d.RegDate).FirstOrDefaultAsync();
            if (lastDate is { } last && doc.RegDate < last.Date)
                throw new ValidationException($"Последният документ в регистъра е от {last:dd.MM.yyyy} г. Номерата вървят по дата – " +
                                              "регистрирайте документа с тази или по-късна дата (датата на подателя се вписва в „от дата“).");
            doc.Number = await NumberingService.NextAsync(db, doc.Direction, doc.Year);
            doc.RegIndex = RegistryIndex.Format(doc.Direction, doc.Number, doc.RegDate);
            doc.CreatedAt = doc.UpdatedAt = now;
            doc.CreatedBy = currentUser.Name;
            Normalize(doc);
            ClearNavigations(doc);
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        finally
        {
            RegisterGate.Release();
        }
        await audit.LogAsync($"Регистриран {doc.Direction.Text().ToLower()} документ", "Document", doc.Id, $"{doc.RegIndex} – {doc.Subject}");
        return doc;
    }

    /// <summary>Променя данните на документ. Номерът и датата на регистрация не подлежат на промяна.</summary>
    public async Task<Document> UpdateAsync(Document doc)
    {
        RequireEdit();
        Validate(doc);
        await using var db = dbFactory.Create();
        var e = await db.Documents.FirstAsync(d => d.Id == doc.Id);
        EnsureNotArchived(e);
        e.Subject = doc.Subject;
        e.DocumentType = doc.DocumentType;
        e.ContactId = doc.ContactId;
        e.Correspondent = doc.Correspondent;
        e.ExternalNumber = doc.ExternalNumber;
        e.ExternalDate = doc.ExternalDate;
        e.DeliveryMethod = doc.DeliveryMethod;
        e.Status = doc.Status;
        e.DueDate = doc.DueDate;
        e.CaseFileId = doc.CaseFileId;
        e.RelatedDocumentId = doc.RelatedDocumentId == doc.Id ? null : doc.RelatedDocumentId;
        e.PageCount = doc.PageCount;
        e.Notes = doc.Notes;
        e.UpdatedAt = clock.Now;
        Normalize(e);
        await db.SaveChangesAsync();
        await audit.LogAsync("Променен документ", "Document", e.Id, e.RegIndex);
        return e;
    }

    public async Task<Document?> GetAsync(int id)
    {
        await Background.Switch();
        await using var db = dbFactory.Create();
        var doc = await db.Documents.AsNoTracking()
            .Include(d => d.Contact).Include(d => d.CaseFile).Include(d => d.RelatedDocument)
            .Include(d => d.Receipts).Include(d => d.Tasks)
            .AsSplitQuery()
            .FirstOrDefaultAsync(d => d.Id == id);
        if (doc is not null)
            doc.Attachments = await db.Attachments.AsNoTracking().Where(a => a.DocumentId == id).OrderBy(a => a.Id).Select(AttachmentService.WithoutText).ToListAsync();
        return doc;
    }

    public async Task<List<ArchiveGroup>> ArchiveGroupsAsync()
    {
        await Background.Switch();
        await using var db = dbFactory.Create();
        var groups = await db.Documents.Where(d => d.IsArchived).GroupBy(d => new { d.Year, d.Direction, d.CaseFileId })
            .Select(g => new { g.Key.Year, g.Key.Direction, g.Key.CaseFileId, Count = g.Count() }).ToListAsync();
        var files = await db.CaseFiles.AsNoTracking().ToDictionaryAsync(c => c.Id);
        return groups.ConvertAll(g =>
        {
            var file = g.CaseFileId is { } id ? files.GetValueOrDefault(id) : null;
            return new ArchiveGroup(g.Year, g.Direction, g.CaseFileId, file?.Index, file?.Title, g.Count);
        });
    }

    public async Task<List<Document>> SearchAsync(DocumentFilter f)
    {
        await Background.Switch();
        await using var db = dbFactory.Create();
        var q = db.Documents.AsNoTracking().Include(d => d.CaseFile).AsQueryable();
        if (f.Direction is { } dir) q = q.Where(d => d.Direction == dir);
        if (f.Archived is { } arch) q = q.Where(d => d.IsArchived == arch);
        if (f.Status is { } st) q = q.Where(d => d.Status == st);
        if (f.OpenOnly) q = q.Where(d => d.Status != DocumentStatus.Completed);
        if (f.CaseFileId is { } cf) q = q.Where(d => d.CaseFileId == cf);
        if (f.ContactId is { } c) q = q.Where(d => d.ContactId == c);
        if (f.Year is { } y) q = q.Where(d => d.Year == y);
        if (f.From is { } from) q = q.Where(d => d.RegDate >= from.Date);
        if (f.To is { } to) q = q.Where(d => d.RegDate < to.Date.AddDays(1));
        if (f.OverdueOnly)
        {
            var today = clock.Today;
            q = q.Where(d => d.DueDate != null && d.DueDate < today && d.Status != DocumentStatus.Completed && !d.IsArchived);
        }
        foreach (var term in SearchNormalizer.Terms(f.Text))
            q = f.SearchContent
                ? q.Where(d => d.SearchText.Contains(term) || db.Attachments.Any(a => a.DocumentId == d.Id && a.ContentText != null && a.ContentText.Contains(term)))
                : q.Where(d => d.SearchText.Contains(term));
        var page = q.OrderByDescending(d => d.Year).ThenByDescending(d => d.Direction).ThenByDescending(d => d.Number)
            .Take(f.Take);
        if (!f.IncludeFiles) return await page.ToListAsync();
        var rows = await page.Select(d => new
            {
                Document = d,
                // Без извлечения текст: до 300 000 знака на файл, които списъкът не показва.
                Files = d.Attachments.AsQueryable().OrderBy(a => a.Id).Select(AttachmentService.WithoutText).ToList()
            }).ToListAsync();
        foreach (var r in rows) r.Document.Attachments = r.Files;
        return rows.ConvertAll(r => r.Document);
    }

    public async Task SetStatusAsync(int id, DocumentStatus status)
    {
        RequireEdit();
        await using var db = dbFactory.Create();
        var e = await db.Documents.FirstAsync(d => d.Id == id);
        EnsureNotArchived(e);
        e.Status = status;
        e.UpdatedAt = clock.Now;
        await db.SaveChangesAsync();
        await audit.LogAsync($"Статус: {status.Text()}", "Document", id, e.RegIndex);
    }

    /// <summary>Архивираният документ е само за четене. За поправка се връща от архива (с отбелязване в дневника).</summary>
    public static void EnsureNotArchived(Document d)
    {
        if (d.IsArchived)
            throw new ValidationException($"Документ {d.RegIndex} е в архива и не може да се променя. " +
                                          "Ако е нужна поправка, върнете го от архива („Върни от архива“), променете го и го архивирайте отново.");
    }

    /// <summary>Премества документ в електронния архив или го връща от него.</summary>
    public async Task SetArchivedAsync(int id, bool archived)
    {
        RequireEdit();
        await using var db = dbFactory.Create();
        var e = await db.Documents.FirstAsync(d => d.Id == id);
        e.IsArchived = archived;
        e.ArchivedAt = archived ? clock.Now : null;
        if (archived) e.Status = DocumentStatus.Completed;
        e.UpdatedAt = clock.Now;
        await db.SaveChangesAsync();
        await audit.LogAsync(archived ? "Архивиран документ" : "Върнат от архива", "Document", id, e.RegIndex);
    }

    /// <summary>Архивира всички приключени документи до посочената година включително.</summary>
    public async Task<int> ArchiveCompletedAsync(int upToYear)
    {
        RequireEdit();
        await using var db = dbFactory.Create();
        var now = clock.Now;
        var docs = await db.Documents.Where(d => !d.IsArchived && d.Status == DocumentStatus.Completed && d.Year <= upToYear).ToListAsync();
        foreach (var d in docs)
        {
            d.IsArchived = true;
            d.ArchivedAt = now;
        }
        await db.SaveChangesAsync();
        if (docs.Count > 0) await audit.LogAsync("Групово архивиране", "Document", null, $"{docs.Count} документа до {upToYear} г.");
        return docs.Count;
    }

    public async Task<List<int>> GetYearsAsync()
    {
        await Background.Switch();
        await using var db = dbFactory.Create();
        var years = await db.Documents.Select(d => d.Year).Distinct().ToListAsync();
        if (!years.Contains(clock.Today.Year)) years.Add(clock.Today.Year);
        return years.OrderByDescending(y => y).ToList();
    }

    private static void Validate(Document d)
    {
        if (string.IsNullOrWhiteSpace(d.Subject)) throw new ValidationException("Въведете относно (описание на документа).");
        if (string.IsNullOrWhiteSpace(d.Correspondent))
            throw new ValidationException(d.Direction == DocumentDirection.Incoming ? "Въведете подател." : "Въведете получател.");
        if (d.PageCount < 0) throw new ValidationException("Броят листове не може да е отрицателен.");
    }

    private static void Normalize(Document d)
    {
        d.Subject = d.Subject.Trim();
        d.Correspondent = d.Correspondent.Trim();
        d.SearchText = SearchNormalizer.Normalize(d.RegIndex, d.Subject, d.Correspondent, d.DocumentType, d.ExternalNumber, d.Notes);
    }

    private static void ClearNavigations(Document d)
    {
        d.Contact = null;
        d.CaseFile = null;
        d.RelatedDocument = null;
        d.Attachments = [];
        d.Receipts = [];
        d.Tasks = [];
    }

    private void RequireEdit()
    {
        if (!currentUser.CanEdit) throw new AccessDeniedException("Нямате права за промяна на документи.");
    }
}

/// <summary>Съхранение на прикачените файлове в хранилището на приложението с проверка на целостта (SHA-256).</summary>
public class AttachmentService(IDbFactory dbFactory, IAppPaths paths, ICurrentUser currentUser, AuditService audit, IClock clock, ITextExtractor extractor)
{
    /// <summary>
    /// Данните за файла без извлечения текст (до 300 000 знака), който никой списък не показва.
    /// </summary>
    internal static readonly System.Linq.Expressions.Expression<Func<Attachment, Attachment>> WithoutText = a => new Attachment
    {
        Id = a.Id, DocumentId = a.DocumentId, FileName = a.FileName, StoredPath = a.StoredPath, Sha256 = a.Sha256, Size = a.Size, AddedAt = a.AddedAt
    };

    /// <summary>Най-много толкова символа текст от един файл се пазят за търсене.</summary>
    public const int MaxContentChars = 300_000;

    /// <summary>Текстът на файла, подготвен за търсене; "" – ако няма текст или не може да се прочете.</summary>
    public string ContentFor(string file, bool ocr = true, CancellationToken ct = default)
    {
        try
        {
            var text = extractor.Extract(file, ocr, ct);
            if (string.IsNullOrWhiteSpace(text)) return "";
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            if (text.Length > MaxContentChars) text = text[..MaxContentChars];
            return text.ToLowerInvariant();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
        {
            return "";
        }
    }

    /// <summary>Дали разпознаването на текст (OCR) работи на този компютър.</summary>
    public bool CanOcr => extractor.CanOcr;

    /// <summary>Файлове, които още чакат обработка за търсене (вкл. разпознаване на текст).</summary>
    public async Task<int> PendingCountAsync()
    {
        await using var db = dbFactory.Create();
        return await db.Attachments.CountAsync(a => a.ContentText == null);
    }

    /// <summary>
    /// След включване на OCR: снимките и PDF файловете, в които досега не е намерен текст, се обработват отново.
    /// Връща броя им.
    /// </summary>
    public async Task<int> QueueForOcrAsync()
    {
        if (!extractor.CanOcr) return 0;
        await using var db = dbFactory.Create();
        var empty = await db.Attachments.Where(a => a.ContentText == "").ToListAsync();
        var queued = 0;
        foreach (var a in empty.Where(a => extractor.IsOcrCandidate(a.FileName)))
        {
            a.ContentText = null;
            queued++;
        }
        await db.SaveChangesAsync();
        return queued;
    }

    /// <summary>Обработва прикачените файлове без извлечен текст (по-стари файлове и чакащи разпознаване). Връща броя обработени;
    /// при прекъсване недовършеният файл остава чакащ.</summary>
    public async Task<int> IndexPendingAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        while (!ct.IsCancellationRequested)
        {
            await using var db = dbFactory.Create();
            var batch = await db.Attachments.AsNoTracking().Where(a => a.ContentText == null).OrderBy(a => a.Id).Take(20).ToListAsync(CancellationToken.None);
            if (batch.Count == 0) break;
            foreach (var a in batch)
            {
                var path = GetFullPath(a);
                string text;
                try
                {
                    text = File.Exists(path) ? await Task.Run(() => ContentFor(path, ct: ct), ct) : "";
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    return done;
                }
                // Файл по файл: ако междувременно някой е премахнат, останалите не губят разпознатия си текст.
                await db.Attachments.Where(x => x.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ContentText, text), CancellationToken.None);
                done++;
                progress?.Report(done);
            }
        }
        return done;
    }

    public async Task<Attachment> AddAsync(int documentId, string sourceFile)
    {
        if (!currentUser.CanEdit) throw new AccessDeniedException("Нямате права за прикачване на файлове.");
        if (!File.Exists(sourceFile)) throw new ValidationException("Файлът не съществува: " + sourceFile);
        await Background.Switch(); // копирането и контролната сума на голям файл

        await using var db = dbFactory.Create();
        var doc = await db.Documents.AsNoTracking().FirstAsync(d => d.Id == documentId);
        DocumentService.EnsureNotArchived(doc);
        var folder = Path.Combine(doc.Year.ToString(), doc.Direction == DocumentDirection.Incoming ? "VH" : "IZH", doc.Number.ToString("D4"));
        Directory.CreateDirectory(Path.Combine(paths.AttachmentsDir, folder));

        var fileName = Path.GetFileName(sourceFile);
        var stored = Path.Combine(folder, $"{Guid.NewGuid():N}{Path.GetExtension(fileName)}");
        var target = Path.Combine(paths.AttachmentsDir, stored);
        SafeStorage.EnsureSpace(paths.AttachmentsDir, new FileInfo(sourceFile).Length, "прикачения файл");
        var partial = target + ".partial";
        string sha;
        try
        {
            await using (var src = File.OpenRead(sourceFile))
            await using (var dst = File.Create(partial))
                await src.CopyToAsync(dst);
            sha = await Hashing.Sha256FileAsync(partial);
            if (sha != await Hashing.Sha256FileAsync(sourceFile))
                throw new IOException("Копието на файла не съвпада с оригинала. Опитайте отново.");
            SafeStorage.Commit(partial, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }

        var att = new Attachment
        {
            DocumentId = documentId,
            FileName = fileName,
            StoredPath = stored.Replace('\\', '/'),
            Sha256 = sha,
            Size = new FileInfo(target).Length,
            AddedAt = clock.Now,
            ContentText = await Task.Run(() => ContentFor(target, ocr: false))
        };
        // Снимка или сканиран PDF: разпознаването (секунди на страница) става във фонов режим – файлът остава „чакащ“.
        if (att.ContentText is "" && extractor.CanOcr && extractor.IsOcrCandidate(fileName)) att.ContentText = null;
        db.Attachments.Add(att);
        try
        {
            await db.SaveChangesAsync();
        }
        catch
        {
            File.Delete(target); // без запис в базата файлът би останал в архива, без да се вижда никъде
            throw;
        }
        await audit.LogAsync("Прикачен файл", "Document", documentId, $"{doc.RegIndex}: {fileName}");
        return att;
    }

    public string GetFullPath(Attachment a) =>
        Path.Combine(paths.AttachmentsDir, a.StoredPath.Replace('/', Path.DirectorySeparatorChar));

    public async Task RemoveAsync(int attachmentId)
    {
        if (!currentUser.CanEdit) throw new AccessDeniedException("Нямате права за премахване на файлове.");
        await using var db = dbFactory.Create();
        var a = await db.Attachments.Include(x => x.Document).FirstAsync(x => x.Id == attachmentId);
        if (a.Document is { } owner) DocumentService.EnsureNotArchived(owner);
        db.Attachments.Remove(a);
        await db.SaveChangesAsync();
        await audit.LogAsync("Премахнат файл", "Document", a.DocumentId, a.FileName);
        try
        {
            File.Delete(GetFullPath(a));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Отворен е в друга програма: записът вече е премахнат, а файлът остава само в папката.
            System.Diagnostics.Trace.TraceWarning($"Файлът {a.StoredPath} не е изтрит: {ex.Message}");
        }
    }

    /// <summary>Проверява дали файлът съществува и не е променян след прикачването.</summary>
    public async Task<bool> VerifyAsync(Attachment a)
    {
        var path = GetFullPath(a);
        return File.Exists(path) && await Hashing.Sha256FileAsync(path) == a.Sha256;
    }

    /// <summary>Проверява всички файлове в хранилището. Връща списък на липсващите или променените.</summary>
    public async Task<(int Total, List<Attachment> Damaged)> VerifyAllAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await Background.Switch();
        await using var db = dbFactory.Create();
        var all = await db.Attachments.AsNoTracking().OrderBy(a => a.Id).Select(WithoutText).ToListAsync(ct);
        var damaged = new List<Attachment>();
        for (var i = 0; i < all.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await VerifyAsync(all[i]))
            {
                var id = all[i].DocumentId;
                all[i].Document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
                damaged.Add(all[i]);
            }
            progress?.Report((i + 1.0) / all.Count);
        }
        return (all.Count, damaged);
    }
}
