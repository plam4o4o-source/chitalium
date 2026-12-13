using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Reports;
using Chitalium.Services;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Tests;

/// <summary>
/// Разпознаване на текст с истинския Tesseract и модела за български. На Windows (CI) библиотеките идват с пакета;
/// на Linux тестовете минават само ако системният Tesseract е свързан в папката x64 (иначе се пропускат).
/// </summary>
public class OcrTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocr-bg.jpg");

    private static bool Available()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("CHITALIUM_OCR_REQUIRED") == "1") Assert.True(SharedOcr.Instance.IsAvailable, SharedOcr.Instance.Problem); // в CI трябва да работи
        return SharedOcr.Instance.IsAvailable;
    }

    [Fact]
    public void Image_IsRecognized()
    {
        if (!Available()) return;
        var text = new TextExtractor(SharedOcr.Instance).Extract(Fixture)!;
        Assert.Contains("ЧИТАЛИЩЕ", text);
        Assert.Contains("празничния концерт", text);
        Assert.Contains("Мария Петрова", text);
    }

    [Fact]
    public async Task ScannedPdf_IsIndexedInBackground_AndFound()
    {
        if (!Available()) return;
        using var env = new TestEnvironment();
        var pdf = Path.Combine(env.Root, "in", "сканиран.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
        ScanPdf.ImagesToPdf([Fixture], pdf);

        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Писмо от кмета"));
        var files = env.Get<AttachmentService>();
        var att = await files.AddAsync(doc.Id, pdf);
        Assert.Null(att.ContentText); // разпознаването чака фоновата обработка
        Assert.Equal(1, await files.PendingCountAsync());

        Assert.Equal(1, await files.IndexPendingAsync());
        var found = await env.Get<DocumentService>().SearchAsync(new DocumentFilter { Text = "празничния концерт" });
        Assert.Contains(found, d => d.Id == doc.Id);
    }

    [Fact]
    public async Task QueueForOcr_RequeuesOnlyEmptyImagesAndPdfs()
    {
        if (!Available()) return;
        using var env = new TestEnvironment();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var files = env.Get<AttachmentService>();
        var txt = await files.AddAsync(doc.Id, env.CreateFile("бележка.txt", "текст"));
        var jpg = await files.AddAsync(doc.Id, env.CreateFile("снимка.jpg", "не е снимка"));
        var docx = await files.AddAsync(doc.Id, env.CreateFile("празен.docx", ""));
        await files.IndexPendingAsync();

        Assert.Equal(1, await files.QueueForOcrAsync()); // само снимката; .docx без текст не е за OCR
        await using var db = env.Get<IDbFactory>().Create();
        Assert.Null((await db.Attachments.FirstAsync(a => a.Id == jpg.Id)).ContentText);
        Assert.NotNull((await db.Attachments.FirstAsync(a => a.Id == txt.Id)).ContentText);
        Assert.NotNull((await db.Attachments.FirstAsync(a => a.Id == docx.Id)).ContentText);
    }
}
