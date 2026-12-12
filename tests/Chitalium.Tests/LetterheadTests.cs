using Chitalium.Core;
using Chitalium.Reports;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Chitalium.Tests;

public class LetterheadTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    private static string AllText(string docx)
    {
        using var doc = WordprocessingDocument.Open(docx, false);
        return string.Join("\n", WordPlaceholders.Roots(doc).SelectMany(r => r.Descendants<Paragraph>()).Select(WordPlaceholders.TextOf));
    }

    /// <summary>Бланка с лого в горния колонтитул и полета, като че ли е направена в Word (полето е разделено на части).</summary>
    private string MakeLetterhead(bool withContentField = true, bool withNumberField = true)
    {
        var file = Path.Combine(_env.Root, "input", "blanka.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var doc = WordprocessingDocument.Create(file, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var header = main.AddNewPart<HeaderPart>();
        header.Header = new Header(new Paragraph(new Run(new Text("НЧ „ТЕСТ“ – ГОРЕН КОЛОНТИТУЛ"))));
        var body = new Body();
        if (withNumberField)
            body.Append(new Paragraph(new Run(new Text("Изх. № ")), new Run(new Text("{НО")), new Run(new Text("МЕР}"))));
        body.Append(new Paragraph(new Run(new Text("Дата: {ДАТА}"))));
        if (withContentField) body.Append(new Paragraph(new Run(new Text("{СЪДЪРЖАНИЕ}"))));
        body.Append(new Paragraph(new Run(new Text("Край на бланката"))));
        body.Append(new SectionProperties(new HeaderReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(header) }));
        main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(body);
        main.Document.Save();
        return file;
    }

    private Task<string> GenerateLetterAsync(string? regIndex) =>
        _env.Get<DocumentGenerator>().GenerateAsync(DocumentGenerator.Templates.First(t => t.Id == "letter"), new Dictionary<string, string>
        {
            ["recipient"] = "Кмета на община Яворец",
            ["subject"] = "Покана",
            ["text"] = "Каним Ви на празника."
        }, regIndex);

    [Fact]
    public async Task Generate_WithLetterhead_KeepsHeader_FillsFields_InsertsContentAtPlaceholder()
    {
        await _env.Get<LetterheadService>().ImportAsync(MakeLetterhead());
        var file = await GenerateLetterAsync("ИЗХ-0007/12.12.2026 г.");

        var text = AllText(file);
        Assert.Contains("ГОРЕН КОЛОНТИТУЛ", text);
        Assert.Contains("Изх. № 0007/12.12.2026 г.", text);
        Assert.Contains("Дата: 12.12.2026 г.", text);
        Assert.DoesNotContain("{", text);
        Assert.Single(text.Split('\n'), l => l.Contains("0007/12.12.2026")); // номерът не се дублира
        var lines = text.Split('\n').ToList();
        Assert.True(lines.FindIndex(l => l.Contains("Кмета на община")) < lines.FindIndex(l => l == "Край на бланката"));
    }

    [Fact]
    public async Task Generate_LetterheadWithoutFields_AppendsContent_AndAddsNumberLine()
    {
        await _env.Get<LetterheadService>().ImportAsync(MakeLetterhead(withContentField: false, withNumberField: false));
        var text = AllText(await GenerateLetterAsync("ИЗХ-0003/12.12.2026 г."));
        Assert.Contains("Изх. № 0003/12.12.2026 г.", text);
        Assert.Contains("Каним Ви на празника.", text);
    }

    [Fact]
    public async Task Generate_WithoutLetterhead_UsesBuiltInHeader()
    {
        Assert.False(_env.Get<LetterheadService>().Exists);
        var text = AllText(await GenerateLetterAsync(null));
        Assert.Contains("Изх. № …………", text);
    }

    [Fact]
    public async Task Letterhead_CreateFromOrganization_ThenRemove()
    {
        var lh = _env.Get<LetterheadService>();
        await lh.CreateFromOrganizationAsync();
        Assert.True(lh.Exists);
        var text = AllText(lh.FilePath);
        Assert.Contains(WordPlaceholders.Number, text);
        Assert.Contains(WordPlaceholders.Content, text);

        var generated = AllText(await GenerateLetterAsync("ИЗХ-0001/12.12.2026 г."));
        Assert.Contains("Изх. № 0001/12.12.2026 г.", generated);

        await lh.RemoveAsync();
        Assert.False(lh.Exists);
    }

    [Fact]
    public async Task Letterhead_RejectsOldDocAndGarbage_AndRequiresAdmin()
    {
        var lh = _env.Get<LetterheadService>();
        await Assert.ThrowsAsync<ValidationException>(() => lh.ImportAsync(_env.CreateFile("old.doc", "x")));
        await Assert.ThrowsAsync<ValidationException>(() => lh.ImportAsync(_env.CreateFile("fake.docx", "не е zip")));
        Assert.False(lh.Exists);

        _env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => lh.ImportAsync(MakeLetterhead()));
    }

    // ------------------------------------------------------------ Вписване на номер

    [Fact]
    public void StampWord_ReplacesSplitPlaceholders_InBodyAndHeader_OriginalUnchanged()
    {
        var src = MakeLetterhead();
        var before = File.ReadAllBytes(src);
        var target = Path.Combine(_env.Root, "out", "stamped.docx");
        var r = _env.Get<DocumentStamper>().Stamp(src, "ИЗХ-0012/12.12.2026 г.", DocumentDirection.Outgoing, target);

        Assert.True(r.UsedPlaceholder);
        var text = AllText(target);
        Assert.Contains("Изх. № 0012/12.12.2026 г.", text);
        Assert.Contains("Дата: 12.12.2026 г.", text);
        Assert.Equal(before, File.ReadAllBytes(src));
    }

    [Fact]
    public void StampWord_WithoutPlaceholders_AddsNumberAtTop()
    {
        var src = MakeLetterhead(withNumberField: false);
        // Без {ДАТА} също – махаме всички полета.
        using (var doc = WordprocessingDocument.Open(src, true))
        {
            foreach (var t in doc.MainDocumentPart!.Document!.Descendants<Text>()) t.Text = t.Text.Replace("{ДАТА}", "").Replace("{СЪДЪРЖАНИЕ}", "Текст");
            doc.MainDocumentPart.Document.Save();
        }
        var target = Path.Combine(_env.Root, "out", "stamped2.docx");
        var r = _env.Get<DocumentStamper>().Stamp(src, "ВХ-0005/12.12.2026 г.", DocumentDirection.Incoming, target);

        Assert.False(r.UsedPlaceholder);
        Assert.StartsWith("Вх. № 0005/12.12.2026 г.", AllText(target).Split('\n').First(l => l.Length > 0 && !l.Contains("КОЛОНТИТУЛ")));
    }

    private string MakePdf(string name, bool fakeSignature = false)
    {
        var file = Path.Combine(_env.Root, "input", name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var pdf = new PdfDocument())
        {
            pdf.AddPage();
            pdf.AddPage();
            pdf.Save(file);
        }
        if (fakeSignature) File.AppendAllText(file, "\n% /ByteRange [0 0 0 0]\n");
        return file;
    }

    [Fact]
    public void StampPdf_AddsStampToFirstPage_KeepsPages_OriginalUnchanged()
    {
        var src = MakePdf("letter.pdf");
        var before = File.ReadAllBytes(src);
        var target = Path.Combine(_env.Root, "out", "letter-stamped.pdf");
        var r = _env.Get<DocumentStamper>().Stamp(src, "ИЗХ-0021/12.12.2026 г.", DocumentDirection.Outgoing, target, "НЧ „Васил Левски – 1922“");

        Assert.Null(r.Warning);
        Assert.Equal(before, File.ReadAllBytes(src));
        using var stamped = PdfReader.Open(target, PdfDocumentOpenMode.Import);
        Assert.Equal(2, stamped.PageCount);
        Assert.True(new FileInfo(target).Length > before.Length + 1000); // вграден шрифт и щемпел
    }

    [Fact]
    public void StampPdf_SignedPdf_WarnsAboutSignature()
    {
        var src = MakePdf("signed.pdf", fakeSignature: true);
        var r = _env.Get<DocumentStamper>().Stamp(src, "ВХ-0002/12.12.2026 г.", DocumentDirection.Incoming, Path.Combine(_env.Root, "out", "s.pdf"));
        Assert.Contains("електронен подпис", r.Warning);
    }

    [Fact]
    public void Stamp_RejectsUnsupportedAndBrokenFiles()
    {
        var stamper = _env.Get<DocumentStamper>();
        var outFile = Path.Combine(_env.Root, "out", "x");
        Assert.Throws<ValidationException>(() => stamper.Stamp(_env.CreateFile("a.doc", "x"), "ИЗХ-0001/12.12.2026 г.", DocumentDirection.Outgoing, outFile + ".doc"));
        Assert.Throws<ValidationException>(() => stamper.Stamp(_env.CreateFile("a.jpg", "x"), "ИЗХ-0001/12.12.2026 г.", DocumentDirection.Outgoing, outFile + ".jpg"));
        Assert.Throws<ValidationException>(() => stamper.Stamp(_env.CreateFile("broken.pdf", "%PDF-1.4 счупен"), "ИЗХ-0001/12.12.2026 г.", DocumentDirection.Outgoing, outFile + ".pdf"));
        Assert.False(File.Exists(outFile + ".pdf"));
    }

    [Fact]
    public void StampedFileName_IsReadable()
    {
        Assert.Equal("Писмо (ИЗХ-0021-2026).pdf", DocumentStamper.StampedFileName("Писмо.pdf", "ИЗХ-0021/12.12.2026 г."));
    }
}

public class ExternalDocumentTests : IDisposable
{
    private readonly TestEnvironment _env = new();
    public void Dispose() => _env.Dispose();

    private string Pdf()
    {
        var f = Path.Combine(_env.Root, "input", "Покана от общината.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        using var pdf = new PdfSharp.Pdf.PdfDocument();
        pdf.AddPage();
        pdf.Save(f);
        return f;
    }

    [Fact]
    public async Task RegisterExternal_GetsNumber_AttachesOriginalAndStampedCopy()
    {
        var svc = _env.Get<ExternalDocumentService>();
        var r = await svc.RegisterAsync(Pdf(), _env.NewDoc(DocumentDirection.Incoming, "Покана", "Община Яворец"));

        Assert.StartsWith("ВХ-0001/", r.Document.RegIndex);
        Assert.NotNull(r.StampedFile);
        Assert.Null(r.Message);
        var doc = await _env.Get<Chitalium.Services.DocumentService>().GetAsync(r.Document.Id);
        Assert.Equal(2, doc!.Attachments.Count);
        Assert.Contains(doc.Attachments, a => a.FileName == "Покана от общината (ВХ-0001-2026).pdf");
    }

    [Fact]
    public async Task RegisterExternal_BrokenPdf_StillRegisters_WithExplanation()
    {
        var bad = _env.CreateFile("счупен.pdf", "%PDF-1.4 няма съдържание");
        var r = await _env.Get<ExternalDocumentService>().RegisterAsync(bad, _env.NewDoc(DocumentDirection.Outgoing));
        Assert.Null(r.StampedFile);
        Assert.Contains("не можа да бъде вписан", r.Message);
        Assert.Single((await _env.Get<Chitalium.Services.DocumentService>().GetAsync(r.Document.Id))!.Attachments);
    }

    [Fact]
    public async Task RegisterExternal_UnsupportedFile_IsRejectedBeforeRegistration()
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _env.Get<ExternalDocumentService>().RegisterAsync(_env.CreateFile("снимка.jpg", "x"), _env.NewDoc(DocumentDirection.Outgoing)));
        var next = await _env.Get<Chitalium.Services.DocumentService>().RegisterAsync(_env.NewDoc(DocumentDirection.Outgoing));
        Assert.StartsWith("ИЗХ-0001/", next.RegIndex); // не е изразходван номер
    }

    [Fact]
    public async Task StampAttachment_AddsStampedCopyToExistingDocument()
    {
        var docs = _env.Get<Chitalium.Services.DocumentService>();
        var doc = await docs.RegisterAsync(_env.NewDoc(DocumentDirection.Outgoing));
        var att = await _env.Get<Chitalium.Services.AttachmentService>().AddAsync(doc.Id, Pdf());
        var (stamped, warning) = await _env.Get<ExternalDocumentService>().StampAttachmentAsync(doc, att);
        Assert.Null(warning);
        Assert.Equal("Покана от общината (ИЗХ-0001-2026).pdf", stamped.FileName);
        Assert.True(await _env.Get<Chitalium.Services.AttachmentService>().VerifyAsync(stamped));
    }
}
