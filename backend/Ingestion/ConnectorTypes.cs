using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

// Les types que les connecteurs partagent, repris de l'ancien moteur.
internal sealed record ObservationDocument(
    string ExternalId, string Version, string Producer, string Title, string Url, string License,
    DateTimeOffset CollectedAt, DateOnly? PublishedOn, string Sha256, DateTimeOffset? ProviderUpdatedAt = null)
{
    public string[] WithdrawalAliases { get; init; } = [];
    public string? PublicKey { get; init; }
}

internal sealed record HearingReference(DateOnly On, string DateAnchor, string Session, string Paragraph)
{
    internal string Locator => $"Audition du {On:yyyy-MM-dd} · {DateAnchor} / {Session} / {Paragraph}";

    internal string Reference(string url) => FormattableString.Invariant($"{url.Split('#')[0]}#{Session}@{On:yyyy-MM-dd}");
}

internal static class ObservationNames
{
    // Keep the published label and its search key. Only the comparison of
    // institutions may ignore a separately written terminal acronym.
    public static string? InstitutionalVariant(string label)
    {
        var core = OrganizationNames.WithoutAcronym(label);
        return core == label ? null : Normalize(core);
    }

    public static string Institution(string label) => Normalize(OrganizationNames.WithoutAcronym(label));

    public static string Normalize(string original)
    {
        var result = new StringBuilder(original.Length);
        var separator = false;
        foreach (var rune in original.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (!Rune.IsLetterOrDigit(rune))
            {
                separator = result.Length > 0;
                continue;
            }

            if (separator)
            {
                result.Append(' ');
                separator = false;
            }

            result.Append(rune.Value switch
            {
                'Œ' or 'œ' => "oe",
                'Æ' or 'æ' => "ae",
                _ => Rune.ToLowerInvariant(rune).ToString()
            });
        }

        return result.ToString();
    }
}

