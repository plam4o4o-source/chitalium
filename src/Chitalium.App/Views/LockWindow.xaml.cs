using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.App.Views;

/// <summary>
/// Заключена програма: отворената страница и незаписаното остават, но не се виждат, докато вписаният потребител
/// не въведе паролата си. Прозорецът не се затваря по друг начин (освен при изключване на Windows).
/// </summary>
public partial class LockWindow : Window
{
    private readonly UserService _users;
    private readonly Func<bool> _confirmSwitch;
    private bool _allowClose;

    public bool Unlocked { get; private set; }
    public bool SwitchUser { get; private set; }

    public LockWindow(UserService users, User user, bool afterInactivity, Func<bool> confirmSwitch)
    {
        InitializeComponent();
        ThemeManager.ScaleWindow(this);
        _users = users;
        _confirmSwitch = confirmSwitch;
        Hint.Text = (afterInactivity ? "Програмата се заключи, защото компютърът не е използван. " : "") +
                    $"Въведете паролата на {user.FullName} ({user.UserName}). Незаписаното не е изгубено.";
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Loaded += (_, _) => PassBox.Focus();
        Activated += (_, _) => PassBox.Focus();
    }

    private async void OnUnlock(object sender, RoutedEventArgs e)
    {
        if (PassBox.Password.Length == 0)
        {
            ShowError("Въведете паролата си.");
            return;
        }
        UnlockButton.IsEnabled = SwitchButton.IsEnabled = false;
        try
        {
            if (await _users.UnlockAsync(PassBox.Password) is { } error)
            {
                ShowError(error);
                PassBox.Clear();
                PassBox.Focus();
                return;
            }
            Unlocked = true;
            ForceClose();
        }
        catch (Exception ex)
        {
            ShowError("Грешка: " + Infrastructure.ErrorText.Describe(ex));
        }
        finally
        {
            UnlockButton.IsEnabled = SwitchButton.IsEnabled = true;
        }
    }

    private void OnSwitch(object sender, RoutedEventArgs e)
    {
        if (!_confirmSwitch()) return;
        SwitchUser = true;
        ForceClose();
    }

    /// <summary>При изключване на Windows и при затваряне на програмата.</summary>
    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
        base.OnClosing(e);
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
