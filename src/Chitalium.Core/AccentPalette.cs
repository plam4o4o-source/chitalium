namespace Chitalium.Core;

/// <summary>Избираемите акцентни цветове (0xRRGGBB) и производните им. Тук, а не в интерфейса, за да се проверява контрастът с тест.</summary>
public sealed record AccentPalette(string Key, string Name, int Light, int Dark)
{
    public static readonly IReadOnlyList<AccentPalette> All =
    [
        new("blue", "Синьо", 0x1F6FEB, 0x4C8DFF),
        new("indigo", "Индиго", 0x5B5BD6, 0x8B8BFF),
        new("teal", "Тюркоазено", 0x0E7490, 0x22B8CF),
        new("green", "Зелено", 0x15803D, 0x3CCB7F),
        new("burgundy", "Бордо", 0xA3123A, 0xF0607E),
        new("orange", "Оранжево", 0xC2410C, 0xFB8C4C)
    ];

    public int Color(bool dark) => dark ? Dark : Light;

    /// <summary>Запълнени бутони: винаги тъмният вариант, за да се чете белият надпис.</summary>
    public int Fill => Light;

    /// <summary>Мекият фон, фонът при посочване и цветът за текст, който се чете върху тях и върху фоновете на страницата.</summary>
    public (int Soft, int Hover, int Text) Derive(bool dark, IEnumerable<int> pageBackgrounds)
    {
        var surface = dark ? 0x141B2B : 0xFFFFFF;
        var soft = ColorContrast.Blend(Color(dark), surface, dark ? 0.22 : 0.12);
        var hover = ColorContrast.Blend(Color(dark), surface, dark ? 0.16 : 0.07);
        return (soft, hover, ColorContrast.Readable(Color(dark), [.. pageBackgrounds, soft, hover], lighten: dark));
    }
}
