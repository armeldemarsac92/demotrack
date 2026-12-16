using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record JorfCabinetArticle(
    string TextId, string ArticleId, string Title, string SubjectName,
    DateOnly PublishedOn, DateOnly SignedOn, DateOnly EffectiveOn,
    string Excerpt, string Locator, string? ContextExcerpt, string? ContextLocator,
    string AuthorityExcerpt, string AuthorityLocator, string SignatureExcerpt, string SignatureLocator)
{
    internal JorfCabinetAppointment? Read() => JorfConnector.ReadCabinetAppointment(this);
}

internal sealed record JorfCabinetAppointment(string Role, string AuthorityRole, string Portfolio, string Signatory, int Segment,
    int HeadingSegment);

internal sealed partial class JorfConnector
{
    private const string CabinetArchive = @"(?<archive>(?:[0-9]{8}-[0-9]{6}/)?jorf/global)/";
    private const string CabinetPrimeMinister = "Premier ministre";
    private const string CabinetPrimeMinisterAuthority = "Le " + CabinetPrimeMinister;
    private const string CabinetOffice = @"(?:ministre|secrétaire d['’][ÉE]tat) [^:;.!?]+?";
    private const string CabinetOf = @"(?<article>du|de la) (?<office>" + CabinetOffice + ")";
    private const string CabinetEffectiveDate = ", à compter du (?<effective>" + CalendarDatePattern + ")";
    private const string CabinetJob = @"(?:directeur|directrice|conseiller|conseillère|chef|cheffe|secrétaire|chargé de mission|chargée de mission|responsable|attaché|attachée|porte-parole)\b";
    private const string CabinetPerson = @"(?<name>\p{Lu}[\p{L}\p{M}'’‐‑-]*(?: (?:(?:de|du|des|d['’]|la|van|von) )*(?:d['’])?\p{Lu}[\p{L}\p{M}'’‐‑-]*)+)";
    private const string CabinetDomain = @"(?:de |du |des |d['’])";
    private const string CabinetDirectOffice = "ministre " + CabinetDomain + @"\p{L}[\p{L}\p{M}'’‐‑ -]*?(?:, " + CabinetDomain + @"\p{L}[\p{L}\p{M}'’‐‑ -]*?)*?";
    private const string CabinetIndependentDomainWord =
        @"(?!(?:à|après|au|aux|avant|avec|chez|contre|dans|de|depuis|des|dès|du|durant|en|entre|et|hors|" +
        @"jusque|la|le|les|mais|malgré|ni|ou|par|parmi|pendant|pour|près|sans|sauf|selon|sous|sur|vers|via|voire)\b|(?:d|jusqu|l)['’])" +
        @"\p{L}[\p{L}\p{M}]*(?:['’‐‑-]\p{L}[\p{L}\p{M}]*)*";
    private const string CabinetIndependentDomain = @"(?:de (?:la |l['’])?|du |des |d['’])" +
        CabinetIndependentDomainWord + "(?: " + CabinetIndependentDomainWord + ")*";

    internal static JorfCabinetAppointment? ReadCabinetAppointment(JorfCabinetArticle article)
    {
        if (article.SignedOn > article.PublishedOn || article.Title is not { Length: > 0 and <= 700 }
            || article.Excerpt is not { Length: > 0 and <= 700 } || article.ContextExcerpt is { Length: > 700 }
            || article.AuthorityExcerpt is not { Length: > 0 and <= 700 }
            || article.SignatureExcerpt is not { Length: > 0 and <= 300 }
            || string.IsNullOrWhiteSpace(article.SubjectName) || !CabinetLocatorsMatch(article, out var segment, out var headingSegment))
            return null;

        var title = CabinetTitle().Match(CabinetLine(article.Title));
        var authority = CabinetVisa().Match(CabinetLine(article.AuthorityExcerpt));
        var office = authority.Groups["office"].Value;
        var feminine = authority.Groups["article"].Value == "La";
        if (CabinetDate(title, "signed") != article.SignedOn || !authority.Success
            || ReadCabinetPortfolio(office, feminine) is not { } portfolio
            || article.SignatureExcerpt.Split('\n', StringSplitOptions.TrimEntries) is not [var dateLine, var signatureLine]
            || CabinetDate(CabinetSignedDate().Match(CabinetLine(dateLine)), "signed") != article.SignedOn
            || CabinetSigner().Match(CabinetLine(signatureLine)) is not { Success: true } signatory
            || CabinetInstitutionalName().IsMatch(signatory.Value))
            return null;

        var authorityRole = $"{authority.Groups["article"].Value} {office}";
        var primeMinister = title.Groups["composition"].Success;
        if (!SameCabinetAuthority(authorityRole, primeMinister ? CabinetPrimeMinisterAuthority : CabinetAuthority(title)))
            return null;

        var statement = CabinetLine(article.Excerpt);
        var heading = article.ContextExcerpt is { } context ? CabinetLine(context) : null;
        var member = heading is null ? CabinetIndividualMember().Match(statement)
            : primeMinister ? CabinetPrimeMinisterMember().Match(statement) : CollectiveCabinetMember().Match(statement);
        var role = member.Groups["role"].Value.TrimEnd();
        if (!member.Success || CompoundDecision().IsMatch(statement)
            || !JorfAppointmentEvidence.SameName(member.Groups["name"].Value, article.SubjectName))
            return null;

        var effective = CabinetDate(member, "effective");
        if (heading is null)
        {
            if (primeMinister || !SameCabinetAuthority(authorityRole, CabinetAuthority(member))
                || (member.Groups["salutation"].Value == "Mme") != member.Groups["gender"].Success
                || CabinetAssignment().Count(statement) != 1)
                return null;
        }
        else if (primeMinister)
        {
            if (!CabinetPrimeMinisterHeading().IsMatch(heading))
                return null;
        }
        else
        {
            var collective = CabinetCollectiveHeading().Match(heading);
            if (!collective.Success || !SameCabinetAuthority(authorityRole, CabinetAuthority(collective)))
                return null;

            var commonDate = CabinetDate(collective, "effective");
            var memberDate = CabinetTerminalDate().Match(role);
            if (memberDate.Success)
            {
                role = memberDate.Groups["role"].Value.TrimEnd();
                effective = CabinetDate(memberDate, "effective");
            }
            if ((collective.Groups["effective"].Success && commonDate is null)
                || (memberDate.Success && (effective is null || (commonDate is not null && effective != commonDate))))
                return null;
            if (!memberDate.Success && CabinetDateMention().IsMatch(statement))
                return null;
            effective ??= commonDate;
        }

        // A date on the collective heading can supply the effective date when the member has none.
        return effective == article.EffectiveOn && !role.EndsWith(',')
            && CabinetDateMention().Count(statement) <= 1 && !CabinetDateMention().IsMatch(role)
            && !OtherCabinetSubject().IsMatch(role) && !CabinetAssignment().IsMatch(role)
            && !CabinetCompetingJob().IsMatch(role) && !CabinetCondition().IsMatch(statement)
            ? new JorfCabinetAppointment(role, authorityRole, portfolio, signatory.Value, segment, headingSegment) : null;
    }

    private static bool CabinetLocatorsMatch(JorfCabinetArticle article, out int lineSegment, out int headingSegment)
    {
        lineSegment = headingSegment = 0;
        var line = CabinetArticleLocator().Match(article.Locator ?? "");
        var visa = CabinetVisaLocator().Match(article.AuthorityLocator ?? "");
        if (!line.Success || !visa.Success || line.Groups["fileId"].Value != article.ArticleId
            || line.Groups["articleId"].Value != article.ArticleId || visa.Groups["fileId"].Value != article.TextId
            || visa.Groups["textId"].Value != article.TextId || line.Groups["archive"].Value != visa.Groups["archive"].Value
            || article.SignatureLocator != $"{visa.Groups["path"].Value} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({article.TextId})"
            || !int.TryParse(line.Groups["segment"].ValueSpan, out lineSegment))
            return false;

        if (article.ContextExcerpt is null)
            return article.ContextLocator is null;

        var context = CabinetArticleLocator().Match(article.ContextLocator ?? "");
        return context.Success && context.Groups["path"].Value == line.Groups["path"].Value
            && context.Groups["articleId"].Value == article.ArticleId
            && int.TryParse(context.Groups["segment"].ValueSpan, out headingSegment) && headingSegment < lineSegment;
    }

    private static string? ReadCabinetPortfolio(string office, bool feminine)
    {
        if (office == CabinetPrimeMinister)
            return feminine ? null : office;
        // A terminal title on the same signed portfolio is part of the authority key.
        const string spokesperson = ", porte-parole du Gouvernement";
        var mainOffice = office.EndsWith(spokesperson, StringComparison.OrdinalIgnoreCase)
            ? office[..^spokesperson.Length] : office;
        if (OtherCabinetSubject().IsMatch(office) || CabinetDateMention().IsMatch(office)
            || CabinetCondition().IsMatch(office) || CabinetCompetingOffice().IsMatch(mainOffice)
            || CabinetCharges().Count(office) > 1)
            return null;

        var attached = CabinetAttachedOffice().Match(office);
        if (attached.Success)
        {
            var grade = attached.Groups["grade"].Value;
            var supervision = attached.Groups["supervision"].Value;
            var remit = attached.Groups["remit"];
            var delegated = grade.StartsWith("ministre délégué", StringComparison.Ordinal);
            // A delegated minister's supervisor can have a list of adjectives in the same remit.
            var supervisors = CabinetSupervision().Match(delegated ? supervision.Replace(", ", " ", StringComparison.Ordinal) : supervision);
            var joint = supervisors.Groups["second"].Success;
            if (mainOffice != office && (!delegated || joint || !remit.Success))
                return null;
            if (!supervisors.Success || CabinetMinisters().Count(supervision) != (joint ? 2 : 1)
                || CabinetExtraAuthority().IsMatch(supervision) || CabinetCharges().IsMatch(supervision))
                return null;
            if (!remit.Success)
                return attached.Groups["secretary"].Success ? office : null;
            return (attached.Groups["gender"].Success == feminine)
                && (!delegated || grade.EndsWith('e') == feminine)
                && !CabinetExtraAuthority().IsMatch(remit.Value) && !CabinetMinisters().IsMatch(remit.Value)
                && ((delegated && !joint) || !CabinetExtraPortfolioClause().IsMatch(remit.Value))
                ? $"{grade} {remit.Value}" : null;
        }

        const string ministerOfState = @"\Aministre d['’][ÉE]tat, ";
        var directOffice = Regex.Replace(office, ministerOfState, "", RegexOptions.CultureInvariant);
        return CabinetDirectMinister().IsMatch(directOffice) && CabinetMinisters().Count(directOffice) == 1
            && !CabinetCharges().IsMatch(directOffice) && !CabinetExtraAuthority().IsMatch(directOffice)
            ? directOffice : null;
    }

    private static string CabinetAuthority(Match match) =>
        $"{(match.Groups["article"].Value == "de la" ? "La" : "Le")} {match.Groups["office"].Value}";

    private static DateOnly? CabinetDate(Match match, string group) => match.Groups[group].Success
        ? ParseFrenchDate(match.Groups[group].Value.ToLowerInvariant()) : null;

    internal static string CabinetLine(string text) => Whitespace().Replace(text, " ").Trim();

    private static bool SameCabinetAuthority(string left, string right) => string.Equals(
        CabinetAuthorityForComparison(left), CabinetAuthorityForComparison(right), StringComparison.OrdinalIgnoreCase);

    private static string CabinetAuthorityForComparison(string authority)
    {
        authority = authority.Replace('’', '\'').Replace('‐', '-').Replace('‑', '-').Normalize(NormalizationForm.FormC);
        // Only a terminal serial comma between independent portfolio items may vary between excerpts.
        var comma = CabinetSerialComma().Match(authority).Groups["comma"];
        return comma.Success ? authority.Remove(comma.Index, comma.Length) : authority;
    }

    [GeneratedRegex(@"\A(?<path>" + CabinetArchive + @"article/JORF/ARTI/(?:[0-9]{2}/){5}(?<fileId>JORFARTI[0-9]{12})\.xml) :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment (?<segment>[1-9][0-9]*) \((?<articleId>JORFARTI[0-9]{12})\)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetArticleLocator();

    [GeneratedRegex(@"\A(?<path>" + CabinetArchive + @"texte/version/JORF/TEXT/(?:[0-9]{2}/){5}(?<fileId>JORFTEXT[0-9]{12})\.xml) :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 \((?<textId>JORFTEXT[0-9]{12})\)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetVisaLocator();

    [GeneratedRegex(@"\AArrêté du (?<signed>" + CalendarDatePattern + @") (?:portant (?:cessation de fonctions et )?nomination au cabinet " + CabinetOf + @"|(?<composition>relatif à la composition du cabinet du (?i:Premier ministre)))\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetTitle();

    [GeneratedRegex(@"\A(?<article>Le|La) (?<office>" + CabinetOffice + "|" + CabinetPrimeMinister + @"),\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetVisa();

    [GeneratedRegex(@"\AFait le (?<signed>" + CalendarDatePattern + @")\.\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetSignedDate();

    [GeneratedRegex(@"\A" + CabinetPerson + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetSigner();

    [GeneratedRegex(@"\b(?:ministre|directeur|directrice|secrétaire|et|par délégation)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetInstitutionalName();

    [GeneratedRegex(@"\ASont nommé(?:e)?s au cabinet " + CabinetOf + "(?:" + CabinetEffectiveDate + @")? *:\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetCollectiveHeading();

    [GeneratedRegex(@"\ASont nommé(?:e)?s au cabinet du Premier ministre *:\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetPrimeMinisterHeading();

    [GeneratedRegex(@"\A(?<salutation>M\.|Mme) " + CabinetPerson + @" est nommé(?<gender>e)? (?<role>" + CabinetJob + @"[^;.:!?]*?),? au cabinet " + CabinetOf + CabinetEffectiveDate + @"\.\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetIndividualMember();

    [GeneratedRegex(@"\A(?<role>(?i:" + CabinetJob + @")[^;.:!?]*?) *: (?:(?:M\.|Mme) )?" + CabinetPerson + "(?:" + CabinetEffectiveDate + @")? *[.;]?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetPrimeMinisterMember();

    [GeneratedRegex(@"\A(?<role>[^,].*?)" + CabinetEffectiveDate + @"\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetTerminalDate();

    [GeneratedRegex(@"\bau (?:sein du )?cabinet\b|\bcabinet (?:du|de la) (?:ministre|secrétaire d['’]état|premi(?:er|ère) ministre)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetAssignment();

    [GeneratedRegex(@"(?:\b(?:ou|et(?: également)?) |, (?:également )?)" + CabinetJob, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetCompetingJob();

    [GeneratedRegex(@"\b(?:sous (?:réserve|condition)|à (?:la )?condition|pour autant que|pour une durée|pendant|durant|jusqu['’](?:au|aux|en|à)|à titre (?:temporaire|provisoire))\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetCondition();

    [GeneratedRegex(@"\A(?<grade>ministre(?: déléguée?)?|(?<secretary>secrétaire d['’][ÉE]tat)) auprès (?<supervision>[^:;.!?]+?)(?:, (?<remit>chargé(?<gender>e)? " + CabinetDomain + @"\p{L}[^:;.!?]*))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetAttachedOffice();

    [GeneratedRegex(@"\A(?:(?:du Premier ministre|de la Première ministre)|(?:du|de la) " + CabinetDirectOffice + @"(?<second> et (?:du|de la) " + CabinetDirectOffice + @")?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetSupervision();

    [GeneratedRegex(@"\A" + CabinetDirectOffice + @"\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CabinetDirectMinister();

    [GeneratedRegex(@"\b(?:ou|cabinet|ministères?|président(?:e)?|directeur|directrice|préf(?:et|ète)|recteur|rectrice|haut[-‐‑ ]commissaire|garde des sceaux|porte[-‐‑]parole du gouvernement|par délégation)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetCompetingOffice();

    [GeneratedRegex(@"\b(?:délégué(?:e)?|auprès|secrétaire)\b|(?:, | et )(?:le|la) ministre\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetExtraAuthority();

    [GeneratedRegex(@"\bministres?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetMinisters();

    [GeneratedRegex(@"\bchargé(?:e)?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetCharges();

    [GeneratedRegex(@"\bet (?:le |la |les |l['’])|,(?! (?:et )?" + CabinetDomain + ")", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetExtraPortfolioClause();

    [GeneratedRegex(@"\A(?:Le|La) ministre déléguée? auprès .+, chargé(?:e)? " + CabinetDomain + @"[^,]+(?:, " + CabinetDomain + @"[^,]+)*, " + CabinetIndependentDomain + @"(?<comma>,) et " + CabinetIndependentDomain + @"\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetSerialComma();
}
