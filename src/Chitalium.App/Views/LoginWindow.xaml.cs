using System.Windows;
using System.Windows.Input;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.App.Views;

public partial class LoginWindow : Window
{
    private readonly UserService _users;

    public User? User { get; private set; }

    public LoginWindow(UserService users, AppInfo app)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        _users = users;
        VersionText.Text = "Версия " + app.Version;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Loaded += async (_, _) =>
        {
            UserBox.Focus();
            var all = await users.GetAllAsync();
            if (all.Count == 1 && all[0].MustChangePassword && all[0].UserName == UserService.DefaultAdminName)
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

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorBox.Visibility = Visibility.Visible;
    }

    private void OnClose(object sender, RoutedEventArgs e) => DialogResult = false;
}
