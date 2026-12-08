using System.Globalization;
using System.Text.RegularExpressions;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Knowledge;

internal sealed record DatedAppointmentCandidate(
    Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId,
    string ClaimantName, string SubjectName, string ClaimedRole, string ClaimedOrganization,
    string PositionKind, DateOnly ClaimedStart, DateOnly ClaimedEnd, DateOnly ObservedOn,
    string DecisionKind, string ArticleId, string Title, string Excerpt, string Locator,
    string? ContextExcerpt, string? ContextLocator, DateOnly PublishedOn, DateOnly? SignedOn,
    DateOnly? EffectiveOn, bool GovernmentActSilent);

internal static partial class DatedAppointmentRule
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string NamedPerson = @"(?:M\.|Mme) (?<name>[^,.;:!?\r\n]+?)";
    private const string OfficeWithDate = @"(?<role>[^,.;:!?\r\n]+?(?:, délégué(?:e)? auprès [^,.;:!?\r\n]+?)?),? " +
        @"à compter du (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\.?\z";

    internal static bool Corroborates(DatedAppointmentCandidate candidate)
    {
        if (candidate.DecisionKind != "nomination" || !MatchesClaim(candidate))
            return false;

        var claimedRole = ObservationNames.Normalize(candidate.ClaimedRole);
        return IsHighCommissioner(claimedRole)
            ? GovernmentAppointmentMatches(candidate, claimedRole)
            : candidate.EffectiveOn == candidate.ClaimedStart && ReadDatedClause(candidate) == candidate.ClaimedStart;
    }

    internal static bool Contradicts(DatedAppointmentCandidate candidate) =>
        candidate.DecisionKind == "fin_fonctions" && MatchesClaim(candidate)
        && candidate.EffectiveOn is { } ended && ended >= candidate.ClaimedStart && ended < candidate.ClaimedEnd
        && ReadDatedClause(candidate) == ended;

    private static bool MatchesClaim(DatedAppointmentCandidate candidate) =>
        candidate.ClaimedStart < candidate.ClaimedEnd && candidate.ClaimedEnd <= candidate.ObservedOn
        && candidate.PublishedOn <= candidate.ObservedOn && !string.IsNullOrWhiteSpace(candidate.ClaimantName)
        && JorfAppointmentEvidence.SameName(candidate.ClaimantName, candidate.SubjectName);

    private static DateOnly? ReadDatedClause(DatedAppointmentCandidate candidate)
    {
        if (candidate.PositionKind == "administrative_assignment")
        {
            var role = ObservationNames.Normalize(candidate.ClaimedRole);
            var organization = ObservationNames.Normalize(candidate.ClaimedOrganization);
            if (IsHighCommissioner(role) || organization.StartsWith("ministere ", StringComparison.Ordinal))
                return ReadMinistryClause(candidate, role, organization);
        }

        return JorfAppointmentEvidence.Read(candidate.Excerpt, candidate.SubjectName.Trim(), candidate.DecisionKind,
            candidate.ClaimedRole, candidate.ClaimedOrganization, requireDatedAppointment: true)?.EffectiveDate;
    }

    private static DateOnly? ReadMinistryClause(DatedAppointmentCandidate candidate, string role, string organization)
    {
        var clause = (candidate.DecisionKind == "nomination" ? MinistryAppointment() : MinistryCessation()).Match(candidate.Excerpt);
        if (!clause.Success || !JorfAppointmentEvidence.SameName(candidate.SubjectName, clause.Groups["name"].Value))
            return null;

        var officialRole = ObservationNames.Normalize(clause.Groups["role"].Value);
        var officeMatches = IsHighCommissioner(role)
            ? MatchesDelegatedOffice(role, organization, officialRole)
            : role == officialRole && MinistryRole().Match(role).Groups["organization"].Value == organization;
        var dateText = clause.Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal);
        return officeMatches && DateOnly.TryParseExact(dateText, "d MMMM yyyy", French, DateTimeStyles.None, out var date)
            ? date : null;
    }

    private static bool GovernmentAppointmentMatches(DatedAppointmentCandidate candidate, string claimedRole)
    {
        if (candidate.PositionKind != "administrative_assignment" || candidate.SignedOn is not { } signedOn
            || signedOn > candidate.PublishedOn || !HasGovernmentArticleLocators(candidate)
            || JorfConnector.ReadGovernmentAppointmentProof(candidate.Title, candidate.ArticleId,
                candidate.Excerpt, candidate.ContextExcerpt, signedOn) is not { GovernmentRole: { } governmentRole } fact
            || !JorfAppointmentEvidence.SameName(candidate.SubjectName, fact.PersonName)
            || !MatchesDelegatedOffice(claimedRole, ObservationNames.Normalize(candidate.ClaimedOrganization),
                ObservationNames.Normalize(governmentRole)))
        {
            return false;
        }

        return candidate.EffectiveOn is { } effective
            ? effective == candidate.ClaimedStart
                && fact.EffectiveAt == effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : candidate.GovernmentActSilent && fact.EffectiveAt is null && signedOn == candidate.ClaimedStart;
    }

    private static bool HasGovernmentArticleLocators(DatedAppointmentCandidate candidate)
    {
        if (candidate.ContextExcerpt is null || candidate.ContextLocator is null
            || candidate.ContextLocator == candidate.Locator)
        {
            return false;
        }

        var clause = ArticleLocator().Match(candidate.Locator);
        var context = ArticleLocator().Match(candidate.ContextLocator);
        return clause.Success && context.Success
            && clause.Groups["article"].Value == candidate.ArticleId
            && context.Groups["article"].Value == candidate.ArticleId
            && clause.Groups["path"].Value == context.Groups["path"].Value;
    }

    private static bool MatchesDelegatedOffice(string claimedRole, string organization, string officialRole)
    {
        if (!IsHighCommissioner(officialRole) || !organization.StartsWith("ministre ", StringComparison.Ordinal))
            return false;

        var attachment = " aupres de la " + organization;
        if (!officialRole.EndsWith(attachment, StringComparison.Ordinal))
            attachment = " aupres du " + organization;
        if (!officialRole.EndsWith(attachment, StringComparison.Ordinal))
            return false;

        var function = officialRole[..^attachment.Length];
        var delegated = officialRole.StartsWith("haute ", StringComparison.Ordinal) ? " deleguee" : " delegue";
        if (function.EndsWith(delegated, StringComparison.Ordinal))
            function = function[..^delegated.Length];

        return claimedRole == function + attachment || claimedRole == function + delegated + attachment;
    }

    private static bool IsHighCommissioner(string role) =>
        role.StartsWith("haut commissaire ", StringComparison.Ordinal)
        || role.StartsWith("haute commissaire ", StringComparison.Ordinal);

    [GeneratedRegex(@"\A" + NamedPerson + @" est nommé(?:e)? " + OfficeWithDate,
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MinistryAppointment();

    [GeneratedRegex(@"\A(?:" + NamedPerson + @" est déchargé(?:e)? de ses fonctions de |" +
        @"Il est mis fin(?:, à sa demande,)? aux fonctions de " + NamedPerson + @"(?:, (?:en qualité de )?| en qualité de ))" + OfficeWithDate,
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MinistryCessation();

    [GeneratedRegex(@"\A(?:chargee? de mission|chef(?:fe)?(?: adjoint(?:e)?)? de service|direct(?:eur|rice)(?: adjoint(?:e)?| general(?:e)?)?) " +
        @"(?:du|au|au sein du) (?<organization>ministere .+)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MinistryRole();

    [GeneratedRegex(@"\A(?<path>.+) :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segments? [1-9][0-9]*(?:–[1-9][0-9]*)? \((?<article>JORFARTI[0-9]{12})\)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ArticleLocator();
}
