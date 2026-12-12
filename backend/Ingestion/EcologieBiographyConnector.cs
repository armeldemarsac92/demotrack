using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class EcologieBiographyConnector(
    IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "ecologie-biographies";
    internal static readonly Uri Index = new("https://www.ecologie.gouv.fr/ministres");
    private const int MaxNotices = 20;
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const int MaxCareerItems = 40;
    internal const string License = "Licence ouverte Etalab 2.0";
    internal const string Producer = "Ministères de la Transition écologique et de l’Aménagement du territoire (ecologie.gouv.fr)";
    private const string Date = @"(?:[0-9]{4}(?:, (?:[0-9]{1,2} )?[\p{L}]+)?|(?:[0-9]{1,2} )?[\p{L}]+ [0-9]{4})";
    private const string Start = $"(?<start>{Date})";
    private const string End = $"(?<end>{Date})";
    private const string Range = $@"{Start} *(?:[-–—/]|(?:à|et)) *{End}";
    private const string CabinetResponsibility = @"charg(?:é|ée) (?:de l'|de |du |des )(?!.*\b(?:au|aux|auprès|cabinet|ministre|et|pour|sur)\b)[\p{Ll}\p{M}'‐‑-]+(?: [\p{Ll}\p{M}'‐‑-]+)*";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly Regex LeadingDates = new(
        $@"^(?:De {Range},|{Range} *:|{Start} \(depuis\) *:) (?<claim>.+)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TrailingDates = new(
        $@" \((?:depuis {Start}|{Range})\)(?=$|[.,;]| et )",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    public async Task<BiographyCollection> ReadAsync(CancellationToken cancellationToken)
    {
        var (profiles, received, indexSha256, _) = await ReadNoticesAsync(ReadProfile, cancellationToken);
        return new BiographyCollection(profiles, received, indexSha256);
    }

    internal Task<(IReadOnlyList<Notice> Notices, int Received, string IndexSha256, string[] Gone)> CaptureAsync(
        CancellationToken cancellationToken) => ReadNoticesAsync((link, page) =>
        {
            var (section, items) = ReadCareer(link, page);
            return CaptureNotice(link, page, section, items);
        }, cancellationToken);

    private async Task<(IReadOnlyList<T> Notices, int Received, string IndexSha256, string[] Gone)> ReadNoticesAsync<T>(
        Func<MinisterLink, Page, T> readNotice, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        Page index;
        MinisterLink[] links;
        using (var activity = Telemetry.Activities.StartActivity("biography.discover"))
        {
            index = await ReadPageAsync(client, Index, cancellationToken)
                ?? throw new InvalidDataException("L’index des ministres n’est plus publié.");
            links = ReadIndex(index.Content);
            activity?.SetTag("source", Source);
            activity?.SetTag("biography.notices", links.Length);
        }
        var notices = new List<T>(links.Length);
        var gone = new List<string>();
        foreach (var link in links)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, cancellationToken);
            var page = await ReadPageAsync(client, link.Url, cancellationToken);
            if (page is null)
                gone.Add(link.Url.AbsoluteUri);
            else
                notices.Add(readNotice(link, page));
        }

        return (notices, links.Length, index.Hash, gone.Order(StringComparer.Ordinal).ToArray());
    }

    private static MinisterLink[] ReadIndex(string main)
    {
        if (Text(PageTitle().Match(main).Groups[1].Value) != "Ministres")
        {
            throw new InvalidDataException("L’index des ministres n’a pas été retrouvé.");
        }

        var cards = MinisterCards().Matches(main);
        if (cards.Count is 0 or > MaxNotices)
        {
            throw new InvalidDataException("L’index des ministres ne contient pas un nombre valide de notices.");
        }

        var links = cards.Select(card =>
        {
            var link = CardLink().Match(card.Groups[1].Value);
            var href = WebUtility.HtmlDecode(link.Groups[1].Value);
            var name = Text(link.Groups[2].Value);
            if (!NoticePath().IsMatch(href) || !PersonName().IsMatch(name))
            {
                throw new InvalidDataException("L’index des ministres contient un lien de notice invalide.");
            }
            return new MinisterLink(new Uri(Index, href), name);
        }).ToArray();
        if (links.Select(link => link.Url).Distinct().Count() != links.Length)
        {
            throw new InvalidDataException("L’index des ministres contient des liens de notices en double.");
        }

        return links;
    }

    private static (string Section, string[] Items) ReadCareer(MinisterLink link, Page page)
    {
        if (!MinisterPage().IsMatch(page.Content) || Text(PageTitle().Match(page.Content).Groups[1].Value) != link.Name)
        {
            throw new InvalidDataException("L’identité de la notice du ministère n’a pas été retrouvée.");
        }

        var career = CareerList().Matches(page.Content);
        if (career.Count != 1)
        {
            throw new InvalidDataException("La section professionnelle de la notice n’a pas été retrouvée.");
        }

        var items = ListItems().Matches(career[0].Groups[3].Value);
        if (items.Count is 0 or > MaxCareerItems)
        {
            throw new InvalidDataException("La liste professionnelle de la notice est invalide.");
        }

        var section = Text(career[0].Groups[2].Value);
        return (section, items.Select(item => Text(item.Groups[1].Value)).ToArray());
    }

    private BiographyProfile ReadProfile(MinisterLink link, Page page)
    {
        var (section, items) = ReadCareer(link, page);
        var positions = new List<BiographyPosition>();
        for (var index = 0; index < items.Length; index++)
        {
            var locator = $"{section}, élément {index + 1}";
            positions.AddRange(ReadPositions(items[index], link.Name, locator));
        }
        var notice = CaptureNotice(link, page, section, items);
        return new BiographyProfile(notice.Id, notice.GivenName, notice.FamilyName, notice.Document, notice.UpdatedAt,
            ConsolidateDocumentedRoles(IdentifyDocumentedAcronyms(positions)).ToArray());
    }

    private Notice CaptureNotice(MinisterLink link, Page page, string section, IReadOnlyList<string> items)
    {
        var updatedAt = ReadEditorialDate(page.Content, "Mis à jour le ");
        var publishedAt = ReadEditorialDate(page.Content, "Publié le ");
        if (updatedAt is null && publishedAt is null)
        {
            throw new InvalidDataException("La date éditoriale de la notice n’a pas été retrouvée.");
        }
        var slug = link.Url.AbsolutePath[1..];
        var id = $"ecologie-{slug}";
        var document = new SourceDocument($"{Source}:{id}:{page.Hash}",
            Producer,
            "Notices biographiques des ministres", slug, link.Url.AbsoluteUri, link.Name, clock.GetUtcNow().ToString("O"),
            publishedAt, slug, License, page.Hash);
        var space = link.Name.IndexOf(' ');
        return new Notice(id, link.Name[..space], link.Name[(space + 1)..], document, updatedAt, section, items);
    }

    private static async Task<Page?> ReadPageAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri != url)
        {
            throw new InvalidDataException("Le ministère n’a pas répondu directement à l’URL officielle.");
        }
        if (url != Index && response.StatusCode == HttpStatusCode.Gone)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "text/html")
        {
            throw new InvalidDataException("Le ministère n’a pas renvoyé une page HTML complète.");
        }

        await response.Content.LoadIntoBufferAsync(MaxPageBytes, timeout.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        var html = await response.Content.ReadAsStringAsync(timeout.Token);
        var main = MainContent().Match(NonContent().Replace(html, ""));
        if (!main.Success)
        {
            throw new InvalidDataException("La page du ministère ne contient pas de contenu principal.");
        }
        return new Page(main.Groups[1].Value, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static string? ReadEditorialDate(string main, string prefix)
    {
        var matches = Paragraphs().Matches(main).Select(match => Text(match.Groups[1].Value))
            .Where(text => text.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0)
        {
            return null;
        }
        if (matches.Length != 1 || ParseDate(matches[0][prefix.Length..]) is not { Length: 10 } date)
        {
            throw new InvalidDataException("Une date éditoriale de la notice du ministère est invalide.");
        }
        return date;
    }

    private static string? ParseDate(string value)
    {
        if (value.Length == 0)
        {
            return null;
        }
        if (DateOnly.TryParseExact(value, ["d MMMM yyyy", "dd MMMM yyyy", "yyyy, d MMMM", "yyyy, dd MMMM"], French, DateTimeStyles.None, out var day))
        {
            return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        // The day only makes the value parseable. It is never included in the projection.
        if (DateOnly.TryParseExact("1 " + value, ["d MMMM yyyy", "d yyyy, MMMM"], French, DateTimeStyles.None, out var month))
        {
            return month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        if (value.Length == 4 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year > 0)
        {
            return value;
        }
        throw new InvalidDataException("Une date du parcours professionnel du ministère est invalide.");
    }

    internal static IEnumerable<BiographyPosition> ReadPositions(string item, string person, string locator)
    {
        var comparable = CompareText(item);
        var leading = LeadingDates.Match(comparable);
        if (leading.Success)
        {
            var claim = leading.Groups["claim"];
            var position = ReadPosition(item[claim.Index..], item, leading, person, locator);
            if (position is not null)
            {
                yield return position;
            }
            yield break;
        }

        var trailing = TrailingDates.Matches(comparable);
        if (trailing.Count == 0)
        {
            // Avoid losing a date expressed in a format this parser does not recognize.
            if (!StandaloneYear().IsMatch(item) && ReadPosition(item, item, null, person, locator) is { } undated)
            {
                yield return undated;
            }
            yield break;
        }

        var offset = 0;
        var ordinal = 0;
        foreach (Match dates in trailing)
        {
            var claim = item[offset..dates.Index];
            if (NamesOtherSubject(claim, person))
                yield break;

            var end = dates.Index + dates.Length;
            var proofLocator = trailing.Count == 1 ? locator : $"{locator}, proposition {++ordinal}";
            var position = ReadPosition(claim, item[offset..end], dates, person, proofLocator);
            if (position is null)
                yield break;

            yield return position;
            offset = end;
        }
    }

    private static BiographyPosition? ReadPosition(string claim, string excerpt, Match? dates, string person, string locator)
    {
        claim = claim.Trim();
        if (NamesOtherSubject(claim, person))
            return null;

        var withoutOtherPerson = NamedPersonSuffix().Replace(claim, "");
        if (withoutOtherPerson != claim && dates?.Groups["claim"].Success == true)
        {
            excerpt = excerpt[..^(claim.Length - withoutOtherPerson.Length)];
            claim = withoutOtherPerson;
        }

        var subject = person + " est ";
        if (claim.StartsWith(subject, StringComparison.OrdinalIgnoreCase))
        {
            claim = claim[subject.Length..];
        }
        claim = NarrativePrefix().Replace(claim.TrimEnd('.'), "");

        var comparable = CompareText(claim);
        var relationship = FindRelationship(claim, comparable, dates is not null);
        if (relationship is null || UnsafeTitleContext().IsMatch(relationship.Title))
        {
            return null;
        }

        var start = ParseDate(dates?.Groups["start"].Value ?? "");
        var end = ParseDate(dates?.Groups["end"].Value ?? "");
        if (start is not null && end is not null)
        {
            var precision = Math.Min(start.Length, end.Length);
            if (string.CompareOrdinal(start[..precision], end[..precision]) > 0)
            {
                throw new InvalidDataException("Une période du parcours professionnel du ministère est inversée.");
            }
        }

        var title = string.Concat(relationship.Title[..1].ToUpper(French), relationship.Title.AsSpan(1));
        var kind = ElectiveRole().IsMatch(title) ? "mandate"
            : LeadershipRole().IsMatch(title) ? "management" : null;
        var (id, groupId, legacyId) = RoleIds(relationship.OrganizationId, title, start, end);
        return new BiographyPosition(id, relationship.OrganizationId, relationship.Name, relationship.Type, title,
            relationship.Sector, start, end, locator)
        {
            Excerpt = excerpt.Trim(), Kind = kind, LegacyId = legacyId, GroupId = groupId,
            OrganizationDesignation = relationship.Designation
        };
    }

    private static Relationship? FindRelationship(string claim, string comparable, bool hasPeriod)
    {
        if (!Role().IsMatch(comparable))
        {
            return null;
        }

        var ambiguous = AmbiguousRelationship().IsMatch(comparable);
        Relationship? unnamedType = null;
        foreach (Match separator in OrganizationSeparator().Matches(comparable))
        {
            var title = claim[..separator.Index];
            var designation = claim[(separator.Index + separator.Length)..];
            var label = CompareText(designation);
            if (UnsafeTitleContext().IsMatch(title) || !OrganizationLabel().IsMatch(label) || NarrativeLabel().IsMatch(label))
            {
                continue;
            }

            var link = separator.Value.Trim().ToLowerInvariant();
            var media = link is "sur" or "pour";
            var company = ExplicitCompany().Match(label);
            var publicInstitution = PublicInstitution().IsMatch(label);
            var cabinet = CabinetInstitution().IsMatch(label);
            // These title forms carry one explicit cabinet complement and one documented period.
            if (ambiguous && (!hasPeriod || link != "au" || !cabinet || !SharedCabinetTitle().IsMatch(CompareText(title)) ||
                !MinisterialPortfolio().IsMatch(label) || AmbiguousRelationship().IsMatch(label)))
            {
                continue;
            }
            if (cabinet && CoordinatedClauses().Split(label).Skip(1).Any(part => Role().IsMatch(part)))
                continue;

            var territorial = TerritorialRole().Match(title);
            if (media && !MediaRole().IsMatch(title) ||
                !company.Success && !publicInstitution && !cabinet && !ProperLabel().IsMatch(label) &&
                    !((link == "chez" || territorial.Success) && NamedPlace().IsMatch(label)) ||
                link.StartsWith('à') && !publicInstitution && !cabinet && !NamedInstitution().IsMatch(label) &&
                    !Initials().IsMatch(label) ||
                link.StartsWith('d') && !publicInstitution && !cabinet && !territorial.Success &&
                    !EmployerBearingRole().IsMatch(title))
            {
                continue;
            }

            var type = company.Success ? "Entreprise" : cabinet ? "Cabinet ministériel"
                : territorial.Success ? "Collectivité territoriale" : publicInstitution ? "Organisme public" : "Organisme";
            if (cabinet && ChiefOfCabinet().Match(claim) is { Success: true } chief &&
                chief.Length == title.Length + separator.Length + "cabinet".Length)
                title = chief.Value;

            var name = company.Success ? designation[company.Groups["name"].Index..] : designation;
            if (territorial.Success && separator.Value.EndsWith("l'", StringComparison.OrdinalIgnoreCase) &&
                claim[separator.Index + separator.Length - 2] == 'L')
            {
                name = "L’" + name;
            }
            name = CompareText(name).Replace('\'', '’');
            var id = OrganizationId(name, type);
            var sector = !media && (cabinet || publicInstitution || territorial.Success) ? "public" : "unknown";
            var relationship = new Relationship(id, name, type, title, sector, designation);
            if (type != "Organisme" || NamedInstitution().IsMatch(label))
                return relationship;

            unnamedType = relationship;
        }

        return unnamedType;
    }

    private static string Fingerprint(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string OrganizationId(string name, string type)
    {
        var normalizedName = CompareText(name).ToLowerInvariant();
        return type == "Entreprise" ? "entreprise-" + Fingerprint(normalizedName)[..24]
            : "organisme-" + Fingerprint($"{type}|{normalizedName}")[..24];
    }

    internal static (string Id, string GroupId, string LegacyId) RoleIds(string organizationId, string title, string? start, string? end)
    {
        var groupId = Fingerprint($"{organizationId}|{CompareText(title).ToLowerInvariant()}")[..32];
        return (Fingerprint($"{groupId}|term|{start}|{end}")[..32], groupId, LegacyStartId(organizationId, title, start));
    }

    internal static ILookup<string, (string Name, string Locator)> DocumentedAcronyms(
        IEnumerable<(string Label, string Locator)> observations) =>
        observations.Select(observation => (Label: BiographyOrganizationLabels.ReadExplicitAcronym(observation.Label), observation.Locator))
            .Where(item => item.Label is not null)
            .DistinctBy(item => (item.Label!.Value.Acronym, CompareText(item.Label.Value.Name).ToUpperInvariant()))
            .ToLookup(item => item.Label!.Value.Acronym, item => (item.Label!.Value.Name, item.Locator), StringComparer.Ordinal);

    internal static IEnumerable<BiographyPosition> IdentifyDocumentedAcronyms(IReadOnlyCollection<BiographyPosition> positions)
    {
        var definitions = DocumentedAcronyms(positions.Select(position => (position.OrganizationName, position.Locator)));
        foreach (var position in positions)
        {
            var label = position.OrganizationName;
            var full = label.EndsWith(')') ? BiographyOrganizationLabels.ReadExplicitAcronym(label) : null;
            var shortName = full?.Acronym ?? label;
            var matches = definitions[shortName].Take(2).ToArray();
            if (matches.Length != 1)
            {
                yield return position;
                continue;
            }

            var definition = matches[0];
            var organizationId = OrganizationId(definition.Name, position.OrganizationType);
            var (id, groupId, legacyId) = RoleIds(organizationId, position.Title, position.StartsAt, position.EndsAt);
            yield return position with
            {
                Id = id, GroupId = groupId, LegacyId = legacyId, OrganizationId = organizationId,
                OrganizationName = definition.Name, OrganizationAcronym = shortName,
                OrganizationAcronymLocator = full is not null ? position.Locator : definition.Locator
            };
        }
    }

    internal static IEnumerable<BiographyPosition> ConsolidateDocumentedRoles(IEnumerable<BiographyPosition> positions)
    {
        foreach (var group in positions.GroupBy(position => position.Id, StringComparer.Ordinal))
        {
            var first = group.First();
            var spelling = group.FirstOrDefault(position => position.OrganizationAcronym is not null);
            yield return first with
            {
                Locator = string.Join('\n', group.Select(position => position.Locator).Distinct(StringComparer.Ordinal)),
                OrganizationAcronym = spelling?.OrganizationAcronym,
                OrganizationAcronymLocator = spelling?.OrganizationAcronymLocator
            };
        }
    }

    internal static IEnumerable<string> LegacyPeriodIds(BiographyPosition position, string? start, string? end)
    {
        yield return position.GroupId!;
        yield return LegacyStartId(position.OrganizationId, position.Title, start);
        foreach (var precision in new[] { 4, 7, 10 })
        {
            yield return Fingerprint($"{position.GroupId}|{DatePrefix(start, precision)}|{DatePrefix(end, precision)}")[..32];
        }
    }

    private static string LegacyStartId(string organizationId, string title, string? start) =>
        Fingerprint($"{organizationId}|{CompareText(title).ToLowerInvariant()}|{start}")[..32];

    private static string? DatePrefix(string? date, int precision) =>
        date is null ? null : date[..Math.Min(precision, date.Length)];

    private static string CompareText(string value) => value.Replace('’', '\'');

    private static bool NamesOtherSubject(string claim, string person) =>
        ExplicitSubject().Match(claim.TrimStart()) is { Success: true } subject &&
        !string.Equals(CompareText(subject.Groups["subject"].Value), CompareText(person), StringComparison.OrdinalIgnoreCase);

    private static string Text(string html) => Whitespace().Replace(
        WebUtility.HtmlDecode(Tags().Replace(html, "")).Normalize(NormalizationForm.FormC), " ").Trim();

    internal sealed record Notice(string Id, string GivenName, string FamilyName, SourceDocument Document,
        string? UpdatedAt, string Section, IReadOnlyList<string> CareerItems);

    private sealed record Page(string Content, string Hash);
    private sealed record MinisterLink(Uri Url, string Name);
    private sealed record Relationship(string OrganizationId, string Name, string Type, string Title, string Sector, string Designation);

    [GeneratedRegex(@" (?:chez |sur |pour |à la |à l'|au |aux |à |de l'|du |de la |des |de |d')", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex OrganizationSeparator();

    [GeneratedRegex(@"\A[\p{L}\p{M}][\p{L}\p{M}\p{Nd}' &(),‐‑-]{1,159}\z", RegexOptions.None, 1000)]
    private static partial Regex OrganizationLabel();

    [GeneratedRegex(@"\A(?:\p{Lu}[\p{L}\p{M}'‐‑-]* [\p{L}\p{Nd}]|\p{Lu}{2,}\z|(?:agence|association|fondation|institut|fonds|groupe|programme) (?:[\p{L}\p{M}][\p{L}\p{M}'-]* ){0,7}\p{Lu})",
        RegexOptions.None, 1000)]
    private static partial Regex ProperLabel();

    [GeneratedRegex(@"\A\p{Lu}", RegexOptions.None, 1000)]
    private static partial Regex NamedPlace();

    [GeneratedRegex(@"\A\p{Lu}{2,}\z", RegexOptions.None, 1000)]
    private static partial Regex Initials();

    [GeneratedRegex(@"\b(?:auprès|chargé|chargée|responsable|détaché|détachée|puis)\b|\s(?:chez|à)\s", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NarrativeLabel();

    [GeneratedRegex(@"\A(?:agence|assemblée|association|chambre|conseil|convention|fondation|institut|fonds|groupe|programme)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NamedInstitution();

    [GeneratedRegex(@"\A(?:l'entreprise|la société) (?<name>\p{Lu}.+)\z", RegexOptions.None, 1000)]
    private static partial Regex ExplicitCompany();

    [GeneratedRegex(@"\Acabinet (?:du|de la) ministre\b|\Acabinet ministériel\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CabinetInstitution();

    [GeneratedRegex(@"\A(?:[Cc]onseill(?:er|ère)(?: spécial(?:e)?)? (?:du|de la) ministre, " + CabinetResponsibility +
        @"|[Cc]hef(?:fe)? (?:de|du) cabinet et conseill(?:er|ère)(?: spécial(?:e)?| " + CabinetResponsibility + @")?)\z", RegexOptions.None, 1000)]
    private static partial Regex SharedCabinetTitle();

    [GeneratedRegex(@"\s+et\s+", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CoordinatedClauses();

    [GeneratedRegex(@"\Acabinet (?:du|de la) ministre(?: délégué(?:e)?)? (?:de l'|de |du |des |d')" +
        @"(?!.*\b(?:cabinet|ministère|ministre)\b|.*\bet (?:au |aux |à |chez |pour |sur |auprès ))" +
        @"(?!.*\bet (?:de la |de l'|de |du |des |d')(?:association|entreprise|fondation|fonds|groupe|institut|société)\b)[\p{L}\p{M}' ‐‑-]+\z",
        RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MinisterialPortfolio();

    [GeneratedRegex(@"\Achef(?:fe)? (?:de|du) cabinet\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ChiefOfCabinet();

    [GeneratedRegex(@"\A(?:conseil (?:général|départemental|régional|municipal)|communauté (?:de communes|d'agglomération)|ministère|établissement public|préfecture|mairie|service de l'État) (?:de |du |des |d'|[\p{Lu}])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex PublicInstitution();

    [GeneratedRegex(@"(?:\bou\b|\b(?:parallèlement|puis|ensuite|notamment|respectivement|qui)\b|\ben parallèle\b|\baux ministères\b|, (?:chargé|chargée|pilote|co-fonde)\b|\bet (?:chez |à (?:l'\p{Lu}|\p{Lu})|au \p{Lu}|aux \p{Lu}|auprès |pour |sur |conseill|président|directeur|directrice|maire)|\bet \p{Lu})",
        RegexOptions.None, 1000)]
    private static partial Regex AmbiguousRelationship();

    [GeneratedRegex(@"\A(?:direct(?:eur|rice)|(?:vice-)?président(?:e)?|chef(?:fe)?|collaborat(?:eur|rice)|secrétaire|responsable|membre|conseill(?:er|ère))(?: |$)", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex EmployerBearingRole();

    [GeneratedRegex(@"\A(?:anime|réalise)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MediaRole();

    [GeneratedRegex(@"^(?:charg(?:é|ée)|responsable|conseill(?:er|ère)|direct(?:eur|rice)|membre|(?:vice-)?président(?:e)?|maire|chef(?:fe)?|collaborat(?:eur|rice)|secrétaire|ingénieur|journaliste|anime|réalise)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Role();

    [GeneratedRegex(@"^(?:(?:puis )?(?:elle|il) |et )", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NarrativePrefix();

    [GeneratedRegex(@"\A(?:(?:et|puis) )?(?<subject>\p{Lu}[\p{L}\p{M}’'-]+(?: \p{Lu}[\p{L}\p{M}’'-]+)+) (?:est|a été|devient|occupe)\b",
        RegexOptions.None, 1000)]
    private static partial Regex ExplicitSubject();

    [GeneratedRegex(@" \([\p{Lu}][\p{Ll}\p{M}’'-]+(?: [\p{Lu}][\p{Ll}\p{M}’'-]+)+\)\.?$", RegexOptions.None, 1000)]
    private static partial Regex NamedPersonSuffix();

    [GeneratedRegex(@"(?<![\p{L}’'-])\p{Lu}[\p{Ll}\p{M}’'-]+(?: \p{Lu}[\p{Ll}\p{M}’'-]+)+|\b(?:M\.|Mme\b|Mlle\b|chez\b|puis\b|ensuite\b|parallèlement\b)", RegexOptions.None, 1000)]
    private static partial Regex UnsafeTitleContext();

    [GeneratedRegex(@"^(?:maire|conseill(?:er|ère) (?:général(?:e)?|municipal(?:e)?|départemental(?:e)?|régional(?:e)?))$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex TerritorialRole();

    [GeneratedRegex(@"^(?:maire|conseill(?:er|ère) (?:général(?:e)?|municipal(?:e)?|départemental(?:e)?|régional(?:e)?))\b",
        RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ElectiveRole();

    [GeneratedRegex(@"^(?:direct(?:eur|rice)|(?:vice-)?président(?:e)?|chef(?:fe)? (?:de|du) cabinet)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex LeadershipRole();

    [GeneratedRegex(@"\b[0-9]{4}\b", RegexOptions.None, 1000)]
    private static partial Regex StandaloneYear();

    [GeneratedRegex(@"<!--[\s\S]*?-->|<(script|style|template|dialog)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NonContent();

    [GeneratedRegex(@"<main\b[^>]*>([\s\S]*?)</main\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MainContent();

    [GeneratedRegex(@"<h1\b[^>]*>\s*<span\b[^>]*>([\s\S]*?)</span\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex PageTitle();

    [GeneratedRegex("""<h3\b[^>]*class="fr-card__title"[^>]*>([\s\S]*?)</h3\s*>""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MinisterCards();

    [GeneratedRegex("""\A\s*<a\b[^>]*\shref="([^"]+)"[^>]*>([\s\S]*?)</a\s*>\s*\z""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CardLink();

    [GeneratedRegex(@"\A/[a-z]+(?:-[a-z]+)+\z", RegexOptions.None, 1000)]
    private static partial Regex NoticePath();

    [GeneratedRegex(@"\A[\p{L}’'\-]+(?: [\p{L}’'\-]+)+\z", RegexOptions.None, 1000)]
    private static partial Regex PersonName();

    [GeneratedRegex(@"\bnode--type-minister\b", RegexOptions.None, 1000)]
    private static partial Regex MinisterPage();

    [GeneratedRegex(@"<(h[2-4])\b[^>]*>(\s*(?:<span\b[^>]*>\s*)?Parcours professionn?el\s*(?:</span\s*>)?\s*)</\1\s*>\s*<ul\b[^>]*>([\s\S]*?)</ul\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CareerList();

    [GeneratedRegex(@"<li\b[^>]*>((?:(?!</?li\b)[\s\S])*)</li\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ListItems();

    [GeneratedRegex(@"<p\b[^>]*>((?:(?!</?p\b)[\s\S])*)</p\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Paragraphs();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();
}
