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

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
