using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Бележка с ПИН за електронната членска карта. Печата се направо на принтера (без файл на диска),
/// за да не остане ПИН-ът във временна папка.
/// </summary>
public static class PinSlip
{
    public static bool Print(string organization, int memberNumber, string fullName, string pin)
    {
        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true) return false;
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(60),
            ColumnWidth = double.PositiveInfinity,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
        };
        doc.Blocks.Add(new Paragraph(new Run(organization)) { FontSize = 15, FontWeight = FontWeights.SemiBold });
        doc.Blocks.Add(new Paragraph(new Run("Електронна членска карта – достъп от мобилното приложение")) { FontSize = 18, FontWeight = FontWeights.Bold });
        doc.Blocks.Add(new Paragraph(new Run($"Член: {fullName}")));
        var table = new Paragraph { FontSize = 16 };
        table.Inlines.Add(new Run("Членски № "));
        table.Inlines.Add(new Bold(new Run(memberNumber.ToString())));
        table.Inlines.Add(new LineBreak());
        table.Inlines.Add(new Run("ПИН "));
        table.Inlines.Add(new Bold(new Run(pin)) { FontFamily = new FontFamily("Consolas"), FontSize = 22 });
        doc.Blocks.Add(table);
        doc.Blocks.Add(new Paragraph(new Run(
            "1. Инсталирайте приложението „Читалище Яворец“ за Android.\n" +
            "2. Отворете „Моето“ → „Членска карта“ и въведете членския номер и ПИН-а.\n" +
            "3. Пазете ПИН-а в тайна. При загуба поискайте нов от читалището – старият спира да важи.\n" +
            "Подробни инструкции и откъде се сваля приложението: chyavorec.org/chlenska-karta")));
        doc.Blocks.Add(new Paragraph(new Run($"Издадена на {DateTime.Today:dd.MM.yyyy}. Можете да оттеглите съгласието си по всяко време в читалището – тогава достъпът спира."))
            { FontSize = 11, Foreground = Brushes.DimGray });
        dlg.PrintDocument(((IDocumentPaginatorSource)doc).DocumentPaginator, $"ПИН – членски № {memberNumber}");
        return true;
    }
}
