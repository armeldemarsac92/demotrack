using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record JorfAppointmentClause(string Role, DateOnly? EffectiveDate);

internal static partial class JorfAppointmentEvidence
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string OnRequest = ", à sa demande";
    private const string AdministrativeLocation =
        @"(?:du conseil d'etat|(?:a l'administration centrale|a la direction generale|au sein) " +
        @"(?:du |de la |de l'|des |d')" +
        @"(?![^,;:.]*\b(?:qui|ou|pour|avec|sous|est|sera|chargee? (?:de|d')|et (?:exerce|assure|mene))\b)[^,;:.!?]+)";

    public static string Holder(string name) => Normalize(name, foldAccents: false);

    public static bool SameName(string left, string right) => Holder(left) == Holder(right);

    public static string? Assignment(string role, string organization)
    {
        role = Normalize(role);
        organization = Normalize(OrganizationAcronym().Replace(organization, ""));
        if (role.Length == 0 || organization.Length == 0)
            return null;

        // The title may already name the same cabinet as the organization's label.
        var includesCabinet = organization.StartsWith("cabinet ", StringComparison.Ordinal)
            && (role.EndsWith(" au " + organization, StringComparison.Ordinal)
                || role.EndsWith(" du " + organization, StringComparison.Ordinal));
        var assignment = includesCabinet ? role : RoleAtOrganization(role, organization);
        return assignment is null ? null : CitationKey(assignment);
    }

    public static JorfAppointmentClause? Measure(string excerpt, string personName, string kind)
    {
        var holder = Holder(personName);
        if (holder.Length == 0 || kind is not ("nomination" or "fin_fonctions"))
            return null;

        excerpt = Whitespace().Replace(excerpt.Trim().Normalize(NormalizationForm.FormC), " ");
        if (ConditionalOrFixedTerm().IsMatch(Normalize(excerpt))
            || ReadIndividualRole(excerpt, holder, kind) is not { } role)
            return null;

        var clause = role.TrimEnd();
        if (clause.EndsWith('.'))
            clause = clause[..^1].TrimEnd();

        if (kind == "fin_fonctions" && clause.EndsWith(OnRequest, StringComparison.Ordinal))
            clause = clause[..^OnRequest.Length];

        var dates = EffectiveDate().Matches(clause);
        DateOnly? effective = null;
        if (dates.Count == 1)
        {
            var date = dates[0];
            if (date.Index == 0 || clause[date.Index - 1] != ' ' || date.Index + date.Length != clause.Length
                || ParseEffectiveDate(date) is not { } day)
                return null;

            effective = day;
            clause = clause[..date.Index].TrimEnd().TrimEnd(',').TrimEnd();
        }
        else if (dates.Count > 1 || kind == "nomination")
        {
            return null;
        }

        return CitationKey(Normalize(clause), allowLocation: true) is { } key
            ? new JorfAppointmentClause(key, effective) : null;
    }

    public static JorfAppointmentClause? Read(string excerpt, string personName, string kind, string dilaRole, string dilaOrganization)
    {
        var originalRole = ReadIndividualRole(excerpt, personName, kind);
        if (originalRole is null)
        {
            return null;
        }

        var clause = originalRole.TrimEnd('.', ' ', ',');
        var dates = EffectiveDate().Matches(clause);
        if (dates.Count > 0)
        {
            clause = clause[..dates[0].Index].TrimEnd(' ', ',');
        }

        var role = Normalize(dilaRole);
        var organization = Normalize(OrganizationAcronym().Replace(dilaOrganization, ""));
        var expected = RoleAtOrganization(role, organization);
        if (expected is null)
        {
            return null;
        }

        // The organization has to qualify the appointed function, not a prior job or the signing authority.
        var expectedPattern = organization.StartsWith("cabinet ", StringComparison.Ordinal)
            ? Regex.Escape(role) + @",? au " + Regex.Escape(organization)
            : Regex.Escape(expected);
        var pattern = @"\A" + expectedPattern +
            @"(?=\z|,| \(groupe [ivx]+\)| a l'administration centrale | a la direction generale | au sein d[eu] | du conseil d'etat\b)";
        if (!Regex.IsMatch(Normalize(clause), pattern, RegexOptions.CultureInvariant))
        {
            return null;
        }

        var effective = dates.Count == 1 ? ParseEffectiveDate(dates[0]) : null;
        return new JorfAppointmentClause(clause, effective);
    }

    private static DateOnly? ParseEffectiveDate(Match match) => DateOnly.TryParseExact(
        match.Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy",
        French, DateTimeStyles.None, out var date) ? date : null;

    private static string? CitationKey(string role, bool allowLocation = false)
    {
        if (PreviousAssignment().IsMatch(role) || EffectiveDateMention().IsMatch(role)
            || ConditionalOrFixedTerm().IsMatch(role) || OtherPerson().IsMatch(role))
            return null;

        // The measure may append an administrative location to the office itself.
        if (allowLocation && AssignmentLocationSuffix().Match(role) is { Success: true, Index: > 0 } location)
            role = role[..location.Index];

        // The entire title and office must agree, including lists and repeated terms.
        return role.Length == 0 ? null : role.Replace(", au cabinet ", " au cabinet ", StringComparison.Ordinal);
    }

    private static string? ReadIndividualRole(string excerpt, string personName, string kind)
    {
        var prefix = kind == "fin_fonctions" ? Cessation().Match(excerpt) : null;
        if (prefix?.Success == true)
        {
            var remainder = excerpt[prefix.Length..];
            var name = CessationNamePrefix().Match(remainder);
            var endOfName = name.Length + personName.Length;
            if (!name.Success || remainder.Length <= endOfName
                || !SameName(remainder[name.Length..endOfName], personName)
                || remainder[endOfName] is not (' ' or ','))
            {
                return null;
            }

            var role = remainder[endOfName..].TrimStart(' ', ',');
            const string capacity = "en qualité de ";
            return OtherPerson().IsMatch(role) ? null
                : role.StartsWith(capacity, StringComparison.Ordinal) ? role[capacity.Length..] : role;
        }

        var match = (kind == "nomination" ? Appointment() : Discharge()).Match(excerpt);
        var subject = match.Groups["name"];
        return match.Success && SameName(subject.Value, personName)
            && !OtherPerson().IsMatch(excerpt[(subject.Index + subject.Length)..]) ? match.Groups["role"].Value : null;
    }

    private static string? RoleAtOrganization(string role, string organization)
    {
        if (organization.StartsWith("cabinet ", StringComparison.Ordinal))
        {
            return $"{role} au {organization}";
        }

        if (organization.StartsWith("direction generale ", StringComparison.Ordinal) &&
            role is "directeur general" or "directrice generale")
        {
            return role + organization["direction generale".Length..];
        }

        if (organization.StartsWith("sous-direction ", StringComparison.Ordinal) &&
            role is "sous-directeur" or "sous-directrice")
        {
            return role + organization["sous-direction".Length..];
        }

        if (organization.StartsWith("service ", StringComparison.Ordinal) && role is "chef de service" or "cheffe de service")
        {
            return role[..role.IndexOf(' ')] + " du " + organization;
        }

        if (organization.StartsWith("service ", StringComparison.Ordinal) && role is "chef du service" or "cheffe du service")
        {
            return role + organization["service".Length..];
        }

        if (organization.StartsWith("section ", StringComparison.Ordinal) && role is "president" or "presidente")
        {
            return role + " de la " + organization;
        }

        return null;
    }

    private static string Normalize(string value, bool foldAccents = true)
    {
        var typography = value.Replace('’', '\'').Replace('‐', '-').Replace('‑', '-');
        var normalized = typography.Normalize(foldAccents ? NormalizationForm.FormD : NormalizationForm.FormC);
        var text = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (!foldAccents || CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                text.Append(char.ToLowerInvariant(character));
            }
        }

        return Whitespace().Replace(text.ToString().Trim(), " ");
    }

    private const string Name = @"(?:M\.|Mme)\s+(?<name>[^,]+?)";

    [GeneratedRegex(@"\A" + Name + @"(?:, [^\r\n]+?,)? est nommé(?:e)?\s+(?<role>\S.+)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Appointment();

    [GeneratedRegex(@"\A" + Name + @"(?:, [^\r\n]+?,)? est déchargé(?:e)? de ses fonctions de (?<role>\S.+)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Discharge();

    [GeneratedRegex(@"\AIl est mis fin(?:" + OnRequest + ",)? aux fonctions de ", RegexOptions.CultureInvariant)]
    private static partial Regex Cessation();

    [GeneratedRegex(@"\A(?:M\.|Mme)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex CessationNamePrefix();

    [GeneratedRegex(@"\b(?:M\.|Mme\b|Mlle\b|Monsieur\b|Madame\b|en remplacement de\b|en succession de\b|en lieu et place de\b)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherPerson();

    [GeneratedRegex(@"\bà compter du (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\b", RegexOptions.CultureInvariant)]
    private static partial Regex EffectiveDate();

    [GeneratedRegex(@"\b(?:a compter|a partir|avec effet)\b", RegexOptions.CultureInvariant)]
    private static partial Regex EffectiveDateMention();

    [GeneratedRegex(@"\b(?:sous (?:reserve|condition)|a (?:la )?condition|pour autant que|si (?:elle|il|l'interessee?)|" +
        @"pour une duree|pendant|durant|jusqu'(?:au|aux|en|a)|a titre (?:temporaire|provisoire))\b", RegexOptions.CultureInvariant)]
    private static partial Regex ConditionalOrFixedTerm();

    [GeneratedRegex(@"\b(?:anciennement|auparavant|precedemment|jusqu'alors)\b|\bancien(?:ne)? (?:directeur|directrice|chef|cheffe|president|presidente|conseiller|conseillere)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex PreviousAssignment();

    [GeneratedRegex(@"(?: \(groupe [ivx]+\)(?:,? " + AdministrativeLocation + @"(?:, " + AdministrativeLocation + @")*)?|" +
        @",? " + AdministrativeLocation + @"(?:, " + AdministrativeLocation + @")*)\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AssignmentLocationSuffix();

    [GeneratedRegex(@"(?: \([A-Z0-9][A-Z0-9/-]{1,14}\)| - [A-Z0-9][A-Z0-9/-]{1,14})\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationAcronym();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
