using System.Windows;
using System.Windows.Input;
using Chitalium.Services;
using Chitalium.Core;
using Chitalium.Reports;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Chitalium.App.Views;

public partial class MailFileChoice(Attachment attachment, bool selected) : ObservableObject
{
    public Attachment Attachment { get; } = attachment;
    public string Name => Attachment.FileName;
    [ObservableProperty] private bool _selected = selected;
}

/// <summary>Изпращане на документ по имейл: получател, тема, текст и избор на прикачените файлове.</summary>
public partial class SendEmailWindow : Window
{
    private readonly EmailSender _sender;
    private readonly Document _doc;
    private readonly List<MailFileChoice> _files;

    public SendEmailWindow(EmailSender sender, Document doc, string to, string signature)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        _sender = sender;
        _doc = doc;
        Hint.Text = $"Документ {doc.RegIndex}: {doc.Subject}";
        ToBox.Text = to;
        SubjectBox.Text = $"{doc.Subject} (изх. № {DocumentGenerator.NumberPart(doc.RegIndex)})";
        BodyBox.Text = $"Здравейте,\n\nИзпращаме Ви приложено писмо с изх. № {doc.RegIndex.TrimEnd('.')}.\n\nПоздрави,\n{signature}";
        _files = doc.Attachments.OrderBy(a => a.AddedAt).Select(a => new MailFileChoice(a, true)).ToList();
        FilesList.ItemsSource = _files;
        if (_files.Count == 0) NoFiles.Visibility = Visibility.Visible;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.TextBox) DragMove();
        };
        Loaded += (_, _) => (to.Length == 0 ? ToBox : BodyBox).Focus();
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        SendButton.IsEnabled = false;
        _sending = new CancellationTokenSource();
        SendButton.Content = "Изпращане…";
        try
        {
            await _sender.SendAsync(_doc, ToBox.Text, SubjectBox.Text, BodyBox.Text,
                _files.Where(f => f.Selected).Select(f => f.Attachment).ToList(), _sending.Token);
            _sending = null;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            ErrorText.Text = "Изпращането е прекъснато – писмото не е изпратено.";
            ErrorText.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is ValidationException or AccessDeniedException)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ErrorText.Text = "Писмото не е изпратено: " + ErrorMessage.Describe(ex);
            ErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            _sending = null;
            SendButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            SendButton.Content = "Изпрати";
        }
    }

    private CancellationTokenSource? _sending;

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_sending is null) DialogResult = false;
        else StopSending();
    }

    /// <summary>Прозорецът остава, докато стане ясно изпратено ли е писмото – иначе потребителят би го пратил втори път.</summary>
    private void StopSending()
    {
        CancelButton.IsEnabled = false;
        SendButton.Content = "Прекъсване…";
        _sending?.Cancel();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_sending is null) return;
        e.Cancel = true;
        StopSending();
    }
}
