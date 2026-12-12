using System.Globalization;
using System.Text;

namespace Chitalium.Core;

/// <summary>Текст за баркод: кирилицата се транслитерира (ИНВ-0001 → INV-0001), останалите не-ASCII знаци отпадат.</summary>
public static class BarcodeText
{
    private static readonly Dictionary<char, string> Translit = new()
    {
        ['А'] = "A", ['Б'] = "B", ['В'] = "V", ['Г'] = "G", ['Д'] = "D", ['Е'] = "E", ['Ж'] = "ZH", ['З'] = "Z", ['И'] = "I", ['Й'] = "Y",
        ['К'] = "K", ['Л'] = "L", ['М'] = "M", ['Н'] = "N", ['О'] = "O", ['П'] = "P", ['Р'] = "R", ['С'] = "S", ['Т'] = "T", ['У'] = "U",
        ['Ф'] = "F", ['Х'] = "H", ['Ц'] = "TS", ['Ч'] = "CH", ['Ш'] = "SH", ['Щ'] = "SHT", ['Ъ'] = "A", ['Ь'] = "Y", ['Ю'] = "YU", ['Я'] = "YA"
    };

    public static string ToAscii(string? text)
    {
        var sb = new StringBuilder();
        foreach (var ch in (text ?? "").Trim().ToUpper(CultureInfo.GetCultureInfo("bg-BG")))
        {
            if (Translit.TryGetValue(ch, out var lat)) sb.Append(lat);
            else if (ch is > ' ' and <= '~') sb.Append(ch);
            else if (ch == ' ') sb.Append(' ');
        }
        return sb.ToString();
    }
}
