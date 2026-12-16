using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed partial class DilaConnector
{
    private const string HistoricalUrl =
        "https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxHistorique/";
    private const string DirectoryUri = "http://lannuaire.service-public.fr/";
    private const string Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private const string Rdfs = "http://www.w3.org/2000/01/rdf-schema#";
    private const string Df = "http://www.df.gouv.fr/administration_francaise/annuaire#";
    private const string BasicOntology = "http://www.mondeca.com/system/basicontology#";

    internal async Task<(SourceDocument Document, IReadOnlyList<DilaAttachment> Attachments)> ReadAttachmentsAsync(
        DateOnly edition, CancellationToken cancellationToken)
    {
        var url = FormattableString.Invariant($"{HistoricalUrl}{edition:yyyy}/dila_refOrga_admin_Etat_fr_{edition:yyyyMMdd}.zip");
        var download = await DownloadAsync(url, null, cancellationToken)
            ?? throw new InvalidDataException("Le fournisseur DILA n’a pas renvoyé d’archive.");
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        using var content = new MemoryStream();
        var document = await ReadEditionAsync(download.Archive, url, edition, content, cancellationToken);
        if (document.Filename.EndsWith(".rdf", StringComparison.Ordinal))
            return (document, ReadRdfAttachments(content, cancellationToken));

        using var json = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
        return (document, ReadJsonAttachments(json.RootElement.GetProperty("service"), cancellationToken));
    }

    private static IReadOnlyList<DilaAttachment> ReadJsonAttachments(
        JsonElement services, CancellationToken cancellationToken)
    {
        var offices = new Dictionary<string, (DilaService Service, string? AlternateKey)>(StringComparer.Ordinal);
        var alternateCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var links = new Dictionary<(string Child, string Parent), DilaHierarchy>();
        var index = -1;
        foreach (var service in services.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            var legacyId = Field(service, "itm_identifiant");
            if (legacyId is null && service.TryGetProperty("itm_identifiant", out var value)
                && value.ValueKind == JsonValueKind.Number)
                legacyId = value.GetRawText();

            var alternateKey = IsNumericIdentifier(legacyId.AsSpan()) ? DirectoryUri + legacyId : null;
            if (alternateKey is not null)
                alternateCounts[alternateKey] = alternateCounts.GetValueOrDefault(alternateKey) + 1;

            if (ReadService(service, index) is not { } office)
                continue;
            if (!offices.TryAdd(office.Id, (office, alternateKey)))
                throw new InvalidDataException("Le référentiel DILA contient un identifiant de service en double.");

            if (office.IsDirectory)
                continue;
            foreach (var link in ReadChildLinks(service, index, office))
            {
                if (link.ChildId != link.ParentId)
                    links.TryAdd((link.ChildId, link.ParentId), link);
            }
        }

        var attachments = new List<DilaAttachment>();
        foreach (var link in links.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!offices.TryGetValue(link.ChildId, out var child) || child.Service.IsDirectory)
                continue;
            var parent = offices[link.ParentId].Service;
            var alternateKey = child.AlternateKey is { } key && alternateCounts[key] == 1 ? key : null;
            var alternateLocator = alternateKey is null ? "" : $" · itm_identifiant {alternateKey}";
            var locator = $"{child.Service.Locator}{alternateLocator} · {link.Locator} · parent {parent.Id} ({parent.Name})";
            attachments.Add(new DilaAttachment(
                child.Service.Id, alternateKey, child.Service.Name, parent.Id, parent.Name, locator, null));
        }
        return attachments;
    }

    private static IReadOnlyList<DilaAttachment> ReadRdfAttachments(
        MemoryStream content, CancellationToken cancellationToken)
    {
        var offices = UniqueRdfDescriptions(content,
            key => key.StartsWith(DirectoryUri, StringComparison.Ordinal) &&
                IsNumericIdentifier(key.AsSpan(DirectoryUri.Length)), cancellationToken).ToArray();
        var references = offices.SelectMany(office => office.Authorities.Select(authority => (Office: office, Authority: authority)))
            .ToLookup(reference => (reference.Office.Label, reference.Authority), reference => reference.Office);
        var authorityKeys = offices.SelectMany(office => office.Authorities).ToHashSet(StringComparer.Ordinal);

        // Only the referenced authority descriptions are needed from the non-service RDF subjects.
        content.Position = 0;
        var parents = new Dictionary<string, (RdfDescription Authority, RdfDescription Ministry)>(StringComparer.Ordinal);
        foreach (var authority in UniqueRdfDescriptions(content, authorityKeys.Contains, cancellationToken))
        {
            var label = authority.Label.Split("<<", 2, StringSplitOptions.TrimEntries)[0];
            if (string.IsNullOrEmpty(label))
                continue;
            var candidates = references[(label, authority.Key)];
            if (candidates.Count() == 1)
                parents.Add(authority.Key, (authority, candidates.Single()));
        }

        var attachments = new List<DilaAttachment>();
        foreach (var office in offices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var authorityKey in office.Authorities)
            {
                if (!parents.TryGetValue(authorityKey, out var parent) || office.Key == parent.Ministry.Key)
                    continue;
                DateOnly? updatedOn = office.UpdatedOn is { } officeDate
                    && parent.Authority.UpdatedOn is { } authorityDate
                    && parent.Ministry.UpdatedOn is { } ministryDate
                    ? new[] { officeDate, authorityDate, ministryDate }.Max() : null;
                var locator = $"{office.Key} / df:ministereDeRattachement -> {authorityKey} · "
                    + $"{parent.Ministry.Key} / rdfs:label = {parent.Ministry.Label}";
                attachments.Add(new DilaAttachment(office.Key, null, office.Label, parent.Ministry.Key,
                    parent.Ministry.Label, locator, updatedOn));
            }
        }
        return attachments;
    }

    private static IEnumerable<RdfDescription> UniqueRdfDescriptions(
        Stream content, Func<string, bool> include, CancellationToken cancellationToken)
    {
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxContentBytes
        });
        if (!reader.IsStartElement("RDF", Rdf))
            throw new InvalidDataException("La racine RDF de l’édition DILA est invalide.");

        var results = new Dictionary<string, RdfDescription?>(StringComparer.Ordinal);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.Depth != 1 || reader.NodeType != XmlNodeType.Element || !reader.IsStartElement("Description", Rdf) ||
                reader.GetAttribute("about", Rdf) is not { Length: > 0 } key || !include(key))
                continue;

            using var subtree = reader.ReadSubtree();
            var row = XElement.Load(subtree);
            var label = row.Elements(XName.Get("label", Rdfs)).Select(e => e.Value.Trim()).ToArray();
            var dates = row.Elements(XName.Get("updated_the", BasicOntology)).Select(e => e.Value.Trim()).ToArray();
            DateOnly? updated = dates is [var value] && DateOnly.TryParseExact(value, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
            var authorities = row.Elements(XName.Get("ministereDeRattachement", Df))
                .Select(e => (string?)e.Attribute(XName.Get("resource", Rdf))).OfType<string>().ToHashSet();
            if (label is not [{ Length: > 0 } name] || !results.TryAdd(key, new(key, name, authorities, updated)))
                results[key] = null;
        }
        return results.Values.OfType<RdfDescription>();
    }

    private static bool IsNumericIdentifier(ReadOnlySpan<char> value) =>
        !value.IsEmpty && !value.ContainsAnyExceptInRange('0', '9');

    private sealed record RdfDescription(string Key, string Label, HashSet<string> Authorities, DateOnly? UpdatedOn);
}
