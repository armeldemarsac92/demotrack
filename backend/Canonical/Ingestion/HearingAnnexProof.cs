using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Canonical.Ingestion;

// The independently reviewed row stays attached to the exact official edition.
// This also permits an undated list, including a list of representatives.
internal sealed record HearingAnnexProof(string Scope, string Url, string Cover, string[] Locators, DateOnly? DepositedOn)
{
    internal HearingAsset? Verify(HearingProofAdapter adapter, HearingAsset asset, string[] passages) =>
        asset.Scope == Scope && asset.Cover == Cover && asset.DepositedOn == DepositedOn &&
        asset.OriginalDocument is { } bytes &&
        Matches(adapter, asset.Document.Url, asset.Document.Sha256, bytes, passages, out var edition)
            ? asset with { Passages = edition }
            : null;

    internal bool Matches(HearingProofAdapter? adapter, string url, string hash, byte[] original, string[] passages)
        => Matches(adapter, url, hash, original, passages, out _);

    internal bool Matches(HearingProofAdapter? adapter, string url, string hash, byte[] original, string[] passages,
        out HearingPassage[] edition)
    {
        edition = [];
        if (adapter is null || url != Url || original is not { Length: > 0 and <= 12 * 1024 * 1024 } || Locators is not { Length: > 0 } || passages.Length != Locators.Length ||
            Locators.Distinct(StringComparer.Ordinal).Count() != Locators.Length ||
            Convert.ToHexStringLower(SHA256.HashData(original)) != hash)
            return false;
        HearingPassage[]? candidates;
        try
        {
            candidates = adapter.ReadAnnex(this, original);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or FormatException)
        {
            return false;
        }
        if (candidates is null)
            return false;
        edition = candidates;
        var selected = candidates.Where(p => Locators.Contains(p.Locator, StringComparer.Ordinal)).ToArray();
        return selected.Select(p => p.Locator).SequenceEqual(Locators, StringComparer.Ordinal) &&
            selected.Select(p => p.Text).SequenceEqual(passages, StringComparer.Ordinal);
    }

    internal bool Identifies(string subject, RawFact fact, string holder, string title)
    {
        var row = fact.Citations.Where(c => c.Passage > 0 && c.Passage <= Locators.Length &&
            subject == $"{Url}#{Locators[c.Passage - 1]}").ToArray();
        return DocumentNormalization.Literal(row, holder) is not null && DocumentNormalization.Literal(row, title) is not null;
    }

    internal bool MatchesDate(PositionVerification check, string subject, string[] passages, DateOnly knownBy,
        HearingPassage[] edition)
    {
        if (check.HearingOn is null)
            return check.HearingDatePassage is null;
        if (check.HearingDatePassage is not { } index || index <= 0 || index > Locators.Length ||
            !check.Passages.Contains(index) || HearingDate.Parse(passages[index - 1],
                DepositedOn is { } deposit && deposit < knownBy ? deposit : knownBy) != check.HearingOn)
            return false;
        var row = Array.FindIndex(Locators, locator => subject == $"{Url}#{locator}");
        if (row < index || Section(Locators[row]) != Section(Locators[index - 1]))
            return false;
        // Check the interval in the official edition, including the passages omitted by the grant.
        // A missing intermediate passage or a new session heading prevents assigning the earlier date.
        var first = Array.FindIndex(edition, p => p.Locator == Locators[index - 1]);
        var last = Array.FindIndex(edition, p => p.Locator == Locators[row]);
        return first >= 0 && last > first && !edition[(first + 1)..(last + 1)].Any(p => p.DateContextInterrupted) &&
            edition[(first + 1)..last].All(p =>
            Locators.Contains(p.Locator, StringComparer.Ordinal) &&
            HearingDate.Parse(p.Text, DateOnly.MaxValue) is null &&
            !Regex.IsMatch(p.Text, @"\A(?:séances?\s+|auditions?\s+|(?:lundi|mardi|mercredi|jeudi|vendredi|samedi|dimanche)\s+|\d{1,2}(?:er)?\s+\p{L}+\s+\d{4}\b)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

        static string Section(string locator) => locator.Split('@', '&')[0];
    }

    internal string Locator(int[] cited) => "Liste des personnes entendues · " + string.Join(", ", cited.Order().Select(i => Locators[i - 1]));

    internal static bool CompleteHtml(byte[] bytes) => Regex.IsMatch(Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, bytes.Length - 256))),
        @"</body>\s*</html>\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
