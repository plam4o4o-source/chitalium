using Velopack;

namespace Chitalium.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack обработва командите на инсталатора (инсталиране, обновяване, деинсталиране) и излиза при нужда.
        // Потребителските данни са в %LOCALAPPDATA%\ChitaliumData – извън инсталационната папка (%LOCALAPPDATA%\Chitalium),
        // чието съдържание Velopack изтрива при деинсталиране и „поправка“.
        VelopackApp.Build().Run();

        // Тест на реално обновяване в CI (без интерфейс): виж Chitalium.Updater.UpdateSelfTest.
        if (args.Length == 4 && args[0] == Chitalium.Updater.UpdateSelfTest.Argument)
        {
            using var output = File.CreateText(args[3]);
            return Chitalium.Updater.UpdateSelfTest.RunAsync(args[1], args[2], output).GetAwaiter().GetResult();
        }

        Infrastructure.ThemeManager.InitMotion(Infrastructure.ThemeManager.ReadReducedMotion());
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
