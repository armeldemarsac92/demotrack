namespace Demotrack;

internal static class BusinessNumbers
{
    internal static bool IsSiren(string? siren)
    {
        if (siren is not { Length: 9 } || siren == "000000000" || !siren.All(char.IsAsciiDigit))
        {
            return false;
        }

        return HasValidChecksum(siren);
    }

    internal static bool IsSiret(string? siret)
    {
        if (siret is not { Length: 14 } || !siret.All(char.IsAsciiDigit))
        {
            return false;
        }

        var siren = siret[..9];
        // Establishments of La Poste can use a checksum divisible by five.
        return (siren == "356000000" && siret.Sum(digit => digit - '0') % 5 == 0) ||
            (IsSiren(siren) && HasValidChecksum(siret));
    }

    internal static bool Consistent(string?[] identifiers, string siren)
    {
        foreach (var reference in identifiers)
        {
            if (reference is null)
                continue;
            if (reference.StartsWith("siren:", StringComparison.Ordinal) && reference[6..] != siren)
                return false;
            if (reference.StartsWith("siret:", StringComparison.Ordinal) &&
                (!IsSiret(reference[6..]) || !reference.AsSpan(6).StartsWith(siren, StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    private static bool HasValidChecksum(ReadOnlySpan<char> digits)
    {
        var sum = 0;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            var value = (digits.Length - 1 - index) % 2 == 0 ? digit : digit * 2;
            sum += value > 9 ? value - 9 : value;
        }

        return sum % 10 == 0;
    }
}
