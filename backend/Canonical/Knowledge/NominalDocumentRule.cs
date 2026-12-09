using System.Text.RegularExpressions;
using Demotrack.Ingestion;
using Microsoft.AspNetCore.WebUtilities;

namespace Demotrack.Canonical.Knowledge;

internal sealed record NominalDocumentCandidate(
    Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId,
    string ReferenceId, string ClaimantName, string SubjectName, string ClaimedRole, string ClaimedOrganization,
    DateOnly ObservedOn, string DecisionKind, string Excerpt, DateOnly PublishedOn, DateOnly? EffectiveOn,
    DateOnly? ClaimedStart = null, DateOnly? ClaimedEnd = null, bool KeepsPreviousCitation = false);

internal static partial class NominalDocumentRule
{
    internal static string? ReferenceId(string value)
    {
        var link = OfficialReference().Match(value);
        var id = link.Groups["id"].Value;
        if (!link.Success)
        {
            link = LegacyReference().Match(value);
            if (!link.Success || ReadLegacyTextId(link.Groups["query"].Value) is not { } textId)
            {
                return null;
            }

            id = textId;
        }

        var fragment = link.Groups["fragment"].Value;
        if (!fragment.StartsWith("JORFARTI", StringComparison.OrdinalIgnoreCase))
        {
            return id;
        }

        if (!ArticleId().IsMatch(fragment))
        {
            return null;
        }

        return id.StartsWith("JORFTEXT", StringComparison.Ordinal) ? $"{id}#{fragment}"
            : id == fragment ? id : null;
    }

    internal static bool Corroborates(NominalDocumentCandidate candidate) =>
        candidate.DecisionKind == "nomination"
        && candidate.ReferenceId.Length > 0
        && candidate.EffectiveOn is { } effective
        && (candidate.ClaimedStart is null || candidate.ClaimedStart == effective)
        && (candidate.ClaimedEnd is null || effective <= candidate.ClaimedEnd)
        && effective <= candidate.ObservedOn && candidate.PublishedOn <= candidate.ObservedOn
        && ReadClause(candidate)?.EffectiveDate == effective;

    internal static bool Contradicts(NominalDocumentCandidate candidate, DateOnly appointmentStartsOn)
    {
        if (candidate.DecisionKind != "fin_fonctions" || candidate.PublishedOn > candidate.ObservedOn
            || ReadClause(candidate) is not { } clause)
        {
            return false;
        }

        // An undated cessation needs the claim's own citation before it can affect the appointment.
        return clause.EffectiveDate is { } ended
            ? ended >= appointmentStartsOn && ended <= candidate.ObservedOn
                && (candidate.ClaimedEnd is null || ended < candidate.ClaimedEnd)
            : candidate.ReferenceId.Length > 0;
    }

    private static JorfAppointmentClause? ReadClause(NominalDocumentCandidate candidate) =>
        JorfAppointmentEvidence.SameName(candidate.ClaimantName, candidate.SubjectName)
            ? JorfAppointmentEvidence.Read(candidate.Excerpt, candidate.SubjectName.Trim(), candidate.DecisionKind,
                candidate.ClaimedRole, candidate.ClaimedOrganization, requireDatedAppointment: candidate.DecisionKind == "nomination")
            : null;

    private static string? ReadLegacyTextId(string query)
    {
        const string parameterName = "cidTexte";
        string? textId = null;
        foreach (var parameter in new QueryStringEnumerable(query))
        {
            if (!parameter.DecodeName().Span.Equals(parameterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (textId is not null || !parameter.EncodedName.Span.SequenceEqual(parameterName)
                || !TextId().IsMatch(parameter.EncodedValue.Span))
            {
                return null;
            }

            textId = parameter.EncodedValue.ToString();
        }

        return textId;
    }

    [GeneratedRegex(@"\A(?i:https?://(?:(?:www\.)?legifrance\.gouv\.fr|www\.journal-officiel\.gouv\.fr))/" +
        @"(?:(?:jorf/id|jorf/texte_jo|loda/id)/(?<id>JORFTEXT[0-9]{12})|(?:jorf/id|jorf/article_jo)/(?<id>JORFARTI[0-9]{12}))" +
        @"/?(?:\?[^#\s]*)?(?:#(?<fragment>[^#\s]*))?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OfficialReference();

    [GeneratedRegex(@"\A(?i:https?://www\.legifrance\.gouv\.fr)/affichTexte\.do\?(?<query>[^#\s]+)(?:#(?<fragment>[^#\s]*))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LegacyReference();

    [GeneratedRegex(@"\AJORFTEXT[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TextId();

    [GeneratedRegex(@"\AJORFARTI[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArticleId();
}
