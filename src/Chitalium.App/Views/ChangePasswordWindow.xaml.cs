using System.Windows;
using System.Windows.Input;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.App.Views;

public partial class ChangePasswordWindow : Window
{
    private readonly UserService _users;
    private readonly User _user;

    public ChangePasswordWindow(UserService users, User user, bool forced)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        _users = users;
        _user = user;
        Hint.Text = forced
            ? "За сигурност на данните трябва да зададете своя лична парола, преди да продължите."
            : $"Потребител: {user.FullName} ({user.UserName})";
        CancelButton.Content = forced ? "Изход" : "Отказ";
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Loaded += (_, _) => OldBox.Focus();
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (NewBox.Password != RepeatBox.Password)
        {
            ShowError("Новата парола и повторението не съвпадат.");
            return;
        }
        try
        {
            await _users.ChangePasswordAsync(_user.Id, OldBox.Password, NewBox.Password);
            DialogResult = true;
        }
        catch (ValidationException ex)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError("Грешка: " + ErrorMessage.Describe(ex));
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
