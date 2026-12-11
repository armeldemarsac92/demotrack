using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record JorfAppointmentClause(string Role, DateOnly? EffectiveDate);

internal static partial class JorfAppointmentEvidence
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string ElectedOfficialsRemit = " et elue?s?";
    private const string AssignmentLocation =
        @"(?:du conseil d'etat|(?:a l'administration centrale|a la direction generale|au sein) " +
        @"(?:du |de la |de l'|des |d')" +
        @"(?![^,;:.]*\b(?:qui|ou|pour|avec|sous|est|sera|chargee? (?:de|d')|et (?:exerce|assure|mene))\b)[^,;:.]+)";

    public static bool SameName(string left, string right) =>
        string.Equals(Normalize(left, foldAccents: false), Normalize(right, foldAccents: false), StringComparison.Ordinal);

    internal static bool SameParliamentaryElectedOfficialsRemit(string left, string right)
    {
        var first = ParliamentaryElectedOfficials().Match(left);
        var second = ParliamentaryElectedOfficials().Match(right);
        return first.Success && second.Success && first.Groups["adviser"].Value == second.Groups["adviser"].Value;
    }

    [GeneratedRegex(@"\A(?<adviser>conseill(?:er|ere) parlementaire)" + ElectedOfficialsRemit + @"\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ParliamentaryElectedOfficials();

    internal static string NormalizeCabinetRemit(string role)
    {
        role = ChiefOfCabinetRemit().Replace(role, "${chief} charge ${preposition} ");
        return CabinetAdviserRemit().Replace(role, "${role} en charge ${remit}");
    }

    internal static string ExpandSharedPortfolioArticle(string office) =>
        SharedPortfolioArticle().Replace(office, "entre les ${first} et les ${second}");

    [GeneratedRegex(@"\bentre les (?<first>[\p{L}\p{M}'’‐‑-]+) et (?:les )?(?<second>(?!les\b)[\p{L}\p{M}'’‐‑-]+)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SharedPortfolioArticle();

    [GeneratedRegex(@"\A(?<chief>chef(?:fe)? de cabinet) (?:en charge|chargee?) (?<preposition>de|du|des) ",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ChiefOfCabinetRemit();

    [GeneratedRegex(@"\A(?:(?<role>conseiller(?: special| technique)?) (?:en charge|charge)|" +
        @"(?<role>conseillere(?: speciale| technique)?) (?:en charge|chargee)) (?<remit>(?:de |du |des |d |d')\S)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetAdviserRemit();

    public static JorfAppointmentClause? Read(string excerpt, string personName, string kind, string dilaRole, string dilaOrganization,
        bool requireDatedAppointment = false)
    {
        var originalRole = ReadIndividualRole(excerpt, personName, kind);
        if (originalRole is null)
        {
            return null;
        }

        var clause = requireDatedAppointment ? originalRole.TrimEnd().TrimEnd('.').TrimEnd() : originalRole.TrimEnd('.', ' ', ',');
        var dates = EffectiveDate().Matches(clause);
        if (requireDatedAppointment && (dates.Count != 1 || dates[0].Index == 0
            || !char.IsWhiteSpace(clause[dates[0].Index - 1]) || dates[0].Index + dates[0].Length != clause.Length
            || ConditionalOrFixedTerm().IsMatch(Normalize(excerpt))))
        {
            return null;
        }

        if (dates.Count > 0)
        {
            clause = requireDatedAppointment
                ? clause[..dates[0].Index].TrimEnd().TrimEnd(',').TrimEnd()
                : clause[..dates[0].Index].TrimEnd(' ', ',');
        }

        var role = Normalize(dilaRole);
        var organization = Normalize(OrganizationAcronym().Replace(dilaOrganization, ""));
        var expected = RoleAtOrganization(role, organization);
        if (expected is null)
        {
            return null;
        }

        // The organization has to qualify the appointed function, not a prior job or the signing authority.
        var cabinet = organization.StartsWith("cabinet ", StringComparison.Ordinal);
        var datedCabinetCessation = cabinet && requireDatedAppointment && kind == "fin_fonctions";
        var normalizedClause = Normalize(clause);
        if (datedCabinetCessation)
        {
            role = NormalizeCabinetRemit(role);
            normalizedClause = NormalizeCabinetRemit(normalizedClause);
        }

        var qualifiedRole = cabinet && (role.EndsWith(" au " + organization, StringComparison.Ordinal)
            || role.EndsWith(" du " + organization, StringComparison.Ordinal));
        var remit = datedCabinetCessation
            ? ParliamentaryElectedOfficials().Match(role) : Match.Empty;
        var rolePattern = remit.Success ? Regex.Escape(remit.Groups["adviser"].Value) + ElectedOfficialsRemit : Regex.Escape(role);
        var organizationPattern = datedCabinetCessation ? CabinetCessationPortfolioPattern(organization) : Regex.Escape(organization);
        var expectedPattern = cabinet
            ? qualifiedRole
                ? Regex.Escape(role[..^organization.Length]) + organizationPattern
                : rolePattern + @",? au " + organizationPattern
            : Regex.Escape(expected);
        if (datedCabinetCessation && CabinetRoleCessationPattern(role, organization, organizationPattern) is { } cabinetPattern)
            expectedPattern = $"(?:{expectedPattern}|{cabinetPattern})";
        // The dated nomination must end with the assignment and its administrative location.
        var assignmentEnd = requireDatedAppointment
            ? @"(?: \(groupe [ivx]+\))?(?:,? " + AssignmentLocation + @"(?:, " + AssignmentLocation + @")*)?\z"
            : @"(?=\z|,| \(groupe [ivx]+\)| a l'administration centrale | a la direction generale | au sein d[eu] | du conseil d'etat\b)";
        var pattern = @"\A" + expectedPattern + assignmentEnd;
        if (!Regex.IsMatch(normalizedClause, pattern, RegexOptions.CultureInvariant))
        {
            return null;
        }

        var effective = dates.Count == 1 && DateOnly.TryParseExact(
            dates[0].Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy",
            French, DateTimeStyles.None, out var date) ? (DateOnly?)date : null;
        return new JorfAppointmentClause(clause, effective);
    }

    private static string CabinetCessationPortfolioPattern(string organization)
    {
        var pattern = new StringBuilder();
        var consumed = 0;
        foreach (Match pair in SharedPortfolioArticle().Matches(organization))
        {
            pattern.Append(Regex.Escape(organization[consumed..pair.Index]));
            pattern.Append(Regex.Escape($"entre les {pair.Groups["first"].Value} et "));
            pattern.Append(@"(?:les\ )?");
            pattern.Append(Regex.Escape(pair.Groups["second"].Value));
            consumed = pair.Index + pair.Length;
        }

        return pattern.Append(Regex.Escape(organization[consumed..])).ToString();
    }

    private static string? CabinetRoleCessationPattern(string role, string organization, string organizationPattern)
    {
        var attachedOffice = new[] { " au sein du ", " au ", " du " }
            .Select(prefix => prefix + organization)
            .FirstOrDefault(suffix => role.EndsWith(suffix, StringComparison.Ordinal));
        var title = attachedOffice is null ? role : role[..^attachedOffice.Length];
        title = title == "chef de " + organization ? "chef de cabinet"
            : title == "cheffe de " + organization ? "cheffe de cabinet" : title;
        var inCabinet = Regex.Escape(title) + @",? (?:au |au sein du )" + organizationPattern;
        return title is "chef de cabinet" or "cheffe de cabinet"
            ? $"(?:{inCabinet}|{Regex.Escape(title[..title.IndexOf(' ')] + " de ")}{organizationPattern})"
            : ChiefOfCabinetRemit().IsMatch(title) || CabinetAdviserRemit().IsMatch(title) ? inCabinet : null;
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

    [GeneratedRegex(@"\AIl est mis fin(?:, à sa demande,)? aux fonctions de ", RegexOptions.CultureInvariant)]
    private static partial Regex Cessation();

    [GeneratedRegex(@"\A(?:M\.|Mme)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex CessationNamePrefix();

    [GeneratedRegex(@"\b(?:M\.|Mme\b|Mlle\b|Monsieur\b|Madame\b|en remplacement de\b|en succession de\b|en lieu et place de\b)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherPerson();

    [GeneratedRegex(@"\bà compter du (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\b", RegexOptions.CultureInvariant)]
    private static partial Regex EffectiveDate();

    [GeneratedRegex(@"\b(?:sous (?:reserve|condition)|a (?:la )?condition|pour autant que|si (?:elle|il|l'interessee?)|" +
        @"pour une duree|pendant|durant|jusqu'(?:au|aux|en|a)|a titre (?:temporaire|provisoire))\b", RegexOptions.CultureInvariant)]
    private static partial Regex ConditionalOrFixedTerm();

    [GeneratedRegex(@"(?: \([A-Z0-9][A-Z0-9/-]{1,14}\)| - [A-Z0-9][A-Z0-9/-]{1,14})\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationAcronym();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
