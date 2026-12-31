using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Дълго действие с индикатор и бутон „Прекъсни“. Една лента в основния прозорец – вижда се и ако страницата се смени.
/// </summary>
public sealed partial class LongOperation : ObservableObject
{
    private CancellationTokenSource? _cts;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private double _percent;
    /// <summary>Още няма отчетен напредък – лентата не показва измислен процент.</summary>
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private string _percentText = "";

    /// <summary>Изпълнява работата извън нишката на интерфейса. Извиква се само когато няма друго текущо действие.</summary>
    public async Task RunAsync(string title, Func<IProgress<double>, CancellationToken, Task> work, bool canCancel)
    {
        if (IsRunning) throw new InvalidOperationException("Вече се изпълнява: " + Title);
        using var cts = _cts = new CancellationTokenSource();
        (Title, Percent, PercentText, IsIndeterminate, CanCancel, IsRunning) = (title, 0, "", true, canCancel, true);
        // Progress<T> се създава тук, за да връща отчетите в нишката на интерфейса.
        var progress = new Progress<double>(value =>
        {
            if (_cts != cts) return;
            var percent = Math.Floor(Math.Clamp(value, 0, 1) * 100);
            if (percent <= Percent && !IsIndeterminate) return;
            IsIndeterminate = false;
            Percent = percent;
            PercentText = $"{percent:0} %";
        });
        try
        {
            await Task.Run(() => work(progress, cts.Token), cts.Token);
        }
        finally
        {
            _cts = null;
            IsRunning = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_cts is not { } cts) return;
        CanCancel = false;
        Title += " – прекъсва се…";
        cts.Cancel();
    }
}
