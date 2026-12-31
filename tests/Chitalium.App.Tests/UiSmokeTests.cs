using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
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
public partial class UiSmokeTests
{
    private static volatile string _step = "начало";
    private static long _stepTicks = DateTime.UtcNow.Ticks;

    private static void Step(string name)
    {
        _step = name;
        Interlocked.Exchange(ref _stepTicks, DateTime.UtcNow.Ticks);
    }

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
        Assert.True(thread.Join(TimeSpan.FromMinutes(8)), $"Тестът на интерфейса не завърши навреме. Последна стъпка: {_step}");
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

        var bg = System.Globalization.CultureInfo.GetCultureInfo("bg-BG");
        Thread.CurrentThread.CurrentCulture = Thread.CurrentThread.CurrentUICulture = bg;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(bg.IetfLanguageTag)));
        App.SuppressStartup = true;
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var sp = App.BuildServices(paths, sc =>
        {
            sc.AddSingleton<IDialogService>(dialogs);
            sc.AddSingleton<IUpdateBackend, OfflineBackend>();
            sc.AddSingleton<ISecretProtector, PlainProtector>();
            sc.AddSingleton<ILicenseStore>(new FileLicenseStore(paths.Root));
            sc.AddSingleton<IMachineFingerprint>(new TestMachine());
        });
        app.UseServices(sp);

        var errors = new List<string>();
        var frame = new DispatcherFrame();

        // Пазач: ако стъпка виси (напр. неочакван модален прозорец), записва и затваря допълнителните прозорци.
        using var watchdog = new Timer(_ =>
        {
            if (DateTime.UtcNow - new DateTime(Interlocked.Read(ref _stepTicks)) < TimeSpan.FromSeconds(20)) return;
            var step = _step;
            Step(step + " (след намеса на пазача)");
            app.Dispatcher.InvokeAsync(() =>
            {
                foreach (var w in app.Windows.OfType<Window>().Where(w => w.IsVisible && w != app.MainWindow).ToList())
                {
                    lock (errors) errors.Add($"[{step}] неочакван прозорец {w.GetType().Name}: „{w.Title}“ {Describe(w)}");
                    try { w.Close(); } catch (Exception ex) { lock (errors) errors.Add("не може да се затвори: " + ex.Message); }
                }
            });
        }, null, 3000, 3000);
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                Step("инициализация на базата");
                await sp.GetRequiredService<DatabaseInitializer>().InitializeAsync();
                var users = sp.GetRequiredService<UserService>();
                await users.EnsureDefaultAdminAsync();
                // Както при истинско стартиране: главният модел се създава преди входа.
                _ = sp.GetRequiredService<MainViewModel>();
                sp.GetRequiredService<CurrentUser>().User = (await users.GetAllAsync()).First(u => u.Role == UserRole.Administrator);
                // Демонстрационните данни първи – документите им са с минали дати, а номерата вървят по дата.
                Step("демонстрационни данни");
                await sp.GetRequiredService<DemoDataService>().SeedAsync();
                await SeedAsync(sp);

                foreach (var theme in new[] { ThemeManager.Light, ThemeManager.Dark })
                {
                    Step($"{theme}: главен прозорец");
                    ThemeManager.Apply(theme);
                    var main = sp.GetRequiredService<MainViewModel>();
                    var window = new MainWindow(main) { Left = 0, Top = 0, Width = 1366, Height = 768, ShowActivated = false, ShowInTaskbar = false };
                    app.MainWindow = window;
                    window.Show();
                    await Pump();
                    if (!main.NavItems.Any(n => n.ViewModel == typeof(UsersViewModel)))
                        lock (errors) errors.Add($"[{theme}] „Потребители и права“ липсва в менюто на администратора");
                    // Броячът показва и нулата.
                    var zero = new TextBlock();
                    Ui.SetCountUp(zero, 0);
                    if (zero.Text != "0") lock (errors) errors.Add($"[{theme}] броячът не показва 0");
                    foreach (var nav in main.NavItems.ToList())
                    {
                        Step($"{theme}/{nav.Title}");
                        await main.NavigateAsync(nav.ViewModel, nav.Parameter);
                        await Pump();
                        await Task.Delay(500);
                        Screenshot(window, $"{theme}-{main.NavItems.IndexOf(nav):00}");
                        Check(errors, bindingErrors, dialogs, $"{theme}/{nav.Title}");
                        if (theme == ThemeManager.Light) CheckNames(window, nav.Title, errors);
                        // На екран под 1366 точки прозорецът остава по-тесен и превъртането е правилно (виж tools/build/Set-Screen.ps1).
                        CheckColumns(window.PageHost, $"{theme}/{nav.Title}", fits: window.ActualWidth >= 1365, errors);
                        if (theme == ThemeManager.Dark)
                            foreach (var text in BlackTexts(window).Take(5))
                                lock (errors) errors.Add($"[{theme}/{nav.Title}] черен текст на тъмен фон: „{text}“");

                        // Избор на първия запис от списъка (редакторът на съществуващ запис).
                        var page = main.CurrentPage!;
                        if (page.GetType().GetProperty("Items")?.GetValue(page) is System.Collections.IList { Count: > 0 } items
                            && page.GetType().GetProperty("Selected") is { CanWrite: true } selected)
                        {
                            Step($"{theme}/{nav.Title}/избран запис");
                            selected.SetValue(page, items[0]);
                            await Pump();
                            Check(errors, bindingErrors, dialogs, $"{theme}/{nav.Title}/избран запис");
                            await Task.Delay(300);
                            Screenshot(window, $"{theme}-{main.NavItems.IndexOf(nav):00}-запис");
                            if (theme == ThemeManager.Light) CheckNames(window, nav.Title + "/избран запис", errors);
                            if (page.GetType().GetProperty("HasUnsavedChanges")?.GetValue(page) is true)
                                lock (errors) errors.Add($"[{theme}/{nav.Title}] току-що избран запис се отчита като променен");
                            if (page.GetType().GetProperty("CancelCommand")?.GetValue(page) is IRelayCommand cancelSel) cancelSel.Execute(null);
                            await Pump();
                        }

                        // Отваряне на редактора (нов запис) и затварянето му без промени.
                        if (main.CurrentPage?.GetType().GetProperty("NewCommand")?.GetValue(main.CurrentPage) is IRelayCommand create && create.CanExecute(null))
                        {
                            Step($"{theme}/{nav.Title}/нов запис");
                            if (create is IAsyncRelayCommand a) await a.ExecuteAsync(null); else create.Execute(null);
                            await Pump();
                            Check(errors, bindingErrors, dialogs, $"{theme}/{nav.Title}/нов запис");
                            if (main.CurrentPage.GetType().GetProperty("CancelCommand")?.GetValue(main.CurrentPage) is IRelayCommand cancel)
                                cancel.Execute(null);
                            await Pump();
                        }
                    }
                    Step($"{theme}: клавиатура");
                    await CheckKeyboardAsync(main, window, theme, errors);
                    // Едър текст на малък екран: страничната лента се свива, а страницата не се отрязва.
                    Step($"{theme}: едър текст");
                    ThemeManager.SetScale(130);
                    await main.NavigateAsync(typeof(RegisterViewModel), null);
                    main.Toasts.Show("Документът е записан.", ToastKind.Success);
                    await Pump();
                    await Task.Delay(500);
                    if (!Ui.GetCompact((DependencyObject)window.FindName("Sidebar")))
                        lock (errors) errors.Add($"[{theme}] страничната лента не се свива при едър текст");
                    Screenshot(window, $"{theme}-едър-текст");
                    main.Toasts.DismissCommand.Execute(main.Toasts.Items[0]);
                    await Task.Delay(700);
                    if (main.Toasts.Items.Count > 0) lock (errors) errors.Add($"[{theme}] затвореното известие остава");
                    ThemeManager.SetScale(100);
                    await Pump();
                    Check(errors, bindingErrors, dialogs, $"{theme}/едър текст");

                    // Смяна на темата с отворен прозорец: преходът свършва и темата се връща.
                    await main.ToggleThemeCommand.ExecuteAsync(null);
                    await Task.Delay(600);
                    if (((UIElement)window.FindName("ThemeFade")).Visibility == Visibility.Visible)
                        lock (errors) errors.Add($"[{theme}] преходът между темите не приключва");
                    await main.ToggleThemeCommand.ExecuteAsync(null);
                    await Task.Delay(600);
                    Check(errors, bindingErrors, dialogs, $"{theme}/смяна на темата");
                    Step($"{theme}: дълго действие");
                    await CheckLongOperationAsync(main, window, theme, errors);
                    Step($"{theme}: заключване");
                    await CheckLockAsync(sp, window, theme, errors);
                    Check(errors, bindingErrors, dialogs, $"{theme}/заключване");
                    window.CloseWithoutPrompt();
                }

                // Самостоятелни прозорци.
                var adminUser = sp.GetRequiredService<CurrentUser>().User!;
                var created = new List<Window>();
                foreach (var create in new Func<Window>[]
                         {
                             () => new LoginWindow(sp.GetRequiredService<UserService>(), sp.GetRequiredService<AccessControlService>(), dialogs, sp.GetRequiredService<AppInfo>()),
                             () => new AccessSetupWindow(sp.GetRequiredService<AccessControlService>(), dialogs, AccessSetupMode.FirstRun),
                             () => new AccessSetupWindow(sp.GetRequiredService<AccessControlService>(), dialogs, AccessSetupMode.Recover, "admin"),
                             () =>
                             {
                                 var w = new AccessSetupWindow(sp.GetRequiredService<AccessControlService>(), dialogs, AccessSetupMode.Enable, "admin");
                                 w.ShowCode("7K3M9-QTX2R-WDHB4-P7K3M-9QTX2");
                                 return w;
                             },
                             () => new ChangePasswordWindow(sp.GetRequiredService<UserService>(), adminUser, forced: true),
                             () => new PasswordPromptWindow("Криптиране на копието", "Без тази парола копието не може да бъде отворено.", BackupService.ValidateArchivePassword),
                             () => new DatabaseRecoveryWindow(sp.GetRequiredService<BackupService>(), dialogs, missing: false),
                             () => new DialogWindow("Тест", "Съобщение", DialogKind.Question, "Да", "Не"),
                             () => new CommandPaletteWindow(new CommandPaletteViewModel(sp.GetRequiredService<MainViewModel>().BuildPaletteCommands(),
                                 _ => Task.FromResult<IReadOnlyList<SearchHit>>([]), _ => Task.CompletedTask)),
                             () => new SendEmailWindow(sp.GetRequiredService<Chitalium.Reports.EmailSender>(),
                                 new Document { RegIndex = "ИЗХ-0001/12.12.2026 г.", Subject = "Покана", Attachments = [new Attachment { FileName = "покана.pdf" }] },
                                 "a@example.org", "Читалище"),
                             () => new SetupWizardWindow(sp.GetRequiredService<SetupWizardViewModel>()),
                             () => new UpdateAvailableWindow(sp.GetRequiredService<UpdateManager>(),
                                 new ReleaseInfo(SemVersion.Parse("9.9.9"), UpdateChannel.Stable) { Notes = "* Промяна", Size = 42_000_000, PublishedAt = DateTime.Today, CanInstall = false },
                                 sp.GetRequiredService<MainViewModel>())
                         })
                {
                    var w = create();
                    created.Add(w);
                    Step("прозорец " + w.GetType().Name);
                    w.Left = -20000;
                    w.ShowActivated = false;
                    w.Show();
                    await Pump();
                    Check(errors, bindingErrors, dialogs, w.GetType().Name);
                    CheckNames(w, w.GetType().Name, errors);
                    await Task.Delay(300);
                    Screenshot(w, $"прозорец-{w.GetType().Name}-{created.Count}");
                    Step("затваряне " + w.GetType().Name);
                    w.Close();
                    await Pump();
                    if (w.IsVisible) lock (errors) errors.Add($"Прозорецът {w.GetType().Name} не се затваря.");
                }
                await CheckSmallScreensAsync(sp, dialogs, errors);
                Step("задаване на парола при първо стартиране");
                await CheckFirstRunAsync(sp, dialogs, errors);

                Step("помощник за настройка");
                var wizard = sp.GetRequiredService<SetupWizardViewModel>();
                await wizard.LoadAsync();
                await wizard.NextCommand.ExecuteAsync(null);           // добре дошли → читалището
                wizard.OrgName = "";
                await wizard.NextCommand.ExecuteAsync(null);
                if (wizard.Error is null || wizard.Step != 1) lock (errors) errors.Add("Помощник: празно наименование е прието.");
                wizard.OrgName = "НЧ „Тест – 1900“";
                wizard.OrgEik = "123";
                await wizard.NextCommand.ExecuteAsync(null);
                if (wizard.Step != 1) lock (errors) errors.Add("Помощник: невалиден ЕИК е приет.");
                wizard.OrgEik = "";
                await wizard.NextCommand.ExecuteAsync(null);           // → бланка
                wizard.LetterheadLater = true;
                await wizard.NextCommand.ExecuteAsync(null);           // → копие
                wizard.MirrorFolder = "";
                await wizard.NextCommand.ExecuteAsync(null);           // → готово
                if (!wizard.IsDone || !await sp.GetRequiredService<SettingsService>().GetBoolAsync(SettingKeys.SetupDone, false)
                    || await sp.GetRequiredService<SettingsService>().GetAsync(SettingKeys.OrgName) != "НЧ „Тест – 1900“")
                    lock (errors) errors.Add($"Помощник: настройката не е завършена ({wizard.Error}).");

                Step("бързи команди");
                var dash = sp.GetRequiredService<DashboardService>();
                var palette = new CommandPaletteViewModel(sp.GetRequiredService<MainViewModel>().BuildPaletteCommands(),
                    async q => await dash.SearchAsync(q, 5), _ => Task.CompletedTask);
                await palette.FilterAsync("тема", 0);
                if (!palette.Items.Any(i => i.Title.Contains("тема"))) lock (errors) errors.Add("Ctrl+K: няма команда за темата.");
                await palette.FilterAsync("Покана", 0);
                if (!palette.Items.Any(i => i.Title.EndsWith("Покана за участие"))) lock (errors) errors.Add("Ctrl+K: не намира документа „Покана за участие“.");
                if (palette.Selected is null) lock (errors) errors.Add("Ctrl+K: няма избран ред.");

                Step("край");
                foreach (var w in app.Windows.OfType<Window>().Where(x => x.IsVisible).ToList())
                {
                    lock (errors) errors.Add($"Остана отворен прозорец {w.GetType().Name} „{w.Title}“ (създаден от теста: {created.Contains(w)}, IsLoaded: {w.IsLoaded}).");
                    w.Close();
                }
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add($"[{_step}] {ex}");
            }
            finally
            {
                frame.Continue = false;
                // Събужда цикъла на диспечера, за да забележи края веднага.
                _ = app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { });
            }
        });
        Dispatcher.PushFrame(frame);
        watchdog.Dispose();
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

    /// <summary>Лентата показва напредъка, интерфейсът остава отзивчив, „Прекъсни“ спира работата и лентата изчезва.</summary>
    private static async Task CheckLongOperationAsync(MainViewModel main, Window window, string theme, List<string> errors)
    {
        void Error(string text) { lock (errors) errors.Add($"[{theme}] дълго действие: {text}"); }
        var uiThread = Environment.CurrentManagedThreadId;
        var workThread = 0;
        var work = main.Operation.RunAsync("Създаване на резервно копие", async (progress, ct) =>
        {
            workThread = Environment.CurrentManagedThreadId;
            progress.Report(0.42);
            await Task.Delay(Timeout.Infinite, ct);
        }, canCancel: true);
        await Pump();
        await Task.Delay(300);
        if (!main.Operation.IsRunning || main.Operation.PercentText != "42 %") Error($"напредъкът не се вижда ({main.Operation.PercentText})");
        if (workThread == uiThread) Error("работата е в нишката на интерфейса");
        Screenshot(window, $"{theme}-дълго-действие");
        main.Operation.CancelCommand.Execute(null);
        try
        {
            await work.WaitAsync(TimeSpan.FromSeconds(5));
            Error("прекъсването не е отчетено");
        }
        catch (OperationCanceledException)
        {
        }
        if (main.Operation.IsRunning) Error("лентата остава след прекъсването");
    }

    /// <summary>
    /// Неактивност → заключен прозорец със скрито съдържание → грешната парола не отключва → вярната връща същата страница.
    /// </summary>
    private static async Task CheckLockAsync(ServiceProvider sp, MainWindow window, string theme, List<string> errors)
    {
        void Error(string text) { lock (errors) errors.Add($"[{theme}] заключване: {text}"); }
        var session = sp.GetRequiredService<SessionLock>();
        var content = (UIElement)window.Content;
        var page = ((MainViewModel)window.DataContext).CurrentPage;

        session.IdleTime = () => TimeSpan.FromMinutes(14);
        await session.CheckAsync();
        if (session.IsLocked) Error("заключва се преди зададеното време");

        session.IdleTime = () => TimeSpan.FromMinutes(16);
        var scenario = window.Dispatcher.InvokeAsync(async () =>
        {
            for (var i = 0; i < 50 && !session.IsLocked; i++) await Task.Delay(100);
            if (Application.Current.Windows.OfType<LockWindow>().FirstOrDefault() is not { } w)
            {
                Error("не се показва прозорец след 16 минути неактивност");
                return;
            }
            await Pump();
            if (content.Visibility == Visibility.Visible) Error("съдържанието на програмата се вижда");
            Screenshot(w, $"{theme}-заключване");
            var box = (PasswordBox)w.FindName("PassBox");
            var unlock = (Button)w.FindName("UnlockButton");
            w.Close(); // Alt+F4 не отключва
            if (!w.IsVisible) Error("прозорецът се затваря без парола");
            box.Password = "грешна-1";
            unlock.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(1500);
            if (!session.IsLocked) Error("отключва се с грешна парола");
            box.Password = UserService.DefaultAdminPassword;
            unlock.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            for (var i = 0; i < 50 && session.IsLocked; i++) await Task.Delay(100);
            if (session.IsLocked)
            {
                Error("не се отключва с вярната парола");
                w.ForceClose();
            }
        });
        await session.CheckAsync(); // връща се след отключването
        await await scenario;
        if (content.Visibility != Visibility.Visible) Error("съдържанието не се връща след отключване");
        if (!ReferenceEquals(page, ((MainViewModel)window.DataContext).CurrentPage)) Error("отворената страница е сменена");
        session.IdleTime = () => TimeSpan.Zero;
    }

    /// <summary>Нова инсталация: несъвпадащи и слаби пароли се отказват, после се показва кодът и старата парола не важи.</summary>
    private static async Task CheckFirstRunAsync(ServiceProvider sp, IDialogService dialogs, List<string> errors)
    {
        void Error(string text) { lock (errors) errors.Add("първо стартиране: " + text); }
        var access = sp.GetRequiredService<AccessControlService>();
        if (!await access.IsFirstRunAsync()) { Error("не се разпознава"); return; }
        var w = new AccessSetupWindow(access, dialogs, AccessSetupMode.FirstRun) { Left = -20000, ShowActivated = false };
        w.Show();
        await Pump();
        var first = (PasswordBox)w.FindName("NewBox");
        var repeat = (PasswordBox)w.FindName("RepeatBox");
        var save = (Button)w.FindName("SaveButton");
        var error = (TextBlock)w.FindName("ErrorText");
        async Task Try(string a, string b)
        {
            (first.Password, repeat.Password) = (a, b);
            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(300);
            for (var i = 0; i < 50 && !save.IsEnabled; i++) await Task.Delay(100);
        }
        await Try("Планина-77", "Планина-78");
        if (error.Visibility != Visibility.Visible || w.PasswordSet) Error("приети са различни пароли");
        await Try("parola123", "parola123");
        if (error.Visibility != Visibility.Visible || w.PasswordSet) Error("приета е често използвана парола");
        await Try("Планина-77", "Планина-77");
        if (!w.PasswordSet || ((TextBox)w.FindName("CodeText")).Text.Length != 29) Error("паролата не е записана или кодът не се показва: " + error.Text);
        w.Close();
        var users = sp.GetRequiredService<UserService>();
        if ((await users.LoginAsync("admin", "admin")).User is not null) Error("първоначалната парола още важи");
        if ((await users.LoginAsync("admin", "Планина-77")).User is null) Error("новата парола не важи");
    }

    /// <summary>Снимка на прозореца в папката от CHITALIUM_SCREENSHOTS (ако е зададена) – за преглед на дизайна.</summary>
    private static void Screenshot(Window window, string name)
    {
        var dir = Environment.GetEnvironmentVariable("CHITALIUM_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(dir) || window.Content is not FrameworkElement root) return;
        Directory.CreateDirectory(dir);
        var scale = root.LayoutTransform.Value.M11;
        var size = new Size(root.ActualWidth * scale, root.ActualHeight * scale);
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // Фонът е на самия прозорец, затова се рисува отделно (иначе снимката е с черен фон).
            dc.DrawRectangle(window.Background, null, new Rect(size));
            dc.DrawRectangle(new System.Windows.Media.VisualBrush(root) { ViewboxUnits = System.Windows.Media.BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 80 };
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = File.Create(Path.Combine(dir, name + ".jpg"));
        enc.Save(f);
    }

    /// <summary>
    /// Обхожда прозореца така, както го вижда екранният четец (UI Automation): всяко поле, бутон, списък и ред трябва да има
    /// разбираемо име – не празно, не код на икона и не име на клас от програмата.
    /// </summary>
    private static void CheckNames(Window window, string where, List<string> errors)
    {
        var seen = new HashSet<string>();
        void Walk(AutomationPeer peer, string parent, int depth)
        {
            if (depth > 40 || seen.Count > 60 || peer is UIElementAutomationPeer { Owner: { IsVisible: false } }) return;
            peer.ResetChildrenCache(); // без това децата са от предишния екран
            var type = peer.GetAutomationControlType();
            var name = peer.GetName() ?? "";
            if (type is AutomationControlType.Edit or AutomationControlType.ComboBox or AutomationControlType.Button or AutomationControlType.CheckBox
                or AutomationControlType.RadioButton or AutomationControlType.List or AutomationControlType.ListItem or AutomationControlType.DataGrid
                or AutomationControlType.DataItem or AutomationControlType.TabItem or AutomationControlType.Tree or AutomationControlType.TreeItem
                && !peer.IsOffscreen() && parent != "ScrollBar")
            {
                var problem = string.IsNullOrWhiteSpace(name) ? "без име"
                    : name.StartsWith("Chitalium.") || name.StartsWith("System.") || name.Contains(" { ") ? $"име на клас „{name}“"
                    : name.Trim().Length == 1 && name.Trim()[0] is >= '\uE000' and <= '\uF8FF' ? "име – код на икона"
                    : null;
                if (problem is not null && !peer.IsOffscreen() && parent != "ScrollBar")
                    seen.Add($"[{where}] екранен четец: {type} {problem} ({peer.GetClassName()}, id „{peer.GetAutomationId()}“, в {parent})");
            }
            foreach (var child in peer.GetChildren() ?? []) Walk(child, string.IsNullOrWhiteSpace(name) ? type == AutomationControlType.ScrollBar ? "ScrollBar" : parent : name, depth + 1);
        }
        try { Walk(UIElementAutomationPeer.CreatePeerForElement(window), "", 0); }
        catch (Exception ex) { seen.Add($"[{where}] екранен четец: {ex.GetType().Name} {ex.StackTrace?.Split('\n')[0].Trim()}"); } // останалите екрани също се проверяват
        lock (errors) errors.AddRange(seen);
    }

    /// <summary>С Tab се излиза от таблицата, а до бутоните в редовете на приложенията може да се стигне.</summary>
    private static async Task CheckKeyboardAsync(MainViewModel main, Window window, string theme, List<string> errors)
    {
        void Error(string text) { lock (errors) errors.Add($"[{theme}] клавиатура: {text}"); }
        await main.NavigateAsync(typeof(ContactsViewModel), null);
        await Pump();
        var grid = Visuals(window).OfType<DataGrid>().First(g => g.IsVisible && g.Items.Count > 1);
        var cell = Visuals(grid).OfType<DataGridCell>().First();
        var next = cell.PredictFocus(FocusNavigationDirection.Down) as DependencyObject;
        if (next is null || !Visuals(grid).Contains(next)) Error("със стрелка надолу не се стига до следващия ред");
        cell.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        if (Keyboard.FocusedElement is DependencyObject f && Visuals(grid).Contains(f)) Error("Tab остава в таблицата");
        if (Visuals(window).OfType<TextBox>().Where(t => t.IsVisible && t.Focusable && !t.IsReadOnly).All(t => !KeyboardNavigation.GetIsTabStop(t)))
            Error("полетата не се достигат с Tab");
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return c;
            foreach (var x in Visuals(c)) yield return x;
        }
    }

    /// <summary>
    /// Екран 1920×1080 при мащаб 125, 150 и 200 % и най-често срещаният лаптоп 1366×768 при 125 %: работната област в точки намалява,
    /// а прозорците (и бутоните им долу) трябва да останат изцяло в нея.
    /// </summary>
    private static async Task CheckSmallScreensAsync(IServiceProvider sp, IDialogService dialogs, List<string> errors)
    {
        var admin = sp.GetRequiredService<CurrentUser>().User!;
        foreach (var (name, width, height) in new[] { ("1920x1080-125", 1536.0, 824.0), ("1366x768-125", 1093.0, 574.0), ("1920x1080-150", 1280.0, 680.0), ("1920x1080-200", 960.0, 500.0) })
        {
            ThemeManager.WorkAreaOverride = new Rect(0, 0, width, height);
            try
            {
                foreach (var create in new Func<Window>[]
                         {
                             () => new LoginWindow(sp.GetRequiredService<UserService>(), sp.GetRequiredService<AccessControlService>(), dialogs, sp.GetRequiredService<AppInfo>()),
                             () => new AccessSetupWindow(sp.GetRequiredService<AccessControlService>(), dialogs, AccessSetupMode.Recover, "admin"),
                             () => new ChangePasswordWindow(sp.GetRequiredService<UserService>(), admin, forced: true),
                             () => new SendEmailWindow(sp.GetRequiredService<Chitalium.Reports.EmailSender>(),
                                 new Document { RegIndex = "ИЗХ-0001/12.12.2026 г.", Subject = "Покана", Attachments = [new Attachment { FileName = "покана.pdf" }] }, "a@example.org", "Читалище"),
                             () => new DialogWindow("Дълго съобщение", string.Join("\n", Enumerable.Repeat("Ред от подробно съобщение за грешка.", 40)), DialogKind.Danger, "Изтрий", "Отказ"),
                             () => new SetupWizardWindow(sp.GetRequiredService<SetupWizardViewModel>())
                         })
                {
                    var w = create();
                    Step($"{name}: {w.GetType().Name}");
                    w.ShowActivated = false;
                    w.Show();
                    await Pump();
                    if (w.ActualHeight > height + 1 || w.ActualWidth > width + 1)
                        lock (errors) errors.Add($"[{name}] {w.GetType().Name} е {w.ActualWidth:F0}×{w.ActualHeight:F0} и излиза от екрана {width}×{height}");
                    foreach (var b in Visuals(w).OfType<Button>().Where(b => b.IsVisible))
                    {
                        var r = b.TransformToAncestor(w).TransformBounds(new Rect(b.RenderSize));
                        if (r.Bottom > w.ActualHeight + 1 || r.Right > w.ActualWidth + 1)
                            lock (errors) errors.Add($"[{name}] {w.GetType().Name}: бутонът „{b.Content ?? b.ToolTip}“ е отрязан");
                    }
                    Screenshot(w, $"екран-{name}-{w.GetType().Name}");
                    w.Close();
                    await Pump();
                }
                Step($"{name}: главен прозорец");
                var main = new MainWindow(sp.GetRequiredService<MainViewModel>()) { Left = 0, Top = 0, ShowActivated = false, ShowInTaskbar = false };
                main.Show();
                await sp.GetRequiredService<MainViewModel>().NavigateAsync(typeof(RegisterViewModel), null);
                await Pump();
                if (main.ActualHeight > height + 1 || main.ActualWidth > width + 1)
                    lock (errors) errors.Add($"[{name}] главният прозорец е {main.ActualWidth:F0}×{main.ActualHeight:F0} и излиза от екрана {width}×{height}");
                Screenshot(main, $"екран-{name}-главен");
                foreach (var nav in sp.GetRequiredService<MainViewModel>().NavItems.ToList())
                {
                    Step($"{name}: {nav.Title}");
                    await sp.GetRequiredService<MainViewModel>().NavigateAsync(nav.ViewModel, nav.Parameter);
                    await Pump();
                    CheckColumns(main.PageHost, $"{name}/{nav.Title}", fits: false, errors);
                    if (Visuals(main.PageHost).OfType<UserControl>().First().Content is not Grid { RowDefinitions.Count: > 0 } page) continue;
                    // Нищо от страницата не е отрязано: цялата е в превъртаната област и списъкът има място за няколко реда.
                    var bottom = page.TranslatePoint(new Point(0, page.RowDefinitions.Sum(r => r.ActualHeight)), main.PageHost).Y;
                    if (bottom > main.PageScroll.ExtentHeight + 1)
                        lock (errors) errors.Add($"[{name}] „{nav.Title}“: долната част е отрязана ({bottom:F0} от {main.PageScroll.ExtentHeight:F0})");
                    if (page.RowDefinitions.Last().ActualHeight < 199)
                        lock (errors) errors.Add($"[{name}] „{nav.Title}“: за формата остават само {page.RowDefinitions.Last().ActualHeight:F0} точки");
                    if (nav.ViewModel == typeof(MembersViewModel) || nav.ViewModel == typeof(RegisterViewModel))
                    {
                        main.PageScroll.ScrollToEnd();
                        await Pump();
                        Screenshot(main, $"екран-{name}-{nav.Title}-долу");
                    }
                }
                main.CloseWithoutPrompt();
                await Pump();
            }
            finally
            {
                ThemeManager.WorkAreaOverride = null;
            }
        }
    }

    /// <summary>Колоните се четат: имената не се свиват, датите и сумите не се режат, а на обикновен прозорец няма превъртане настрани.</summary>
    private static void CheckColumns(DependencyObject root, string where, bool fits, List<string> errors)
    {
        foreach (var grid in Visuals(root).OfType<DataGrid>().Where(g => g.IsVisible && g.ActualWidth > 0))
        {
            foreach (var c in grid.Columns.Where(c => c.Visibility == Visibility.Visible))
            {
                var least = c.Width.IsStar ? Ui.ColumnMinWidth : c.Width.IsAbsolute ? c.Width.Value : 0;
                if (c.ActualWidth < least - 1)
                    lock (errors) errors.Add($"[{where}] колоната „{c.Header}“ е {c.ActualWidth:F0} точки вместо поне {least:F0} и текстът се реже");
            }
            // Номер, дата и сума в колона с постоянна ширина се виждат целите: „31.12.20…“ не е дата.
            foreach (var cells in Visuals(grid).OfType<DataGridCell>().Where(c => c.Column is DataGridTextColumn { Width.IsAbsolute: true }).GroupBy(c => (DataGridTextColumn)c.Column))
            {
                var blocks = cells.Select(c => Visuals(c).OfType<TextBlock>().FirstOrDefault()).OfType<TextBlock>().Where(t => t.TextWrapping == TextWrapping.NoWrap).ToList();
                if (blocks.Count == 0) continue;
                var (look, place) = (blocks[0], cells.First().ActualWidth - cells.First().Padding.Left - cells.First().Padding.Right);
                foreach (var text in blocks.Select(t => t.Text).Concat(PossibleTexts(cells.Key, cells.First().DataContext)).Where(t => t.Length > 0).Distinct())
                {
                    var probe = new TextBlock { Text = text, FontFamily = look.FontFamily, FontSize = look.FontSize, FontWeight = look.FontWeight, FontStyle = look.FontStyle };
                    probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    if (probe.DesiredSize.Width > place + 1)
                        lock (errors) errors.Add($"[{where}] „{text}“ в колоната „{cells.Key.Header}“ се реже: {probe.DesiredSize.Width:F0} точки в {place:F0}");
                }
            }
            // Прегледът на справка е с толкова колони, колкото има самата справка – той се превърта по замисъл.
            if (grid.AutoGenerateColumns) continue;
            var scroll = Visuals(grid).OfType<ScrollViewer>().FirstOrDefault();
            if (fits && scroll?.ScrollableWidth > 1)
                lock (errors) errors.Add($"[{where}] таблицата не се побира: излиза с {scroll.ScrollableWidth:F0} точки");
        }
    }

    /// <summary>Какво може да се появи в колоната освен примерните данни: всички видове и състояния и сума от 100 000.</summary>
    private static IEnumerable<string> PossibleTexts(DataGridTextColumn column, object? item)
    {
        if (column.Binding is not System.Windows.Data.Binding { Path.Path: { Length: > 0 } path } binding || item is null) return [];
        if (path == nameof(Document.DocumentType)) return EnumText.DocumentTypes;
        if (binding.StringFormat is { } format && (format == "N2" || format.Contains("0.00"))) return [100_000m.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("bg-BG"))];
        var type = item.GetType();
        foreach (var part in path.Split('.'))
            if ((type = type?.GetProperty(part)?.PropertyType) is null) return [];
        type = Nullable.GetUnderlyingType(type!) ?? type!;
        return type.IsEnum && binding.Converter is { } converter
            ? Enum.GetValues(type).Cast<object>().Select(v => converter.Convert(v, typeof(string), null, System.Globalization.CultureInfo.CurrentUICulture)?.ToString() ?? "")
            : [];
    }

    private static string Describe(Window w) =>
        string.Join(" | ", FindTexts(w).Take(6));

    private static IEnumerable<string> FindTexts(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is TextBlock { Text.Length: > 0 } t) yield return t.Text;
            foreach (var x in FindTexts(c)) yield return x;
        }
    }

    private static IEnumerable<string> BlackTexts(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is TextBlock { IsVisible: true, Text.Length: > 0, Foreground: System.Windows.Media.SolidColorBrush b } t && b.Color == System.Windows.Media.Colors.Black) yield return t.Text;
            foreach (var x in BlackTexts(c)) yield return x;
        }
    }

    private static async Task Pump()
    {
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            await Task.Delay(120);
        }
    }

    private static void Check(List<string> errors, BindingErrorListener bindings, RecordingDialogs dialogs, string where)
    {
        lock (errors)
        {
            foreach (var e in bindings.Drain()) errors.Add($"[{where}] binding: {e}");
            foreach (var e in dialogs.DrainErrors()) errors.Add($"[{where}] грешка: {e}");
        }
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
        public string? AskPassword(string title, string hint, Func<string, string?>? validateNew = null) => null;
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

internal sealed class TestMachine : IMachineFingerprint
{
    public string Get() => "00000000-test-machine-0000-000000000001";
}
