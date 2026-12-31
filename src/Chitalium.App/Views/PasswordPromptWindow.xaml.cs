using System.Windows;
using System.Windows.Input;

namespace Chitalium.App.Views;

/// <summary>Парола за криптиран архив – въвеждане на съществуваща или задаване на нова.</summary>
public partial class PasswordPromptWindow : Window
{
    private readonly Func<string, string?>? _validateNew;

    public string? Password { get; private set; }

    /// <param name="validateNew">Проверка на нова парола (връща грешката или null); null – въвежда се съществуваща парола.</param>
    public PasswordPromptWindow(string title, string hint, Func<string, string?>? validateNew)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        _validateNew = validateNew;
        Title = TitleText.Text = title;
        Hint.Text = hint;
        if (validateNew is null) RepeatPanel.Visibility = Visibility.Collapsed;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Loaded += (_, _) => PassBox.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var error = PassBox.Password.Length == 0 ? "Въведете паролата."
            : _validateNew is null ? null
            : _validateNew(PassBox.Password)
              ?? (PassBox.Password != RepeatBox.Password ? "Паролата и повторението не съвпадат."
                  : Written.IsChecked != true ? "Запишете паролата и отбележете това. Ако бъде забравена, копието не може да бъде отворено от никого – и от нас." : null);
        if (error is not null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        Password = PassBox.Password;
        DialogResult = true;
    }
}
