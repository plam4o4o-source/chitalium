using Chitalium.Core;
using Chitalium.Services;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Chitalium.Reports;

public record TemplateField(string Key, string Label, bool Multiline = false, string Default = "");

public record DocumentTemplate(string Id, string Name, string Description, string Heading, IReadOnlyList<TemplateField> Fields, string Body, bool HasRecipient = true,
    string? SourceFile = null)
{
    /// <summary>Собствен шаблон на читалището (Word файл с полета).</summary>
    public bool IsCustom => SourceFile is not null;
}

/// <summary>Генерира официални документи във формат Word (.docx) с бланката на организацията.</summary>
public class DocumentGenerator(SettingsService settings, IAppPaths paths, IClock clock, LetterheadService letterhead)
{
    public static readonly IReadOnlyList<DocumentTemplate> Templates =
    [
        new("letter", "Официално писмо", "Писмо до институция, организация или гражданин", "",
        [
            new("recipient", "До (получател)", true),
            new("subject", "Относно"),
            new("salutation", "Обръщение", false, "Уважаеми господине/госпожо,"),
            new("text", "Текст на писмото", true)
        ], "ОТНОСНО: {subject}\n\n{salutation}\n\n{text}\n\nС уважение,"),
        new("note", "Служебна бележка", "Удостоверява обстоятелство пред трета страна", "СЛУЖЕБНА БЕЛЕЖКА",
        [
            new("person", "Име на лицето"),
            new("fact", "Обстоятелство, което се удостоверява", true),
            new("purpose", "Да послужи пред", false, "където е необходимо")
        ], "Настоящата служебна бележка се издава на {person} в уверение на това, че {fact}\n\nБележката се издава, за да послужи пред {purpose}.", false),
        new("certificate", "Удостоверение", "Удостоверение за членство, участие или заемана длъжност", "УДОСТОВЕРЕНИЕ",
        [
            new("person", "Име на лицето"),
            new("text", "Текст на удостоверението", true),
            new("purpose", "Да послужи пред", false, "където е необходимо")
        ], "{org} удостоверява, че {person} {text}\n\nНастоящото удостоверение се издава, за да послужи пред {purpose}.", false),
        new("invitation", "Покана", "Покана за събрание, заседание или събитие", "ПОКАНА",
        [
            new("recipient", "До (получател)", true),
            new("event", "Събитие", false, "Общо отчетно събрание"),
            new("when", "Дата и час"),
            new("place", "Място"),
            new("agenda", "Дневен ред / програма", true)
        ], "Имаме удоволствието да Ви поканим на {event}, което ще се проведе на {when} в {place}.\n\nДНЕВЕН РЕД:\n{agenda}\n\nРазчитаме на Вашето присъствие."),
        new("order", "Заповед", "Заповед на председателя / ръководителя", "ЗАПОВЕД",
        [
            new("basis", "На основание", true, "чл. … от Устава на читалището"),
            new("orders", "Нареждам", true),
            new("control", "Контрол по изпълнението", false, "Контролът по изпълнението на заповедта възлагам на …")
        ], "На основание {basis}\n\nН А Р Е Ж Д А М:\n\n{orders}\n\n{control}\n\nЗаповедта да се доведе до знанието на заинтересованите лица за сведение и изпълнение.", false),
        new("protocol", "Протокол", "Протокол от заседание или събрание", "ПРОТОКОЛ",
        [
            new("meeting", "Вид на заседанието", false, "заседание на читалищното настоятелство"),
            new("when", "Дата и място"),
            new("present", "Присъстващи", true),
            new("agenda", "Дневен ред", true),
            new("decisions", "Разисквания и решения", true)
        ], "Днес, {when}, се проведе {meeting}.\n\nПРИСЪСТВАХА:\n{present}\n\nДНЕВЕН РЕД:\n{agenda}\n\nРАЗИСКВАНИЯ И РЕШЕНИЯ:\n{decisions}\n\nПротоколчик: ………………………", false),
    ];

    /// <summary>Проверка преди регистрация на изходящ номер – за да не се хаби номер при непопълнена форма.</summary>
    public static void Validate(DocumentTemplate template, IReadOnlyDictionary<string, string> values)
    {
        var missing = template.Fields.FirstOrDefault(f => f.Default.Length == 0 && string.IsNullOrWhiteSpace(values.GetValueOrDefault(f.Key)));
        if (missing is not null) throw new ValidationException($"Попълнете полето „{missing.Label}“.");
        if (template.SourceFile is { } src && !File.Exists(src))
            throw new ValidationException($"Файлът на шаблона „{template.Name}“ липсва: {src}");
    }

    /// <summary>Попълва шаблона и записва документа. Връща пътя до създадения файл.</summary>
    public async Task<string> GenerateAsync(DocumentTemplate template, IReadOnlyDictionary<string, string> values, string? regIndex, string? targetFile = null)
    {
        var org = await OrganizationInfo.LoadAsync(settings);
        Validate(template, values);

        if (template.SourceFile is not null) return FromWord(template, values, regIndex, targetFile, org);

        string V(string key) => values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim()
            : template.Fields.FirstOrDefault(f => f.Key == key)?.Default ?? "";

        var body = template.Body.Replace("{org}", org.Name);
        foreach (var f in template.Fields) body = body.Replace("{" + f.Key + "}", V(f.Key));

        var file = targetFile ?? Path.Combine(paths.GeneratedDir, $"{template.Name} {clock.Now:yyyy-MM-dd HHmmss}.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);

        // Съдържание на документа (без бланката).
        var numberLine = WordText.Para("Изх. № " + NumberText(regIndex), size: 22, spaceBefore: 200);
        var content = new List<OpenXmlElement>();
        if (template.HasRecipient)
        {
            content.Add(WordText.Para("ДО", bold: true, spaceBefore: 300));
            foreach (var line in Lines(V("recipient"))) content.Add(WordText.Para(line, bold: true));
        }
        if (template.Heading.Length > 0)
            content.Add(WordText.Para(template.Heading, bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 500, spaceAfter: 300));

        var first = true;
        foreach (var line in Lines(body, keepEmpty: true))
        {
            if (line.Length == 0)
            {
                content.Add(WordText.Para(""));
                continue;
            }
            content.Add(WordText.Para(line, align: JustificationValues.Both, firstLineIndent: true, spaceBefore: first ? 300 : 0));
            first = false;
        }
        content.Add(WordText.Para(org.HeadTitle.ToUpperInvariant() + ":  ……………………", bold: true, spaceBefore: 700));
        if (org.Head.Length > 0) content.Add(WordText.Para("/" + org.Head + "/", indentLeft: 2200));

        return WriteWithLetterhead(file, content, numberLine, regIndex, org);
    }

    /// <summary>Собствен шаблон: копие на Word файла със заместени полета (без бланката – шаблонът е цял документ).</summary>
    private string FromWord(DocumentTemplate template, IReadOnlyDictionary<string, string> values, string? regIndex, string? targetFile, OrganizationInfo org)
    {
        if (!File.Exists(template.SourceFile)) throw new ValidationException("Файлът на шаблона липсва. Добавете шаблона отново.");
        var file = targetFile ?? Path.Combine(paths.GeneratedDir, $"{template.Name} {clock.Now:yyyy-MM-dd HHmmss}.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return WritableFile.OrDelete(file, () =>
        {
            WritableFile.Copy(template.SourceFile!, file);
            using var doc = WordPlaceholders.OpenEditable(file);
            var all = CustomTemplateService.Values(template, values, org, clock.Today);
            foreach (var (k, v) in Values(regIndex)) all[k] = v;
            WordPlaceholders.ReplaceAll(doc, all);
            WordPlaceholders.ExpandLineBreaks(doc);
            return file;
        });
    }

    /// <summary>Записва съдържанието върху бланката (Word файл на читалището или вградена бланка от данните му).</summary>
    public async Task<string> WriteAsync(string file, IReadOnlyList<OpenXmlElement> content, bool withNumber = false)
    {
        var org = await OrganizationInfo.LoadAsync(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var numberLine = withNumber ? WordText.Para("Изх. № " + NumberText(null), size: 22, spaceBefore: 200) : null;
        return WriteWithLetterhead(file, content.ToList(), numberLine, null, org);
    }

    private string WriteWithLetterhead(string file, List<OpenXmlElement> content, Paragraph? numberLine, string? regIndex, OrganizationInfo org) =>
        WritableFile.OrDelete(file, () => WriteLetterhead(file, content, numberLine, regIndex, org));

    private string WriteLetterhead(string file, List<OpenXmlElement> content, Paragraph? numberLine, string? regIndex, OrganizationInfo org)
    {
        if (letterhead.Exists)
        {
            // Бланка от Word: копие на файла (с лого, колонтитули и стилове) + съдържанието на мястото на {СЪДЪРЖАНИЕ}.
            WritableFile.Copy(letterhead.FilePath, file);
            using var doc = WordPlaceholders.OpenEditable(file);
            if (numberLine is not null && !WordPlaceholders.Contains(doc, WordPlaceholders.Number) && !WordPlaceholders.Contains(doc, WordPlaceholders.RegIndex))
                content.Insert(0, numberLine);
            WordPlaceholders.InsertContent(doc, content);
            WordPlaceholders.ReplaceAll(doc, Values(regIndex));
            return file;
        }

        using (var doc = WordprocessingDocument.Create(file, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var b = new Body();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(b);

            // Вградена бланка от данните на организацията
            b.Append(WordText.Para(org.Name.ToUpperInvariant(), bold: true, size: 30, align: JustificationValues.Center));
            var contact = string.Join("  •  ", new[]
            {
                string.Join(", ", new[] { org.City, org.Address }.Where(s => s.Length > 0)),
                org.Phone.Length > 0 ? "тел. " + org.Phone : "",
                org.Email,
                org.Eik.Length > 0 ? "ЕИК " + org.Eik : ""
            }.Where(s => s.Length > 0));
            if (contact.Length > 0) b.Append(WordText.Para(contact, size: 18, align: JustificationValues.Center));
            b.Append(WordText.Rule());
            if (numberLine is not null) b.Append(numberLine);
            foreach (var e in content) b.Append(e);

            b.Append(new SectionProperties(
                new PageSize { Width = 11906, Height = 16838 },
                new PageMargin { Top = 1134, Bottom = 1134, Left = 1417, Right = 1134 }));
            main.Document.Save();
        }
        return file;
    }

    /// <summary>„0001/12.12.2026 г.“ от индекса или празно място за ръчно попълване.</summary>
    private string NumberText(string? regIndex) =>
        regIndex is { Length: > 0 } ? NumberPart(regIndex) : $"………… / {clock.Today:dd.MM.yyyy} г.";

    private Dictionary<string, string> Values(string? regIndex) => new()
    {
        [WordPlaceholders.Number] = NumberText(regIndex),
        [WordPlaceholders.RegIndex] = regIndex ?? $"………… / {clock.Today:dd.MM.yyyy} г.",
        [WordPlaceholders.Date] = DatePart(regIndex) ?? $"{clock.Today:dd.MM.yyyy} г.",
    };

    /// <summary>„ИЗХ-0001/12.12.2026 г.“ → „0001/12.12.2026 г.“.</summary>
    public static string NumberPart(string regIndex) => regIndex.IndexOf('-') is var i and > 0 ? regIndex[(i + 1)..] : regIndex;

    /// <summary>„ИЗХ-0001/12.12.2026 г.“ → „12.12.2026 г.“.</summary>
    public static string? DatePart(string? regIndex) => regIndex?.IndexOf('/') is { } i and > 0 ? regIndex[(i + 1)..] : null;

    private static IEnumerable<string> Lines(string text, bool keepEmpty = false) =>
        text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).Where(l => keepEmpty || l.Length > 0);
}
