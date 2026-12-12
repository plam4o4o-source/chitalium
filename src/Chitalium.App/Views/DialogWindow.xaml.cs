using System.Windows;
using System.Windows.Input;
using Chitalium.App.Infrastructure;

namespace Chitalium.App.Views;

public partial class DialogWindow : Window
{
    public DialogWindow(string title, string message, DialogKind kind, string yes, string? no)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        YesButton.Content = yes;
        if (no is null) NoButton.Visibility = Visibility.Collapsed;
        else NoButton.Content = no;

        var (icon, tone) = kind switch
        {
            DialogKind.Question => (Icons.Info, "blue"),
            DialogKind.Warning => (Icons.Warning, "amber"),
            DialogKind.Danger => (Icons.Error, "red"),
            _ => (Icons.Info, "blue")
        };
        IconText.Text = icon;
        IconBg.Background = (System.Windows.Media.Brush)new StatusBrushConverter().Convert(tone, typeof(object), null, null!);
        IconText.Foreground = (System.Windows.Media.Brush)new StatusBrushConverter { Foreground = true }.Convert(tone, typeof(object), null, null!);
        if (kind == DialogKind.Danger && no is not null) YesButton.Style = (Style)FindResource("Btn.Primary");
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
    }

    private void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnNo(object sender, RoutedEventArgs e) => DialogResult = false;
}
