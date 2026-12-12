using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Reports;
using Chitalium.Services;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Tests;

public class ContentSearchTests : IDisposable
{
    private readonly TestEnvironment _env = new();
    public void Dispose() => _env.Dispose();

    private string Input(string name)
    {
        var file = Path.Combine(_env.Root, "input", name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return file;
    }

    private string Docx(string name, string text)
    {
        var file = Input(name);
        using var doc = WordprocessingDocument.Create(file, WordprocessingDocumentType.Document);
        doc.AddMainDocumentPart().Document = new W.Document(new W.Body(new W.Paragraph(new W.Run(new W.Text(text)))));
        return file;
    }

    private async Task<Document> Doc(string subject) =>
        await _env.Get<DocumentService>().RegisterAsync(new Document { Direction = DocumentDirection.Incoming, Subject = subject, Correspondent = "Община" });

    [Fact]
    public async Task Search_FindsDocumentsByAttachmentContent_WordExcelPdfEmailText()
    {
        var files = _env.Get<AttachmentService>();
        var d1 = await Doc("Писмо");
        await files.AddAsync(d1.Id, Docx("писмо.docx", "Покана за участие в Международния фолклорен фестивал Пловдив"));
        var d2 = await Doc("Таблица");
        var xlsx = Input("бюджет.xlsx");
        using (var wb = new XLWorkbook())
        {
            wb.AddWorksheet("Лист1").Cell("B3").Value = "Субсидия за самодейци";
            wb.SaveAs(xlsx);
        }
        await files.AddAsync(d2.Id, xlsx);
        var d3 = await Doc("Сканирано");
        var pdf = Input("blank.pdf");
        using (var p = new PdfSharp.Pdf.PdfDocument())
        {
            p.AddPage();
            p.Save(pdf);
        }
        var stamped = Input("stamped.pdf");
        _env.Get<DocumentStamper>().Stamp(pdf, "ВХ-0077/12.12.2026 г.", DocumentDirection.Incoming, stamped);
        await files.AddAsync(d3.Id, stamped);
        var d4 = await Doc("Имейл");
        var eml = Input("mail.eml");
        await File.WriteAllTextAsync(eml, "From: Kmet <kmet@example.com>\r\nTo: chitalishte@example.com\r\nSubject: =?utf-8?B?" +
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("Годишна програма")) + "?=\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n\r\nМоля, изпратете предложенията до 10 ноември.\r\n");
        await files.AddAsync(d4.Id, eml);

        var docs = _env.Get<DocumentService>();
        async Task<int[]> Find(string text) => (await docs.SearchAsync(new DocumentFilter { Text = text })).Select(d => d.Id).ToArray();
        Assert.Equal([d1.Id], await Find("фолклорен ФЕСТИВАЛ"));
        Assert.Equal([d2.Id], await Find("самодейци"));
        Assert.Equal([d3.Id], await Find("0077"));
        Assert.Equal([d4.Id], await Find("предложенията"));
        Assert.Equal([d4.Id], await Find("годишна програма"));
        Assert.Empty(await docs.SearchAsync(new DocumentFilter { Text = "фестивал", SearchContent = false }));

        // Глобалното търсене също намира документа по съдържанието на файла.
        Assert.Contains(await _env.Get<DashboardService>().SearchAsync("фолклорен"), h => h.RefId == d1.Id);
    }

    [Fact]
    public async Task IndexPending_ProcessesOlderAttachments_AndUnsupportedGetEmptyText()
    {
        var files = _env.Get<AttachmentService>();
        var d = await Doc("Стар документ");
        var a = await files.AddAsync(d.Id, Docx("стар.docx", "Договор за дарение на носии"));
        var img = Input("снимка.jpg");
        await File.WriteAllBytesAsync(img, [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var b = await files.AddAsync(d.Id, img);

        // Като прикачени преди 1.6 – без текст.
        await using (var db = _env.Get<IDbFactory>().Create())
        {
            await db.Attachments.ExecuteUpdateAsync(s => s.SetProperty(x => x.ContentText, (string?)null));
        }
        Assert.Empty(await _env.Get<DocumentService>().SearchAsync(new DocumentFilter { Text = "носии" }));

        Assert.Equal(2, await files.IndexPendingAsync());
        Assert.Equal(0, await files.IndexPendingAsync());
        Assert.Single(await _env.Get<DocumentService>().SearchAsync(new DocumentFilter { Text = "носии" }));
        await using var db2 = _env.Get<IDbFactory>().Create();
        Assert.Equal("", (await db2.Attachments.FirstAsync(x => x.Id == b.Id)).ContentText);
        Assert.Contains("договор за дарение", (await db2.Attachments.FirstAsync(x => x.Id == a.Id)).ContentText);
    }

    [Fact]
    public void CorruptFile_GivesEmptyText_DoesNotThrow()
    {
        var bad = Input("повреден.docx");
        File.WriteAllText(bad, "не е zip");
        Assert.Equal("", _env.Get<AttachmentService>().ContentFor(bad));
    }
}
