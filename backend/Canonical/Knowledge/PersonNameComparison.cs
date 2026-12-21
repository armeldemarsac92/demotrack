namespace Demotrack.Canonical.Knowledge;

// Compare only the normalized spelling. A match can suggest a document to read,
// never confirm an identity or supply evidence for another comparison.
internal static class PersonNameComparison
{
    internal static string? Compare(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
            return null;
        if (left == right)
            return "normalized";
        if (!left.Contains(' ') || !right.Contains(' '))
            return null;

        var first = left.Replace(" ", "");
        var second = right.Replace(" ", "");
        if (first == second)
            return "joined";

        var a = left.Split(' ');
        var b = right.Split(' ');
        if (a.Length != b.Length)
            return a.Length < b.Length ? Additional(a, b) : Additional(b, a);

        if (a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal)))
            return "inverted";

        // A spelling edit must leave at least one full component intact.
        string? match = null;
        for (var index = 0; index < a.Length; index++)
        {
            if (a[index] == b[index])
                continue;
            if (match is not null || !OneEdit(a[index], b[index]))
                return null;
            match = "edit";
        }
        return match;
    }

    private static string? Additional(string[] shorter, string[] longer)
    {
        if (shorter[0] != longer[0] || shorter[^1] != longer[^1])
            return null;

        var next = 1;
        for (var i = 1; i < longer.Length - 1 && next < shorter.Length - 1; i++)
            if (shorter[next] == longer[i])
                next++;
        return next == shorter.Length - 1 ? "additional" : null;
    }

    // Adjacent transpositions were markedly less ambiguous on the development
    // names. Other single edits are restricted to longer components.
    private static bool OneEdit(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        const int minimumLength = 8;
        if (a.Length > b.Length)
            return OneEdit(b, a);
        if (b.Length - a.Length > 1)
            return false;

        var index = a.CommonPrefixLength(b);
        var left = a[index..];
        var right = b[index..];
        if (a.Length != b.Length)
            return a.Length >= minimumLength && left.SequenceEqual(right[1..]);

        return a.Length >= minimumLength && left[1..].SequenceEqual(right[1..]) ||
               left.Length >= 2 && left[0] == right[1] && left[1] == right[0] &&
               left[2..].SequenceEqual(right[2..]);
    }
}
