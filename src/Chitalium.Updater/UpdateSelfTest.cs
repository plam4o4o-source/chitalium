using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;
using VelopackUpdateManager = Velopack.UpdateManager;

namespace Chitalium.Updater;

/// <summary>
/// Тест на реално обновяване (използва се само от CI): инсталираната програма проверява локална папка с версии,
/// изтегля новата (delta, ако има), проверява я със същия код като при клиентите и я прилага.
/// <code>Chitalium.exe --self-test-update &lt;папка&gt; &lt;канал&gt;</code>
/// Изходен код: 0 – обновяването е подготвено и ще се приложи след излизане; иначе – грешка.
/// </summary>
public static class UpdateSelfTest
{
    public const string Argument = "--self-test-update";

    public static async Task<int> RunAsync(string folder, string channel, TextWriter output)
    {
        var log = new ConsoleLogger(output);
        try
        {
            var mgr = new VelopackUpdateManager(new SimpleFileSource(new DirectoryInfo(folder)), new UpdateOptions { ExplicitChannel = channel });
            if (!mgr.IsInstalled)
            {
                output.WriteLine("ГРЕШКА: програмата не е инсталирана чрез инсталатора.");
                return 2;
            }
            output.WriteLine($"Инсталирана версия: {mgr.CurrentVersion}");
            var update = await mgr.CheckForUpdatesAsync();
            if (update is null)
            {
                output.WriteLine("ГРЕШКА: не е открита нова версия.");
                return 3;
            }
            output.WriteLine($"Нова версия: {update.TargetFullRelease.Version}; delta пакети: {update.DeltasToTarget.Length}");
            await mgr.DownloadUpdatesAsync(update, p => { });
            await VelopackUpdateBackend.VerifyDownloadedAsync(update, log, CancellationToken.None);
            output.WriteLine("Проверката на пакета е успешна.");
            mgr.WaitExitThenApplyUpdates(update.TargetFullRelease, silent: true, restart: false, restartArgs: []);
            output.WriteLine("Обновяването ще се приложи след излизане.");
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine("ГРЕШКА: " + ex);
            return 1;
        }
    }

    private sealed class ConsoleLogger(TextWriter output) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            output.WriteLine($"[{logLevel}] {formatter(state, exception)}");
    }
}
