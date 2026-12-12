using System.Windows;
using System.Windows.Controls;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class GeneratorView : UserControl
{
    public GeneratorView()
    {
        InitializeComponent();
    }

    private void OnExternalDrop(object sender, DragEventArgs e)
    {
        if (DataContext is GeneratorViewModel vm && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            vm.DropExternal(files[0]);
    }
}
