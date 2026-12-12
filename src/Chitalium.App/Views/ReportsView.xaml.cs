using System.Windows.Controls;
using System.Windows.Data;

namespace Chitalium.App.Views;

public partial class ReportsView : UserControl
{
    public ReportsView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Колоните на справките имат имена като „Рег. №“. Точката в пътя на привързването WPF тълкува като
    /// достъп до свойство, затова колоните се привързват чрез индексатор на реда: [Рег. №].
    /// </summary>
    private void OnAutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (e.Column is DataGridBoundColumn bound)
            bound.Binding = new Binding($"[{e.PropertyName}]");
        e.Column.Header = e.PropertyName;
        if (e.Column is DataGridTextColumn text && TryFindResource("CellText") is System.Windows.Style style)
            text.ElementStyle = style;
    }
}
