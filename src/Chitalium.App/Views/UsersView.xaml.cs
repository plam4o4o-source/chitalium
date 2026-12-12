using System.Windows.Controls;
using System.ComponentModel;
using System.Windows;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class UsersView : UserControl
{
    public UsersView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged o) o.PropertyChanged -= OnVmChanged;
            if (e.NewValue is INotifyPropertyChanged n) n.PropertyChanged += OnVmChanged;
        };
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is UsersViewModel vm && vm.NewPassword != NewPasswordBox.Password)
            vm.NewPassword = NewPasswordBox.Password;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Паролата не се пази в изгледа след запис или смяна на избрания потребител.
        if (e.PropertyName == nameof(UsersViewModel.NewPassword) && sender is UsersViewModel { NewPassword: "" } && NewPasswordBox.Password.Length > 0)
            NewPasswordBox.Clear();
    }
}
