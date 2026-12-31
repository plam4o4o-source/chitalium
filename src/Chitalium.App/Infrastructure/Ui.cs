using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Chitalium.Core;

namespace Chitalium.App.Infrastructure;

/// <summary>Прикачени свойства, използвани от стиловете на контролите.</summary>
public static class Ui
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static string? GetIcon(DependencyObject o) => (string?)o.GetValue(IconProperty);
    public static void SetIcon(DependencyObject o, string? v) => o.SetValue(IconProperty, v);

    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached("Placeholder", typeof(string), typeof(Ui), new PropertyMetadata(null));

    public static string? GetPlaceholder(DependencyObject o) => (string?)o.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject o, string? v) => o.SetValue(PlaceholderProperty, v);

    /// <summary>Акцентен цвят на карта или бутон (напр. цвета на статистическа карта).</summary>
    public static readonly DependencyProperty AccentProperty =
        DependencyProperty.RegisterAttached("Accent", typeof(Brush), typeof(Ui), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static Brush? GetAccent(DependencyObject o) => (Brush?)o.GetValue(AccentProperty);
    public static void SetAccent(DependencyObject o, Brush? v) => o.SetValue(AccentProperty, v);

    /// <summary>Текст, който таблицата показва, когато няма записи.</summary>
    public static readonly DependencyProperty EmptyTextProperty =
        DependencyProperty.RegisterAttached("EmptyText", typeof(string), typeof(Ui), new PropertyMetadata("Няма записи за показване"));

    public static string GetEmptyText(DependencyObject o) => (string)o.GetValue(EmptyTextProperty);
    public static void SetEmptyText(DependencyObject o, string v) => o.SetValue(EmptyTextProperty, v);

    /// <summary>Данните още се зареждат – таблицата показва скелет вместо „няма записи“.</summary>
    public static readonly DependencyProperty IsLoadingProperty =
        DependencyProperty.RegisterAttached("IsLoading", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsLoading(DependencyObject o) => (bool)o.GetValue(IsLoadingProperty);
    public static void SetIsLoading(DependencyObject o, bool v) => o.SetValue(IsLoadingProperty, v);

    // Избрани така, че всички таблици да се побират без превъртане при прозорец 1366×768 (списъкът е около 600 точки).
    public const double MainColumnMinWidth = 100;
    public const double ColumnMinWidth = 60;

    /// <summary>
    /// Гъвкавите колони (*) не се свиват под четима ширина: на тесен екран името оставаше „М…“. При недостиг таблицата се превърта настрани.
    /// Постоянните колони (дата, сума) също се пазят – иначе WPF отнема липсващото място от тях и датата се чете „02.12.20…“.
    /// </summary>
    public static readonly DependencyProperty ReadableColumnsProperty =
        DependencyProperty.RegisterAttached("ReadableColumns", typeof(bool), typeof(Ui), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not System.Windows.Controls.DataGrid grid || e.NewValue is not true) return;
            grid.Loaded += (_, _) =>
            {
                foreach (var c in grid.Columns)
                {
                    if (c.ReadLocalValue(System.Windows.Controls.DataGridColumn.MinWidthProperty) != DependencyProperty.UnsetValue) continue;
                    if (c.Width.IsStar) c.MinWidth = c.Width.Value >= 2 ? MainColumnMinWidth : ColumnMinWidth;
                    else if (c.Width.IsAbsolute) c.MinWidth = c.Width.Value;
                }
            };
        }));

    public static bool GetReadableColumns(DependencyObject o) => (bool)o.GetValue(ReadableColumnsProperty);
    public static void SetReadableColumns(DependencyObject o, bool v) => o.SetValue(ReadableColumnsProperty, v);

    /// <summary>Тясна странична лента – само икони (малък екран или едър текст).</summary>
    public static readonly DependencyProperty CompactProperty =
        DependencyProperty.RegisterAttached("Compact", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetCompact(DependencyObject o) => (bool)o.GetValue(CompactProperty);
    public static void SetCompact(DependencyObject o, bool v) => o.SetValue(CompactProperty, v);

    /// <summary>Пулсиране на скелета, докато е видим (изключено при „по-малко анимации“).</summary>
    public static readonly DependencyProperty ShimmerProperty =
        DependencyProperty.RegisterAttached("Shimmer", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnShimmerChanged));

    public static bool GetShimmer(DependencyObject o) => (bool)o.GetValue(ShimmerProperty);
    public static void SetShimmer(DependencyObject o, bool v) => o.SetValue(ShimmerProperty, v);

    private static void OnShimmerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not true) return;
        el.IsVisibleChanged += (_, _) =>
        {
            if (el.IsVisible && !ThemeManager.ReducedMotion)
                el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.45, TimeSpan.FromSeconds(0.8))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            else
                el.BeginAnimation(UIElement.OpacityProperty, null);
        };
    }

    /// <summary>Число, което при показване „отброява“ от 0 до стойността си.</summary>
    public static readonly DependencyProperty CountUpProperty =
        DependencyProperty.RegisterAttached("CountUp", typeof(int), typeof(Ui), new PropertyMetadata(-1, OnCountUpChanged)); // -1: и нулата се показва

    public static int GetCountUp(DependencyObject o) => (int)o.GetValue(CountUpProperty);
    public static void SetCountUp(DependencyObject o, int v) => o.SetValue(CountUpProperty, v);

    private static readonly DependencyProperty CountCurrentProperty =
        DependencyProperty.RegisterAttached("CountCurrent", typeof(int), typeof(Ui),
            new PropertyMetadata(0, (d, e) => { if (d is TextBlock t) t.Text = ((int)e.NewValue).ToString("N0", CultureInfo.GetCultureInfo("bg-BG")); }));

    private static void OnCountUpChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock t) return;
        var to = (int)e.NewValue;
        if (ThemeManager.ReducedMotion || to <= 0)
        {
            t.BeginAnimation(CountCurrentProperty, null);
            t.SetValue(CountCurrentProperty, to);
            t.Text = to.ToString("N0", CultureInfo.GetCultureInfo("bg-BG"));
            return;
        }
        t.BeginAnimation(CountCurrentProperty, new Int32Animation((int)t.GetValue(CountCurrentProperty), to, TimeSpan.FromMilliseconds(Math.Min(900, 350 + to * 20)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
}

/// <summary>Кодове на иконите от шрифта Segoe Fluent Icons / Segoe MDL2 Assets.</summary>
public static class Icons
{
    public const string Home = "", Mail = "", Send = "", Package = "", Contact = "", People = "",
        Document = "", Page = "", Library = "", Calendar = "", CheckList = "", List = "",
        Report = "", Settings = "", SaveCopy = "", Sync = "", Add = "", Save = "",
        Delete = "", Edit = "", Print = "", Search = "", Attach = "", Download = "",
        Upload = "", Warning = "", Error = "", Info = "", Check = "", Cancel = "",
        Lock = "", History = "", Shield = "", Clock = "", Folder = "", Open = "",
        Refresh = "", Undo = "", Power = "", Color = "", Bank = "", Excel = "", Key = "", Members = "\uE716", Meetings = "\uE902", Activities = "\uE8D6",
        Money = "\uE8C7", Project = "\uE7C1", Gift = "\uEB51", Hall = "\uE80F", Volunteer = "\uE8E1", Nsi = "\uE9D2";
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value switch
        {
            bool x => x,
            int i => i != 0,
            string s => !string.IsNullOrWhiteSpace(s),
            null => false,
            _ => true
        };
        return b ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>Показва изброими типове с българските им наименования.</summary>
public sealed class EnumTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        DocumentDirection v => v.Text(),
        DocumentStatus v => v.Text(),
        DeliveryMethod v => v.Text(),
        ContactType v => v.Text(),
        ReceiptStatus v => v.Text(),
        InventoryStatus v => v.Text(),
        InventorySource v => v.Text(),
        CashAccount v => v.Text(),
        CashDirection v => v.Text(),
        ProjectStatus v => v.Text(),
        DonationKind v => v.Text(),
        DonorType v => v.Text(),
        BookingKind v => v.Text(),
        MemberKind v => v.Text(),
        GoverningBody v => v.Text(),
        MeetingStatus v => v.Text(),
        GroupKind v => v.Text(),
        EventKind v => v.Text(),
        TaskState v => v.Text(),
        UserRole v => v.Text(),
        UpdateChannel v => v.Text(),
        UpdateHistoryStatus v => v.Text(),
        null => "",
        _ => value.ToString() ?? ""
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Цвят на етикетите за статус. Цветовете са полупрозрачни и изглеждат добре и в двете теми.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public bool Foreground { get; set; }

    // Тъмен вариант на цвета за светлата тема и светъл за тъмната: етикетът се чете (контраст поне 4,5:1).
    private static readonly Dictionary<string, (Color Light, Color Dark)> TextColors = new()
    {
        ["blue"] = (Color.FromRgb(0x1D, 0x5F, 0xD1), Color.FromRgb(0x7F, 0xB0, 0xFF)),
        ["amber"] = (Color.FromRgb(0x8F, 0x56, 0x00), Color.FromRgb(0xF5, 0xB7, 0x4D)),
        ["green"] = (Color.FromRgb(0x14, 0x6C, 0x33), Color.FromRgb(0x5F, 0xD0, 0x8A)),
        ["red"] = (Color.FromRgb(0xB4, 0x25, 0x25), Color.FromRgb(0xFF, 0x8F, 0x8F)),
        ["gray"] = (Color.FromRgb(0x56, 0x62, 0x76), Color.FromRgb(0xAE, 0xB8, 0xCA)),
        ["purple"] = (Color.FromRgb(0x66, 0x39, 0xC0), Color.FromRgb(0xB7, 0x9C, 0xFF))
    };

    // Общи (незамразени) четки: при смяна на темата се сменя само цветът им и показаните етикети се обновяват сами.
    private static readonly Dictionary<string, SolidColorBrush> TextBrushes = [];
    private static bool _dark;

    public static void ApplyTheme(bool dark)
    {
        _dark = dark;
        foreach (var (tone, brush) in TextBrushes) brush.Color = dark ? TextColors[tone].Dark : TextColors[tone].Light;
    }

    private static SolidColorBrush TextBrush(string tone)
    {
        if (!TextBrushes.TryGetValue(tone, out var b))
            TextBrushes[tone] = b = new SolidColorBrush(_dark ? TextColors[tone].Dark : TextColors[tone].Light);
        return b;
    }

    private static readonly Dictionary<string, Color> Colors = new()
    {
        ["blue"] = Color.FromRgb(0x2F, 0x7B, 0xF5),
        ["amber"] = Color.FromRgb(0xE0, 0x8A, 0x00),
        ["green"] = Color.FromRgb(0x1E, 0x9E, 0x4A),
        ["red"] = Color.FromRgb(0xD9, 0x3A, 0x3A),
        ["gray"] = Color.FromRgb(0x7A, 0x86, 0x99),
        ["purple"] = Color.FromRgb(0x7B, 0x4F, 0xD6)
    };

    public static string Tone(object? value) => value switch
    {
        DocumentStatus.Registered => "blue",
        DocumentStatus.InProgress => "amber",
        DocumentStatus.Completed => "green",
        ReceiptStatus.Sent => "blue",
        ReceiptStatus.Delivered => "green",
        ReceiptStatus.Returned => "amber",
        ReceiptStatus.Lost => "red",
        TaskState.New => "blue",
        TaskState.InProgress => "amber",
        TaskState.Done => "green",
        TaskState.Cancelled => "gray",
        UpdateHistoryStatus.Installed => "green",
        UpdateHistoryStatus.Downloaded => "blue",
        UpdateHistoryStatus.Failed => "red",
        UpdateHistoryStatus.RolledBack => "amber",
        UserRole.Administrator => "purple",
        UserRole.Clerk => "blue",
        true => "red",
        string s when Colors.ContainsKey(s) => s,
        _ => "gray"
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (Foreground) return TextBrush(Tone(value));
        var c = Colors[Tone(value)];
        var brush = new SolidColorBrush(Color.FromArgb(0x2E, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class FileSizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is long n
        ? n switch
        {
            < 1024 => $"{n} B",
            < 1024 * 1024 => $"{n / 1024.0:F0} KB",
            _ => $"{n / 1024.0 / 1024.0:F1} MB"
        }
        : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Стойност (0..max) към височина на стълбче в диаграмата.</summary>
public sealed class BarHeightConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 3 || values[0] is not int v || values[1] is not int max || values[2] is not double h || max <= 0) return 0.0;
        return Math.Max(v > 0 ? 3 : 0, h * v / max);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Позволява обвързване на свойства на колони в DataGrid (те не са във визуалното дърво).</summary>
public sealed class BindingProxy : Freezable
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(object), typeof(BindingProxy));

    public object? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    protected override Freezable CreateInstanceCore() => new BindingProxy();
}

/// <summary>Видимо само когато всички стойности са true.</summary>
public sealed class AllTrueToVisibility : IMultiValueConverter
{
    public static readonly AllTrueToVisibility Instance = new();

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.All(v => v is true) ? Visibility.Visible : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Показва само името на файла от пълен път.</summary>
public sealed class FileNameConverter : IValueConverter
{
    public static readonly FileNameConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s ? Path.GetFileName(s) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>true, когато стойността не е null (за бутони, които изискват избран запис).</summary>
public sealed class HasValueConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
