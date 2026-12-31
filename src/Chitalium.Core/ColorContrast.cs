namespace Chitalium.Core;

/// <summary>Контраст между два цвята (0xRRGGBB) по WCAG 2: поне 4,5:1 за текст и 3:1 за рамки и икони.</summary>
public static class ColorContrast
{
    public const double Text = 4.5;
    public const double Graphics = 3.0;

    public static double Luminance(int rgb)
    {
        static double Channel(int v)
        {
            var c = v / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(rgb >> 16 & 0xFF) + 0.7152 * Channel(rgb >> 8 & 0xFF) + 0.0722 * Channel(rgb & 0xFF);
    }

    public static double Ratio(int a, int b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>Цветът <paramref name="top"/>, положен върху <paramref name="bottom"/> с дадена плътност.</summary>
    public static int Blend(int top, int bottom, double opacity)
    {
        int Mix(int shift) => (int)((bottom >> shift & 0xFF) + ((top >> shift & 0xFF) - (bottom >> shift & 0xFF)) * opacity);
        return Mix(16) << 16 | Mix(8) << 8 | Mix(0);
    }

    /// <summary>Най-близкият до <paramref name="color"/> цвят, който се чете върху всеки от фоновете (към черно или към бяло).</summary>
    public static int Readable(int color, IReadOnlyCollection<int> backgrounds, bool lighten, double ratio = Text)
    {
        for (var step = 0; step <= 50; step++)
        {
            var c = Blend(lighten ? 0xFFFFFF : 0, color, step / 50.0);
            if (backgrounds.All(b => Ratio(c, b) >= ratio)) return c;
        }
        return lighten ? 0xFFFFFF : 0;
    }
}
