using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Chitalium.Services;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Декларация за съгласие за електронната членска карта – попълнена с имената и номера на члена,
/// печата се направо на принтера. Подписаният екземпляр остава в читалището като доказателство
/// за съгласието (чл. 7, ал. 1 от ОРЗД); датата му се записва в „Членове“ → „Запиши съгласието“.
/// </summary>
public static class ConsentForm
{
    public static bool Print(OrganizationInfo org, int memberNumber, string fullName)
    {
        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true) return false;
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(56, 48, 56, 48),
            ColumnWidth = double.PositiveInfinity,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 11.5,
            LineHeight = 17,
        };
        var contacts = string.Join(", ", new[] { org.Eik.Length > 0 ? "ЕИК " + org.Eik : "", org.Address, org.City, org.Email, org.Phone }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        doc.Blocks.Add(P(org.Name, 13, FontWeights.SemiBold, TextAlignment.Center));
        if (contacts.Length > 0) doc.Blocks.Add(P(contacts, 10, FontWeights.Normal, TextAlignment.Center, Brushes.DimGray));
        doc.Blocks.Add(P("ДЕКЛАРАЦИЯ ЗА СЪГЛАСИЕ", 16, FontWeights.Bold, TextAlignment.Center, margin: new Thickness(0, 14, 0, 0)));
        doc.Blocks.Add(P("за обработване на лични данни за електронната членска карта в мобилното приложение „Читалище Яворец“",
            11.5, FontWeights.Normal, TextAlignment.Center));

        var who = new Paragraph { Margin = new Thickness(0, 12, 0, 6) };
        who.Inlines.Add(new Run("Долуподписаният/ата "));
        who.Inlines.Add(new Bold(new Run(fullName)));
        who.Inlines.Add(new Run($", член на читалището с членски № {memberNumber},"));
        doc.Blocks.Add(who);

        doc.Blocks.Add(P($"давам съгласие {org.Name} (администратор на лични данни) да изпраща на сървъра си chyavorec.org " +
                         "(хостван при Vercel Inc.) следните мои данни, за да виждам членската си карта и членския си внос в мобилното приложение:"));
        doc.Blocks.Add(List(
            "членски номер, имена, вид членство и дата на приемане;",
            "платените години на членския внос (година, сума, дата на плащане);",
            "хеш на ПИН-а за вход (самият ПИН не се пази никъде)."));
        doc.Blocks.Add(P("Не се изпращат ЕГН, адрес, телефон и имейл. Данните на сървъра се пазят шифровани и се изтриват при оттегляне на " +
                         "съгласието или при прекратяване на членството – при следващото изпращане от програмата на читалището."));
        doc.Blocks.Add(P("Известно ми е, че:", weight: FontWeights.SemiBold));
        doc.Blocks.Add(List(
            "съгласието е доброволно – отказът не засяга членството ми;",
            "мога да го оттегля по всяко време в читалището; оттеглянето не засяга законността на обработването дотогава;",
            "имам право на достъп, коригиране и изтриване на данните и на жалба до Комисията за защита на личните данни (www.cpdp.bg);",
            "подробности: chyavorec.org/app-privacy; инструкции за вход: chyavorec.org/chlenska-karta."));

        doc.Blocks.Add(SignLine("Дата: ...................................", "Подпис: ......................................................"));

        doc.Blocks.Add(P("Попълва се само за член под 14 години – съгласието дава родител или настойник:", 10.5, FontWeights.SemiBold,
            margin: new Thickness(0, 18, 0, 4)));
        doc.Blocks.Add(P("Имена на родителя/настойника: ...........................................................................................", 10.5));
        doc.Blocks.Add(SignLine("Дата: ...................................", "Подпис: ......................................................", 10.5));

        doc.Blocks.Add(P("Съгласието е записано в CHITALIUM на ......................... от ......................................................",
            9.5, FontWeights.Normal, foreground: Brushes.DimGray, margin: new Thickness(0, 20, 0, 0)));
        dlg.PrintDocument(((IDocumentPaginatorSource)doc).DocumentPaginator, $"Съгласие – членски № {memberNumber}");
        return true;
    }

    private static Paragraph P(string text, double size = 11.5, FontWeight? weight = null, TextAlignment align = TextAlignment.Left,
        Brush? foreground = null, Thickness? margin = null) =>
        new(new Run(text))
        {
            FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextAlignment = align,
            Foreground = foreground ?? Brushes.Black, Margin = margin ?? new Thickness(0, 0, 0, 6),
        };

    private static List List(params string[] items)
    {
        var list = new List { MarkerStyle = TextMarkerStyle.Disc, Margin = new Thickness(18, 0, 0, 6), Padding = new Thickness(0) };
        foreach (var i in items) list.ListItems.Add(new ListItem(new Paragraph(new Run(i)) { Margin = new Thickness(0, 0, 0, 2) }));
        return list;
    }

    private static Paragraph SignLine(string left, string right, double size = 11.5)
    {
        var p = new Paragraph { FontSize = size, Margin = new Thickness(0, 16, 0, 0) };
        p.Inlines.Add(new Run(left));
        p.Inlines.Add(new Run("        "));
        p.Inlines.Add(new Run(right));
        return p;
    }
}
