using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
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
        // При 200 % мащаб работната област е по-малка от най-малкия размер на прозореца и част от него остава извън екрана.
        var area = ThemeManager.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        vm.ThemeChanged += OnThemeChanged;
        vm.ThemeChanging += CaptureForFade;
        vm.Toasts.Items.CollectionChanged += OnToastsChanged;
        ApplyScale();
        SizeChanged += (_, _) => ApplyCompact();
        PageScroll.SizeChanged += (_, _) => PageHost.Width = Math.Max(PageScroll.ActualWidth, MinPageWidth);
        ThemeManager.ScaleChanged += ApplyScale;
        // Моделът живее колкото програмата, а прозорецът се сменя при всеки нов вход.
        Closed += (_, _) =>
        {
            ThemeManager.ScaleChanged -= ApplyScale;
            vm.ThemeChanged -= OnThemeChanged;
            vm.ThemeChanging -= CaptureForFade;
            vm.Toasts.Items.CollectionChanged -= OnToastsChanged;
        };
        InputBindings.Add(new KeyBinding(new RelayCommandAdapter(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }), Key.F, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.OpenPaletteCommand, Key.K, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.LockCommand, Key.L, ModifierKeys.Control));
    }

    /// <summary>„Едър текст“: целият интерфейс се мащабира (текст, бутони, таблици).</summary>
    private void ApplyScale()
    {
        Root.LayoutTransform = Math.Abs(ThemeManager.Scale - 1) < 0.01 ? Transform.Identity : new ScaleTransform(ThemeManager.Scale, ThemeManager.Scale);
        ApplyCompact();
    }

    private const double MinPageWidth = 840;
    /// <summary>Под тази полезна ширина страничната лента показва само иконите.</summary>
    private const double CompactBelow = 1120;

    private void ApplyCompact()
    {
        var width = (ActualWidth > 0 ? ActualWidth : Width) / ThemeManager.Scale;
        var compact = width < CompactBelow;
        if (compact == Ui.GetCompact(Sidebar)) return;
        Ui.SetCompact(Sidebar, compact);
        SidebarColumn.Width = new GridLength(compact ? 68 : 272);
        BrandText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Brand.Margin = compact ? new Thickness(15, 16, 0, 12) : new Thickness(20, 16, 16, 12);
        SidebarFooter.Margin = compact ? new Thickness(10, 8, 10, 14) : new Thickness(14, 8, 14, 14);
        DemoCard.MaxHeight = compact ? 0 : double.PositiveInfinity;
        DemoCard.Padding = compact ? new Thickness(0) : new Thickness(12, 8, 12, 8);
        VersionLabel.Text = compact ? "" : "Версия ";
        OrgText.MaxWidth = compact ? 220 : 380;
    }

    // ---------------------------------------------------------------- преход при смяна на темата

    private void CaptureForFade()
    {
        if (ThemeManager.ReducedMotion || !IsVisible || Root.ActualWidth < 1) return;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            // Картината на Root включва и мащаба за едър текст.
            var size = new Size(Root.ActualWidth * ThemeManager.Scale, Root.ActualHeight * ThemeManager.Scale);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Background, null, new Rect(size));
                dc.DrawRectangle(new VisualBrush(Root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
            }
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX), (int)Math.Ceiling(size.Height * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(visual);
            bmp.Freeze();
            ThemeFade.BeginAnimation(OpacityProperty, null);
            ThemeFade.Source = bmp;
            ThemeFade.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is OutOfMemoryException or ArgumentException or COMException)
        {
            ClearFade(); // без преход – темата просто се сменя
        }
    }

    private void OnThemeChanged()
    {
        ApplyTitleBarTheme();
        if (ThemeFade.Source is null) return;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260));
        fade.Completed += (_, _) => ClearFade();
        ThemeFade.BeginAnimation(OpacityProperty, fade);
    }

    private void ClearFade()
    {
        ThemeFade.Source = null;
        ThemeFade.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- известия и търсене

    /// <summary>Известието не получава фокус – екранният четец го прочита само ако му бъде подадено.</summary>
    private void OnToastsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var t in e.NewItems?.OfType<Toast>() ?? []) ScreenReader.Announce(this, t.Message);
    }

    private void OnToastEnter(object sender, MouseEventArgs e) => SetHover(sender, true);
    private void OnToastLeave(object sender, MouseEventArgs e) => SetHover(sender, false);

    private static void SetHover(object sender, bool hover)
    {
        if (sender is FrameworkElement { DataContext: Toast t }) t.IsHovered = hover;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when _vm.SearchText.Length > 0:
                _vm.SearchText = "";
                break;
            case Key.Enter when _vm.IsSearchOpen:
                _vm.OpenFirstHit();
                break;
            case Key.Down when _vm.IsSearchOpen && SearchList.Items.Count > 0:
                SearchList.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    public void CloseWithoutPrompt()
    {
        _skipPrompt = true;
        _vm.ThemeChanged -= OnThemeChanged;
        _vm.ThemeChanging -= CaptureForFade;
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
