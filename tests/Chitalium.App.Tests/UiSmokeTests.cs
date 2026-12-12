using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Chitalium.App;
using Chitalium.App.Infrastructure;
using Chitalium.App.ViewModels;
using Chitalium.App.Views;
using Chitalium.Core;
using Chitalium.Services;
using Chitalium.Updater;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Chitalium.App.Tests;

/// <summary>
/// Отваря всеки екран на програмата в истински WPF прозорец (в двете теми) и проверява, че няма
/// грешки в XAML, липсващи ресурси или неработещи привързвания (bindings). WPF позволява само един
/// обект Application на процес, затова всичко е в един тест.
/// </summary>
public class UiSmokeTests
{
    [Fact]
    public void AllScreensRenderWithoutErrors()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Run(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(4)), "Тестът на интерфейса не завърши навреме.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "chitalium-ui-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var dialogs = new RecordingDialogs();
        var bindingErrors = new BindingErrorListener();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var sp = App.BuildServices(paths, sc =>
        {
            sc.AddSingleton<IDialogService>(dialogs);
            sc.AddSingleton<IUpdateBackend, OfflineBackend>();
            sc.AddSingleton<ISecretProtector, PlainProtector>();
        });
        app.UseServices(sp);

        var errors = new List<string>();
        var frame = new DispatcherFrame();
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await sp.GetRequiredService<DatabaseInitializer>().InitializeAsync();
                var users = sp.GetRequiredService<UserService>();
                await users.EnsureDefaultAdminAsync();
                sp.GetRequiredService<CurrentUser>().User = (await users.GetAllAsync()).First(u => u.Role == UserRole.Administrator);
                await SeedAsync(sp);

                foreach (var theme in new[] { ThemeManager.Light, ThemeManager.Dark })
                {
                    ThemeManager.Apply(theme);
                    var main = sp.GetRequiredService<MainViewModel>();
                    var window = new MainWindow(main) { Left = -20000, Top = -20000, Width = 1440, Height = 900, ShowActivated = false, ShowInTaskbar = false };
                    app.MainWindow = window;
                    window.Show();
                    foreach (var nav in main.NavItems.ToList())
                    {
                        await main.NavigateAsync(nav.ViewModel, nav.Parameter);
                        await Pump();
                        Check(errors, bindingErrors, dialogs, $"{theme}/{nav.Title}");

                        // Отваряне на редактора (нов запис) и затварянето му без промени.
                        if (main.CurrentPage?.GetType().GetProperty("NewCommand")?.GetValue(main.CurrentPage) is IRelayCommand create && create.CanExecute(null))
                        {
                            if (create is IAsyncRelayCommand a) await a.ExecuteAsync(null); else create.Execute(null);
                            await Pump();
                            Check(errors, bindingErrors, dialogs, $"{theme}/{nav.Title}/нов запис");
                            if (main.CurrentPage.GetType().GetProperty("CancelCommand")?.GetValue(main.CurrentPage) is IRelayCommand cancel)
                                cancel.Execute(null);
                            await Pump();
                        }
                    }
                    window.CloseWithoutPrompt();
                }

                // Самостоятелни прозорци.
                var adminUser = sp.GetRequiredService<CurrentUser>().User!;
                foreach (var w in new Window[]
                         {
                             new LoginWindow(sp.GetRequiredService<UserService>(), sp.GetRequiredService<AppInfo>()),
                             new ChangePasswordWindow(sp.GetRequiredService<UserService>(), adminUser, forced: true),
                             new DialogWindow("Тест", "Съобщение", DialogKind.Question, "Да", "Не"),
                             new UpdateAvailableWindow(sp.GetRequiredService<UpdateManager>(),
                                 new ReleaseInfo(SemVersion.Parse("9.9.9"), UpdateChannel.Stable) { Notes = "* Промяна", Size = 42_000_000, PublishedAt = DateTime.Today, CanInstall = false },
                                 sp.GetRequiredService<MainViewModel>())
                         })
                {
                    w.Left = -20000;
                    w.ShowActivated = false;
                    w.Show();
                    await Pump();
                    Check(errors, bindingErrors, dialogs, w.GetType().Name);
                    w.Close();
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.ToString());
            }
            finally
            {
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        app.Shutdown();
        sp.Dispose();
        PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors);
        try { Directory.Delete(root, true); } catch { /* временни файлове */ }

        if (errors.Count > 0) throw new InvalidOperationException("Открити проблеми в интерфейса:\n" + string.Join("\n", errors));
    }

    private static async Task SeedAsync(IServiceProvider sp)
    {
        var docs = sp.GetRequiredService<DocumentService>();
        var contacts = sp.GetRequiredService<ContactService>();
        var c = await contacts.SaveAsync(new Contact { Name = "Община Тест", Type = ContactType.Institution, City = "София", Email = "test@example.com" });
        var inc = await docs.RegisterAsync(new Document
        {
            Direction = DocumentDirection.Incoming, Subject = "Покана за участие", Correspondent = c.Name, ContactId = c.Id, DueDate = DateTime.Today.AddDays(3)
        });
        var outDoc = await docs.RegisterAsync(new Document { Direction = DocumentDirection.Outgoing, Subject = "Отговор", Correspondent = c.Name, RelatedDocumentId = inc.Id });
        await sp.GetRequiredService<ReceiptService>().SaveAsync(new ReturnReceipt { DocumentId = outDoc.Id, Recipient = c.Name, TrackingNumber = "RR000000001BG", SentDate = DateTime.Today });
        await sp.GetRequiredService<TaskService>().SaveAsync(new WorkTask { Title = "Подготовка на отговор", DocumentId = inc.Id, DueDate = DateTime.Today.AddDays(-1) });
    }

    private static async Task Pump()
    {
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Task.Delay(120);
        }
    }

    private static void Check(List<string> errors, BindingErrorListener bindings, RecordingDialogs dialogs, string where)
    {
        foreach (var e in bindings.Drain()) errors.Add($"[{where}] binding: {e}");
        foreach (var e in dialogs.DrainErrors()) errors.Add($"[{where}] грешка: {e}");
    }

    private sealed class BindingErrorListener : TraceListener
    {
        private readonly List<string> _items = [];
        private string _partial = "";
        public override void Write(string? message) => _partial += message;
        public override void WriteLine(string? message)
        {
            lock (_items) _items.Add(_partial + message);
            _partial = "";
        }
        public List<string> Drain()
        {
            lock (_items)
            {
                var r = _items.ToList();
                _items.Clear();
                return r;
            }
        }
    }

    private sealed class RecordingDialogs : IDialogService
    {
        private readonly List<string> _errors = [];
        public List<string> DrainErrors() { var r = _errors.ToList(); _errors.Clear(); return r; }
        public bool Confirm(string message, string title = "", bool danger = false, string yes = "", string no = "") => false;
        public void Info(string message, string title = "") { }
        public void Warn(string message, string title = "") => _errors.Add("Предупреждение: " + message);
        public void Error(string message, string title = "") => _errors.Add(message);
        public string? OpenFile(string filter = "", string? title = null) => null;
        public string[] OpenFiles(string filter = "", string? title = null) => [];
        public string? SaveFile(string fileName, string filter, string? title = null) => null;
        public string? PickFolder(string? title = null) => null;
        public void OpenPath(string path) { }
        public void OpenUrl(string url) { }
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plain) => plain;
        public string? Unprotect(string protectedText) => protectedText;
    }

    private sealed class OfflineBackend : IUpdateBackend
    {
        public bool IsInstalled => false;
        public SemVersion CurrentVersion => SemVersion.Parse("1.0.0");
        public Task<ReleaseInfo?> GetLatestAsync(UpdateSettings settings, UpdateChannel channel, CancellationToken ct) => Task.FromResult<ReleaseInfo?>(null);
        public Task DownloadAsync(UpdateSettings settings, ReleaseInfo release, IProgress<int> progress, CancellationToken ct) => Task.CompletedTask;
        public Task VerifyAsync(UpdateSettings settings, ReleaseInfo release, CancellationToken ct) => Task.CompletedTask;
        public void ApplyOnExitAndRestart(UpdateSettings settings, ReleaseInfo release) { }
    }
}
