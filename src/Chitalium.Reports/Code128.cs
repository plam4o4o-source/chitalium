using System.Globalization;
using System.Text;
using Chitalium.Core;

namespace Chitalium.Reports;

/// <summary>Баркод Code 128 (набор B – латиница, цифри и знаци), изчертан като SVG. Чете се от всеки USB скенер.</summary>
public static class Code128
{
    private static readonly string[] Patterns =
    [
        "11011001100", "11001101100", "11001100110", "10010011000", "10010001100", "10001001100", "10011001000", "10011000100",
        "10001100100", "11001001000", "11001000100", "11000100100", "10110011100", "10011011100", "10011001110", "10111001100",
        "10011101100", "10011100110", "11001110010", "11001011100", "11001001110", "11011100100", "11001110100", "11101101110",
        "11101001100", "11100101100", "11100100110", "11101100100", "11100110100", "11100110010", "11011011000", "11011000110",
        "11000110110", "10100011000", "10001011000", "10001000110", "10110001000", "10001101000", "10001100010", "11010001000",
        "11000101000", "11000100010", "10110111000", "10110001110", "10001101110", "10111011000", "10111000110", "10001110110",
        "11101110110", "11010001110", "11000101110", "11011101000", "11011100010", "11011101110", "11101011000", "11101000110",
        "11100010110", "11101101000", "11101100010", "11100011010", "11101111010", "11001000010", "11110001010", "10100110000",
        "10100001100", "10010110000", "10010000110", "10000101100", "10000100110", "10110010000", "10110000100", "10011010000",
        "10011000010", "10000110100", "10000110010", "11000010010", "11001010000", "11110111010", "11000010100", "10001111010",
        "10100111100", "10010111100", "10010011110", "10111100100", "10011110100", "10011110010", "11110100100", "11110010100",
        "11110010010", "11011011110", "11011110110", "11110110110", "10101111000", "10100011110", "10001011110", "10111101000",
        "10111100010", "11110101000", "11110100010", "10111011110", "10111101110", "11101011110", "11110101110", "11010000100",
        "11010010000", "11010011100", "11000111010",
    ];

    private const int StartB = 104, Stop = 106;

    /// <summary>
    /// Стойност за баркода. Code 128 не поддържа кирилица, затова „ИНВ-0001“ се кодира като „INV-0001“.
    /// Търсенето в инвентарната книга разпознава и двата вида.
    /// </summary>
    public static string BarcodeValue(string text) => BarcodeText.ToAscii(text);

    /// <summary>Модулите на баркода: '1' – черна, '0' – бяла черта с ширина един модул.</summary>
    public static string Modules(string value)
    {
        if (value.Length == 0 || value.Any(ch => ch is < ' ' or > '~'))
            throw new ArgumentException("Code 128 B кодира само ASCII знаци.", nameof(value));
        var sb = new StringBuilder(Patterns[StartB]);
        var checksum = StartB;
        for (var i = 0; i < value.Length; i++)
        {
            var code = value[i] - 32;
            sb.Append(Patterns[code]);
            checksum += (i + 1) * code;
        }
        sb.Append(Patterns[checksum % 103]);
        sb.Append(Patterns[Stop]).Append("11"); // стоп символът е 13 модула
        return sb.ToString();
    }

    /// <summary>SVG с ширина в модули (мащабира се с CSS); тихата зона от 10 модула е включена.</summary>
    public static string Svg(string value, double heightModules = 30)
    {
        var modules = Modules(value);
        const int quiet = 10;
        var sb = new StringBuilder();
        var width = modules.Length + 2 * quiet;
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {heightModules}\" preserveAspectRatio=\"none\" shape-rendering=\"crispEdges\"><rect width=\"{width}\" height=\"{heightModules}\" fill=\"#fff\"/>");
        for (var i = 0; i < modules.Length;)
        {
            if (modules[i] == '0') { i++; continue; }
            var start = i;
            while (i < modules.Length && modules[i] == '1') i++;
            sb.Append(CultureInfo.InvariantCulture, $"<rect x=\"{start + quiet}\" width=\"{i - start}\" height=\"{heightModules}\"/>");
        }
        return sb.Append("</svg>").ToString();
    }
}
