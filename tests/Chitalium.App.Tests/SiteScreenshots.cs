using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Chitalium.App;
using Chitalium.App.Infrastructure;
using Chitalium.App.ViewModels;
using Chitalium.App.Views;
using Chitalium.Core;
using Chitalium.Services;
using Chitalium.Updater;
using Microsoft.Extensions.DependencyInjection;

namespace Chitalium.App.Tests;

/// <summary>
/// Снимки на екраните за сайта – с примерните данни от демонстрацията, без лента за пробен период.
/// Работи само при зададена CHITALIUM_SITE_SHOTS (стъпка в CI при ръчно пускане) и в отделен процес,
/// защото WPF допуска един Application на процес.
/// </summary>
public partial class UiSmokeTests
{
    private const double SiteWidth = 1440 + 16, SiteHeight = 783 + 39; // с рамката на прозореца; съотношението на галерията в сайта (1600×870)

    [Fact]
    public void SiteScreenshots()
    {
        var dir = Environment.GetEnvironmentVariable("CHITALIUM_SITE_SHOTS");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { RunSite(dir); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(4)), "Снимките за сайта не завършиха навреме.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void RunSite(string dir)
    {
        Directory.CreateDirectory(dir);
        var root = Path.Combine(Path.GetTempPath(), "chitalium-site-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var bg = System.Globalization.CultureInfo.GetCultureInfo("bg-BG");
        Thread.CurrentThread.CurrentCulture = Thread.CurrentThread.CurrentUICulture = bg;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(bg.IetfLanguageTag)));
        App.SuppressStartup = true;
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var version = typeof(App).Assembly.GetName().Version!.ToString(3);
        var sp = App.BuildServices(paths, sc =>
        {
            sc.AddSingleton<IDialogService>(new RecordingDialogs());
            sc.AddSingleton<IUpdateBackend, OfflineBackend>();
            sc.AddSingleton<ISecretProtector, PlainProtector>();
            sc.AddSingleton<ILicenseStore>(new FileLicenseStore(paths.Root));
            sc.AddSingleton<IMachineFingerprint>(new TestMachine());
            sc.AddSingleton(new AppInfo(version));
        });
        app.UseServices(sp);

        Exception? error = null;
        var frame = new DispatcherFrame();
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await sp.GetRequiredService<DatabaseInitializer>().InitializeAsync();
                var users = sp.GetRequiredService<UserService>();
                await users.EnsureDefaultAdminAsync();
                var main = sp.GetRequiredService<MainViewModel>();
                var admin = (await users.GetAllAsync()).First(u => u.Role == UserRole.Administrator);
                admin.FullName = "Мария Петрова";
                sp.GetRequiredService<CurrentUser>().User = admin;
                await sp.GetRequiredService<DemoDataService>().SeedAsync();
                // Примерното читалище е изпълнило задълженията си за годината.
                foreach (var d in StatutoryDeadlines.All)
                    await sp.GetRequiredService<SettingsService>().SetAsync(StatutoryDeadlines.SettingKey(d.Code, DateTime.Today.Year), true);

                (string Name, Type Page, object? Arg, bool Select)[] shots =
                [
                    ("tablo", typeof(DashboardViewModel), null, false),
                    ("vhodyashta-korespondentsiya", typeof(RegisterViewModel), DocumentDirection.Incoming, true),
                    ("chlenove", typeof(MembersViewModel), null, true),
                    ("sabraniya", typeof(MeetingsViewModel), null, true),
                    ("deynosti", typeof(ActivitiesViewModel), null, true),
                    ("zali-i-naemi", typeof(HallsViewModel), null, true),
                    ("kasova-kniga", typeof(CashBookViewModel), null, true),
                    ("proekti", typeof(ProjectsViewModel), null, true),
                    ("dareniya", typeof(DonationsViewModel), null, true),
                    ("srokove", typeof(DeadlinesViewModel), null, false),
                    ("inventarna-kniga", typeof(InventoryViewModel), null, true),
                    ("otchet-nsi", typeof(NsiReportViewModel), null, false),
                ];
                foreach (var theme in new[] { ThemeManager.Light, ThemeManager.Dark })
                {
                    ThemeManager.Apply(theme);
                    var window = new MainWindow(main) { Left = 0, Top = 0, Width = SiteWidth, Height = SiteHeight, ShowActivated = false, ShowInTaskbar = false };
                    app.MainWindow = window;
                    window.Show();
                    // Лентата за пробния период не е част от програмата при редовна работа.
                    foreach (var b in ((System.Windows.Controls.Panel)window.FindName("SidebarFooter")).Children.OfType<System.Windows.Controls.Button>())
                        b.Visibility = Visibility.Collapsed;
                    await Pump();
                    foreach (var (name, page, arg, select) in shots)
                    {
                        await main.NavigateAsync(page, arg);
                        await Pump();
                        var vm = main.CurrentPage!;
                        if (select && vm.GetType().GetProperty("Items")?.GetValue(vm) is System.Collections.IList { Count: > 0 } items
                            && vm.GetType().GetProperty("Selected") is { CanWrite: true } selected)
                        {
                            selected.SetValue(vm, vm is ProjectsViewModel ? items[items.Count - 1] : items[0]); // при проектите – този с финансиране и разходи
                            await Pump();
                        }
                        if (vm is RegisterViewModel { Documents.Count: > 0 } register) register.SelectedDocument = register.Documents[0];
                        await Task.Delay(900); // анимациите свършват
                        SaveSite(window, Path.Combine(dir, name + (theme == ThemeManager.Dark ? "-dark" : "") + ".png"));
                        if (vm.GetType().GetProperty("CancelCommand")?.GetValue(vm) is System.Windows.Input.ICommand cancel && cancel.CanExecute(null)) cancel.Execute(null);
                        await Pump();
                    }
                    window.CloseWithoutPrompt();
                }
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                frame.Continue = false;
                _ = app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { });
            }
        });
        Dispatcher.PushFrame(frame);
        app.Shutdown();
        sp.Dispose();
        try { Directory.Delete(root, true); } catch { /* временни файлове */ }
        if (error is not null) throw new InvalidOperationException("Снимките за сайта не са направени.", error);
    }

    /// <summary>Двойна разделителна способност – текстът остава остър и след намаляване.</summary>
    private static void SaveSite(Window window, string file)
    {
        var root = (FrameworkElement)window.Content;
        var size = new Size(root.ActualWidth, root.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(window.Background, null, new Rect(size));
            dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
        }
        var bmp = new RenderTargetBitmap((int)(size.Width * 2), (int)(size.Height * 2), 192, 192, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(file);
        enc.Save(f);
    }
}
