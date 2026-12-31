using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Chitalium.Core;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Chitalium.App.Infrastructure;

public enum ToastKind { Info, Success, Warning, Error }

public partial class Toast : ObservableObject
{
    public required string Message { get; init; }
    /// <summary>Изплъзва се навън, преди да бъде премахнато.</summary>
    [ObservableProperty] private bool _isClosing;
    /// <summary>Мишката е върху известието – не се скрива, докато се чете.</summary>
    public bool IsHovered { get; set; }
    public ToastKind Kind { get; init; }
    public string Icon => Kind switch
    {
        ToastKind.Success => Icons.Check,
        ToastKind.Warning => Icons.Warning,
        ToastKind.Error => Icons.Error,
        _ => Icons.Info
    };
    public string Tone => Kind switch
    {
        ToastKind.Success => "green",
        ToastKind.Warning => "amber",
        ToastKind.Error => "red",
        _ => "blue"
    };
}

/// <summary>Общи услуги на интерфейса, достъпни за всички изгледи: навигация, известия и диалози.</summary>
public interface IShell
{
    Task NavigateAsync(Type viewModel, object? parameter = null);
    Task NavigateAsync<T>(object? parameter = null) where T : ViewModelBase => NavigateAsync(typeof(T), parameter);
    void Toast(string message, ToastKind kind = ToastKind.Success);
    IDialogService Dialogs { get; }
    ICurrentUser User { get; }
    /// <summary>Текущото дълго действие (архивиране, експорт, проверка) – едно в даден момент.</summary>
    LongOperation Operation { get; }
}

public interface IDialogService
{
    bool Confirm(string message, string title = "Потвърждение", bool danger = false, string yes = "Да", string no = "Отказ");
    void Info(string message, string title = "CHITALIUM");
    void Warn(string message, string title = "Внимание");
    void Error(string message, string title = "Грешка");
    string? OpenFile(string filter = "Всички файлове|*.*", string? title = null);
    string[] OpenFiles(string filter = "Всички файлове|*.*", string? title = null);
    string? SaveFile(string fileName, string filter, string? title = null);
    string? PickFolder(string? title = null);
    void OpenPath(string path);
    void OpenUrl(string url);
    /// <summary>Парола за криптиран архив; с проверка – задаване на нова. null при отказ.</summary>
    string? AskPassword(string title, string hint, Func<string, string?>? validateNew = null);
}

public sealed class DialogService : IDialogService
{
    private static Window? Owner => Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;

    private static bool Show(string title, string message, DialogKind kind, string yes, string? no)
    {
        var w = new Views.DialogWindow(title, message, kind, yes, no);
        var owner = Owner;
        if (owner is not null && owner != w && owner.IsVisible) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w.ShowDialog() == true;
    }

    public bool Confirm(string message, string title = "Потвърждение", bool danger = false, string yes = "Да", string no = "Отказ") =>
        Show(title, message, danger ? DialogKind.Danger : DialogKind.Question, yes, no);

    public void Info(string message, string title = "CHITALIUM") => Show(title, message, DialogKind.Info, "OK", null);
    public void Warn(string message, string title = "Внимание") => Show(title, message, DialogKind.Warning, "OK", null);
    public void Error(string message, string title = "Грешка") => Show(title, message, DialogKind.Danger, "OK", null);

    public string? AskPassword(string title, string hint, Func<string, string?>? validateNew = null)
    {
        var w = new Views.PasswordPromptWindow(title, hint, validateNew);
        if (Owner is { IsVisible: true } owner && owner != w) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w.ShowDialog() == true ? w.Password : null;
    }

    public string? OpenFile(string filter = "Всички файлове|*.*", string? title = null)
    {
        var d = new OpenFileDialog { Filter = filter, Title = title ?? "Избор на файл" };
        return d.ShowDialog(Owner) == true ? d.FileName : null;
    }

    public string[] OpenFiles(string filter = "Всички файлове|*.*", string? title = null)
    {
        var d = new OpenFileDialog { Filter = filter, Title = title ?? "Избор на файлове", Multiselect = true };
        return d.ShowDialog(Owner) == true ? d.FileNames : [];
    }

    public string? SaveFile(string fileName, string filter, string? title = null)
    {
        var d = new SaveFileDialog { FileName = fileName, Filter = filter, Title = title ?? "Запис като", AddExtension = true };
        return d.ShowDialog(Owner) == true ? d.FileName : null;
    }

    public string? PickFolder(string? title = null)
    {
        var d = new OpenFolderDialog { Title = title ?? "Избор на папка" };
        return d.ShowDialog(Owner) == true ? d.FolderName : null;
    }

    public void OpenPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("Файлът не е намерен: " + path);
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Няма програма за този вид файл (напр. без Office). Самото действие е успешно – файлът е на мястото си.
            Warn($"Файлът е готов, но Windows не може да го отвори: {ex.Message}\n\nТой е тук:\n{path}", "Отваряне на файл");
        }
    }

    public void OpenUrl(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}

public enum DialogKind { Info, Question, Warning, Danger }

/// <summary>Базов клас на изгледите с централизирана обработка на грешките.</summary>
public abstract partial class ViewModelBase(IShell shell, ILogger logger) : ObservableObject
{
    protected IShell Shell { get; } = shell;
    protected ILogger Log { get; } = logger;
    protected IDialogService Dialogs => Shell.Dialogs;

    private int _busy;

    /// <summary>Работи се. Брои припокриващите се действия – първото приключило не скрива индикатора на останалите.</summary>
    public bool IsBusy => _busy > 0;

    protected void BeginBusy()
    {
        if (Interlocked.Increment(ref _busy) == 1) OnPropertyChanged(nameof(IsBusy));
    }

    protected void EndBusy()
    {
        if (Interlocked.Decrement(ref _busy) == 0) OnPropertyChanged(nameof(IsBusy));
    }

    public bool CanEdit => Shell.User.CanEdit;
    public bool IsAdmin => Shell.User.IsAdmin;
    public abstract string Title { get; }

    /// <summary>Извиква се при всяко отваряне на изгледа.</summary>
    public virtual Task OnNavigatedToAsync(object? parameter) => Task.CompletedTask;

    /// <summary>Дали има незаписани промени, които биха се загубили при напускане.</summary>
    public virtual bool HasUnsavedChanges => false;

    /// <summary>Извиква се, когато изгледът бъде сменен – тук се прекратяват абонаментите за събития на дълготрайни обекти.</summary>
    public virtual void OnNavigatedFrom() { }

    /// <summary>Търсенето тръгва, щом писането спре за кратко, а не при всяка буква.</summary>
    protected static async Task AfterTypingAsync(Func<bool> isCurrent, Func<Task> search)
    {
        await Task.Delay(200);
        if (isCurrent()) await search();
    }

    /// <summary>Изпълнява действие и показва разбираемо съобщение при грешка.</summary>
    protected async Task<bool> RunAsync(Func<Task> action, string? success = null)
    {
        BeginBusy();
        try
        {
            await action();
            if (success is not null) Shell.Toast(success);
            return true;
        }
        catch (OperationCanceledException)
        {
            // потребителят се е отказал в допълнителен въпрос – без съобщение
        }
        catch (ValidationException ex)
        {
            Dialogs.Warn(ex.Message, "Проверете данните");
        }
        catch (AccessDeniedException ex)
        {
            Dialogs.Warn(ex.Message, "Нямате права");
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Грешка в {View}", GetType().Name);
            Dialogs.Error(ErrorText.Describe(ex));
        }
        finally
        {
            EndBusy();
        }
        return false;
    }

    /// <summary>
    /// Дълго действие с напредък и „Прекъсни“ в долната част на прозореца. Работата е извън нишката на интерфейса.
    /// </summary>
    protected async Task<bool> RunLongAsync(string title, Func<IProgress<double>, CancellationToken, Task> work, string? success = null, bool canCancel = true)
    {
        if (Shell.Operation.IsRunning)
        {
            Dialogs.Info($"В момента се изпълнява: {Shell.Operation.Title}. Изчакайте да приключи или го прекъснете.");
            return false;
        }
        var cancelled = false;
        var ok = await RunAsync(async () =>
        {
            try
            {
                await Shell.Operation.RunAsync(title, work, canCancel);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
        }, success);
        if (cancelled) Shell.Toast("Действието е прекъснато.", ToastKind.Info);
        return ok;
    }
}

public static class ErrorText
{
    public static string Describe(Exception ex) => ex switch
    {
        FileNotFoundException f => "Файлът не е намерен: " + (f.FileName ?? f.Message),
        ArchiveDecryptionException or DiskSpaceException or MirrorUnavailableException => ex.Message,
        UnauthorizedAccessException => "Няма достъп до файла или папката. Проверете дали файлът не е отворен в друга програма.",
        IOException io => "Грешка при работа с файл: " + io.Message,
        Microsoft.EntityFrameworkCore.DbUpdateException db => "Грешка при запис в базата данни: " + (db.InnerException?.Message ?? db.Message),
        _ => ex.Message
    };
}

/// <summary>Шифроване на чувствителни настройки с Windows DPAPI (обвързано с потребителския профил).</summary>
public sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Chitalium.Settings.v1");

    public string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public string? Unprotect(string protectedText)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception)
        {
            return null; // данните са от друг потребител/компютър – токенът трябва да се въведе отново
        }
    }
}

public sealed record AccentOption(string Key, string Name, Color Light, Color Dark)
{
    public SolidColorBrush Brush => new(Light);
}

public static class ThemeManager
{
    public const string Light = "Light";
    public const string Dark = "Dark";

    public static readonly IReadOnlyList<AccentOption> Accents =
    [
        new("blue", "Синьо", (Color)ColorConverter.ConvertFromString("#1F6FEB"), (Color)ColorConverter.ConvertFromString("#4C8DFF")),
        new("indigo", "Индиго", (Color)ColorConverter.ConvertFromString("#5B5BD6"), (Color)ColorConverter.ConvertFromString("#8B8BFF")),
        new("teal", "Тюркоазено", (Color)ColorConverter.ConvertFromString("#0E7490"), (Color)ColorConverter.ConvertFromString("#22B8CF")),
        new("green", "Зелено", (Color)ColorConverter.ConvertFromString("#15803D"), (Color)ColorConverter.ConvertFromString("#3CCB7F")),
        new("burgundy", "Бордо", (Color)ColorConverter.ConvertFromString("#A3123A"), (Color)ColorConverter.ConvertFromString("#F0607E")),
        new("orange", "Оранжево", (Color)ColorConverter.ConvertFromString("#C2410C"), (Color)ColorConverter.ConvertFromString("#FB8C4C")),
    ];

    public static string Current { get; private set; } = Light;
    public static AccentOption Accent { get; private set; } = Accents[0];
    public static double Scale { get; private set; } = 1.0;
    /// <summary>„По-малко анимации“ – преходите и броячите се показват веднага.</summary>
    public static bool ReducedMotion { get; private set; }

    public static event Action? ScaleChanged;

    public static void Apply(string theme)
    {
        theme = theme == Dark ? Dark : Light;
        var dicts = Application.Current.Resources.MergedDictionaries;
        var existing = dicts.FirstOrDefault(d => d.Source?.OriginalString.Contains("/Themes/Light.xaml") == true
                                                 || d.Source?.OriginalString.Contains("/Themes/Dark.xaml") == true);
        var fresh = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Chitalium;component/Themes/{theme}.xaml") };
        ApplyAccent(fresh, theme, Accent);
        if (existing is null) dicts.Insert(0, fresh);
        else dicts[dicts.IndexOf(existing)] = fresh;
        Current = theme;
        StatusBrushConverter.ApplyTheme(theme == Dark);
    }

    public static void SetAccent(string key)
    {
        Accent = Accents.FirstOrDefault(a => a.Key == key) ?? Accents[0];
        if (Application.Current is not null) Apply(Current);
    }

    private static void ApplyAccent(ResourceDictionary d, string theme, AccentOption accent)
    {
        var c = theme == Dark ? accent.Dark : accent.Light;
        // Мекият вариант – акцентът, смесен с фона (светъл или тъмен).
        var bg = theme == Dark ? Color.FromRgb(0x14, 0x1B, 0x2B) : Colors.White;
        var mix = theme == Dark ? 0.28 : 0.12;
        Color Blend(Color a, Color b, double t) => Color.FromRgb((byte)(b.R + (a.R - b.R) * t), (byte)(b.G + (a.G - b.G) * t), (byte)(b.B + (a.B - b.B) * t));
        d["Color.Accent"] = c;
        d["Brush.Accent"] = Freeze(new SolidColorBrush(c));
        // Бял надпис върху светлия (тъмна тема) акцент не се чете – запълването е винаги с тъмния вариант.
        var fill = accent.Light;
        d["Brush.AccentFill"] = Freeze(new SolidColorBrush(fill));
        d["Brush.AccentSoft"] = Freeze(new SolidColorBrush(Blend(c, bg, mix)));
        if (accent == Accents[0]) return; // основният цвят – стойностите от темата
        // Останалите цветни елементи (избран раздел в менюто, посочване, заглавни ленти) следват акцента.
        d["Brush.SidebarActive"] = Freeze(new SolidColorBrush(fill));
        d["Brush.Hover"] = Freeze(new SolidColorBrush(Blend(c, bg, theme == Dark ? 0.16 : 0.07)));
        var hero = new LinearGradientBrush(fill, Blend(fill, Colors.Black, theme == Dark ? 0.55 : 0.7), new Point(0, 0), new Point(1, 1));
        hero.Freeze();
        d["Brush.Hero"] = hero;
    }

    private static SolidColorBrush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    public static void SetScale(int percent)
    {
        Scale = Math.Clamp(percent, 90, 150) / 100.0;
        ScaleChanged?.Invoke();
    }

    /// <summary>„Едър текст“ и в отделните прозорци (съобщения, вход, помощник) – доколкото се побират на екрана.</summary>
    public static void ScaleWindow(Window w)
    {
        if (w.Content is not FrameworkElement root) return;
        var area = SystemParameters.WorkArea;
        var s = Math.Min(Scale, area.Width / w.Width);
        if (!double.IsNaN(w.Height)) s = Math.Min(s, area.Height / w.Height);
        if (double.IsNaN(s) || Math.Abs(s - 1) < 0.01 || Scale > 1 && s < 1) return;
        root.LayoutTransform = new ScaleTransform(s, s);
        w.Width *= s;
        if (!double.IsNaN(w.Height)) w.Height *= s;
    }

    /// <summary>
    /// Извиква се веднъж при стартиране, преди да е създаден интерфейсът. Анимациите в стиловете се ускоряват
    /// толкова, че завършват мигновено; индикаторите за зареждане задават собствена скорост и не се засягат.
    /// </summary>
    private const string MotionKey = @"Software\Chitalium";

    /// <summary>Настройката се пази и в регистъра: чете се преди зареждането на стиловете (в Program.Main).</summary>
    public static bool ReadReducedMotion()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(MotionKey);
            return k?.GetValue("ReducedMotion") is int v && v == 1;
        }
        catch
        {
            return false;
        }
    }

    public static void SaveReducedMotion(bool reduced)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(MotionKey);
            k.SetValue("ReducedMotion", reduced ? 1 : 0, RegistryValueKind.DWord);
        }
        catch
        {
            // без регистър – настройката просто не се прилага
        }
    }

    public static void InitMotion(bool reduced)
    {
        ReducedMotion = reduced;
        if (reduced)
            Timeline.SpeedRatioProperty.OverrideMetadata(typeof(Storyboard), new FrameworkPropertyMetadata(1000.0));
    }
}

/// <summary>Известия в долния десен ъгъл, които изчезват автоматично.</summary>
public sealed partial class ToastHost
{
    public ObservableCollection<Toast> Items { get; } = [];

    public void Show(string message, ToastKind kind)
    {
        void Add()
        {
            var t = new Toast { Message = message, Kind = kind };
            Items.Add(t);
            while (Items.Count > 4) Items.RemoveAt(0);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(kind == ToastKind.Error ? 8 : 4) };
            timer.Tick += (_, _) =>
            {
                if (t.IsHovered) return; // чете се – изчаква до следващото отброяване
                timer.Stop();
                Dismiss(t);
            };
            timer.Start();
        }

        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) Add();
        else d.BeginInvoke(Add);
    }

    /// <summary>Известието първо се плъзга навън (XAML следи IsClosing), после се премахва.</summary>
    [RelayCommand]
    private void Dismiss(Toast t)
    {
        if (t.IsClosing) return;
        if (ThemeManager.ReducedMotion)
        {
            Items.Remove(t);
            return;
        }
        t.IsClosing = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Items.Remove(t);
        };
        timer.Start();
    }
}
