using System.Windows;
using System.Windows.Input;
using Chitalium.App.Infrastructure;

namespace Chitalium.App.Views;

public partial class DialogWindow : Window
{
    public DialogWindow(string title, string message, DialogKind kind, string yes, string? no)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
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
        if (kind == DialogKind.Danger && no is not null)
        {
            // Необратимо действие: червен бутон, а Enter избира безопасния отговор.
            YesButton.SetResourceReference(BackgroundProperty, "Brush.Danger");
            YesButton.SetResourceReference(BorderBrushProperty, "Brush.Danger");
            YesButton.IsDefault = false;
            NoButton.IsDefault = true;
        }
        Loaded += (_, _) =>
        {
            (NoButton.IsDefault ? NoButton : YesButton).Focus();
            ScreenReader.Announce(this, message);
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
    }

    private void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnNo(object sender, RoutedEventArgs e) => DialogResult = false;
}
