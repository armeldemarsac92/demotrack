using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record JorfCabinetIssuer(
    string AuthorityExcerpt, string AuthorityLocator, string SignatureExcerpt, string SignatureLocator);

internal sealed record JorfCabinetSignatory(string Name, string AuthorityRole, string Portfolio, DateOnly SignedOn);

internal sealed record JorfCabinetAppointment(
    string PersonName, string Role, string AuthorityRole, DateOnly EffectiveOn);

internal sealed partial class JorfConnector
{
    private const string DirectCabinetDomain = @"(?:de |du |des |d['’])\p{L}[\p{L}\p{M}'’‐‑ -]*";

    private static CabinetSignature? ReadCabinetIssuer(XElement version, string path, string id, string title, DateOnly signedOn)
    {
        if (ReadCabinetAppointmentTitle(title, signedOn) is not { } titleOffice)
        {
            return null;
        }

        var visas = ReadVersionLines(version, "VISAS");
        var signatures = ReadVersionLines(version, "SIGNATAIRES");
        if (visas.Length < 2 || !SameCabinetText(visas[^1], "Arrête :") || signatures.Length != 2
            || visas.Skip(1).SkipLast(1).Any(line => !CabinetVisaCitation().IsMatch(line)))
        {
            return null;
        }

        var signature = string.Join('\n', signatures);
        if (ReadCabinetSignatory(visas[0], signature) is not { } signatory || signatory.SignedOn != signedOn
            || !SameCabinetAuthorityRole(signatory.AuthorityRole, titleOffice))
        {
            return null;
        }

        var issuer = new JorfCabinetIssuer(visas[0], $"{path} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({id})",
            signature, $"{path} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({id})");
        return new CabinetSignature(issuer, signatory.AuthorityRole);
    }

    internal static string? ReadCabinetAppointmentTitle(string title, DateOnly signedOn)
    {
        if (title.Length > 700)
        {
            return null;
        }

        var cabinet = CabinetAppointmentTitle().Match(Whitespace().Replace(title, " ").Trim());
        return cabinet.Success && ParseFrenchDate(cabinet.Groups["date"].Value.ToLowerInvariant()) == signedOn
            ? ReadCabinetOfficeDeclaration(cabinet) : null;
    }

    private static string? ReadCabinetArticleTitle(XElement context, string id)
    {
        var titles = context.Elements("TITRE_TXT").Take(2).ToArray();
        return titles switch
        {
            [] => null,
            [var title] when Attribute(title, "id_txt") == id && title.Value is { Length: <= 700 } value => value,
            _ => ""
        };
    }

    private static string[] ReadVersionLines(XElement version, string section)
    {
        var group = version.Element(section);
        var content = group?.Element("CONTENU");
        if (group is null || content is null || version.Elements(section).Skip(1).Any() || group.Elements().Skip(1).Any()
            || group.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
        {
            return [];
        }

        return ArticleLines(content);
    }

    private static JorfFact WithCabinetIssuer(JorfFact fact, CabinetSignature signature)
    {
        if (fact is not { Kind: "nomination", EffectiveAt: not null })
        {
            return fact;
        }

        var appointment = fact.ContextExcerpt is { } heading
            ? ReadCollectiveCabinetAppointment(heading, fact.Excerpt)
            : ReadIndividualCabinetAppointment(fact.Excerpt);
        return appointment is not null && IsoDate(appointment.EffectiveOn) == fact.EffectiveAt
            && JorfAppointmentEvidence.SameName(appointment.PersonName, fact.PersonName)
            && SameCabinetAuthorityRole(appointment.AuthorityRole, signature.AuthorityRole)
            ? fact with { CabinetIssuer = signature.Issuer }
            : fact;
    }

    internal static JorfCabinetSignatory? ReadCabinetSignatory(string authorityExcerpt, string signatureExcerpt)
    {
        if (authorityExcerpt.Length > 700 || signatureExcerpt.Length > 300)
        {
            return null;
        }

        var authority = CabinetAuthorityClause().Match(Whitespace().Replace(authorityExcerpt, " ").Trim());
        var signatureLines = signatureExcerpt.Split('\n', StringSplitOptions.TrimEntries);
        if (!authority.Success || signatureLines is not [var dateLine, var nameLine]
            || CabinetSignatureDelegation().IsMatch(signatureExcerpt))
        {
            return null;
        }

        var role = authority.Groups["role"].Value;
        var article = authority.Groups["article"].Value;
        var portfolio = ReadCabinetPortfolio(role, article == "La");
        var date = CabinetSignatureDate().Match(Whitespace().Replace(dateLine, " "));
        var name = CabinetSignatureName().Match(Whitespace().Replace(nameLine, " "));
        return portfolio is not null
            && name.Success && !CabinetInstitutionalName().IsMatch(name.Value)
            && date.Success && ParseFrenchDate(date.Groups["date"].Value) is { } signedOn
            ? new JorfCabinetSignatory(name.Value, $"{article} {role}", portfolio, signedOn)
            : null;
    }

    internal static JorfCabinetAppointment? ReadCollectiveCabinetAppointment(string heading, string excerpt)
    {
        if (heading.Length > 700 || excerpt.Length > 700)
        {
            return null;
        }

        var cabinet = CabinetHeading().Match(Whitespace().Replace(heading, " ").Trim());
        if (ReadCabinetOfficeDeclaration(cabinet) is not { } authority)
        {
            return null;
        }

        var statement = Whitespace().Replace(excerpt, " ").Trim();
        var nominee = CollectiveCabinetMember().Match(statement);
        var effective = TerminalCabinetEffectiveDate().Match(nominee.Groups["role"].Value.TrimEnd());
        var role = effective.Groups["role"].Value.Trim();
        return nominee.Success && effective.Success && !role.EndsWith(',') && CabinetDateMention().Count(statement) == 1
            && !OtherCabinetSubject().IsMatch(role) && !CompoundDecision().IsMatch(statement)
            && !CabinetConditionalOrFixedTerm().IsMatch(role)
            && ParseFrenchDate(effective.Groups["date"].Value.ToLowerInvariant()) is { } effectiveOn
            ? new JorfCabinetAppointment(nominee.Groups["name"].Value, role, authority, effectiveOn)
            : null;
    }

    internal static JorfCabinetAppointment? ReadIndividualCabinetAppointment(string excerpt)
    {
        if (excerpt.Length > 700)
        {
            return null;
        }

        var statement = Whitespace().Replace(excerpt, " ").Trim();
        var nominee = IndividualCabinetMember().Match(statement);
        if (!nominee.Success || (nominee.Groups["salutation"].Value == "Mme") != (nominee.Groups["gender"].Length == 1)
            || ReadCabinetOfficeDeclaration(nominee) is not { } authority
            || CabinetDateMention().Count(statement) != 1 || CabinetAssignment().Count(statement) != 1
            || CompoundDecision().IsMatch(statement))
        {
            return null;
        }

        var job = nominee.Groups["job"].Value;
        return !job.EndsWith(',') && !OtherCabinetSubject().IsMatch(job) && !OtherIndividualCabinetJob().IsMatch(job)
            && !CabinetConditionalOrFixedTerm().IsMatch(statement)
            && ParseFrenchDate(nominee.Groups["date"].Value.ToLowerInvariant()) is { } effectiveOn
            ? new JorfCabinetAppointment(nominee.Groups["name"].Value, job, authority, effectiveOn)
            : null;
    }

    internal static bool SameCabinetAuthorityRole(string left, string right) =>
        SameCabinetText(left, right);

    private static bool SameCabinetText(string left, string right) =>
        string.Equals(CabinetTextTypography(left), CabinetTextTypography(right), StringComparison.OrdinalIgnoreCase);

    private static string CabinetTextTypography(string value) =>
        Whitespace().Replace(value.Trim().Replace('’', '\'').Replace('‐', '-').Replace('‑', '-'), " ")
            .Normalize(NormalizationForm.FormC);

    private static string? ReadCabinetOfficeDeclaration(Match declaration)
    {
        var authority = declaration.Groups["role"].Value;
        var feminine = declaration.Groups["article"].Value == "de la";
        return declaration.Success && ReadCabinetPortfolio(authority, feminine) is not null
            ? $"{(feminine ? "La" : "Le")} {authority}" : null;
    }

    private static string? ReadCabinetPortfolio(string role, bool feminine)
    {
        if (OtherCabinetSubject().IsMatch(role) || CabinetDateMention().IsMatch(role)
            || CabinetSignatureDelegation().IsMatch(role))
        {
            return null;
        }

        var office = DelegatedCabinetOffice().Match(role);
        if (office.Success && (office.Groups["gender"].Value == "e") == feminine
            && CabinetCharge().Count(role) == 1 && CabinetMinister().Count(role) == 2)
        {
            return $"{office.Groups["grade"].Value} {office.Groups["portfolio"].Value}";
        }

        return DirectCabinetOffice().IsMatch(role) && CabinetMinister().Count(role) == 1
            && !CabinetCharge().IsMatch(role) && !OtherCabinetAuthority().IsMatch(role) ? role : null;
    }

    private sealed record CabinetSignature(JorfCabinetIssuer Issuer, string AuthorityRole)
    {
        public long RetainedBytes => 120 + 2L * (AuthorityRole.Length + Issuer.AuthorityExcerpt.Length
            + Issuer.AuthorityLocator.Length + Issuer.SignatureExcerpt.Length + Issuer.SignatureLocator.Length);
    }

    [GeneratedRegex(@"\A(?<article>Le|La) (?<role>ministre .+),\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetAuthorityClause();

    [GeneratedRegex(@"\AFait le (?<date>" + CalendarDatePattern + @")\.\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetSignatureDate();

    [GeneratedRegex(@"\A" + PersonNamePattern + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetSignatureName();

    [GeneratedRegex(@"\b(?:par délégation|pour (?:le|la) ministre|p\.?\s*d\.)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetSignatureDelegation();

    [GeneratedRegex(@"\b(?:ministre|directeur|directrice|secrétaire|et)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetInstitutionalName();

    [GeneratedRegex(@"\ASont nommé(?:e)?s au cabinet (?<article>du|de la) (?<role>ministre [^:]+?) *:\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex CabinetHeading();

    [GeneratedRegex(@"\AArrêté du (?<date>" + CalendarDatePattern + @") portant nomination au cabinet " +
        @"(?<article>du|de la) (?<role>ministre [^:]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetAppointmentTitle();

    [GeneratedRegex(@"\A(?<salutation>M\.|Mme) " + PersonNamePattern + @" est nommé(?<gender>e?) " +
        @"(?<job>" + CabinetMemberRolePattern + @"\b[^;.:!?]*?) au cabinet (?<article>du|de la) " +
        @"(?<role>ministre [^;.:!?]+?), à compter du (?<date>" + CalendarDatePattern + @")\.\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IndividualCabinetMember();

    [GeneratedRegex(@"\bau (?:sein du )?cabinet\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetAssignment();

    [GeneratedRegex(@"(?:\b(?:ou|et(?: également)?) |, (?:également )?)" + CabinetMemberRolePattern + @"\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherIndividualCabinetJob();

    [GeneratedRegex(@"\AVu (?:le\s|la\s|les\s|l['’])\S.*[;,]\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetVisaCitation();

    [GeneratedRegex(@"\A(?<grade>ministre délégué(?<gender>e?)) auprès (?:du|de la) ministre [^.;:!?]+?, " +
        @"(?<portfolio>chargé\k<gender> (?:de |du |des |d['’])\p{L}[^.;:!?]*)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex DelegatedCabinetOffice();

    [GeneratedRegex(@"\Aministre " + DirectCabinetDomain + @"(?:, " + DirectCabinetDomain + @")*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DirectCabinetOffice();

    [GeneratedRegex(@"\b(?:délégué(?:e)?|auprès|secrétaire d['’]état|garde des sceaux|porte[-‐‑]parole du gouvernement)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherCabinetAuthority();

    [GeneratedRegex(@"\bchargé(?:e)?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetCharge();

    [GeneratedRegex(@"\bministres?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetMinister();

    [GeneratedRegex(@"\A(?<role>[^,].*?), à compter du (?<date>" + CalendarDatePattern + @")\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TerminalCabinetEffectiveDate();

    [GeneratedRegex(@"\b(?:sous (?:réserve|condition)|à (?:la )?condition|pour autant que|pour une durée|pendant|durant|" +
        @"jusqu['’](?:au|aux|en|à)|à titre (?:temporaire|provisoire))\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetConditionalOrFixedTerm();
}
