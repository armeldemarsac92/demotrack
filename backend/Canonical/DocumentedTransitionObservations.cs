using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Demotrack.Ingestion;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Demotrack.Canonical;

internal sealed partial class DocumentedTransitionObservations(
    IHttpClientFactory clients, TimeProvider clock, EntrepriseConnector enterprises) : ISourceConnector
{
    public const string Source = "documented-transitions";
    private const int MaxDocumentBytes = 2 * 1024 * 1024;

    public string SourceKey => Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken token)
    {
        using var client = clients.CreateClient(Source);
        var collectedAt = clock.GetUtcNow();
        var observations = new List<Observation>();
        var dependencies = new List<(string Url, string Hash)>();
        foreach (var transition in Transitions)
        {
            var former = await ReadRoleAsync(client, transition, transition.Former, collectedAt, token);
            var later = await ReadRoleAsync(client, transition, transition.Later, collectedAt, token);
            var biography = await ReadAttachmentAsync(client, transition, collectedAt, token);
            var publisher = await ReadPublisherAsync(client, transition.Later, collectedAt, token);

            var personKey = $"{Source}:person:{transition.Id}";
            observations.Add(new PersonObservation(new ObservationEvidence(personKey, transition.IdentityLocator,
                "official_record", biography.PublishedOn, [later.Url],
                WithdrawalKeys: [new("document", later.ExternalId), new("document", later.Url)], Document: biography),
                personKey, transition.GivenName, transition.FamilyName));
            AddRole(observations, transition, transition.Former, former, personKey);
            AddRole(observations, transition, transition.Later, later, personKey, publisher);
            dependencies.AddRange([(former.Url, former.Sha256), (later.Url, later.Sha256), (biography.Url, biography.Sha256)]);
            if (publisher is not null)
                dependencies.Add((publisher.Url, publisher.Sha256));
        }

        foreach (var transition in CabinetTransitions)
            await AddCabinetTransitionAsync(client, transition, collectedAt, observations, dependencies, token);

        var sourceHash = Digest(JsonSerializer.SerializeToUtf8Bytes(dependencies.Select(entry => new { entry.Url, entry.Hash })));
        var observationHash = Digest(JsonSerializer.SerializeToUtf8Bytes(observations.Select(observation => (object)(observation with
        {
            Evidence = observation.Evidence with { Document = observation.Evidence.Document! with { CollectedAt = default } }
        }))));
        var document = new ObservationDocument($"{Source}:collection", $"documented-transitions-v2:{observationHash}",
            "Demotrack", "Collection des changements de fonction documentés", "", "", collectedAt, null, sourceHash);
        var transitionCount = Transitions.Length + CabinetTransitions.Length;
        return new ObservationSnapshot(Source, document, observations, transitionCount, Rejected: 0,
            new Dictionary<string, int> { ["person"] = transitionCount, ["position"] = transitionCount * 2 });
    }

    private static void AddRole(List<Observation> observations, Transition transition, Role role,
        ObservationDocument document, string personKey, ObservationDocument? publisher = null)
    {
        var organizationKey = $"{Source}:org:{transition.Id}:{role.OrganizationId}";
        var roleKey = $"{Source}:position:{transition.Id}:{role.Id}";
        ObservationEvidence Evidence(string id, string locator) => new(id, locator, "official_record",
            document.PublishedOn, role.References, WithdrawalKeys: [new("observation", personKey)], Document: document);

        var organizationEvidence = publisher is null ? Evidence(organizationKey, role.OrganizationLocator) :
            new ObservationEvidence(organizationKey, role.Publisher!.Locator, "declaration", publisher.PublishedOn, [],
                Document: publisher);
        observations.Add(new OrganizationObservation(organizationEvidence,
            organizationKey, role.Organization, "documented_organization", role.Sector, role.OrganizationType, [],
            role.Publisher is { } registered && publisher is not null ? [$"siren:{registered.Siren}"] : []));
        var positionEvidence = Evidence(roleKey, role.Locator) with { SourceRecordId = role.SourceRecordId };
        observations.Add(new PositionObservation(positionEvidence, personKey, organizationKey, role.Title,
            role.Kind, role.EndsOn is null ? "unknown" : "ended", role.StartsOn, role.EndsOn,
            "day", role.EndsOn is null ? null : "day", IsoDate(role.StartsOn), role.EndsOn is { } end ? IsoDate(end) : null,
            SourcePublishedOn: document.PublishedOn));
    }

    private static async Task<ObservationDocument> ReadRoleAsync(HttpClient client, Transition transition, Role role,
        DateTimeOffset collectedAt, CancellationToken token)
    {
        var source = role.Document;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await ReadOfficialAsync(client, source.Url, "text/html", timeout.Token);
        var hash = Digest(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        using var page = new HtmlParser().ParseDocument(await response.Content.ReadAsStringAsync(timeout.Token));
        var section = page.QuerySelector(source.Scope) ??
            throw new InvalidDataException($"Le contenu documentaire de {source.Id} est introuvable.");
        foreach (var claim in source.Claims)
        {
            var scope = claim.Field is null ? section : section.QuerySelectorAll(".entity-predicate")
                .SingleOrDefault(field => field.QuerySelector(".entity-predicate-predicate code")?.TextContent == claim.Field);
            if (scope is null || scope.QuerySelectorAll(claim.Selector).Count(element =>
                    Matches(element.TextContent, claim.Pattern, transition, role)) != 1)
                throw new InvalidDataException($"Le passage documentaire de {source.Id} est introuvable ou ambigu ({claim.Selector}, {claim.Field}).");
        }

        var biography = transition.Biography;
        if (role == transition.Later && section.QuerySelectorAll(biography.LinkSelector).Count(link =>
            Uri.TryCreate(source.Url, link.GetAttribute("href"), out var target) && target == biography.Url &&
            Matches(link.TextContent, biography.LinkPattern, transition, role)) != 1)
            throw new InvalidDataException($"La biographie associée à {source.Id} est introuvable ou ambiguë.");

        return new ObservationDocument($"{Source}:document:{source.Id}", hash, source.Producer, source.Title,
            source.Url.AbsoluteUri, source.License, collectedAt, source.PublishedOn, hash);
    }

    private static async Task<ObservationDocument> ReadAttachmentAsync(HttpClient client, Transition transition,
        DateTimeOffset collectedAt, CancellationToken token)
    {
        var attachment = transition.Biography;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await ReadOfficialAsync(client, attachment.Url, "application/pdf", timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
        if (pdf.NumberOfPages != attachment.Pages)
            throw new InvalidDataException($"La biographie jointe de {transition.Id} a une pagination inattendue.");

        var page = ObservationNames.Normalize(ContentOrderTextExtractor.GetText(pdf.GetPage(1), true));
        if (!Matches(page, attachment.FormerPattern, transition, transition.Former, pdfTypography: true) ||
            attachment.LaterPattern is { } later &&
            !Matches(page, later, transition, transition.Later, pdfTypography: true))
            throw new InvalidDataException($"La biographie jointe ne confirme pas le parcours de {transition.Id}.");

        var hash = Digest(payload);
        return new ObservationDocument($"{Source}:document:{transition.Id}:biography", hash,
            transition.Later.Document.Producer, $"Biographie de {transition.GivenName} {transition.FamilyName}",
            attachment.Url.AbsoluteUri, "", collectedAt, null, hash);
    }

    private static async Task<ObservationDocument?> ReadPublisherAsync(HttpClient client, Role role,
        DateTimeOffset collectedAt, CancellationToken token)
    {
        if (role.Publisher is not { } publisher)
            return null;

        var siret = publisher.Siret;
        if (publisher.Url.Authority != role.Document.Url.Authority || !EntrepriseConnector.IsSiren(publisher.Siren) ||
            siret is not null && (!EntrepriseConnector.IsSiret(siret) || !siret.StartsWith(publisher.Siren, StringComparison.Ordinal)))
            throw new InvalidDataException("La déclaration de l’association doit provenir du même domaine et citer un SIREN valide.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await ReadOfficialAsync(client, publisher.Url, "application/pdf", timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
        var page = ObservationNames.Normalize(ContentOrderTextExtractor.GetText(pdf.GetPage(publisher.Page), true));
        var name = Regex.Escape(ObservationNames.Normalize(role.Organization));
        var identity = publisher.IdentityPattern.Replace("{organization}", name, StringComparison.Ordinal)
            .Replace("{siren}", publisher.Siren, StringComparison.Ordinal);
        if (siret is not null)
            identity = identity.Replace("{siret}", $"{siret[..3]} {siret[3..6]} {siret[6..9]} {siret[9..]}", StringComparison.Ordinal);
        if (!MatchesText(page, identity) ||
            publisher.FilingPattern is { } filing &&
            !MatchesText(page, filing.Replace("{siren}", publisher.Siren, StringComparison.Ordinal)))
            throw new InvalidDataException("La déclaration ne confirme pas le nom de l’association et son SIREN dans le même encadré.");

        var hash = Digest(payload);
        return new ObservationDocument($"{Source}:document:{publisher.Id}", hash, role.Document.Producer,
            publisher.Title, publisher.Url.AbsoluteUri, "", collectedAt, publisher.PublishedOn, hash);
    }

    private static async Task<HttpResponseMessage> ReadOfficialAsync(HttpClient client, Uri url, string mediaType, CancellationToken token)
    {
        if (url is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } ||
            !(url.Host switch
            {
                "www.assemblee-nationale.fr" => (mediaType == "text/html" && url.Query == "?archive=oui" &&
                    AssemblyArchivePath().IsMatch(url.AbsolutePath)) || (mediaType == "application/pdf" &&
                    url.Query.Length == 0 && AssemblyReportPath().IsMatch(url.AbsolutePath)),
                "www.hatvp.fr" => mediaType == "application/pdf" && url.Query.Length == 0 &&
                    HatvpOpinionPath().IsMatch(url.AbsolutePath),
                "www.france-terre-asile.org" or "rdf.archives-nationales.culture.gouv.fr" or "www.oxfamfrance.org"
                    => url.Query.Length == 0,
                _ => false
            }))
            throw new InvalidDataException("La pièce ne désigne pas une URL officielle autorisée.");

        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        try
        {
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
                response.Content.Headers.ContentType?.MediaType != mediaType)
                throw new InvalidDataException("La requête officielle n’a pas renvoyé directement la pièce attendue.");

            await response.Content.LoadIntoBufferAsync(MaxDocumentBytes, token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool Matches(string text, string pattern, Transition transition, Role role, bool pdfTypography = false)
    {
        string Literal(string value) => Regex.Escape(pdfTypography ? ObservationNames.Normalize(value) : Normalize(value));

        var expression = pattern
            .Replace("{person}", Literal($"{transition.GivenName} {transition.FamilyName}"), StringComparison.Ordinal)
            .Replace("{title}", Literal(role.Title), StringComparison.Ordinal)
            .Replace("{organization}", Literal(role.Organization), StringComparison.Ordinal)
            .Replace("{start}", Literal(FrenchDate(role.StartsOn)), StringComparison.Ordinal)
            .Replace("{end}", role.EndsOn is { } end ? Literal(FrenchDate(end)) : "", StringComparison.Ordinal)
            .Replace("{published}", role.Document.PublishedOn is { } published ? Literal(FrenchDate(published)) : "", StringComparison.Ordinal)
            .Replace("{years}", Literal($"{role.StartsOn.Year}-{role.EndsOn?.Year}"), StringComparison.Ordinal);
        return MatchesText(pdfTypography ? text : Normalize(text), expression);
    }

    private static bool MatchesText(string text, string expression) =>
        Regex.Matches(text, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Count == 1;

    private static string FrenchDate(DateOnly date) => date.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"));
    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Normalize(string text) => Whitespace().Replace(text.Replace('’', '\'').Normalize(), " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\A/dyn/deputes/PA[0-9]{1,6}/fonctions\z")]
    private static partial Regex AssemblyArchivePath();

    private sealed record Transition(string Id, string GivenName, string FamilyName, string IdentityLocator,
        Role Former, Role Later, BiographyAttachment Biography);
    private sealed record Role(string Id, string Title, string Kind, string OrganizationId, string Organization,
        string OrganizationType, string Sector, DateOnly StartsOn, DateOnly? EndsOn, string Locator,
        string OrganizationLocator, RoleDocument Document, string[] References, PublisherIdentity? Publisher = null,
        string? SourceRecordId = null);
    private sealed record RoleDocument(string Id, Uri Url, string Producer, string Title, string License,
        DateOnly? PublishedOn, string Scope, HtmlClaim[] Claims);
    private sealed record HtmlClaim(string Selector, string Pattern, string? Field = null);
    private sealed record BiographyAttachment(Uri Url, string LinkSelector, string LinkPattern, int Pages,
        string FormerPattern, string? LaterPattern = null);
    private sealed record PublisherIdentity(string Id, Uri Url, string Siren, DateOnly? PublishedOn, string Title,
        string Locator, int Page, string IdentityPattern, string? FilingPattern = null, string? Siret = null);
}
