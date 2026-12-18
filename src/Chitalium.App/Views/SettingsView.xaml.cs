using System.Windows.Controls;

namespace Chitalium.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // След запис/зареждане на настройките полето за парола се изчиства (паролата остава само шифрована).
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is ViewModels.SettingsViewModel vm)
                vm.PropertyChanged += (_, a) =>
                {
                    if (a.PropertyName == nameof(ViewModels.SettingsViewModel.MailStatus) && MailPasswordBox.Password.Length > 0) MailPasswordBox.Clear();
                    if (a.PropertyName == nameof(ViewModels.SettingsViewModel.CardStatus) && CardKeyBox.Password.Length > 0) CardKeyBox.Clear();
                };
        };
    }

    private void OnCardKeyChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.SettingsViewModel vm) vm.CardKey = CardKeyBox.Password;
    }

    private void OnMailPasswordChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.SettingsViewModel vm) vm.MailPassword = MailPasswordBox.Password;
    }
}
