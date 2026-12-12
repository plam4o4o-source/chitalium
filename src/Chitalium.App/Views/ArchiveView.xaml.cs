using System.Windows.Controls;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class ArchiveView : UserControl
{
    public ArchiveView()
    {
        InitializeComponent();
    }

    private void OnTreeSelected(object sender, System.Windows.RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is ArchiveViewModel vm)
            vm.SelectedNode = e.NewValue as ArchiveNode;
    }
}
