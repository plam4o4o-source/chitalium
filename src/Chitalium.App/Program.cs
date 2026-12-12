using Velopack;

namespace Chitalium.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack обработва командите на инсталатора (инсталиране, обновяване, деинсталиране) и излиза при нужда.
        // Потребителските данни са в %LOCALAPPDATA%\Chitalium и не се засягат от инсталиране или обновяване.
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
