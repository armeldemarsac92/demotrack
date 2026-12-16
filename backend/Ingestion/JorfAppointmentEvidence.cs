using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record JorfAppointmentClause(string Role, DateOnly? EffectiveDate, string? Institution = null);

internal static partial class JorfAppointmentEvidence
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string OnRequest = ", à sa demande";

    public static string Holder(string name) => Normalize(name, foldAccents: false);

    public static bool SameName(string left, string right) => Holder(left) == Holder(right);

    public static string? Institution(string value)
    {
        var name = OrganizationNames.WithoutAcronym(Normalize(value, foldCase: false));
        return name.Length == 0 ? null : name.ToLowerInvariant();
    }

    public static string? Assignment(string role, string organization)
    {
        role = Normalize(role);
        if (role.Length == 0 || Institution(organization) is not { } office)
            return null;

        // The title may already name the same cabinet as the organization's label.
        var includesCabinet = office.StartsWith("cabinet ", StringComparison.Ordinal)
            && (role.EndsWith(" au " + office, StringComparison.Ordinal)
                || role.EndsWith(" du " + office, StringComparison.Ordinal));
        var assignment = includesCabinet ? role : RoleAtOrganization(role, office);
        return assignment is not null && IsUnambiguousAssignment(assignment) ? CitationKey(assignment) : null;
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

        return MeasureAssignment(clause, effective);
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
        var organization = Institution(dilaOrganization);
        if (organization is null)
            return null;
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

    private static JorfAppointmentClause? MeasureAssignment(string clause, DateOnly? effective)
    {
        clause = Normalize(clause, foldCase: false);
        if (!IsUnambiguousAssignment(clause.ToLowerInvariant()))
            return null;

        var first = AssignmentQualification().Match(clause);
        if (!first.Success)
            return new JorfAppointmentClause(CitationKey(clause), effective);
        if (first.Index == 0)
            return null;

        var role = CitationKey(clause[..first.Index]);
        var location = first;
        var groupBeforeLocation = first.Groups["group"].Success;
        if (groupBeforeLocation)
        {
            var groupEnd = first.Index + first.Length;
            if (groupEnd == clause.Length)
                return new JorfAppointmentClause(role, effective);

            location = first.NextMatch();
            if (!location.Success || location.Index != groupEnd || location.Groups["group"].Success)
                return null;
        }

        // A single administrative qualification may be accompanied by a function group.
        var following = location.NextMatch();
        if (following.Success && (groupBeforeLocation || !following.Groups["group"].Success
            || following.Index + following.Length != clause.Length))
            return null;

        var name = location.Groups["name"];
        var start = name.Success ? name.Index : location.Index + location.Length;
        var end = following.Success ? following.Index : clause.Length;
        var institution = Institution(clause[start..end]);
        if (institution is null || UnclearInstitution().IsMatch(institution)
            || (location.Groups["council"].Success && !institution.Equals(name.Value, StringComparison.OrdinalIgnoreCase)))
            return null;

        return new JorfAppointmentClause(role, effective, institution);
    }

    private static bool IsUnambiguousAssignment(string role) => role.Length > 0 && !PreviousAssignment().IsMatch(role)
        && !EffectiveDateMention().IsMatch(role) && !ConditionalOrFixedTerm().IsMatch(role) && !OtherPerson().IsMatch(role);

    private static string CitationKey(string role) => role.ToLowerInvariant().Replace(", au cabinet ", " au cabinet ", StringComparison.Ordinal);

    internal static string? EndingRole(string clause, string holder)
    {
        var prefix = Cessation().Match(clause);
        if (!prefix.Success)
            return null;
        const string marker = " exercées par ";
        var pos = clause.IndexOf(marker, prefix.Length, StringComparison.Ordinal);
        if (pos <= prefix.Length)
            return null;
        var subject = clause[(pos + marker.Length)..];
        return subject == $"M. {holder}" || subject == $"Mme {holder}"
            ? clause[prefix.Length..pos].TrimEnd(',') : null;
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

    private static string Normalize(string value, bool foldAccents = true, bool foldCase = true)
    {
        var typography = value.Replace('’', '\'').Replace('‐', '-').Replace('‑', '-');
        var normalized = typography.Normalize(foldAccents ? NormalizationForm.FormD : NormalizationForm.FormC);
        var text = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (!foldAccents || CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                text.Append(foldCase ? char.ToLowerInvariant(character) : character);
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

    [GeneratedRegex(@"(?:\A|,? )(?:(?<group>\(groupe [ivx]+\))|du (?<name>(?<council>conseil d'etat))\b|" +
        @"a la (?<name>direction generale)(?= (?:de |du |des |d'))|" +
        @"(?:a l'administration centrale|au sein) (?:de la |de l'|du |des |de |d'))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AssignmentQualification();

    [GeneratedRegex(@"[,;:.!?()]|\b(?:qui|ou|pour|avec|sous|est|sera|chargee? (?:de|d')|" +
        @"et (?:exerce|assure|mene|(?:du |de la |de l'|des |d'|de )?" +
        @"(?:ministere|direction generale|administration centrale|cabinet|conseil|sous-direction|section|service)))\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex UnclearInstitution();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
