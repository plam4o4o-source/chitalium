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

        var run = new Run(runProps);
        var lines = XmlText.Clean(text).TrimEnd('\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) run.Append(new Break());
            run.Append(new Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve });
        }
        return new Paragraph(props, run);
    }

    public static Paragraph Rule() => new(new ParagraphProperties(
        new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 12, Space = 1, Color = "1F4E79" }),
        new SpacingBetweenLines { After = "120" }));

    /// <summary>Проста таблица с рамка; първият ред е заглавен (удебелен, със сив фон).</summary>
    public static Table Table(IReadOnlyList<string> header, IEnumerable<string[]> rows, int size = 20)
    {
        var border = (uint)4;
        var t = new Table(new TableProperties(
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = border }, new BottomBorder { Val = BorderValues.Single, Size = border },
                new LeftBorder { Val = BorderValues.Single, Size = border }, new RightBorder { Val = BorderValues.Single, Size = border },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = border }, new InsideVerticalBorder { Val = BorderValues.Single, Size = border })));
        t.Append(Row(header, size, true));
        foreach (var r in rows) t.Append(Row(r, size, false));
        return t;
    }

    private static TableRow Row(IReadOnlyList<string> cells, int size, bool head)
    {
        var row = new TableRow();
        if (head) row.Append(new TableRowProperties(new TableHeader()));
        foreach (var c in cells)
        {
            var cellProps = new TableCellProperties();
            if (head) cellProps.Append(new Shading { Val = ShadingPatternValues.Clear, Fill = "E7ECF3" });
            row.Append(new TableCell(cellProps, Para(c, bold: head, size: size, spaceAfter: 0)));
        }
        return row;
    }
}
