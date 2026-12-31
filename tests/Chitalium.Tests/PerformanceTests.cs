using System.Data.Common;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Reports;
using Chitalium.Services;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chitalium.Tests;

/// <summary>Регресии на скоростта, измерени с брой заявки и заредени данни, а не с време – времето зависи от машината.</summary>
public class PerformanceTests
{
    /// <summary>Брои заявките и помни в коя нишка се отваря базата.</summary>
    private sealed class CountingFactory(IDbFactory inner) : DbCommandInterceptor, IDbFactory
    {
        public int Queries;
        public readonly List<int> Threads = [];
        public string DatabaseFile => inner.DatabaseFile;
        public string ConnectionString => inner.ConnectionString;

        public ChitaliumDbContext Create()
        {
            lock (Threads) Threads.Add(Environment.CurrentManagedThreadId);
            return new(new DbContextOptionsBuilder<ChitaliumDbContext>().UseSqlite(ConnectionString).AddInterceptors(this).Options);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Queries);
            return new(result);
        }
    }

    private static T With<T>(TestEnvironment env, IDbFactory factory) =>
        (T)Activator.CreateInstance(typeof(T), typeof(T).GetConstructors().Single().GetParameters()
            .Select(p => p.ParameterType == typeof(IDbFactory) ? factory : env.Services.GetService(p.ParameterType)).ToArray())!;

    [Fact]
    public async Task CashYear_GivesTheSameNumbersAsTheMonths_WithFewQueries()
    {
        using var env = new TestEnvironment();
        var cash = env.Get<CashService>();
        var rnd = new Random(5);
        foreach (var acc in new[] { CashAccount.Cash, CashAccount.Bank })
        {
            await cash.SetOpeningBalanceAsync(acc, 50_123.45m);
            for (var i = 0; i < 60; i++)
                await cash.SaveAsync(new CashEntry
                {
                    Account = acc, Date = new DateTime(2025, 6, 1).AddDays(rnd.Next(0, 480)), Amount = rnd.Next(1, 90_000) / 100m, Description = "Запис " + i,
                    Direction = i % 3 == 0 ? CashDirection.Expense : CashDirection.Income, Category = i % 3 == 0 ? "Материали и консумативи" : "Наеми"
                });
        }
        await cash.CloseMonthAsync(CashAccount.Cash, 2026, 2);

        var counting = new CountingFactory(env.Get<IDbFactory>());
        var year = await With<CashService>(env, counting).YearAsync(2026);
        Assert.InRange(counting.Queries, 1, 12); // беше 96

        foreach (var (account, months) in new[] { (CashAccount.Cash, year.Cash), (CashAccount.Bank, year.Bank) })
            for (var m = 1; m <= 12; m++)
            {
                var one = await cash.MonthAsync(account, 2026, m);
                var y = months[m - 1];
                Assert.Equal((one.Opening, one.Income, one.Expense, one.Closing, one.IsLocked), (y.Opening, y.Income, y.Expense, y.Closing, y.IsLocked));
                Assert.Equal(one.Entries.Select(e => (e.Id, e.Balance)), y.Entries.Select(e => (e.Id, e.Balance)));
            }
        Assert.True(year.Cash[1].IsLocked);
        Assert.False(year.Cash[2].IsLocked);
    }

    [Fact]
    public async Task DocumentLists_DoNotLoadTheExtractedText()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        var d = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        await using (var db = env.Get<IDbFactory>().Create())
        {
            foreach (var n in new[] { "б.pdf", "а.pdf" })
                db.Attachments.Add(new Attachment { DocumentId = d.Id, FileName = n, StoredPath = n, Sha256 = "x", Size = 5, AddedAt = env.Clock.Now, ContentText = "думаредка" });
            await db.SaveChangesAsync();
        }

        var found = Assert.Single(await docs.SearchAsync(new DocumentFilter { Text = "думаредка" })); // търсенето в съдържанието остава
        Assert.Equal(["б.pdf", "а.pdf"], found.Attachments.Select(a => a.FileName)); // редът на добавяне също
        Assert.All(found.Attachments, a => Assert.Null(a.ContentText));
        var opened = (await docs.GetAsync(d.Id))!;
        Assert.Equal(2, opened.Attachments.Count);
        Assert.All(opened.Attachments, a => Assert.Null(a.ContentText));

        // Записът на отворения документ не бива да изтрие извлечения текст.
        opened.Subject = "Покана за събрание";
        await docs.UpdateAsync(opened);
        Assert.Single(await docs.SearchAsync(new DocumentFilter { Text = "думаредка" }));
    }

    [Fact]
    public async Task ArchiveGroups_CountEveryArchivedDocument()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        for (var i = 0; i < 5; i++)
        {
            var d = await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Документ " + i));
            if (i > 0) await docs.SetArchivedAsync(d.Id, true);
        }
        var groups = await docs.ArchiveGroupsAsync();
        Assert.Equal(4, groups.Sum(g => g.Count));
        Assert.Equal((env.Clock.Today.Year, DocumentDirection.Incoming, 4), groups.Select(g => (g.Year, g.Direction, g.Count)).Single());
    }

    /// <summary>„Асинхронните“ методи на SQLite работят в извикващата нишка – без превключването прозорецът замръзва.</summary>
    [Fact]
    public async Task HeavyReads_LeaveTheUiThread()
    {
        using var env = new TestEnvironment();
        var counting = new CountingFactory(env.Get<IDbFactory>());
        Func<Task>[] reads =
        [
            () => With<DocumentService>(env, counting).SearchAsync(new DocumentFilter()), () => With<DocumentService>(env, counting).GetAsync(1),
            () => With<CashService>(env, counting).YearAsync(2026), () => With<ReportService>(env, counting).BuildAsync(ReportKind.Members, new(2026, 1, 1), new(2026, 12, 31)),
            () => With<DashboardService>(env, counting).GetStatsAsync(), () => With<DashboardService>(env, counting).SearchAsync("покана"),
            () => With<InventoryService>(env, counting).SearchAsync(), () => With<MemberService>(env, counting).SearchAsync(null, MemberFilter.Active, 2026)
        ];
        var ui = 0;
        var done = new List<Task>();
        var thread = new Thread(() =>
        {
            ui = Environment.CurrentManagedThreadId;
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            foreach (var r in reads) done.Add(r());
        });
        thread.Start();
        thread.Join();
        await Task.WhenAll(done);
        Assert.NotEmpty(counting.Threads);
        Assert.DoesNotContain(ui, counting.Threads);
    }

    [Fact]
    public void Excel_KeepsBordersHeaderAndMoney()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xlsx");
        try
        {
            ReportService.ExportXlsx(new ReportTable
            {
                Title = "Заглавие", Subtitle = "Период", Organization = "Читалище", GeneratedAt = new DateTime(2026, 1, 1),
                Columns = ["№", "Име", "Сума"], Rows = { new[] { "1", "Проба", "1 234,56" }, new[] { "2", "", "0,50" } }
            }, file);
            using var wb = new XLWorkbook(file);
            var ws = wb.Worksheet(1);
            Assert.Equal(1234.56m, ws.Cell(6, 3).GetValue<decimal>());
            Assert.Equal("#,##0.00", ws.Cell(6, 3).Style.NumberFormat.Format);
            Assert.True(ws.Cell(5, 1).Style.Font.Bold);
            Assert.False(ws.Cell(6, 1).Style.Font.Bold);
            foreach (var c in new[] { ws.Cell(5, 1), ws.Cell(6, 2), ws.Cell(7, 2), ws.Cell(7, 3) }) // празната клетка също е с рамка
            {
                Assert.Equal(XLBorderStyleValues.Thin, c.Style.Border.TopBorder);
                Assert.Equal(XLBorderStyleValues.Thin, c.Style.Border.RightBorder);
                Assert.Equal(XLAlignmentVerticalValues.Top, c.Style.Alignment.Vertical);
            }
            Assert.Equal(XLBorderStyleValues.None, ws.Cell(9, 1).Style.Border.TopBorder);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Разпознаване, което спира насред документа, както при изход от програмата.</summary>
    private sealed class StoppingOcr(CancellationTokenSource stop, bool disposed) : IOcrEngine
    {
        public int Calls;
        public bool IsAvailable => true;
        public string? Problem => null;

        public string Recognize(byte[] image, CancellationToken ct = default)
        {
            if (++Calls < 2) return "първа страница";
            stop.Cancel();
            ObjectDisposedException.ThrowIf(disposed, this);
            ct.ThrowIfCancellationRequested();
            return "";
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedOcr_LeavesTheFileWaiting_NotHalfIndexed(bool disposed)
    {
        using var env = new TestEnvironment();
        var image = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocr-bg.jpg");
        var pdf = Path.Combine(env.Root, "сканиран.pdf");
        ScanPdf.ImagesToPdf([image, image], pdf);
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        using var stop = new CancellationTokenSource();
        var files = new AttachmentService(env.Get<IDbFactory>(), env.Paths, env.CurrentUser, env.Get<AuditService>(), env.Clock, new TextExtractor(new StoppingOcr(stop, disposed)));
        await files.AddAsync(doc.Id, pdf);

        Assert.Equal(0, await files.IndexPendingAsync(ct: stop.Token));
        Assert.Equal(1, await files.PendingCountAsync()); // преди: записваше се само първата страница и файлът не се обработваше повече
    }

    /// <summary>
    /// Въпросът „работи ли OCR“ идва от прозореца и не бива да чака края на разпознаването. Ключалката на разпознаването се държи
    /// направо от теста: така резултатът не зависи от скоростта на компютъра и от това дали OCR библиотеките са налични.
    /// </summary>
    [Fact]
    public void OcrAvailability_DoesNotWaitForRecognition()
    {
        using var ocr = new TesseractOcr(NullLogger<TesseractOcr>.Instance, Path.Combine(AppContext.BaseDirectory, "няма-такава-папка"));
        var gate = (Lock)typeof(TesseractOcr).GetField("_gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(ocr)!;
        var answered = false;
        var window = new Thread(() =>
        {
            _ = ocr.IsAvailable;
            _ = ocr.Problem;
            answered = true;
        }) { IsBackground = true };
        lock (gate)
        {
            window.Start();
            Assert.True(window.Join(TimeSpan.FromSeconds(20)), "Отговорът чака края на разпознаването.");
        }
        Assert.True(answered);
        Assert.False(ocr.IsAvailable);
        Assert.Contains("tessdata", ocr.Problem);
    }
}
