using System.Globalization;

namespace Chitalium.Core;

/// <summary>Сума словом на български („сто двадесет и пет евро и 50 евроцента“) за удостоверения и ордери.</summary>
public static class MoneyWords
{
    private enum Gender { Masculine, Feminine, Neuter }

    private static readonly string[] Teens =
        ["десет", "единадесет", "дванадесет", "тринадесет", "четиринадесет", "петнадесет", "шестнадесет", "седемнадесет", "осемнадесет", "деветнадесет"];
    private static readonly string[] Tens = ["", "", "двадесет", "тридесет", "четиридесет", "петдесет", "шестдесет", "седемдесет", "осемдесет", "деветдесет"];
    private static readonly string[] Hundreds = ["", "сто", "двеста", "триста", "четиристотин", "петстотин", "шестстотин", "седемстотин", "осемстотин", "деветстотин"];
    private static readonly string[] Units = ["", "", "", "три", "четири", "пет", "шест", "седем", "осем", "девет"];

    private static string Unit(int n, Gender g) => n switch
    {
        1 => g switch { Gender.Masculine => "един", Gender.Feminine => "една", _ => "едно" },
        2 => g == Gender.Masculine ? "два" : "две",
        _ => Units[n]
    };

    /// <summary>Думите за число от 0 до 999 като отделни съставни части („сто“, „двадесет“, „пет“).</summary>
    private static List<string> Parts(int n, Gender g)
    {
        var parts = new List<string>();
        if (n >= 100) parts.Add(Hundreds[n / 100]);
        var rest = n % 100;
        if (rest is >= 10 and < 20) parts.Add(Teens[rest - 10]);
        else
        {
            if (rest >= 20) parts.Add(Tens[rest / 10]);
            if (rest % 10 > 0) parts.Add(Unit(rest % 10, g));
        }
        return parts;
    }

    /// <summary>Свързва частите със „и“ пред последната: „сто двадесет и пет“, „сто и пет“, „хиляда и петстотин“.</summary>
    private static string Join(List<string> parts) =>
        parts.Count < 2 ? string.Concat(parts) : string.Join(" ", parts.Take(parts.Count - 1)) + " и " + parts[^1];

    /// <summary>Цяло число словом (0 – 999 999 999) в мъжки, женски или среден род.</summary>
    private static string Number(long n, Gender g)
    {
        if (n == 0) return "нула";
        if (n > 999_999_999) return n.ToString("N0", CultureInfo.GetCultureInfo("bg-BG"));
        var millions = (int)(n / 1_000_000);
        var thousands = (int)(n / 1000 % 1000);
        var rest = (int)(n % 1000);
        var parts = new List<string>();
        if (millions > 0) parts.Add(millions == 1 ? "един милион" : Join(Parts(millions, Gender.Masculine)) + " милиона");
        if (thousands > 0) parts.Add(thousands == 1 ? "хиляда" : Join(Parts(thousands, Gender.Feminine)) + " хиляди");
        var tail = Parts(rest, g);
        // „Две хиляди и сто“, но „две хиляди сто двадесет и пет“: „и“ стои само пред последната съставна дума.
        if (tail.Count == 0) return Join(parts);
        if (tail.Count == 1) return Join([.. parts, tail[0]]);
        return string.Join(" ", parts.Append(Join(tail)));
    }

    /// <summary>Сума в евро словом: „сто двадесет и пет евро и 50 евроцента“.</summary>
    public static string Euro(decimal amount)
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        amount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
        var whole = (long)decimal.Truncate(amount);
        var cents = (int)((amount - whole) * 100);
        var text = $"{Number(whole, Gender.Neuter)} евро";
        if (cents > 0) text += $" и {cents} {(cents == 1 ? "евроцент" : "евроцента")}";
        return text;
    }
}
