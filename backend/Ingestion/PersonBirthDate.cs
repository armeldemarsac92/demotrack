using System.Globalization;

namespace Demotrack.Ingestion;

internal sealed record PersonBirthDate(DateOnly Value, string Precision, string Locator)
{
    internal static bool Compatible(DateTime? first, string? firstPrecision, DateTime? second, string? secondPrecision)
    {
        if (first is not { } left || second is not { } right)
            return true;
        if (left.Year != right.Year)
            return false;
        if (firstPrecision == "year" || secondPrecision == "year")
            return true;
        return left.Month == right.Month &&
            (firstPrecision == "month" || secondPrecision == "month" || left.Day == right.Day);
    }

    internal static PersonBirthDate? ParseIso(string? raw, string locator)
    {
        if (raw is null)
            return null;
        var (format, precision) = raw.Length switch
        {
            4 => ("yyyy", "year"),
            7 => ("yyyy-MM", "month"),
            _ => ("yyyy-MM-dd", "day")
        };
        return DateOnly.TryParseExact(raw, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? new PersonBirthDate(value, precision, locator)
            : null;
    }

    public override string ToString() => nameof(PersonBirthDate);
}
