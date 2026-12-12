using System.Xml.Linq;

namespace Chitalium.Tests;

/// <summary>
/// Бърза проверка на ресурсите на темите без WPF (работи и под Linux): повтарящ се ключ или
/// втори неявен стил за същия тип срива програмата още при стартиране.
/// </summary>
public class XamlResourceTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string AppDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Chitalium.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("Chitalium.slnx"), "src", "Chitalium.App");
    }

    public static TheoryData<string> Dictionaries()
    {
        var data = new TheoryData<string>();
        foreach (var f in Directory.GetFiles(Path.Combine(AppDir(), "Themes"), "*.xaml")) data.Add(Path.GetFileName(f));
        return data;
    }

    [Theory]
    [MemberData(nameof(Dictionaries))]
    public void ThemeDictionary_HasNoDuplicateKeys(string file)
    {
        var root = XDocument.Load(Path.Combine(AppDir(), "Themes", file)).Root!;
        var keys = root.Elements()
            .Select(e => (string?)e.Attribute(X + "Key")
                         ?? (e.Name.LocalName == "Style" ? "{implicit}" + (string?)e.Attribute("TargetType") : null))
            .Where(k => k is not null)
            .ToList();
        var dupes = keys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.True(dupes.Count == 0, $"{file}: повтарящи се ресурси: {string.Join(", ", dupes)}");
    }

    [Fact]
    public void LightAndDarkThemes_DefineTheSameBrushes()
    {
        static HashSet<string> Keys(string f) => XDocument.Load(Path.Combine(AppDir(), "Themes", f)).Root!
            .Elements().Select(e => (string?)e.Attribute(X + "Key")).OfType<string>().ToHashSet();
        var light = Keys("Light.xaml");
        var dark = Keys("Dark.xaml");
        Assert.Empty(light.Except(dark));
        Assert.Empty(dark.Except(light));
    }
}
