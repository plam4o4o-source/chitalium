using System.Windows;
using System.Windows.Input;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.App.Views;

public partial class LoginWindow : Window
{
    private readonly UserService _users;
    private readonly AccessControlService _access;
    private readonly Infrastructure.IDialogService _dialogs;

    public User? User { get; private set; }

    public LoginWindow(UserService users, AccessControlService access, Infrastructure.IDialogService dialogs, AppInfo app)
    {
        InitializeComponent();
        // Украсата се движи непрекъснато и собствената ѝ скорост не зависи от „По-малко анимации“ – затова тук се спира изрично.
        if (Infrastructure.ThemeManager.ReducedMotion) Triggers.Clear();
        Infrastructure.ThemeManager.ScaleWindow(this);
        _users = users;
        _access = access;
        _dialogs = dialogs;
        VersionText.Text = "Версия " + app.Version;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Loaded += async (_, _) =>
        {
            UserBox.Focus();
            if (await users.HasOnlyDefaultAdminAsync())
            {
                FirstRunHint.Visibility = Visibility.Visible;
                UserBox.Text = UserService.DefaultAdminName;
                PassBox.Focus();
            }
        };
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UserBox.Text) || PassBox.Password.Length == 0)
        {
            ShowError("Въведете потребителско име и парола.");
            return;
        }
        LoginButton.IsEnabled = false;
        try
        {
            var (user, error) = await _users.LoginAsync(UserBox.Text, PassBox.Password);
            if (user is null)
            {
                ShowError(error ?? "Неуспешен вход.");
                PassBox.Clear();
                PassBox.Focus();
                return;
            }
            User = user;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowError("Грешка при вход: " + ex.Message);
        }
        finally
        {
            LoginButton.IsEnabled = true;
        }
    }

    private async void OnForgotten(object sender, RoutedEventArgs e)
    {
        if (!await _access.HasRecoveryCodeAsync())
        {
            _dialogs.Info("За тази програма още не е създаден код за възстановяване.\n\n" +
                          "Нова парола може да ви зададе друг администратор от „Потребители и права“. Ако няма друг администратор, " +
                          "потърсете поддръжка – данните ви не са загубени.", "Забравена парола");
            return;
        }
        var w = new AccessSetupWindow(_access, _dialogs, AccessSetupMode.Recover, UserBox.Text) { Owner = this };
        w.ShowDialog();
        if (!w.PasswordSet) return;
        ErrorBox.Visibility = Visibility.Collapsed;
        UserBox.Text = w.RecoveredUser ?? UserBox.Text;
        PassBox.Focus();
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorBox.Visibility = Visibility.Visible;
    }

    private void OnClose(object sender, RoutedEventArgs e) => DialogResult = false;
}
