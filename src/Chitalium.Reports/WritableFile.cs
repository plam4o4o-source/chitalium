using System.Text;
using System.Xml;

namespace Chitalium.Reports;

internal static class WritableFile
{
    /// <summary>Копие, което може да се редактира: Windows пренася и „само за четене“ (файл от диск, мрежова папка), а тогава вписването на номер се проваля.</summary>
    public static void Copy(string source, string target)
    {
        if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
        File.Copy(source, target, true);
        File.SetAttributes(target, FileAttributes.Normal);
    }

    /// <summary>Изпълнява записа; при грешка не оставя повреден файл.</summary>
    public static string OrDelete(string file, Func<string> write)
    {
        try
        {
            return write();
        }
        catch
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}

internal static class XmlText
{
    /// <summary>
    /// Текст, допустим във Word файл. При копиране от Word и PDF идват невидими управляващи знаци, с които записът
    /// се проваля – след като номерът вече е взет. Shift+Enter от Word (\v) става нов ред.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 >= text.Length || text[i + 1] != '\n') sb.Append('\n');
            }
            else if (c is '\v' or '\f') sb.Append('\n');
            else if (XmlConvert.IsXmlChar(c)) sb.Append(c);
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], c)) sb.Append(c).Append(text[++i]);
        }
        return sb.ToString();
    }
}
