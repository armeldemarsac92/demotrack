using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "senat-hearings";
    private const string MappingVersion = "rules:5";
    private const string AppendixMappingVersion = "rules:6";
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const string OfficialSite = "https://www.senat.fr";
    private const string License = "Conditions de reproduction du Sénat (https://www.senat.fr/mentions-legales.html)";
    private const string NameWord = @"(?:d['’])?\p{Lu}[\p{L}\p{M}'’‐‑-]*";
    private const string DatedOrganizationType =
        @"agence|association|centre|collectivité|comité|commission|conseil|direction|entreprise|établissement|fédération|fondation|groupe|hôpital|institut|ministère|observatoire|organisation|région|service|société|syndicat|union|université";
    private const string OrganizationArticle = @"(?:(?:l['’]|(?:la|le|les) ))?";
    private static readonly Uri Origin = new(OfficialSite);
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public static bool IsSupportedSelector(string selector) => AppendixPath().IsMatch(selector);

    public async Task<SenateHearingEdition> ReadManualReportAsync(string selector,
        SenateHearingAnalysisSelection? selection, CancellationToken token)
    {
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        using var appendix = await ReadSelectedAppendixAsync(client, selector, timeout.Token);
        var edition = ReadAppendixEdition(appendix, selection, timeout.Token);
        return edition.AnalysisRequested || edition.Snapshot is { Received: > 0 } ? edition
            : throw new InvalidDataException("Aucune affiliation nominative n’est lisible dans cette annexe du Sénat.");
    }

    private async Task<VerifiedAppendix> ReadSelectedAppendixAsync(HttpClient client, string selector,
        CancellationToken token, string? archiveSession = null)
    {
        var path = AppendixPath().Match(selector);
        if (!path.Success)
            throw new ArgumentException("Indiquez le chemin de la page HTML numérotée d’une annexe du Sénat.", nameof(selector));

        var report = path.Groups["report"].Value;
        var appendixUrl = new Uri(Origin, selector);
        var reportUrl = new Uri(Origin, $"/rap/{report}/{report}.html");
        var coverBytes = await DownloadAsync(client, reportUrl, token);
        using var cover = await ParseAsync(coverBytes, token);
        var edition = ReadEdition(cover, reportUrl, path, archiveSession);

        var links = cover.QuerySelectorAll(".page-content section.section li > a[href]")
            .Select(link => (Title: Text(link), Href: link.GetAttribute("href")))
            .Where(link => AppendixHeading().IsMatch(link.Title)).Distinct().ToArray();
        if (links is not [var link] || !Uri.TryCreate(reportUrl, link.Href, out var linked) ||
            linked.GetLeftPart(UriPartial.Query) != appendixUrl.AbsoluteUri || !AppendixAnchor().IsMatch(linked.Fragment))
        {
            throw new InvalidDataException("Le sommaire du Sénat ne désigne pas cette page comme annexe d’auditions unique.");
        }

        return await ReadVerifiedAppendixAsync(client, reportUrl, linked, link.Title, edition, path, token,
            archiveSession);
    }

    private async Task<VerifiedAppendix> ReadVerifiedAppendixAsync(HttpClient client, Uri reportUrl, Uri linked,
        string title, SenateReportEdition edition, Match path, CancellationToken token, string? archiveSession = null)
    {
        var appendixUrl = new Uri(linked.GetLeftPart(UriPartial.Path));
        var appendixBytes = await DownloadAsync(client, appendixUrl, token);
        var appendix = await ParseAsync(appendixBytes, token);
        try
        {
            var appendixEdition = ReadEdition(appendix, reportUrl, path, archiveSession);
            if ((appendixEdition.Title, appendixEdition.Date) != (edition.Title, edition.Date))
                throw new InvalidDataException("Le titre ou la date de l’annexe diffère du sommaire du Sénat.");

            var heading = appendix.GetElementById(linked.Fragment[1..])?.Closest("h2");
            if (heading?.ParentElement is not { LocalName: "section" } section || !section.ClassList.Contains("section") ||
                !AppendixHeading().IsMatch(Text(heading)) || Text(heading) != title)
            {
                throw new InvalidDataException("Le titre d’annexe ne correspond pas au renvoi du sommaire du Sénat.");
            }

            var scope = $"{path.Groups["report"].Value}:hearings";
            var document = SenateDocument(scope, (edition.Title, edition.Date), $"{edition.Title} — {title}", appendixUrl,
                appendixBytes, AppendixMappingVersion);
            return new VerifiedAppendix(appendix, heading, document, reportUrl, linked, edition.Date);
        }
        catch
        {
            appendix.Dispose();
            throw;
        }
    }

    private static SenateHearingEdition ReadAppendixEdition(VerifiedAppendix appendix,
        SenateHearingAnalysisSelection? selection, CancellationToken token)
    {
        var heading = appendix.Heading;
        var scope = appendix.Document.ExternalId;
        var datedLayout = IsDatedWitnessLayout(Text(heading));
        if (selection is not null || datedLayout)
        {
            if (selection is null && (ExplicitlyEmptyAppendix(heading) ||
                !HearingSectionBlocks(heading, token).Any(passage => passage.Block.LocalName == "p" && passage.Text.Length > 0)))
                return new SenateHearingEdition(scope, null);

            return new SenateHearingEdition(scope, null, AnalysisRequested: true,
                AnalysisInput: selection is not null ? ReadAnalysisInput(appendix, selection, token) : null,
                DatedWitnessDocument: datedLayout ? (appendix.Document, appendix.Cover) : null);
        }

        var affiliations = ReadAffiliations(heading, appendix.DepositedOn, token);
        var snapshot = affiliations.Count > 0 || ExplicitlyEmptyAppendix(heading)
            ? BuildSnapshot(scope, appendix.Document, appendix.Cover, appendix.Anchor, affiliations, appendix.DepositedOn)
            : null;
        return new SenateHearingEdition(scope, snapshot);
    }

    private ObservationDocument SenateDocument(string scope, (string Title, DateOnly Date) edition,
        string title, Uri url, byte[] bytes, string mappingVersion = MappingVersion)
    {
        var depositedOn = edition.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new ObservationDocument(scope, $"{mappingVersion}:{depositedOn}", "Sénat", title,
            url.AbsoluteUri, License, clock.GetUtcNow(), PublishedOn: null, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static bool ExplicitlyEmptyAppendix(IElement heading)
    {
        return heading.NextElementSibling is { LocalName: "p" } paragraph &&
            paragraph.QuerySelector("a[href], br") is null && EmptyAppendixLabel().IsMatch(Text(paragraph)) &&
            paragraph.NextElementSibling?.LocalName is null or "nav" or "h2";
    }

    private static CancellationTokenSource ReadTimeout(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        return timeout;
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri != url || response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Le Sénat n’a pas renvoyé un document HTML complet à l’URL officielle.");
        }

        await response.Content.LoadIntoBufferAsync(MaxPageBytes, token);
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    private static async Task<IDocument> ParseAsync(byte[] bytes, CancellationToken token)
    {
        var ending = Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, bytes.Length - 256)));
        if (!HtmlEnding().IsMatch(ending))
            throw new InvalidDataException("Le document HTML du Sénat est incomplet.");

        using var stream = new MemoryStream(bytes);
        return await new HtmlParser().ParseDocumentAsync(stream, token);
    }

    private static SenateReportEdition ReadEdition(IDocument html, Uri reportUrl, Match path,
        string? archiveSession = null)
    {
        var canonical = html.QuerySelectorAll("head link[rel='canonical']");
        var titles = html.QuerySelectorAll("header h1.page-title");
        if (canonical.Length != 1 || canonical[0].GetAttribute("href") != reportUrl.AbsoluteUri ||
            titles.Length != 1 || titles[0].ParentElement is not { } metadata || Text(titles[0]).Length is 0 or > 500)
        {
            throw new InvalidDataException("L’édition officielle du rapport du Sénat est introuvable.");
        }

        var dates = metadata.QuerySelectorAll("p > time[date]");
        if (dates.Length != 1 || dates[0].ParentElement is not { } notice ||
            DepositNotice().Match(Text(notice)) is not { Success: true } deposit ||
            deposit.Groups["number"].Value.TrimStart('0') != path.Groups["number"].Value.TrimStart('0') ||
            (archiveSession is null
                ? !deposit.Groups["year"].Value.EndsWith(path.Groups["year"].Value, StringComparison.Ordinal)
                : deposit.Groups["session"].Value != archiveSession) ||
            Text(dates[0]) != deposit.Groups["date"].Value ||
            !DateOnly.TryParseExact(dates[0].GetAttribute("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ||
            !DateOnly.TryParseExact(Text(dates[0]).Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy",
                French, DateTimeStyles.None, out var printedDate) || date != printedDate ||
            date.Year - int.Parse(deposit.Groups["year"].Value, CultureInfo.InvariantCulture) is not (0 or 1))
        {
            throw new InvalidDataException("Le numéro ou la date de dépôt du rapport du Sénat est introuvable.");
        }

        return new SenateReportEdition(Text(titles[0]), date, deposit.Groups["session"].Value);
    }

    private static List<Affiliation> ReadAffiliations(IElement heading, DateOnly depositedOn, CancellationToken token)
    {
        var result = new List<Affiliation>();
        var reading = !Text(heading).EndsWith("CONTRIBUTIONS ÉCRITES", StringComparison.OrdinalIgnoreCase);
        string? organization = null;
        DateOnly? hearingOn = null;
        var paragraph = 0;
        foreach (var (block, text) in HearingSectionBlocks(heading, token))
        {
            if (!IsPlainHearingParagraph(block))
            {
                organization = null;
                hearingOn = null;
                continue;
            }

            paragraph++;
            if (reading && hearingOn.HasValue && block.PreviousElementSibling?.FirstElementChild is { LocalName: "u" } previousDate &&
                ParseHearingDate(Text(previousDate), depositedOn) == hearingOn &&
                block.FirstElementChild is { LocalName: "u" } hearingMode && block.ChildElementCount == 1 &&
                text == Text(hearingMode) && (text.Equals("Audition", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("Table ronde", StringComparison.OrdinalIgnoreCase)))
            {
                organization = null;
                continue;
            }

            if (block.ClassList.Contains("sh_center"))
            {
                hearingOn = null;
                if (text.Equals("PERSONNES ENTENDUES", StringComparison.OrdinalIgnoreCase))
                {
                    reading = true;
                    organization = null;
                    continue;
                }
            }

            if (!reading)
                continue;
            if (HearingSectionLabel().IsMatch(text))
                hearingOn = null;
            if (block.FirstElementChild is { LocalName: "u" } dateMarker)
            {
                organization = null;
                hearingOn = block.ChildElementCount == 1 && text == Text(dateMarker)
                    ? ParseHearingDate(text, depositedOn)
                    : null;
                continue;
            }

            if (ReadInlineOrganizationHeading(block) is { } inline)
            {
                organization = null;
                var witnesses = inline.Label is { } inlineLabel
                    ? ReadInlineAffiliations(inline.Emphasis, inlineLabel, paragraph, hearingOn)
                    : [];
                result.AddRange(witnesses);
                if (witnesses.Count == 0)
                    hearingOn = null;
                continue;
            }

            if (block.FirstElementChild is { LocalName: "strong" or "b" } label &&
                block.ChildElementCount == 1 && text == Text(label))
            {
                organization = ReadOrganization(text.TrimEnd(' ', ':'));
                if (organization is null)
                    hearingOn = null;
                continue;
            }

            var witness = WitnessLine().Match(text);
            if (organization is not null && witness.Success)
            {
                var role = ReadRole(witness.Groups["role"].Value);
                if (role is not null)
                    result.Add(new Affiliation(organization, witness.Groups["name"].Value, role, paragraph, hearingOn));
            }
            else
            {
                organization = null;
                hearingOn = null;
            }
        }

        return result;
    }

    private static IEnumerable<(IElement Block, string Text)> HearingSectionBlocks(IElement heading,
        CancellationToken token)
    {
        for (var block = heading.NextElementSibling; block is not null; block = block.NextElementSibling)
        {
            token.ThrowIfCancellationRequested();
            if (block.LocalName is "nav" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
                yield break;

            var text = Text(block);
            if (ContributionLabel().IsMatch(text))
                yield break;

            yield return (block, text);
        }
    }

    private static bool IsPlainHearingParagraph(IElement block) =>
        block.LocalName == "p" && block.QuerySelector("a[href], br") is null;

    [GeneratedRegex(@"\A" + OrganizationArticle + "(?:" + DatedOrganizationType + @") .+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatedOrganizationLabel();

    [GeneratedRegex(@"\b(?:et|ou) (?!(?:de |d['’]|du |des |à |au |aux |pour ))|\b(?:et|ou) (?:de |d['’]|du |des |à |au |aux |pour )" +
        OrganizationArticle + "(?:" + DatedOrganizationType + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinedDatedOrganizations();

    [GeneratedRegex(@"\A(?:(?:la|le|les) )?groupe de travail\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericDatedOrganization();

    private static DateOnly? ParseHearingDate(string text, DateOnly depositedOn)
    {
        var normalized = text.Replace("1er ", "1 ", StringComparison.OrdinalIgnoreCase);
        return DateOnly.TryParseExact(normalized, ["dddd d MMMM yyyy", "d MMMM yyyy"], French,
            DateTimeStyles.None, out var date) && date <= depositedOn ? date : null;
    }

    private static (IElement Emphasis, string? Label)? ReadInlineOrganizationHeading(IElement block)
    {
        var first = block.ChildNodes.FirstOrDefault(node => !string.IsNullOrWhiteSpace(node.TextContent));
        if (block.FirstElementChild is { LocalName: "em" } emphasis)
        {
            var label = Text(emphasis);
            if (label.StartsWith("- ", StringComparison.Ordinal))
                return (emphasis, first == emphasis ? label[2..] : null);
        }
        if (first is IText marker && Text(marker) == "-" && marker.NextSibling is IElement { LocalName: "em" } organization)
            return (organization, Text(organization));
        return null;
    }

    private static List<Affiliation> ReadInlineAffiliations(
        IElement emphasis, string heading, int paragraph, DateOnly? hearingOn)
    {
        if (!heading.EndsWith(':') || ReadOrganization(heading.TrimEnd(' ', ':')) is not { } organization)
            return [];

        var affiliations = new List<Affiliation>();
        var next = emphasis.NextSibling;
        while (next is IText whitespace && string.IsNullOrWhiteSpace(whitespace.TextContent))
            next = next.NextSibling;
        var plural = false;
        while (next is IElement { LocalName: "strong" or "b" } witness && witness.NextSibling is IText roleNode)
        {
            var name = InlineName().Match(Text(witness));
            var salutation = name.Groups["salutation"].Value;
            if (!name.Success || (salutation.Length == 0 && !plural))
                return [];
            plural = salutation is "MM." or "Mmes" || (plural && salutation.Length == 0);

            next = roleNode.NextSibling;
            var roleText = Normalize(roleNode.TextContent);
            if (!roleText.StartsWith(", ", StringComparison.Ordinal))
                return [];
            roleText = roleText[2..];
            if (next is not null)
            {
                if (roleText.EndsWith(" et", StringComparison.Ordinal))
                    roleText = roleText[..^3];
                else if (next is IElement { LocalName: "strong" or "b", ChildElementCount: 0 } spacer &&
                    string.IsNullOrWhiteSpace(spacer.TextContent) &&
                    spacer.NextSibling is IText conjunction && Text(conjunction) == "et" &&
                    conjunction.NextSibling is IElement { LocalName: "strong" or "b" } followingWitness &&
                    ReadRole(roleText.TrimEnd(' ', ',')) is not null)
                    next = followingWitness;
                else if (!roleText.EndsWith(','))
                    return [];
                roleText = roleText.TrimEnd(' ', ',');
            }

            if (ReadRole(roleText) is { } role)
                affiliations.Add(new Affiliation(organization, name.Groups["name"].Value, role, paragraph, hearingOn));
        }

        return next is null ? affiliations : [];
    }

    private static string? ReadOrganization(string value) =>
        OrganizationLabel().IsMatch(value) && !AmbiguousOrganization().IsMatch(value) ? value : null;

    private static string? ReadRole(string value)
    {
        var role = value.TrimEnd(' ', '.', ';');
        return RoleLabel().IsMatch(role) && !AmbiguousRole().IsMatch(role) && !DatedRole().IsMatch(role) ? role : null;
    }

    private static ObservationSnapshot BuildSnapshot(string scope, ObservationDocument document, Uri reportUrl,
        Uri anchor, List<Affiliation> affiliations, DateOnly? depositedOn)
    {
        var observations = new List<Observation>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var uniquePositions = 0;
        var date = depositedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string[] withdrawalAliases = document.Url == reportUrl.AbsoluteUri
            ? [document.Url] : [document.Url, reportUrl.AbsoluteUri];
        var withdrawals = withdrawalAliases.Select(alias => new ObservationWithdrawalKey("document", alias)).ToArray();
        var positions = affiliations.GroupBy(affiliation => (
            Organization: ObservationNames.Normalize(affiliation.Organization),
            Person: ObservationNames.Normalize(affiliation.Name),
            Role: ObservationNames.Normalize(affiliation.Role),
            ProofOn: depositedOn.HasValue ? null : affiliation.HearingOn));
        foreach (var group in positions)
        {
            var affiliation = group.MaxBy(item => item.HearingOn)!;
            var organizationHash = Hash(group.Key.Organization);
            var personHash = Hash(group.Key.Person);
            // Minutes supply one observed date for each hearing. Its proof can only share observations from that day.
            var proofScope = group.Key.ProofOn is { } proofOn
                ? $"{scope}:hearing:{proofOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : scope;
            var organizationKey = $"{proofScope}:organization:{organizationHash}";
            var personKey = $"{proofScope}:person:{organizationHash}:{personHash}";
            var positionKey = $"{proofScope}:affiliation:{organizationHash}:{personHash}:{Hash(group.Key.Role)}";

            var locator = affiliation.PdfLocation is { } pdf
                ? FormattableString.Invariant($"{document.Url}#page={pdf.Page} / dépôt du {date} / ligne {pdf.Line}")
                : affiliation.HearingReference?.AbsoluteUri ??
                    $"{anchor.AbsoluteUri} / dépôt du {date} / paragraphe {affiliation.Paragraph}";
            if (affiliation.HearingOn is { } hearingOn)
                locator += $" / audition du {hearingOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            if (affiliation.HearingDateParagraph is { } dateParagraph)
                locator += FormattableString.Invariant($" / date au paragraphe {dateParagraph}");
            if (affiliation.OrganizationParagraph is { } organizationParagraph && organizationParagraph != affiliation.Paragraph)
                locator += FormattableString.Invariant($" / organisme au paragraphe {organizationParagraph}");
            var evidence = new ObservationEvidence(positionKey, locator,
                "official_record", depositedOn ?? affiliation.HearingOn, [], SourceRecordId: scope,
                WithdrawalKeys: withdrawals, Document: document);
            if (keys.Add(personKey))
            {
                // The Senate gives a display name without separately labelled family and given names.
                observations.Add(new PersonObservation(evidence with { ExternalId = personKey },
                    personKey, "", affiliation.Name));
            }
            if (keys.Add(organizationKey))
            {
                observations.Add(new OrganizationObservation(evidence with { ExternalId = organizationKey },
                    organizationKey, affiliation.Organization, "documented_organization", "unknown", null, [], []));
            }

            uniquePositions++;
            observations.Add(new PositionObservation(evidence, personKey, organizationKey, affiliation.Role,
                ProfessionalAffiliation.PositionKind(group.Key.Role), "unknown", AffiliationIdentityRole: AffiliationIdentityRole.Mention,
                AffiliationHearingOn: affiliation.HearingOn, AffiliationOrganizationLabel: affiliation.Organization));
        }

        return new ObservationSnapshot(Source, document, observations, uniquePositions, 0,
            new Dictionary<string, int>(), PublicationScope: scope, DocumentWithdrawalAliases: withdrawalAliases,
            TrackDocumentCorrections: true);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Text(INode node) => Normalize(InnerText(node));

    private static string InnerText(INode node) => node switch
    {
        IElement { LocalName: "br" } => " ",
        IElement element => string.Concat(element.ChildNodes.Select(InnerText)),
        IText text => text.TextContent,
        _ => ""
    };

    private static string Normalize(string value) => Whitespace().Replace(value, " ").Trim().Normalize(NormalizationForm.FormC);

    [GeneratedRegex(@"\A/rap/(?<report>[alr](?<year>[0-9]{2})-(?<number>[0-9]{1,4})(?:-[0-9]{1,4}){0,4})/\k<report>[1-9][0-9]{0,3}\.html\z")]
    private static partial Regex AppendixPath();

    [GeneratedRegex(@"\A(?:Rapport(?: général| d’information| d'information)?|Avis) n° *(?<number>[0-9]{1,4}) \((?<session>(?<year>[0-9]{4})-[0-9]{4})\),(?: [^,]{1,80},){0,4} déposé le (?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DepositNotice();

    [GeneratedRegex(@"\A#toc[0-9]{1,6}\z")]
    private static partial Regex AppendixAnchor();

    [GeneratedRegex(@"\A(?:néant|aucune personne entendue)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyAppendixLabel();

    [GeneratedRegex(@"\Aliste des personnes (?:auditionnées|entendues(?: (?:et des contributions écrites|dans le cadre des auditions|par (?:le rapporteur|la rapporteure|les rapporteurs|la commission)))?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppendixHeading();

    [GeneratedRegex(@"\A(?:[-–—]\s*)?(?:contributions? écrites?|liste des contributions(?: écrites)?)\s*[:\-–—]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContributionLabel();

    [GeneratedRegex(@"\A(?:[-–—] )?(?:auditions?|tables?[ \-‐‑]rondes?|personnes entendues)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HearingSectionLabel();

    [GeneratedRegex(@"\A[\p{Lu}\p{N}][^:;.!?–—/+&]{0,179}\z")]
    private static partial Regex OrganizationLabel();

    [GeneratedRegex(@"\A(?i:auditions?|tables?[ \-‐‑]rondes?|participants?|personnalités?|personnes?|experts?|universitaires?|contributions?|annexes?|Mme)\b| et \p{Lu}")]
    private static partial Regex AmbiguousOrganization();

    [GeneratedRegex(@"\A(?:[-–—] )?(?:M\.?|Mme\.?) (?<name>" + NameWord + @"(?: (?:de|du|des|la|le|van|von|" + NameWord + @")){0,6} " + NameWord + @"), (?<role>.+)\z")]
    private static partial Regex WitnessLine();

    [GeneratedRegex(@"\A(?:(?<salutation>M\.|Mme|MM\.|Mmes) )?(?<name>" + NameWord + @"(?: (?:de|du|des|la|le|van|von|" + NameWord + @")){0,6} " + NameWord + @")\z")]
    private static partial Regex InlineName();

    [GeneratedRegex(@"\A(?:(?:sous[‐‑-])?direct(?:eur|rice)|chef(?:fe)?|secrétaire|président(?:e)?|vice[‐‑-]président(?:e)?|responsable|délégué(?:e)?|chargé(?:e)?|adjoint(?:e)?|conseill(?:er|ère)|administrat(?:eur|rice)|juriste|ingénieur(?:e)?)\b[^;.!?]{0,299}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RoleLabel();

    [GeneratedRegex(@"\b(?i:chez|ancien(?:ne)?|exerçait)\b|\b(?:M\.|Mme) |\b(?i:d['’]|(?:de|du|des|pour|à|au|aux) (?:la |le |les |l['’])?)[«“""]?\p{Lu}| (?i:et) (?:directeur|directrice|président|présidente|responsable|délégué|déléguée|chef|cheffe|membre)\b| \p{Lu}[\p{L}\p{M}'’‐‑-]*\z")]
    private static partial Regex AmbiguousRole();

    [GeneratedRegex(@"\b(?:(?:de|du|en|entre|depuis|jusqu['’]en) (?:[0-9]{1,2}(?:er)? \p{L}+ )?(?:19|20)[0-9]{2}|(?:19|20)[0-9]{2}\s*(?:[-–—]|à|et)\s*(?:19|20)[0-9]{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatedRole();

    [GeneratedRegex(@"</body>\s*</html>\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlEnding();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private sealed record SenateReportEdition(string Title, DateOnly Date, string Session);

    private sealed record VerifiedAppendix(IDocument Html, IElement Heading, ObservationDocument Document,
        Uri Cover, Uri Anchor, DateOnly DepositedOn) : IDisposable
    {
        public void Dispose() => Html.Dispose();
    }

    private sealed record Affiliation(string Organization, string Name, string Role, int Paragraph, DateOnly? HearingOn,
        Uri? HearingReference = null, (int Page, int Line)? PdfLocation = null, int? HearingDateParagraph = null,
        int? OrganizationParagraph = null);
}
