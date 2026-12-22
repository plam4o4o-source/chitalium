using Chitalium.Core;
using Chitalium.Services;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Chitalium.Reports;

/// <summary>
/// Бланка на организацията като Word файл (.docx) – с лого, колонтитули, шрифтове и полета.
/// Пази се в папката с данни (Templates\letterhead.docx), затова не се губи при обновяване.
/// </summary>
public class LetterheadService(IAppPaths paths, SettingsService settings, ICurrentUser currentUser, AuditService audit)
{
    private const long MaxSize = 20 * 1024 * 1024;

    public string FilePath => Path.Combine(paths.Root, "Templates", "letterhead.docx");
    public bool Exists => File.Exists(FilePath);
    public DateTime? Modified => Exists ? File.GetLastWriteTime(FilePath) : null;

    /// <summary>Зарежда бланка от Word файл (.docx или .dotx). Файлът се проверява, преди да замени текущата бланка.</summary>
    public async Task ImportAsync(string sourceFile)
    {
        RequireAdmin();
        var info = new FileInfo(sourceFile);
        if (!info.Exists) throw new ValidationException("Файлът не съществува.");
        if (info.Length > MaxSize) throw new ValidationException("Файлът е по-голям от 20 MB – това не е типично за бланка.");
        var ext = info.Extension.ToLowerInvariant();
        if (ext is ".doc" or ".dot")
            throw new ValidationException("Старият формат на Word (.doc) не се поддържа. Отворете бланката в Word и я запишете като „Документ на Word (.docx)“.");

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".new";
        WritableFile.Copy(sourceFile, temp);
        try
        {
            using (var doc = WordPlaceholders.OpenEditable(temp))
            {
                if (doc.MainDocumentPart?.Document?.Body is null) throw new ValidationException("Файлът не съдържа текст на документ.");
            }
            File.Move(temp, FilePath, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        await audit.LogAsync("Заредена бланка", "Letterhead", null, info.Name);
    }

    /// <summary>
    /// Създава бланка от данните на организацията (горен колонтитул с наименование и контакти, полета за номер и съдържание),
    /// която после може да бъде редактирана в Word – напр. за добавяне на лого.
    /// </summary>
    public async Task CreateFromOrganizationAsync()
    {
        RequireAdmin();
        var org = await OrganizationInfo.LoadAsync(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".new";
        using (var doc = WordprocessingDocument.Create(temp, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var headerPart = main.AddNewPart<HeaderPart>();
            var contact = string.Join("  •  ", new[]
            {
                string.Join(", ", new[] { org.City, org.Address }.Where(s => s.Length > 0)),
                org.Phone.Length > 0 ? "тел. " + org.Phone : "",
                org.Email,
                org.Eik.Length > 0 ? "ЕИК " + org.Eik : ""
            }.Where(s => s.Length > 0));
            headerPart.Header = new Header(
                WordText.Para(org.Name.ToUpperInvariant(), bold: true, size: 30, align: JustificationValues.Center, spaceAfter: 40),
                WordText.Para(contact, size: 18, align: JustificationValues.Center, spaceAfter: 40),
                WordText.Rule());
            headerPart.Header.Save();

            var body = new Body(
                WordText.Para("Изх. № " + WordPlaceholders.Number, size: 22, spaceBefore: 120),
                WordText.Para(WordPlaceholders.Content),
                new SectionProperties(
                    new HeaderReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(headerPart) },
                    new PageSize { Width = 11906, Height = 16838 },
                    new PageMargin { Top = 1985, Bottom = 1134, Left = 1417, Right = 1134, Header = 567, Footer = 567 }));
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(body);
            main.Document.Save();
        }
        File.Move(temp, FilePath, true);
        await audit.LogAsync("Създадена бланка", "Letterhead");
    }

    public async Task RemoveAsync()
    {
        RequireAdmin();
        if (!Exists) return;
        File.Delete(FilePath);
        await audit.LogAsync("Премахната бланка", "Letterhead");
    }

    private void RequireAdmin()
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да променя бланката.");
    }
}
