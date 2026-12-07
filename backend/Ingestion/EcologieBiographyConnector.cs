using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class EcologieBiographyConnector(
    IHttpClientFactory clients, TimeProvider clock, ILogger<EcologieBiographyConnector> logger)
{
    public const string Source = "ecologie-biographies";
    internal static readonly Uri Index = new("https://www.ecologie.gouv.fr/ministres");
    private const int MaxNotices = 20;
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const int MaxCareerItems = 40;
    private const string License = "Licence ouverte Etalab 2.0";
    private const string Date = @"(?:[0-9]{4}(?:, (?:[0-9]{1,2} )?[\p{L}]+)?|(?:[0-9]{1,2} )?[\p{L}]+ [0-9]{4})";
    private const string Start = $"(?<start>{Date})";
    private const string End = $"(?<end>{Date})";
    private const string Range = $@"{Start} *(?:[-–—/]|(?:à|et)) *{End}";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly Regex LeadingDates = new(
        $@"^(?:De {Range},|{Range} *:|{Start} \(depuis\) *:) (?<claim>.+)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TrailingDates = new(
        $@" \((?:depuis {Start}|{Range})\)(?=$|[.,;]| et )",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    // Aliases qualify the organizations, independently of the positions found in the notices.
    private static readonly Organization[] Organizations =
    [
        new("agence-francaise-de-developpement", "Agence française de développement", "Établissement public", "public",
            "Agence française de développement (AFD) de Saint-Denis de la Réunion", "Agence française de développement (AFD)", "AFD"),
        new("assemblee-nationale", "Assemblée nationale", "Institution parlementaire", "public"),
        new("departement-aveyron", "Département de l’Aveyron", "Collectivité territoriale", "public",
            "conseil général de l’Aveyron", "conseil départemental de l’Aveyron"),
        new("levezou-pareloup", "Communauté de communes de Lévézou Pareloup", "Intercommunalité", "public"),
        new("cabinet-action-comptes-publics", "Cabinet du ministre de l’Action et des Comptes publics", "Cabinet ministériel", "public"),
        new("cabinet-interieur", "Cabinet du ministre de l’Intérieur", "Cabinet ministériel", "public"),
        new("pnue", "Programme des Nations unies pour l’environnement", "Organisation intergouvernementale", "public"),
        new("wwf-france", "WWF France", "Fondation", "private", "WWF France ou Fonds mondial pour la nature France"),
        new("commune-chateaugiron", "Châteaugiron", "Commune", "public", "Châteaugiron (Ille-et-Vilaine)"),
        new("commune-hay-les-roses", "L’Haÿ-les-Roses", "Commune", "public", "L’Haÿ-les-Roses (Val-de-Marne)"),
        new("departement-val-de-marne", "Département du Val-de-Marne", "Collectivité territoriale", "public",
            "Val-de-Marne, canton de L’Haÿ-les-Roses"),
        new("region-provence-alpes-cote-d-azur", "Provence-Alpes-Côte d’Azur", "Région", "public", "Provence-Alpes-Côte-d’Azur"),
        new("europe-1", "Europe 1", "Radio privée", "private"),
        new("france-televisions", "France Télévisions", "Société nationale de programme", "public"),
        new("cese", "Conseil économique, social et environnemental", "Institution constitutionnelle", "public")
    ];
    private static readonly (string Name, Organization Organization)[] Aliases = Organizations
        .SelectMany(organization => organization.Aliases.Select(name => (Name: name, Organization: organization)))
        .OrderByDescending(alias => alias.Name.Length).ToArray();

    public async Task<BiographyCollection> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        MinisterLink[] links;
        using (var activity = Telemetry.Activities.StartActivity("biography.discover"))
        {
            var index = await ReadPageAsync(client, Index, cancellationToken)
                ?? throw new InvalidDataException("L’index des ministres n’est plus publié.");
            links = ReadIndex(index.Content);
            activity?.SetTag("source", Source);
            activity?.SetTag("biography.notices", links.Length);
        }
        var associations = await BiographyAssociationEvidence.ReadManifestAsync(cancellationToken);
        var profiles = new List<BiographyProfile>(links.Length);
        foreach (var link in links)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, cancellationToken);
            var page = await ReadPageAsync(client, link.Url, cancellationToken);
            if (page is not null)
            {
                var profile = ReadNotice(link, page);
                foreach (var evidence in associations[profile.Document.Url])
                {
                    var positions = profile.Positions.Where(position => BiographyAssociationEvidence.Matches(evidence, position)).ToArray();
                    if (positions.Length != 1 || await ReadAssociationEvidenceAsync(client, evidence, cancellationToken) is not { } attestation)
                        continue;

                    profile = profile with { Positions = profile.Positions.Select(position => ReferenceEquals(position, positions[0])
                        ? position with { OrganizationAttestation = attestation }
                        : position).ToArray() };
                }
                profiles.Add(profile);
            }
        }

        return new BiographyCollection(profiles, links.Length);
    }

    private async Task<BiographyOrganizationAttestation?> ReadAssociationEvidenceAsync(
        HttpClient client, AssociationCorroboration evidence, CancellationToken token)
    {
        try
        {
            return await BiographyAssociationEvidence.ObserveAsync(client, clock, evidence, token);
        }
        catch (Exception exception) when (BiographyConnector.IsDiscoveryFailure(exception, token) ||
            exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            logger.LogWarning("Attestation du dépôt de comptes DILA indisponible ({ErrorType}).",
                exception.GetType().Name);
            return null;
        }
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

    private BiographyProfile ReadNotice(MinisterLink link, Page page)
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
        var positions = new List<BiographyPosition>();
        for (var index = 0; index < items.Count; index++)
        {
            var item = Text(items[index].Groups[1].Value);
            var locator = $"{section}, élément {index + 1}";
            positions.AddRange(ReadPositions(item, link.Name, locator));
        }
        var updatedAt = ReadEditorialDate(page.Content, "Mis à jour le ");
        var publishedAt = ReadEditorialDate(page.Content, "Publié le ");
        if (updatedAt is null && publishedAt is null)
        {
            throw new InvalidDataException("La date éditoriale de la notice n’a pas été retrouvée.");
        }
        var slug = link.Url.AbsolutePath[1..];
        var id = $"ecologie-{slug}";
        var document = new SourceDocument($"{Source}:{id}:{page.Hash}",
            "Ministères de la Transition écologique et de l’Aménagement du territoire (ecologie.gouv.fr)",
            "Notices biographiques des ministres", slug, link.Url.AbsoluteUri, link.Name, clock.GetUtcNow().ToString("O"),
            publishedAt, slug, License, page.Hash);
        var space = link.Name.IndexOf(' ');
        return new BiographyProfile(id, link.Name[..space], link.Name[(space + 1)..], document, updatedAt,
            positions.GroupBy(position => position.Id, StringComparer.Ordinal).SelectMany(IdentifyPeriods).ToArray());
    }

    private static IEnumerable<BiographyPosition> IdentifyPeriods(IGrouping<string, BiographyPosition> group)
    {
        var periods = group.DistinctBy(position => (position.StartsAt, position.EndsAt)).ToArray();
        if (periods.Length == 1)
        {
            return periods;
        }

        var years = periods.ToLookup(position => PeriodKey(position, 4), StringComparer.Ordinal);
        var months = periods.ToLookup(position => PeriodKey(position, 7), StringComparer.Ordinal);
        return periods.Select(position =>
        {
            // Use the least precise bounds that distinguish the terms. A correction at that precision can change the ID.
            var year = PeriodKey(position, 4);
            var month = PeriodKey(position, 7);
            var period = years[year].Count() == 1 ? year : months[month].Count() == 1 ? month : PeriodKey(position, 10);
            return position with { Id = Fingerprint($"{group.Key}|{period}")[..32], PreviousId = group.Key };
        });
    }

    private static string PeriodKey(BiographyPosition position, int precision) =>
        $"{DatePrefix(position.StartsAt, precision)}|{DatePrefix(position.EndsAt, precision)}";

    private static string? DatePrefix(string? date, int precision) => date is null ? null : date[..Math.Min(precision, date.Length)];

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

    private static IEnumerable<BiographyPosition> ReadPositions(string item, string person, string locator)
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
        foreach (Match dates in trailing)
        {
            var end = dates.Index + dates.Length;
            var position = ReadPosition(item[offset..dates.Index], item[offset..end], dates, person, locator);
            if (position is not null)
            {
                yield return position;
            }
            offset = end;
        }
    }

    private static BiographyPosition? ReadPosition(string claim, string excerpt, Match? dates, string person, string locator)
    {
        claim = claim.Trim();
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
        var relationship = FindRelationship(claim, comparable);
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

        var organization = relationship.Organization;
        var title = string.Concat(relationship.Title[..1].ToUpper(French), relationship.Title.AsSpan(1));
        var kind = ElectiveRole().IsMatch(title) ? "mandate"
            : LeadershipRole().IsMatch(title) ? "management" : null;
        var id = Fingerprint($"{organization.Id}|{CompareText(title).ToLowerInvariant()}")[..32];
        var legacyId = Fingerprint($"{organization.Id}|{CompareText(title).ToLowerInvariant()}|{start}")[..32];
        return new BiographyPosition(id, organization.Id, organization.Name, organization.Type, title,
            relationship.Sector, start, end, locator)
        {
            Excerpt = excerpt.Trim(), Kind = kind, LegacyId = legacyId, OrganizationDesignation = relationship.Designation
        };
    }

    private static Relationship? FindRelationship(string claim, string comparable)
    {
        foreach (var (alias, organization) in Aliases)
        {
            if (!comparable.EndsWith(alias, StringComparison.OrdinalIgnoreCase) || comparable.Length == alias.Length)
            {
                continue;
            }
            var prefix = comparable[..^alias.Length];
            var separator = OrganizationSeparator().Match(prefix);
            if (!separator.Success || !Role().IsMatch(prefix[..separator.Index]))
            {
                continue;
            }

            var title = claim[..separator.Index];
            if (organization.Type == "Commune" && !MunicipalRole().IsMatch(title))
            {
                continue;
            }
            if (organization.Type == "Cabinet ministériel" && comparable.StartsWith("chef de cabinet ", StringComparison.OrdinalIgnoreCase)
                && title.Equals("chef", StringComparison.OrdinalIgnoreCase))
            {
                title = claim[.."chef de cabinet".Length];
            }
            var separatorText = separator.Value.Trim().ToLowerInvariant();
            var sector = separatorText is "sur" or "pour" ? "unknown" : organization.Sector;
            return new Relationship(organization, title, sector, alias);
        }

        var company = NamedCompany().Match(comparable);
        if (!company.Success || !Role().IsMatch(company.Groups["title"].Value))
        {
            return null;
        }
        var name = claim.Substring(company.Groups["company"].Index, company.Groups["company"].Length);
        var id = "entreprise-" + Fingerprint(CompareText(name).ToLowerInvariant())[..24];
        return new Relationship(new Organization(id, name, "Entreprise", "unknown"),
            claim[..company.Groups["title"].Length], "unknown");
    }

    private static string Fingerprint(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string CompareText(string value) => value.Replace('’', '\'');

    private static string Text(string html) => Whitespace().Replace(
        WebUtility.HtmlDecode(Tags().Replace(html, "")).Normalize(NormalizationForm.FormC), " ").Trim();

    private sealed record Page(string Content, string Hash);
    private sealed record MinisterLink(Uri Url, string Name);
    private sealed record Organization(string Id, string Name, string Type, string Sector, params string[] OtherNames)
    {
        public string[] Aliases { get; } = [.. OtherNames.Select(CompareText), CompareText(Name)];
    }
    private sealed record Relationship(Organization Organization, string Title, string Sector, string? Designation = null);

    [GeneratedRegex(@" (?:chez |sur |pour |à l'|au |aux |à |de l'|du |de la |des |de |d')$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex OrganizationSeparator();

    [GeneratedRegex(@"^(?:charg(?:é|ée)|responsable|conseill(?:er|ère)|direct(?:eur|rice)|membre|(?:vice-)?président(?:e)?|maire|chef|collaborat(?:eur|rice)|secrétaire|ingénieur|journaliste|anime|réalise)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Role();

    [GeneratedRegex(@"^(?:(?:puis )?(?:elle|il) |et )", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NarrativePrefix();

    [GeneratedRegex(@" \([\p{Lu}][\p{Ll}\p{M}’'-]+(?: [\p{Lu}][\p{Ll}\p{M}’'-]+)+\)\.?$", RegexOptions.None, 1000)]
    private static partial Regex NamedPersonSuffix();

    [GeneratedRegex(@"(?<![\p{L}’'-])\p{Lu}[\p{Ll}\p{M}’'-]+(?: \p{Lu}[\p{Ll}\p{M}’'-]+)+|\b(?:M\.|Mme\b|Mlle\b|puis\b|ensuite\b|parallèlement\b)", RegexOptions.None, 1000)]
    private static partial Regex UnsafeTitleContext();

    [GeneratedRegex(@"^(?:maire|conseill(?:er|ère) municipal(?:e)?)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MunicipalRole();

    [GeneratedRegex(@"^(?:maire|conseill(?:er|ère) (?:municipal(?:e)?|départemental(?:e)?|régional(?:e)?))\b",
        RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ElectiveRole();

    [GeneratedRegex(@"^(?:direct(?:eur|rice)|(?:vice-)?président(?:e)?|chef de cabinet)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex LeadershipRole();

    [GeneratedRegex(@"\b[0-9]{4}\b", RegexOptions.None, 1000)]
    private static partial Regex StandaloneYear();

    [GeneratedRegex(@"^(?<title>[^().;:]+) chez (?:l'entreprise|la société) (?<company>[\p{Lu}][\p{L}\p{M}0-9’'& -]{1,80})$", RegexOptions.None, 1000)]
    private static partial Regex NamedCompany();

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
