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
    private const string CabinetDomainIntroducer = @"(?:de |du |des |d['’])";
    private const string DirectCabinetDomain = CabinetDomainIntroducer + @"\p{L}[\p{L}\p{M}'’‐‑ -]*";
    private const string DirectCabinetOfficePattern = "ministre " + DirectCabinetDomain + @"(?:, " + DirectCabinetDomain + @")*";
    private const string CabinetSupervisor = "(?:du|de la) " + DirectCabinetOfficePattern;
    private const string CabinetOfficePrefix = "(?:ministre|" + StateSecretaryOfficePattern + ") ";
    private const string CabinetCessationPrefix = "cessation de fonctions et ";
    private const string PrimeMinisterOffice = "Premier ministre";
    private const string PrimeMinisterAuthority = "Le " + PrimeMinisterOffice;
    private const string PoleWord = @"\p{L}[\p{L}\p{M}]*(?:['’‐‑-]\p{L}[\p{L}\p{M}]*)*";
    private const string IndependentCabinetDomainWord =
        @"(?!(?:à|après|au|aux|avant|avec|chez|contre|dans|de|depuis|des|dès|du|durant|en|entre|et|hors|" +
        @"jusque|la|le|les|mais|malgré|ni|ou|par|parmi|pendant|pour|près|sans|sauf|selon|sous|sur|vers|via|voire)\b|" +
        @"(?:d|jusqu|l)['’])" + PoleWord;
    private const string IndependentCabinetDomain = @"(?:de (?:la |l['’])?|du |des |d['’])" +
        IndependentCabinetDomainWord + @"(?: " + IndependentCabinetDomainWord + @")*";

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

        var statement = Whitespace().Replace(title, " ").Trim();
        if (IsPrimeMinisterCabinetCompositionTitle(statement, signedOn))
        {
            return PrimeMinisterAuthority;
        }

        var cabinet = CabinetAppointmentTitle().Match(statement);
        return cabinet.Success && ParseFrenchDate(cabinet.Groups["date"].Value.ToLowerInvariant()) == signedOn
            ? ReadCabinetOfficeDeclaration(cabinet) : null;
    }

    internal static bool IsMixedCabinetAppointmentTitle(string title) =>
        Whitespace().Replace(title, " ").Contains(
            " portant " + CabinetCessationPrefix + "nomination au cabinet ", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrimeMinisterCabinetCompositionTitle(string title, DateOnly signedOn)
    {
        var composition = PrimeMinisterCabinetCompositionTitle().Match(title);
        return composition.Success && ParseFrenchDate(composition.Groups["date"].Value.ToLowerInvariant()) == signedOn;
    }

    private static string? ReadCabinetArticleTitle(XElement context, string id)
    {
        var titles = context.Elements("TITRE_TXT");
        if (!titles.Any())
            return null;

        var initialTitles = titles
            .Where(title => !ConsolidatedTextId().IsMatch(Attribute(title, "id_txt") ?? ""))
            .Take(2).ToArray();
        return initialTitles is [var initial] && Attribute(initial, "id_txt") == id && initial.Value is { Length: <= 700 } value
            ? value : "";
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

        var context = Whitespace().Replace(heading, " ").Trim();
        var statement = Whitespace().Replace(excerpt, " ").Trim();
        if (PrimeMinisterCabinetHeading().IsMatch(context))
        {
            return ReadPrimeMinisterCabinetMember(statement) is { } member && member.EffectiveOn is { } date
                ? new JorfCabinetAppointment(member.Name, member.Role, PrimeMinisterAuthority, date)
                : null;
        }

        var cabinet = CabinetHeading().Match(context);
        if (ReadCabinetOfficeDeclaration(cabinet) is not { } authority)
        {
            return null;
        }

        var nominee = CollectiveCabinetMember().Match(statement);
        var headingDate = cabinet.Groups["date"];
        var commonDate = headingDate.Success ? ParseFrenchDate(headingDate.Value.ToLowerInvariant()) : null;
        var memberRole = nominee.Groups["role"].Value.TrimEnd();
        var effective = TerminalCabinetEffectiveDate().Match(memberRole);
        var role = effective.Success ? effective.Groups["role"].Value.TrimEnd() : memberRole;
        var memberDate = effective.Success ? ParseFrenchDate(effective.Groups["date"].Value.ToLowerInvariant()) : null;
        return nominee.Success && !role.EndsWith(',') && CabinetDateMention().Count(statement) == (effective.Success ? 1 : 0)
            && (!headingDate.Success || commonDate is not null)
            && (!effective.Success || (memberDate is not null && (commonDate is null || memberDate == commonDate)))
            && !OtherCabinetSubject().IsMatch(role) && !CabinetAssignment().IsMatch(role)
            && !CabinetAuthorityInRole().IsMatch(role)
            && !OtherIndividualCabinetJob().IsMatch(role) && !CompoundDecision().IsMatch(statement)
            && !CabinetConditionalOrFixedTerm().IsMatch(role)
            && (memberDate ?? commonDate) is { } effectiveOn
            ? new JorfCabinetAppointment(nominee.Groups["name"].Value, role, authority, effectiveOn)
            : null;
    }

    private static List<JorfFact>? ReadPrimeMinisterCabinetFacts(string id, string path, string[] excerpts)
    {
        List<JorfFact>? facts = null;
        (string Excerpt, string Locator)? context = null;
        for (var index = 0; index < excerpts.Length; index++)
        {
            var statement = Whitespace().Replace(excerpts[index], " ").Trim();
            if (statement.Length > 700)
            {
                context = null;
                continue;
            }

            if (PrimeMinisterCabinetHeading().IsMatch(statement))
            {
                context = (statement, ArticleLocator(path, id, index));
                continue;
            }

            if (context is not { } heading
                || (PrimeMinisterCabinetPole().IsMatch(statement) && !OtherCabinetPole().IsMatch(statement)))
            {
                continue;
            }

            if (ReadPrimeMinisterCabinetMember(statement) is not { } member)
            {
                context = null;
                continue;
            }

            if (member.EffectiveOn is { } date)
            {
                (facts ??= []).Add(CreateFact(id, path, index, "nomination", member.Name, statement,
                    IsoDate(date), heading.Locator, heading.Excerpt));
            }
        }

        return facts;
    }

    private static (string Name, string Role, DateOnly? EffectiveOn)? ReadPrimeMinisterCabinetMember(string statement)
    {
        var nominee = PrimeMinisterCabinetMember().Match(statement);
        var role = nominee.Groups["role"].Value.TrimEnd();
        if (!nominee.Success || role.EndsWith(',') || OtherCabinetSubject().IsMatch(role)
            || CabinetAssignment().IsMatch(role) || OtherIndividualCabinetJob().IsMatch(role)
            || CompoundDecision().IsMatch(statement) || CabinetConditionalOrFixedTerm().IsMatch(role))
        {
            return null;
        }

        var dateText = nominee.Groups["date"];
        if (!dateText.Success)
        {
            return CabinetDateMention().IsMatch(statement) ? null : (nominee.Groups["name"].Value, role, null);
        }

        return CabinetDateMention().Count(statement) == 1
            && ParseFrenchDate(dateText.Value.ToLowerInvariant()) is { } date
            ? (nominee.Groups["name"].Value, role, date) : null;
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
        return job[^1] is not (',' or ' ') && !OtherCabinetSubject().IsMatch(job) && !OtherIndividualCabinetJob().IsMatch(job)
            && !CabinetConditionalOrFixedTerm().IsMatch(statement)
            && ParseFrenchDate(nominee.Groups["date"].Value.ToLowerInvariant()) is { } effectiveOn
            ? new JorfCabinetAppointment(nominee.Groups["name"].Value, job, authority, effectiveOn)
            : null;
    }

    internal static bool SameCabinetAuthorityRole(string left, string right)
    {
        left = CabinetTextTypography(left);
        right = CabinetTextTypography(right);
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            || string.Equals(WithoutCabinetPortfolioSerialComma(left), WithoutCabinetPortfolioSerialComma(right),
                StringComparison.OrdinalIgnoreCase);
    }

    private static string WithoutCabinetPortfolioSerialComma(string authority)
    {
        const int articleLength = 3;
        if (!authority.Contains(", et ", StringComparison.OrdinalIgnoreCase)
            || authority[..articleLength] is not ("Le " or "La "))
        {
            return authority;
        }

        var role = authority[articleLength..];
        var portfolio = DelegatedCabinetOffice().Match(role).Groups["portfolio"];
        if (!portfolio.Success || ReadCabinetPortfolio(role, authority.StartsWith("La ", StringComparison.Ordinal)) is null)
        {
            return authority;
        }

        var comma = CabinetPortfolioSerialComma().Match(portfolio.Value).Groups["comma"];
        return comma.Success ? authority.Remove(articleLength + portfolio.Index + comma.Index, 1) : authority;
    }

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
        if (role == PrimeMinisterOffice)
        {
            return feminine ? null : role;
        }

        if (OtherCabinetSubject().IsMatch(role) || CabinetDateMention().IsMatch(role)
            || CabinetSignatureDelegation().IsMatch(role))
        {
            return null;
        }

        var office = DelegatedCabinetOffice().Match(role);
        var jointSupervision = office.Groups["jointSupervision"];
        var portfolio = office.Groups["portfolio"].Value;
        if (office.Success && (office.Groups["gender"].Value == "e") == feminine
            && CabinetCharge().Count(role) == 1 && CabinetMinister().Count(role) == (jointSupervision.Success ? 3 : 2)
            && (!jointSupervision.Success || (!OtherCabinetAuthority().IsMatch(jointSupervision.Value)
                && !OtherCabinetSupervision().IsMatch(role) && !OtherCabinetPortfolioClause().IsMatch(portfolio))))
        {
            return $"{office.Groups["grade"].Value} {portfolio}";
        }

        if (AttachedCabinetOffice().Match(role) is { Success: true } attached)
        {
            var secretary = attached.Groups["secretary"].Success;
            var responsibility = attached.Groups["portfolio"];
            var supervision = attached.Groups["supervision"].Value;
            var expectedMinisters = (secretary ? 0 : 1) + (attached.Groups["jointSupervision"].Success ? 2 : 1);
            if (CabinetMinister().Count(role) != expectedMinisters
                || OtherCabinetPortfolioClause().IsMatch(supervision)
                || OtherCabinetAuthority().IsMatch(supervision) || OtherCabinetSupervision().IsMatch(supervision)
                || CabinetCharge().IsMatch(supervision))
                return null;

            if (!responsibility.Success)
                return secretary ? role : null;

            return (attached.Groups["gender"].Value == "e") == feminine
                && CabinetCharge().Count(role) == 1
                && !OtherCabinetPortfolioClause().IsMatch(responsibility.Value)
                && !OtherCabinetAuthority().IsMatch(responsibility.Value)
                && !OtherCabinetSupervision().IsMatch(responsibility.Value)
                ? $"{attached.Groups["grade"].Value} {responsibility.Value}" : null;
        }

        var ministerOfState = MinisterOfStateCabinetOffice().Match(role);
        if (ministerOfState.Success && (OtherCabinetSupervision().IsMatch(ministerOfState.Groups["portfolio"].Value)
            || OtherCabinetPortfolioClause().IsMatch(ministerOfState.Groups["portfolio"].Value)))
            return null;

        var directOffice = ministerOfState.Success ? ministerOfState.Groups["office"].Value : role;
        return DirectCabinetOffice().IsMatch(directOffice) && CabinetMinister().Count(directOffice) == 1
            && !CabinetCharge().IsMatch(directOffice) && !OtherCabinetAuthority().IsMatch(directOffice) ? directOffice : null;
    }

    private sealed record CabinetSignature(JorfCabinetIssuer Issuer, string AuthorityRole)
    {
        public long RetainedBytes => 120 + 2L * (AuthorityRole.Length + Issuer.AuthorityExcerpt.Length
            + Issuer.AuthorityLocator.Length + Issuer.SignatureExcerpt.Length + Issuer.SignatureLocator.Length);
    }

    [GeneratedRegex(@"\A(?<article>Le|La) (?<role>" + CabinetOfficePrefix + @".+|" + PrimeMinisterOffice + @"),\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex CabinetAuthorityClause();

    [GeneratedRegex(@"\ALEGITEXT[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ConsolidatedTextId();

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

    [GeneratedRegex(@"\ASont nommé(?:e)?s au cabinet (?<article>du|de la) (?<role>" + CabinetOfficePrefix + @"[^:]+?)" +
        @"(?:, à compter du (?<date>" + CalendarDatePattern + @"))? *:\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex CabinetHeading();

    [GeneratedRegex(@"\ASont nommé(?:e)?s au cabinet du (?i:" + PrimeMinisterOffice + @") *:\z", RegexOptions.CultureInvariant)]
    private static partial Regex PrimeMinisterCabinetHeading();

    [GeneratedRegex(@"\A(?:Au pôle|Pôle) " + PoleWord + @"(?:,? " + PoleWord + @")* *:\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrimeMinisterCabinetPole();

    [GeneratedRegex(@"\b(?:cabinet|ministres?|ministères?|auprès|présidences?|président(?:e)?s?|secrétariats?)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherCabinetPole();

    [GeneratedRegex(@"\A(?<role>(?i:" + CabinetMemberRolePattern + @")\b[^;.:!?]*?) *: (?:(?:M\.|Mme) )?" +
        PersonNamePattern + @"(?:, à compter du (?<date>" + CalendarDatePattern + @"))? *[.;]?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrimeMinisterCabinetMember();

    [GeneratedRegex(@"\AArrêté du (?<date>" + CalendarDatePattern +
        @") portant (?:" + CabinetCessationPrefix + @")?nomination au cabinet " +
        @"(?<article>du|de la) (?<role>" + CabinetOfficePrefix + @"[^:]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetAppointmentTitle();

    [GeneratedRegex(@"\AArrêté du (?<date>" + CalendarDatePattern +
        @") relatif à la composition du cabinet du (?i:" + PrimeMinisterOffice + @")\z", RegexOptions.CultureInvariant)]
    private static partial Regex PrimeMinisterCabinetCompositionTitle();

    [GeneratedRegex(@"\A(?<salutation>M\.|Mme) " + PersonNamePattern + @" est nommé(?<gender>e?) " +
        @"(?<job>" + CabinetMemberRolePattern + @"\b[^;.:!?]*?),? au cabinet (?<article>du|de la) " +
        @"(?<role>" + CabinetOfficePrefix + @"[^;.:!?]+?), à compter du (?<date>" + CalendarDatePattern + @")\.\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IndividualCabinetMember();

    [GeneratedRegex(@"\bau (?:sein du )?cabinet\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetAssignment();

    [GeneratedRegex(@"\bcabinet (?:du|de la) (?:ministre\b|" + StateSecretaryOfficePattern + @"\b|" +
        PrimeMinisterOffice + @"\b|Première ministre\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetAuthorityInRole();

    [GeneratedRegex(@"(?:\b(?:ou|et(?: également)?) |, (?:également )?)" + CabinetMemberRolePattern + @"\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherIndividualCabinetJob();

    [GeneratedRegex(@"\AVu (?:le\s|la\s|les\s|l['’])\S.*[;,]\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetVisaCitation();

    [GeneratedRegex(@"\A(?<grade>ministre délégué(?<gender>e?)) auprès " +
        @"(?:(?<jointSupervision>" + CabinetSupervisor + " et " + CabinetSupervisor + @")|" +
        @"(?:du|de la) ministre [^.;:!?]+?|du Premier ministre|de la Première ministre), " +
        @"(?<portfolio>chargé\k<gender> " + CabinetDomainIntroducer + @"\p{L}[^.;:!?]*)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex DelegatedCabinetOffice();

    // Both domains next to the optional comma must stand on their own.
    [GeneratedRegex(@"\Achargée? " + DirectCabinetDomain + @"(?:, " + DirectCabinetDomain + @")*, " +
        IndependentCabinetDomain + @"(?<comma>,) et " + IndependentCabinetDomain + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetPortfolioSerialComma();

    [GeneratedRegex(@"\A(?<grade>(?<secretary>" + StateSecretaryOfficePattern + @")|ministre) auprès " +
        @"(?<supervision>(?<jointSupervision>" + CabinetSupervisor + " et " + CabinetSupervisor + @")|" +
        CabinetSupervisor + @"|du Premier ministre|de la Première ministre)" +
        @"(?:, (?<portfolio>chargé(?<gender>e?) " + CabinetDomainIntroducer + @"\p{L}[^.;:!?]*))?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AttachedCabinetOffice();

    [GeneratedRegex(@"\A" + DirectCabinetOfficePattern + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DirectCabinetOffice();

    [GeneratedRegex(@"\Aministre d['’][ÉE]tat, (?<office>ministre (?<portfolio>.+))\z", RegexOptions.CultureInvariant)]
    private static partial Regex MinisterOfStateCabinetOffice();

    [GeneratedRegex(@"\b(?:ou|cabinet|ministères?|président(?:e)?|directeur|directrice|secrétaire|préf(?:et|ète)|" +
        @"recteur|rectrice|garde des sceaux|porte[-‐‑]parole du gouvernement)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherCabinetSupervision();

    [GeneratedRegex(@"\bet (?:le |la |les |l['’])|,(?! (?:et )?" + CabinetDomainIntroducer + ")",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherCabinetPortfolioClause();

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
