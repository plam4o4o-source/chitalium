using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.App.Views;

public enum AccessSetupMode
{
    /// <summary>Нова инсталация: паролата на администратора (или изричен избор за работа без парола).</summary>
    FirstRun,
    /// <summary>Програмата досега е стартирала без парола – еднократен избор след обновяването.</summary>
    Choice,
    /// <summary>Включване на входа от „Настройки“.</summary>
    Enable,
    /// <summary>Забравена парола – с кода за възстановяване.</summary>
    Recover
}

/// <summary>Задаване на парола за вход и показване на кода за възстановяване.</summary>
public partial class AccessSetupWindow : Window
{
    private readonly AccessControlService _access;
    private readonly IDialogService _dialogs;
    private readonly AccessSetupMode _mode;
    private readonly string? _userName;
    private bool _busy;

    /// <summary>Избран е режим без парола (само при първо стартиране и при еднократния избор).</summary>
    public bool SingleUserChosen { get; private set; }
    /// <summary>Паролата е зададена (прозорецът може да е затворен и от показания код).</summary>
    public bool PasswordSet { get; private set; }
    /// <summary>Чия парола е сменена при възстановяване.</summary>
    public string? RecoveredUser { get; private set; }

    public AccessSetupWindow(AccessControlService access, IDialogService dialogs, AccessSetupMode mode, string? userName = null)
    {
        InitializeComponent();
        ThemeManager.ScaleWindow(this);
        _access = access;
        _dialogs = dialogs;
        _mode = mode;
        _userName = userName;
        (TitleText.Text, Hint.Text) = mode switch
        {
            AccessSetupMode.FirstRun => ("Задайте парола за администратора",
                $"CHITALIUM пази лични данни на членовете и финансови документи, затова входът е с парола. Потребителското име е „{UserService.DefaultAdminName}“; останалите служители се добавят от „Потребители и права“."),
            AccessSetupMode.Choice => ("Да се заключва ли програмата с парола?",
                $"Досега CHITALIUM се отваряше без парола – всеки, който седне на компютъра, вижда личните данни на членовете и касата. Препоръчваме да зададете парола сега. Потребителското ви име е „{userName}“."),
            AccessSetupMode.Recover => ("Забравена парола", "Въведете кода за възстановяване, който сте записали, и нова парола за администратора."),
            _ => ("Включване на входа с парола", $"От следващото стартиране програмата ще иска потребител и парола. Потребителското ви име е „{userName}“.")
        };
        CodePanel.Visibility = mode == AccessSetupMode.Recover ? Visibility.Visible : Visibility.Collapsed;
        SingleUserButton.Visibility = mode is AccessSetupMode.FirstRun or AccessSetupMode.Choice ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Content = mode switch { AccessSetupMode.FirstRun => "Изход", AccessSetupMode.Choice => "По-късно", _ => "Отказ" };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Loaded += (_, _) => (mode == AccessSetupMode.Recover ? (IInputElement)CodeBox : NewBox).Focus();
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (NewBox.Password != RepeatBox.Password)
        {
            ShowError("Паролата и повторението не съвпадат.");
            return;
        }
        await RunAsync(async () =>
        {
            string code;
            switch (_mode)
            {
                case AccessSetupMode.FirstRun:
                    code = await _access.CompleteFirstRunAsync(NewBox.Password);
                    break;
                case AccessSetupMode.Recover:
                    (RecoveredUser, code) = await _access.ResetPasswordAsync(CodeBox.Text, NewBox.Password, _userName);
                    break;
                default:
                    code = await _access.EnableLoginAsync(NewBox.Password);
                    break;
            }
            PasswordSet = true;
            ShowCode(code);
        });
    }

    /// <summary>Показва новия код; паролите се изчистват от полетата.</summary>
    internal void ShowCode(string code)
    {
        NewBox.Clear();
        RepeatBox.Clear();
        TitleText.Text = "Код за възстановяване";
        CodeText.Text = code;
        PasswordPanel.Visibility = Visibility.Collapsed;
        RecoveryPanel.Visibility = Visibility.Visible;
        SaveButton.IsDefault = false;
        DoneButton.Focus();
    }

    private async void OnSingleUser(object sender, RoutedEventArgs e)
    {
        if (_busy || !_dialogs.Confirm(
                "Програмата ще стартира направо като администратор. Всеки, който има достъп до този компютър, ще вижда и променя всички данни, " +
                "а историята няма да показва кой какво е направил.\n\nИзберете това само ако с компютъра работи един човек и Windows е с парола. " +
                "Входът може да се включи по-късно от „Настройки“.\n\nДа работи ли програмата без парола?",
                "Работа без парола", danger: true, yes: "Без парола")) return;
        await RunAsync(async () =>
        {
            if (_mode == AccessSetupMode.FirstRun) await _access.ChooseSingleUserAtFirstRunAsync();
            else await _access.EnableSingleUserAsync();
            SingleUserChosen = true;
            DialogResult = true;
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        _busy = true;
        SaveButton.IsEnabled = SingleUserButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is ValidationException or AccessDeniedException)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError("Грешка: " + Infrastructure.ErrorText.Describe(ex));
        }
        finally
        {
            _busy = false;
            SaveButton.IsEnabled = SingleUserButton.IsEnabled = true;
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CodeText.Text);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException)
        {
            CodeText.Focus();
            CodeText.SelectAll(); // клипбордът е зает от друга програма – текстът остава избран за Ctrl+C
        }
    }

    private void OnDone(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>Докато паролата се записва, прозорецът не се затваря (Alt+F4) – резултатът трябва да се види.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy && !SingleUserChosen) e.Cancel = true;
        base.OnClosing(e);
    }
}
