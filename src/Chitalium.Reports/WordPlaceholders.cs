using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Chitalium.Reports;

/// <summary>
/// Полета за заместване в Word документи (бланки и външни документи).
/// Word често разделя написания текст на няколко „runs“ (напр. „{НО“ + „МЕР}“), затова търсенето е по целия абзац.
/// </summary>
public static class WordPlaceholders
{
    /// <summary>Номер и дата от регистрационния индекс: „0001/12.12.2026 г.“.</summary>
    public const string Number = "{НОМЕР}";
    /// <summary>Пълен регистрационен индекс: „ИЗХ-0001/12.12.2026 г.“.</summary>
    public const string RegIndex = "{РЕГ_ИНДЕКС}";
    /// <summary>Дата на регистрация: „12.12.2026 г.“.</summary>
    public const string Date = "{ДАТА}";
    /// <summary>Мястото в бланката, където се поставя съдържанието на документа.</summary>
    public const string Content = "{СЪДЪРЖАНИЕ}";

    /// <summary>Всички части с текст: основен текст, горни и долни колонтитули.</summary>
    public static IEnumerable<OpenXmlPartRootElement> Roots(WordprocessingDocument doc)
    {
        var main = doc.MainDocumentPart ?? throw new InvalidDataException("Файлът не съдържа Word документ.");
        if (main.Document is { } d) yield return d;
        foreach (var h in main.HeaderParts) if (h.Header is { } x) yield return x;
        foreach (var f in main.FooterParts) if (f.Footer is { } x) yield return x;
    }

    public static bool Contains(WordprocessingDocument doc, string placeholder) =>
        Roots(doc).SelectMany(r => r.Descendants<Paragraph>()).Any(p => TextOf(p).Contains(placeholder, StringComparison.Ordinal));

    /// <summary>Замества полетата навсякъде. Връща броя на заместванията.</summary>
    public static int ReplaceAll(WordprocessingDocument doc, IReadOnlyDictionary<string, string> values)
    {
        var count = 0;
        foreach (var root in Roots(doc).ToList())
        {
            foreach (var p in root.Descendants<Paragraph>().ToList())
            {
                var texts = p.Descendants<Text>().ToList();
                if (texts.Count == 0) continue;
                var full = string.Concat(texts.Select(t => t.Text));
                if (!values.Keys.Any(k => full.Contains(k, StringComparison.Ordinal))) continue;

                // Ако полето е изцяло в един елемент – замяна на място (запазва форматирането на всяка част).
                foreach (var t in texts)
                    foreach (var (k, v) in values)
                        if (t.Text.Contains(k, StringComparison.Ordinal))
                        {
                            count += Occurrences(t.Text, k);
                            t.Text = t.Text.Replace(k, v, StringComparison.Ordinal);
                            t.Space = SpaceProcessingModeValues.Preserve;
                        }

                // Разделено поле – текстът на абзаца отива в първия елемент (с неговото форматиране).
                full = string.Concat(texts.Select(t => t.Text));
                if (!values.Keys.Any(k => full.Contains(k, StringComparison.Ordinal))) continue;
                foreach (var (k, v) in values)
                {
                    count += Occurrences(full, k);
                    full = full.Replace(k, v, StringComparison.Ordinal);
                }
                texts[0].Text = full;
                texts[0].Space = SpaceProcessingModeValues.Preserve;
                foreach (var t in texts.Skip(1)) t.Text = "";
            }
            root.Save();
        }
        return count;
    }

    /// <summary>
    /// Поставя абзаците на мястото на {СЪДЪРЖАНИЕ} (абзацът с полето се премахва).
    /// Ако бланката няма такова поле – добавя ги в края на основния текст.
    /// </summary>
    public static void InsertContent(WordprocessingDocument doc, IReadOnlyList<OpenXmlElement> content)
    {
        var body = doc.MainDocumentPart!.Document!.Body ?? throw new InvalidDataException("Бланката няма основен текст.");
        var anchor = body.Descendants<Paragraph>().FirstOrDefault(p => TextOf(p).Contains(Content, StringComparison.Ordinal));
        if (anchor is not null)
        {
            foreach (var e in content) anchor.InsertBeforeSelf(e);
            anchor.Remove();
        }
        else
        {
            // Последният елемент на тялото обикновено е SectionProperties (размер на страницата, колонтитули) – остава последен.
            var sect = body.Elements<SectionProperties>().LastOrDefault();
            foreach (var e in content)
                if (sect is not null) sect.InsertBeforeSelf(e);
                else body.Append(e);
        }
        doc.MainDocumentPart.Document.Save();
    }

    /// <summary>Нов ред в заместен текст („\n“) става истински нов ред в Word.</summary>
    public static void ExpandLineBreaks(WordprocessingDocument doc)
    {
        foreach (var root in Roots(doc).ToList())
        {
            var changed = false;
            foreach (var t in root.Descendants<Text>().Where(t => t.Text.Contains('\n')).ToList())
            {
                var parts = t.Text.Replace("\r\n", "\n").Split('\n');
                t.Text = parts[0];
                t.Space = SpaceProcessingModeValues.Preserve;
                OpenXmlElement after = t;
                foreach (var part in parts.Skip(1))
                {
                    after = after.InsertAfterSelf(new Break());
                    after = after.InsertAfterSelf(new Text(part) { Space = SpaceProcessingModeValues.Preserve });
                }
                changed = true;
            }
            if (changed) root.Save();
        }
    }

    public static string TextOf(Paragraph p) => string.Concat(p.Descendants<Text>().Select(t => t.Text));

    private static int Occurrences(string s, string k)
    {
        var n = 0;
        for (var i = s.IndexOf(k, StringComparison.Ordinal); i >= 0; i = s.IndexOf(k, i + k.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    /// <summary>Отваря .docx/.dotx за редактиране; шаблон (.dotx) се превръща в документ.</summary>
    public static WordprocessingDocument OpenEditable(string file)
    {
        try
        {
            var doc = WordprocessingDocument.Open(file, true);
            if (doc.DocumentType != WordprocessingDocumentType.Document) doc.ChangeDocumentType(WordprocessingDocumentType.Document);
            return doc;
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or FileFormatException or IOException and not FileNotFoundException)
        {
            throw new Chitalium.Core.ValidationException("Файлът не може да бъде отворен като Word документ (.docx). " +
                                                         "Ако е във стария формат .doc, отворете го в Word и го запишете като .docx.");
        }
    }
}
