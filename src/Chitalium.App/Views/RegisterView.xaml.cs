using System.Windows;
using System.Windows.Controls;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Views;

public partial class RegisterView : UserControl
{
    public RegisterView()
    {
        InitializeComponent();
    }

    /// <summary>Прикачване на файлове чрез плъзгане с мишката.</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not RegisterViewModel vm || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        // Писмо (.eml), пуснато във входящия регистър без отворен документ, се регистрира като нов входящ документ.
        if (vm.IsIncoming && !vm.HasCurrent && files.Length > 0 && files.All(Chitalium.Reports.EmailImportService.IsEmail))
            await vm.ImportEmailsAsync(files);
        else
            await vm.AttachFilesAsync(files);
    }

    /// <summary>Плъзгане на писмо (.eml) върху празния панел на входящия регистър.</summary>
    private async void OnDropEmail(object sender, DragEventArgs e)
    {
        if (DataContext is RegisterViewModel { IsIncoming: true } vm && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            if (files.Any(Chitalium.Reports.EmailImportService.IsEmail)) await vm.ImportEmailsAsync(files);
            else vm.ShowDropHint();
        }
    }
}
