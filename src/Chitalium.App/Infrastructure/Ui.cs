using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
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
        Refresh = "", Undo = "", Power = "", Color = "", Bank = "", Excel = "", Key = "";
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
        var c = Colors[Tone(value)];
        var brush = new SolidColorBrush(Foreground ? c : Color.FromArgb(0x2E, c.R, c.G, c.B));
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
