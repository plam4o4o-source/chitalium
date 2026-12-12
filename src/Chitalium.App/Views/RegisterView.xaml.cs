using System.Windows;
using System.Windows.Controls;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class RegisterView : UserControl
{
    public RegisterView()
    {
        InitializeComponent();
    }

    /// <summary>Прикачване на файлове чрез плъзгане с мишката.</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is RegisterViewModel vm && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            await vm.AttachFilesAsync(files);
    }
}
