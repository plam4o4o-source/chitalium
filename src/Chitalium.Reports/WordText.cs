using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Chitalium.Reports;

/// <summary>Абзаци в официален стил (Times New Roman, български език).</summary>
internal static class WordText
{
    public static Paragraph Para(string text, bool bold = false, int size = 24, JustificationValues? align = null,
        int spaceBefore = 0, int spaceAfter = 80, bool firstLineIndent = false, int indentLeft = 0)
    {
        var props = new ParagraphProperties(
            new SpacingBetweenLines { Before = spaceBefore.ToString(), After = spaceAfter.ToString(), Line = "300", LineRule = LineSpacingRuleValues.Auto });
        if (firstLineIndent || indentLeft > 0)
            props.Append(new Indentation { FirstLine = firstLineIndent ? "709" : null, Left = indentLeft > 0 ? indentLeft.ToString() : null });
        if (align is { } a) props.Append(new Justification { Val = a });

        var runProps = new RunProperties(
            new RunFonts { Ascii = "Times New Roman", HighAnsi = "Times New Roman", ComplexScript = "Times New Roman" });
        if (bold) runProps.Append(new Bold());
        runProps.Append(new FontSize { Val = size.ToString() });
        runProps.Append(new Languages { Val = "bg-BG" });

        return new Paragraph(props, new Run(runProps, new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
    }

    public static Paragraph Rule() => new(new ParagraphProperties(
        new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 12, Space = 1, Color = "1F4E79" }),
        new SpacingBetweenLines { After = "120" }));
}
