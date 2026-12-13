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
    DateOnly? EffectiveOn, bool GovernmentActSilent, string? TextId = null, string? AuthorityExcerpt = null,
    string? AuthorityLocator = null, string? SignatureExcerpt = null, string? SignatureLocator = null,
    long? HatvpPersonObservationId = null, long? HatvpCabinetObservationId = null,
    long? JorfPersonObservationId = null, long? CatalogueObservationId = null, byte[]? CabinetProofFingerprint = null);

internal static partial class DatedAppointmentRule
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string NamedPerson = @"(?:M\.|Mme) (?<name>[^,.;:!?\r\n]+?)";
    private const string OfficeWithDate = @"(?<role>[^,.;:!?\r\n]+?(?:, délégué(?:e)? auprès [^,.;:!?\r\n]+?)?),? " +
        @"à compter du (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\.?\z";
    private const string JorfArchivePath = @"(?<archive>(?:[0-9]{8}-[0-9]{6}/)?jorf/global)";

    internal static bool Corroborates(DatedAppointmentCandidate candidate) =>
        candidate.DecisionKind == "nomination" && RejectionReason(candidate, out _) is null;

    internal static AppointmentRejectionReason? RejectionReason(DatedAppointmentCandidate appointment, out bool usesCabinetSignature)
    {
        usesCabinetSignature = false;
        if (!MatchesClaim(appointment))
            return AppointmentRejectionReason.IncompatibleClaim;

        var claimedRole = ObservationNames.Normalize(appointment.ClaimedRole);
        if (appointment.PositionKind == "ministerial_cabinet")
        {
            var organization = ObservationNames.Normalize(appointment.ClaimedOrganization);
            if (organization is "cabinet" or "cabinet ministeriel" or "cabinet du ministre" or "cabinet de la ministre")
                return AppointmentRejectionReason.UnidentifiedCabinet;

            if (appointment.ContextExcerpt is not null || appointment.ContextLocator is not null
                || JorfConnector.IsMixedCabinetAppointmentTitle(appointment.Title) || CabinetRequiringIssuer().IsMatch(organization))
            {
                var rejection = SignedCabinetAppointmentRejectionReason(appointment, claimedRole, organization);
                usesCabinetSignature = rejection is null;
                return rejection;
            }
        }

        if (IsHighCommissioner(claimedRole))
            return GovernmentAppointmentMatches(appointment, claimedRole)
                ? null : AppointmentRejectionReason.UnverifiedGovernmentAppointment;

        return appointment.EffectiveOn == appointment.ClaimedStart && ReadDatedClause(appointment) == appointment.ClaimedStart
            ? null : AppointmentRejectionReason.UncorroboratedAppointment;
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
            || signedOn > candidate.PublishedOn || ReadSameArticleLocators(candidate) is null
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

    private static AppointmentRejectionReason? SignedCabinetAppointmentRejectionReason(
        DatedAppointmentCandidate candidate, string claimedRole, string organization)
    {
        if (candidate.EffectiveOn != candidate.ClaimedStart || candidate.SignedOn is not { } signedOn
            || signedOn > candidate.PublishedOn || candidate.AuthorityExcerpt is not { } authority
            || candidate.SignatureExcerpt is not { } signature || !HasCabinetLocators(candidate))
        {
            return AppointmentRejectionReason.UnverifiedSignedCabinetAppointment;
        }

        var parsed = candidate.ContextExcerpt is { } heading
            ? JorfConnector.ReadCollectiveCabinetAppointment(heading, candidate.Excerpt)
            : JorfConnector.ReadIndividualCabinetAppointment(candidate.Excerpt);
        if (parsed is not { } appointment
            || JorfConnector.ReadCabinetAppointmentTitle(candidate.Title, signedOn) is not { } titleAuthority
            || !JorfConnector.SameCabinetAuthorityRole(appointment.AuthorityRole, titleAuthority)
            || appointment.EffectiveOn != candidate.ClaimedStart
            || !JorfAppointmentEvidence.SameName(candidate.SubjectName, appointment.PersonName)
            || JorfConnector.ReadCabinetSignatory(authority, signature) is not { } signatory
            || signatory.SignedOn != signedOn
            || !JorfConnector.SameCabinetAuthorityRole(appointment.AuthorityRole, signatory.AuthorityRole)
            || !MatchesCabinetOffice(candidate.ClaimedOrganization, signatory))
        {
            return AppointmentRejectionReason.UnverifiedSignedCabinetAppointment;
        }

        return MatchesCabinetRole(claimedRole, ObservationNames.Normalize(appointment.Role), organization)
            ? null : AppointmentRejectionReason.UnresolvedCabinetRole;
    }

    private static bool MatchesCabinetRole(string claimedRole, string officialRole, string organization)
    {
        var cabinetScope = " au sein du " + organization;
        var claimedTitle = claimedRole.EndsWith(cabinetScope, StringComparison.Ordinal)
            ? claimedRole[..^cabinetScope.Length] : claimedRole;
        if (claimedRole == officialRole || JorfAppointmentEvidence.NormalizeCabinetRemit(claimedTitle)
            == JorfAppointmentEvidence.NormalizeCabinetRemit(officialRole))
            return true;

        if (JorfAppointmentEvidence.SameParliamentaryElectedOfficialsRemit(claimedRole, officialRole))
        {
            return true;
        }

        return officialRole switch
        {
            "directeur de cabinet" or "directeur du cabinet" =>
                claimedRole is "directeur de cabinet" or "directeur du cabinet" || claimedRole == "directeur du " + organization,
            "directrice de cabinet" or "directrice du cabinet" =>
                claimedRole is "directrice de cabinet" or "directrice du cabinet" || claimedRole == "directrice du " + organization,
            "chef de cabinet" => claimedRole == "chef de " + organization,
            "cheffe de cabinet" => claimedRole == "cheffe de " + organization,
            "chef adjoint de cabinet" or "chef adjoint du cabinet" =>
                claimedRole is "chef adjoint de cabinet" or "chef adjoint du cabinet" || claimedRole == "chef adjoint du " + organization,
            "cheffe adjointe de cabinet" or "cheffe adjointe du cabinet" =>
                claimedRole is "cheffe adjointe de cabinet" or "cheffe adjointe du cabinet" || claimedRole == "cheffe adjointe du " + organization,
            _ => false
        };
    }

    private static bool MatchesCabinetOffice(string organization, JorfCabinetSignatory signatory)
    {
        var namedCabinet = NamedCabinet().Match(organization.Trim());
        var articleEnd = signatory.AuthorityRole.IndexOf(' ') + 1;
        var signedOffice = signatory.AuthorityRole[articleEnd..];
        if (namedCabinet.Success)
        {
            var pronoun = namedCabinet.Groups["pronoun"];
            var minister = namedCabinet.Groups["minister"].Value;
            if (pronoun.Success && (minister.Equals("Madame", StringComparison.OrdinalIgnoreCase) !=
                pronoun.Value.Equals("elle", StringComparison.OrdinalIgnoreCase)))
                return false;

            var claimedOffice = ObservationNames.Normalize(JorfAppointmentEvidence.ExpandSharedPortfolioArticle(namedCabinet.Groups["office"].Value));
            return JorfAppointmentEvidence.SameName(namedCabinet.Groups["name"].Value, signatory.Name)
                && (claimedOffice == ObservationNames.Normalize(JorfAppointmentEvidence.ExpandSharedPortfolioArticle(signatory.Portfolio))
                    || claimedOffice == ObservationNames.Normalize(JorfAppointmentEvidence.ExpandSharedPortfolioArticle(signedOffice)));
        }

        var unnamedCabinet = UnnamedCabinet().Match(organization.Trim());
        var signatoryArticle = signatory.AuthorityRole[..articleEnd];
        return unnamedCabinet.Success && unnamedCabinet.Groups["masculine"].Success == (signatoryArticle == "Le ")
            && JorfConnector.SameCabinetAuthorityRole(
                JorfAppointmentEvidence.ExpandSharedPortfolioArticle(signatoryArticle + unnamedCabinet.Groups["office"].Value),
                JorfAppointmentEvidence.ExpandSharedPortfolioArticle(signatory.AuthorityRole));
    }

    private static bool HasCabinetLocators(DatedAppointmentCandidate candidate)
    {
        if (candidate.TextId is not { } textId || candidate.AuthorityLocator is not { } authority
            || candidate.SignatureLocator is not { } signature)
        {
            return false;
        }

        var line = ArticleLocator().Match(candidate.Locator);
        if (!IsSingleArticleSegment(line, candidate.ArticleId, out var lineSegment))
            return false;

        if ((candidate.ContextExcerpt is not null || candidate.ContextLocator is not null)
            && (ReadSameArticleLocators(candidate) is not { } article
                || !IsSingleArticleSegment(article.Context, candidate.ArticleId, out var headingSegment)
                || headingSegment >= lineSegment))
        {
            return false;
        }

        var visa = CabinetVisaLocator().Match(authority);
        var articleFile = CabinetArticlePath().Match(line.Groups["path"].Value);
        var versionPath = visa.Groups["path"].Value;
        return articleFile.Success && articleFile.Groups["id"].Value == candidate.ArticleId
            && visa.Success && visa.Groups["text"].Value == textId && visa.Groups["id"].Value == textId
            && articleFile.Groups["archive"].Value == visa.Groups["archive"].Value
            && signature == $"{versionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({textId})";
    }

    private static bool IsSingleArticleSegment(Match locator, string articleId, out int segment)
    {
        segment = 0;
        return locator.Success && locator.Groups["article"].Value == articleId
            && !locator.Groups["plural"].Success && !locator.Groups["lastSegment"].Success
            && int.TryParse(locator.Groups["firstSegment"].ValueSpan, out segment);
    }

    private static (Match Clause, Match Context)? ReadSameArticleLocators(DatedAppointmentCandidate candidate)
    {
        if (candidate.ContextExcerpt is null || candidate.ContextLocator is null
            || candidate.ContextLocator == candidate.Locator)
        {
            return null;
        }

        var clause = ArticleLocator().Match(candidate.Locator);
        var context = ArticleLocator().Match(candidate.ContextLocator);
        return clause.Success && context.Success
            && clause.Groups["article"].Value == candidate.ArticleId
            && context.Groups["article"].Value == candidate.ArticleId
            && clause.Groups["path"].Value == context.Groups["path"].Value
            ? (clause, context) : null;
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

    [GeneratedRegex(@"\Acabinet (?:de (?:madame|monsieur)\b|(?:du|de la) (?:secretaire d etat aupres|ministre aupres)\b|" +
        @"(?:du ministre delegue|de la ministre deleguee) " +
        @"aupres (?:du premier ministre\b|de la premiere ministre\b|" +
        @"(?:du ministre|de la ministre) .+ et (?:du ministre|de la ministre)\b))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetRequiringIssuer();

    [GeneratedRegex(@"\Acabinet de (?<minister>Monsieur|Madame) (?<name>[^,;]+), (?:alors|lorsqu['’](?<pronoun>elle|il) était) (?<office>[^;]+)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex NamedCabinet();

    [GeneratedRegex(@"\Acabinet\s+(?:(?<masculine>du)|de\s+la)\s+(?<office>.+)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking | RegexOptions.Singleline)]
    private static partial Regex UnnamedCabinet();

    [GeneratedRegex(@"\A(?<path>" + JorfArchivePath + @"/texte/version/JORF/TEXT/(?:[0-9]{2}/){5}(?<id>JORFTEXT[0-9]{12})\.xml)" +
        @" :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 \((?<text>JORFTEXT[0-9]{12})\)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetVisaLocator();

    [GeneratedRegex(@"\A" + JorfArchivePath + @"/article/JORF/ARTI/(?:[0-9]{2}/){5}(?<id>JORFARTI[0-9]{12})\.xml\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetArticlePath();

    [GeneratedRegex(@"\A(?<path>.+) :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment(?<plural>s)? (?<firstSegment>[1-9][0-9]*)(?:–(?<lastSegment>[1-9][0-9]*))? \((?<article>JORFARTI[0-9]{12})\)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ArticleLocator();
}
