using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Chitalium.App.Infrastructure;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _skipPrompt;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += async (_, _) =>
        {
            ApplyTitleBarTheme();
            await vm.InitializeAsync();
        };
        vm.ThemeChanged += ApplyTitleBarTheme;
        ApplyScale();
        ThemeManager.ScaleChanged += ApplyScale;
        Closed += (_, _) => ThemeManager.ScaleChanged -= ApplyScale;
        InputBindings.Add(new KeyBinding(new RelayCommandAdapter(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }), Key.F, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.OpenPaletteCommand, Key.K, ModifierKeys.Control));
    }

    /// <summary>„Едър текст“: целият интерфейс се мащабира (текст, бутони, таблици).</summary>
    private void ApplyScale() =>
        Root.LayoutTransform = Math.Abs(ThemeManager.Scale - 1) < 0.01 ? Transform.Identity : new ScaleTransform(ThemeManager.Scale, ThemeManager.Scale);

    public void CloseWithoutPrompt()
    {
        _skipPrompt = true;
        _vm.ThemeChanged -= ApplyTitleBarTheme;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_skipPrompt && _vm.CurrentPage is { HasUnsavedChanges: true } &&
            !_vm.Dialogs.Confirm("Имате незаписани промени. Да затворите ли програмата въпреки това?", "Незаписани промени", danger: true, yes: "Затвори"))
            e.Cancel = true;
        base.OnClosing(e);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Тъмна заглавна лента на Windows 10/11 при тъмна тема.</summary>
    private void ApplyTitleBarTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = ThemeManager.Current == ThemeManager.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            // Windows 11: заоблени ъгли и фон Mica в заглавната лента (на Windows 10 атрибутите се пренебрегват).
            var round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            var mica = 2; // DWMSBT_MAINWINDOW
            DwmSetWindowAttribute(hwnd, 38, ref mica, sizeof(int));
        }
        catch (Exception)
        {
            // По-стари версии на Windows не поддържат атрибута.
        }
    }
}

internal sealed class RelayCommandAdapter(Action action) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => action();
}
