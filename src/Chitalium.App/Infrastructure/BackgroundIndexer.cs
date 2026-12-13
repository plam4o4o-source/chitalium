using Chitalium.Services;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Обработва във фонов режим прикачените файлове, които чакат текст за търсене (вкл. разпознаване на текст – секунди на страница).
/// Едновременно работи само една обработка; ако междувременно има нови файлове, тя се повтаря.
/// </summary>
public sealed class BackgroundIndexer(AttachmentService files, ILogger<BackgroundIndexer> log)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _again;

    public void Kick() => _ = RunAsync();

    private async Task RunAsync()
    {
        if (!await _gate.WaitAsync(0))
        {
            _again = true;
            return;
        }
        try
        {
            do
            {
                _again = false;
                var done = await Task.Run(() => files.IndexPendingAsync());
                if (done > 0) log.LogInformation("Обработени за търсене по съдържание: {Count} файла", done);
            } while (_again);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Обработката на файловете за търсене е неуспешна");
        }
        finally
        {
            _gate.Release();
        }
    }
}
