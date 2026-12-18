using System.Windows.Controls;

namespace Chitalium.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // След успешен запис полетата за тайни се изчистват винаги (тайната остава само шифрована).
        // По-рано се чистеха само при промяна на текста за състоянието – при същия текст старият
        // ключ оставаше в полето и новият, поставен след него, се долепяше към стария.
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ViewModels.SettingsViewModel old)
            {
                old.CardKeyCleared -= ClearCardKeyBox;
                old.MailPasswordCleared -= ClearMailPasswordBox;
            }
            if (e.NewValue is ViewModels.SettingsViewModel vm)
            {
                vm.CardKeyCleared += ClearCardKeyBox;
                vm.MailPasswordCleared += ClearMailPasswordBox;
            }
        };
    }

    private void ClearCardKeyBox() { if (CardKeyBox.Password.Length > 0) CardKeyBox.Clear(); }

    private void ClearMailPasswordBox() { if (MailPasswordBox.Password.Length > 0) MailPasswordBox.Clear(); }

    private void OnCardKeyChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.SettingsViewModel vm) vm.CardKey = CardKeyBox.Password;
    }

    private void OnMailPasswordChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.SettingsViewModel vm) vm.MailPassword = MailPasswordBox.Password;
    }
}
