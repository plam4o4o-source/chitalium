using System.Windows;
using System.Windows.Input;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class SetupWizardWindow : Window
{
    private readonly SetupWizardViewModel _vm;

    public SetupWizardWindow(SetupWizardViewModel vm)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        DataContext = _vm = vm;
        vm.CloseRequested += done => DialogResult = done;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.TextBox) DragMove();
        };
    }

    private async void OnClose(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsDone) await _vm.SkipAsync();
        DialogResult = _vm.IsDone;
    }
}
