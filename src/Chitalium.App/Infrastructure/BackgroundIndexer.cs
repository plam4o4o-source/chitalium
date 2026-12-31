using Chitalium.Services;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Обработва във фонов режим прикачените файлове, които чакат текст за търсене (вкл. разпознаване на текст – секунди на страница).
/// Едновременно работи само една обработка; ако междувременно има нови файлове, тя се повтаря. Прекъсната (от потребителя
/// или при изход) оставя недовършения файл „чакащ“ – при следващото пускане той се обработва отначало.
/// </summary>
public sealed class BackgroundIndexer(AttachmentService files, ILogger<BackgroundIndexer> log) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _run;
    private volatile bool _again;

    public bool IsRunning { get; private set; }
    /// <summary>Спряна от потребителя – до „Продължи“ или следващото стартиране.</summary>
    public bool IsPaused { get; private set; }

    /// <summary>Напредък или край; идва от фонова нишка.</summary>
    public event Action? Changed;

    public void Kick()
    {
        if (!IsPaused) _ = RunAsync();
    }

    public void Pause()
    {
        IsPaused = true;
        _run?.Cancel();
        Changed?.Invoke();
    }

    public void Resume()
    {
        IsPaused = false;
        Kick();
    }

    private async Task RunAsync()
    {
        if (!await _gate.WaitAsync(0))
        {
            _again = true;
            return;
        }
        try
        {
            var run = _run = new CancellationTokenSource();
            do
            {
                _again = false;
                IsRunning = true;
                var done = await Task.Run(() => files.IndexPendingAsync(new Report(this), run.Token));
                if (done > 0) log.LogInformation("Обработени за търсене по съдържание: {Count} файла", done);
            } while (_again && !run.IsCancellationRequested);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Обработката на файловете за търсене е неуспешна");
        }
        finally
        {
            _run = null;
            IsRunning = false;
            _gate.Release();
            Changed?.Invoke();
        }
        if (_again) Kick(); // нов файл или „Продължи“, дошли докато спряната обработка е довършвала страницата си
    }

    public void Dispose()
    {
        IsPaused = true;
        _run?.Cancel();
    }

    private sealed class Report(BackgroundIndexer owner) : IProgress<int>
    {
        void IProgress<int>.Report(int value) => owner.Changed?.Invoke();
    }
}
