using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class CommandPaletteWindow : Window
{
    private readonly CommandPaletteViewModel _vm;
    private bool _closing;

    public CommandPaletteWindow(CommandPaletteViewModel vm)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        DataContext = _vm = vm;
        vm.SelectFirst();
        Loaded += (_, _) => QueryBox.Focus();
        Deactivated += (_, _) => SafeClose();
        PreviewKeyDown += OnKey;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: SafeClose(); e.Handled = true; break;
            case Key.Down: _vm.Move(1); List.ScrollIntoView(_vm.Selected); e.Handled = true; break;
            case Key.Up: _vm.Move(-1); List.ScrollIntoView(_vm.Selected); e.Handled = true; break;
            case Key.Enter: Run(); e.Handled = true; break;
        }
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListBoxItem) Run();
    }

    private void Run()
    {
        var item = _vm.Selected;
        if (item is null) return;
        SafeClose();
        // Командата се изпълнява след затварянето, за да не остава прозорецът над новия раздел.
        Owner?.Dispatcher.BeginInvoke(async () => await item.Run());
    }

    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }
}
