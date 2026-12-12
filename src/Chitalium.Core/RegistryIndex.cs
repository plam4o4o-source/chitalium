using System.Globalization;

namespace Chitalium.Core;

/// <summary>Форматиране на регистрационните индекси: „ВХ-0001/12.12.2026 г.“ и „ИЗХ-0001/12.12.2026 г.“.</summary>
public static class RegistryIndex
{
    public const string IncomingPrefix = "ВХ";
    public const string OutgoingPrefix = "ИЗХ";

    public static string Prefix(DocumentDirection direction) =>
        direction == DocumentDirection.Incoming ? IncomingPrefix : OutgoingPrefix;

    public static string Format(DocumentDirection direction, int number, DateTime date) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix(direction)}-{number:D4}/{date:dd.MM.yyyy} г.");
}
