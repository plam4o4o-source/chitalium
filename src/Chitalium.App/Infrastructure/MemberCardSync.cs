using Chitalium.Services;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Фонова синхронизация на електронната членска карта: на всеки 15 минути и веднага след промяна в „Членове“
/// (съгласие, ПИН, плащане, отписване). Неизменен регистър не се изпраща наново (виж <see cref="MemberCardService.SyncAsync"/>).
/// Едновременно работи само една синхронизация; ако междувременно има промяна, тя се повтаря.
/// </summary>
public sealed class MemberCardSync(MemberCardService cards, ILogger<MemberCardSync> log)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _again;
    private PeriodicTimer? _timer;

    /// <summary>Резултатът от последната синхронизация (за „Настройки“).</summary>
    public event Action<MemberCardSyncResult>? Completed;

    public void Start()
    {
        if (_timer is not null) return;
        _timer = new PeriodicTimer(Interval);
        var timer = _timer;
        Kick();
        _ = Task.Run(async () =>
        {
            while (await timer.WaitForNextTickAsync()) Kick();
        });
    }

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
                var r = await Task.Run(() => cards.SyncAsync());
                if (r.Outcome == MemberCardSyncOutcome.Sent) log.LogInformation("Електронна членска карта: изпратени {Count} членове", r.Members);
                else if (r.Outcome == MemberCardSyncOutcome.Failed) log.LogWarning("Електронна членска карта: {Message}", r.Message);
                if (r.Outcome is MemberCardSyncOutcome.Sent or MemberCardSyncOutcome.Failed) Completed?.Invoke(r);
            } while (_again);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Синхронизацията на електронната членска карта е неуспешна");
        }
        finally
        {
            _gate.Release();
        }
    }
}
