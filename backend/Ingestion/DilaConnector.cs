using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal sealed partial class DilaConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "dila";
    public const string ExportUrl =
        "https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/dila_refOrga_admin_Etat_fr_latest.zip";
    private const int MaxArchiveBytes = 16 * 1024 * 1024;
    private const int MaxContentBytes = 96 * 1024 * 1024;
    private const string InvalidCurrentEdition = "Le fichier JSON DILA ou sa date a changé de format.";

    public async Task<DilaSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        (await ReadIfChangedAsync(null, cancellationToken))?.Snapshot
        ?? throw new InvalidDataException("Le fournisseur DILA n’a pas renvoyé d’archive.");

    internal async Task<(DilaSnapshot Snapshot, DateTimeOffset? LastModified)?> ReadIfChangedAsync(
        DateTimeOffset? modifiedSince, CancellationToken cancellationToken)
    {
        if (await DownloadAsync(ExportUrl, modifiedSince, cancellationToken) is not { } download)
            return null;

        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        using var content = new MemoryStream();
        var document = await ReadEditionAsync(download.Archive, ExportUrl, null, content, cancellationToken);
        using var json = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
        return (Normalize(json.RootElement.GetProperty("service"), document, cancellationToken), download.LastModified);
    }

    private async Task<SourceDocument> ReadEditionAsync(
        byte[] archive, string url, DateOnly? edition, MemoryStream content, CancellationToken cancellationToken)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        if (zip.Entries.Count != 1)
        {
            throw new InvalidDataException("Le ZIP DILA doit contenir exactement un fichier.");
        }

        var entry = zip.Entries[0];
        var match = ExportFilename().Match(entry.FullName);
        if (!match.Success || entry.Length is <= 0 or > MaxContentBytes ||
            !DateOnly.TryParseExact(match.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var fileDate) ||
            (edition.HasValue ? edition != fileDate : match.Groups[2].Value != "json"))
            throw new InvalidDataException(edition is null ? InvalidCurrentEdition : "L’archive DILA ne correspond pas à l’édition demandée.");

        content.Capacity = (int)entry.Length;
        await using var entryStream = entry.Open();
        await CopyBoundedAsync(entryStream, content, MaxContentBytes, cancellationToken);
        var hash = Convert.ToHexStringLower(SHA256.HashData(content.GetBuffer().AsSpan(0, (int)content.Length)));
        content.Position = 0;
        const string dataset = "Référentiel de l’organisation administrative de l’État";
        return new SourceDocument(
            $"dila:{hash}", "Service-Public.gouv.fr / DILA", dataset,
            entry.Name, edition is not null ? url : new Uri(new Uri(url), Path.ChangeExtension(entry.Name, "zip")).AbsoluteUri,
            dataset, clock.GetUtcNow().ToString("O"), fileDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            entry.Name, "Licence ouverte Etalab 2.0", hash);
    }

    private async Task<(byte[] Archive, DateTimeOffset? LastModified)?> DownloadAsync(
        string url, DateTimeOffset? modifiedSince, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        using var client = clients.CreateClient(Source);
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            TimeSpan? wait = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.IfModifiedSince = modifiedSince;
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (modifiedSince is not null && response.StatusCode == HttpStatusCode.NotModified)
                    return null;

                var transient = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                if (transient && attempt < 3)
                {
                    var retryAfter = response.Headers.RetryAfter;
                    wait = retryAfter?.Delta ?? (retryAfter?.Date - clock.GetUtcNow()) ?? TimeSpan.FromSeconds(attempt * 2);
                    if (wait > TimeSpan.FromSeconds(30))
                    {
                        response.EnsureSuccessStatusCode();
                    }
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > MaxArchiveBytes)
                    {
                        throw new InvalidDataException("L’archive DILA dépasse la limite de taille.");
                    }

                    await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var output = new MemoryStream();
                    await CopyBoundedAsync(input, output, MaxArchiveBytes, timeout.Token);
                    Telemetry.DownloadBytes.Add(output.Length, new KeyValuePair<string, object?>("source", Source));
                    return (output.ToArray(), response.Content.Headers.LastModified);
                }
            }
            catch (HttpRequestException exception) when (attempt < 3 && exception.StatusCode is null)
            {
                wait = TimeSpan.FromSeconds(attempt * 2);
            }
            catch (OperationCanceledException) when (attempt < 3 && !cancellationToken.IsCancellationRequested)
            {
                wait = TimeSpan.FromSeconds(attempt * 2);
            }

            var delay = wait.GetValueOrDefault();
            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cancellationToken);
        }
    }

    private static async Task CopyBoundedAsync(
        Stream input, Stream output, int maximumBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > maximumBytes)
            {
                throw new InvalidDataException("Le flux DILA dépasse la limite de taille.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static DilaSnapshot Normalize(
        JsonElement services, SourceDocument document, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.normalize");
        var organizations = new Dictionary<string, DilaOrganization>(StringComparer.Ordinal);
        var positions = new Dictionary<string, DilaPosition?>(StringComparer.Ordinal);
        var hierarchy = new Dictionary<(string Child, string Parent), DilaHierarchy>();
        var received = 0;
        var serviceIndex = -1;
        var rejected = 0;
        var duplicates = 0;
        var contradictoryIdentifiers = 0;

        foreach (var service in services.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            serviceIndex++;
            received++;
            if (ReadService(service, serviceIndex) is not { } serviceInfo)
            {
                rejected++;
                continue;
            }

            var (organizationId, externalId, name, locator, isDirectory) = serviceInfo;
            var recordUrl = WebUrl(Field(service, "url_service_public"));
            var websites = service.GetProperty("site_internet").EnumerateArray()
                .Select(link => WebUrl(Field(link, "valeur"))).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var website = websites.FirstOrDefault();
            var formerNames = service.GetProperty("ancien_nom").EnumerateArray()
                .Select(value => value.GetString()?.Trim())
                .OfType<string>().Where(value => value.Length > 0).Distinct().ToArray();
            var suppliedSiren = Field(service, "siren");
            var siren = suppliedSiren;
            var suppliedSiret = Field(service, "siret");
            siren = EntrepriseConnector.IsSiren(siren) ? siren : null;
            var siret = EntrepriseConnector.IsSiret(suppliedSiret) ? suppliedSiret : null;
            var invalidSiret = suppliedSiret is not null && siret is null;
            if (siret is not null)
            {
                var legalUnit = siret[..9];
                if (siren is not null && siren != legalUnit)
                {
                    siren = null;
                    siret = null;
                    contradictoryIdentifiers++;
                }
                else
                {
                    siren = legalUnit;
                }
            }
            var type = Field(service, "type_organisme");
            var organization = new DilaOrganization(
                organizationId, externalId, name, type, Field(service, "sigle"),
                Field(service, "mission"), website, siren, siret, invalidSiret, formerNames, recordUrl, locator, isDirectory)
            {
                Presence = ReadPresence(service, organizationId, type, isDirectory, websites, recordUrl,
                    suppliedSiret, suppliedSiren, siren)
            };
            if (!organizations.TryAdd(organizationId, organization))
            {
                throw new InvalidDataException("Le référentiel DILA contient un identifiant de service en double.");
            }

            var assignmentIndex = 0;
            foreach (var assignment in service.GetProperty("affectation_personne").EnumerateArray())
            {
                var assignmentLocator = $"/service/{serviceIndex}/affectation_personne/{assignmentIndex++} (service {externalId})";
                received++;
                var person = assignment.GetProperty("personne");
                var given = Field(person, "prenom");
                var family = Field(person, "nom");
                var title = Field(assignment, "fonction");
                if (given is null || family is null || title is null)
                {
                    rejected++;
                    continue;
                }

                // DILA does not supply a person ID. The comparison is scoped to one published assignment.
                var references = person.GetProperty("texte_reference").EnumerateArray()
                    .Select(entry => OfficialReference(Field(entry, "valeur"))).OfType<string>().Distinct().ToArray();
                var key = StableKey(organizationId, given, family, title);
                var position = new DilaPosition($"dila:position:{key}", $"dila:person:{key}", given, family, title,
                    organizationId, assignmentLocator, references);
                if (!positions.TryAdd(key, position))
                {
                    duplicates++;
                    if (positions[key] is not null)
                    {
                        rejected++;
                        positions[key] = null;
                    }
                    rejected++;
                }
            }

            foreach (var link in ReadChildLinks(service, serviceIndex, serviceInfo))
            {
                received++;
                if (link.ChildId == organizationId)
                {
                    rejected++;
                }
                else if (!hierarchy.TryAdd((link.ChildId, organizationId), link))
                {
                    duplicates++;
                    rejected++;
                }
            }
        }

        var linked = hierarchy.Values.Where(link => organizations.ContainsKey(link.ChildId))
            .Select(link => link with
            {
                IsDirectoryGrouping = organizations[link.ChildId].IsDirectory || organizations[link.ParentId].IsDirectory
            }).ToArray();
        rejected += hierarchy.Count - linked.Length;
        var subordinate = linked.Where(link => !link.IsDirectoryGrouping).Select(link => link.ChildId).ToHashSet(StringComparer.Ordinal);
        var offices = organizations.Values.Select(organization =>
            subordinate.Contains(organization.Id) && organization.Presence is { } presence
                ? organization with { Presence = presence with { Extent = OrganizationExtent.Subdivision } }
                : organization).ToArray();
        return new DilaSnapshot(document, offices, positions.Values.OfType<DilaPosition>().ToArray(),
            linked, received, rejected, duplicates, contradictoryIdentifiers);
    }

    private static OrganizationPresence? ReadPresence(JsonElement service, string id, string? type,
        bool isDirectory, string[] websites, string? recordUrl, string? suppliedSiret, string? suppliedSiren, string? siren)
    {
        if (isDirectory || Field(service, "statut_de_diffusion") != "true" || Field(service, "version_type") != "Publiable")
            return null;

        var extent = suppliedSiret is not null ? OrganizationExtent.Subdivision :
            suppliedSiren != siren ? OrganizationExtent.Unspecified :
            type is "Établissement public" or "Association d'utilité publique" or "Groupement d'intérêt public"
                ? OrganizationExtent.Whole : OrganizationExtent.Unspecified;
        return new OrganizationPresence(new("dila:annuaire", id, IsOriginal: true), extent,
            websites.Where(url => url != recordUrl && !IsDirectoryWebsite(url))
                .Select(OrganizationSite.From).OfType<OrganizationSite>().Distinct().ToArray(), PhysicalAddress(service));
    }

    private static bool IsDirectoryWebsite(string url)
    {
        var host = new Uri(url).Host.TrimEnd('.');
        return host is "lannuaire.service-public.gouv.fr" or "lannuaire.service-public.fr"
            or "annuaire.service-public.gouv.fr" or "annuaire.service-public.fr";
    }

    private static OrganizationAddress? PhysicalAddress(JsonElement service)
    {
        if (!service.TryGetProperty("adresse", out var addresses) || addresses.ValueKind != JsonValueKind.Array)
            return null;

        OrganizationAddress? result = null;
        foreach (var address in addresses.EnumerateArray())
        {
            if (Field(address, "type_adresse") != "Adresse")
                continue;

            var street = Field(address, "numero_voie");
            var postalCode = Field(address, "code_postal");
            var city = Field(address, "nom_commune");
            if (Field(address, "pays") != "France" || Field(address, "complement1") is not null ||
                Field(address, "complement2") is not null || Field(address, "service_distribution") is not null ||
                postalCode is not { Length: 5 } || !postalCode.All(char.IsAsciiDigit))
                return null;

            var physical = OrganizationAddress.From(street, postalCode, city, "FR");
            if (physical is null || (result is not null && physical != result))
                return null;
            result = physical;
        }
        return result;
    }

    private static DilaService? ReadService(JsonElement service, int index)
    {
        var externalId = Field(service, "id");
        var name = Field(service, "nom");
        return externalId is not null && Guid.TryParseExact(externalId, "D", out _) && name is not null
            ? new DilaService(OrganizationKey(externalId), externalId, name, $"/service/{index} (id {externalId})",
                Field(service, "type_repertoire") == "Répertoire")
            : null;
    }

    private static IEnumerable<DilaHierarchy> ReadChildLinks(JsonElement service, int index, DilaService parent)
    {
        var hierarchyIndex = -1;
        foreach (var link in service.GetProperty("hierarchie").EnumerateArray())
        {
            hierarchyIndex++;
            if (Field(link, "type_hierarchie") == "Service Fils")
            {
                var locator = $"/service/{index}/hierarchie/{hierarchyIndex} (service {parent.ExternalId})";
                yield return new DilaHierarchy(OrganizationKey(Field(link, "service")), parent.Id, locator);
            }
        }
    }

    private static string OrganizationKey(string? externalId) => $"dila:org:{externalId}";

    private sealed record DilaService(string Id, string ExternalId, string Name, string Locator, bool IsDirectory);

    private static string? Field(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;

    private static string? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
        && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    private static string? OfficialReference(string? value)
    {
        var url = WebUrl(value);
        if (url is null)
        {
            return null;
        }

        var host = new Uri(url).Host;
        return host is "www.legifrance.gouv.fr" or "legifrance.gouv.fr" or "www.journal-officiel.gouv.fr"
            ? url : null;
    }

    private static string StableKey(params string[] parts)
    {
        var normalized = parts.Select(part => part.Normalize(NormalizationForm.FormC));
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized)));
    }

    [GeneratedRegex(@"\Adila_refOrga_admin_Etat_fr_(\d{8})\.(json|rdf)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExportFilename();
}
