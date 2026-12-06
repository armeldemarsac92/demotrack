using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class WikidataConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "wikidata";
    private const string Api = "https://www.wikidata.org/w/api.php";
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly string[] Properties = ["P39", "P108", "P106", "P69", "P512"];
    private static readonly Selection[] Selections =
    [
        // Q33230494 documents the same government career as the ministry's notice.
        new("pannier-runacher-agnes", "Q33230494", "https://www.ecologie.gouv.fr/agnes-pannier-runacher"),
        // Q3167797 lists Metz's mayoralty and the Senate mandate described by the Élysée.
        new("rausch-jean-marie", "Q3167797", "https://www.elysee.fr/emmanuel-macron/2024/01/08/deces-de-jean-marie-rausch")
    ];

    public async Task<IReadOnlyList<WikidataSnapshot>> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        var ids = string.Join("%7C", Selections.Select(selection => selection.Qid));
        var url = $"{Api}?action=wbgetentities&ids={ids}&props=claims%7Cinfo&format=json";
        var payload = await DownloadAsync(client, url, cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        using var json = JsonDocument.Parse(payload);
        var entities = Field(json.RootElement, "entities");
        return Selections.Select(selection => ReadSnapshot(selection, Field(entities, selection.Qid))).ToArray();
    }

    private async Task<byte[]> DownloadAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        activity?.SetTag("source", Source);
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var delay = TimeSpan.FromSeconds(attempt * 2);
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var transient = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                if (transient && attempt < 3)
                {
                    var retryAfter = response.Headers.RetryAfter;
                    delay = retryAfter?.Delta ?? (retryAfter?.Date - clock.GetUtcNow()) ?? delay;
                    if (delay > TimeSpan.FromSeconds(15))
                    {
                        response.EnsureSuccessStatusCode();
                    }
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != new Uri(url) ||
                        response.Content.Headers.ContentType?.MediaType != "application/json")
                    {
                        throw new InvalidDataException("Wikidata n’a pas renvoyé directement la réponse JSON attendue.");
                    }

                    await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
                    var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", Source));
                    return payload;
                }
            }
            catch (HttpRequestException exception) when (attempt < 3 && exception.StatusCode is null)
            {
                // Retry a transient transport failure with the same bounded backoff.
            }
            catch (OperationCanceledException) when (attempt < 3 && !cancellationToken.IsCancellationRequested)
            {
                // The caller's cancellation always propagates immediately.
            }

            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cancellationToken);
        }
    }

    private WikidataSnapshot ReadSnapshot(Selection selection, JsonElement entity)
    {
        var claims = Field(entity, "claims");
        var version = Field(entity, "lastrevid");
        if (StringField(entity, "id") != selection.Qid ||
            claims.ValueKind != JsonValueKind.Object || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt64(out var revision) || revision <= 0)
        {
            throw new InvalidDataException($"Réponse Wikidata inattendue pour {selection.Qid}.");
        }

        var statements = Properties.SelectMany(property => ReadStatements(claims, selection.Qid, property)).ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entity.GetRawText())));
        var document = new SourceDocument($"{Source}:{selection.Qid}:{revision}:{hash}",
            "Wikidata", "Déclarations structurées Wikibase", $"{selection.Qid}:{revision}",
            $"https://www.wikidata.org/w/index.php?oldid={revision}", $"{selection.Qid} · {revision}",
            clock.GetUtcNow().ToString("O"), null, $"{selection.Qid}-{revision}.json", "CC0 1.0", hash);
        return new WikidataSnapshot(selection.BiographyId, selection.Qid, selection.BiographyUrl, revision, document, statements);
    }

    private static IReadOnlyList<WikidataStatement> ReadStatements(JsonElement claims, string qid, string property)
    {
        var statements = Field(claims, property);
        if (statements.ValueKind == JsonValueKind.Undefined)
        {
            return [];
        }

        if (statements.ValueKind != JsonValueKind.Array || statements.GetArrayLength() > 128)
        {
            throw new InvalidDataException($"Liste de déclarations Wikidata invalide pour {qid}/{property}.");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<WikidataStatement>();
        foreach (var statement in statements.EnumerateArray())
        {
            var id = StringField(statement, "id");
            var rank = StringField(statement, "rank");
            var snak = Field(statement, "mainsnak");
            if (id is null || !id.StartsWith(qid + "$", StringComparison.Ordinal) ||
                !Guid.TryParseExact(id[(qid.Length + 1)..], "D", out _) || !ids.Add(id) ||
                rank is not ("normal" or "preferred" or "deprecated") || StringField(snak, "property") != property)
            {
                throw new InvalidDataException($"Déclaration Wikidata invalide pour {qid}/{property}.");
            }

            // Claims without an item value cannot propose a specific role, employer, occupation or education.
            if (ReadQid(snak) is not { } valueQid)
            {
                continue;
            }

            var qualifiers = Field(statement, "qualifiers");
            var locator = $"https://www.wikidata.org/wiki/{qid}#{id}";
            result.Add(new WikidataStatement(id, property, valueQid, rank, locator,
                ReadDates(qualifiers, "P580"), ReadDates(qualifiers, "P582"),
                ArrayField(qualifiers, "P512").Select(ReadQid).OfType<string>().ToArray(),
                ReadReferences(statement)));
        }

        return result;
    }

    private static WikidataDate[] ReadDates(JsonElement qualifiers, string property)
    {
        var dates = new List<WikidataDate>();
        foreach (var snak in ArrayField(qualifiers, property))
        {
            var value = SnakValue(snak);
            var time = StringField(value, "time");
            var calendar = StringField(value, "calendarmodel");
            var precision = Field(value, "precision");
            if (time is null || calendar is null || precision.ValueKind != JsonValueKind.Number ||
                !precision.TryGetInt32(out var digits) || digits is < 0 or > 14 || !WikibaseTime().IsMatch(time))
            {
                continue;
            }

            var date = time[..time.IndexOf('T')];
            var firstDash = date.IndexOf('-', 1);
            var year = date[..firstDash].TrimStart('+');
            var month = date.Substring(firstDash, 3);
            var day = date[(firstDash + 3)..];
            dates.Add(digits switch
            {
                9 => new WikidataDate(year, "year", calendar),
                10 => new WikidataDate(year + month, "month", calendar),
                11 => new WikidataDate(year + month + day, "day", calendar),
                _ => new WikidataDate(time, $"wikibase:{digits.ToString(CultureInfo.InvariantCulture)}", calendar)
            });
        }

        return dates.ToArray();
    }

    private static WikidataReference[] ReadReferences(JsonElement statement)
    {
        var references = new List<WikidataReference>();
        foreach (var reference in ArrayField(statement, "references"))
        {
            var hash = StringField(reference, "hash");
            var snaks = Field(reference, "snaks");
            if (hash is not { Length: 40 } || !hash.All(Uri.IsHexDigit) || snaks.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var values = new List<WikidataReferenceValue>();
            foreach (var group in snaks.EnumerateObject())
            {
                foreach (var snak in ArrayField(snaks, group.Name))
                {
                    var datatype = StringField(snak, "datatype");
                    var value = SnakValue(snak);
                    if (group.Name is "P248" or "P143" && ReadQid(snak) is { } sourceQid)
                    {
                        values.Add(new WikidataReferenceValue(group.Name, sourceQid));
                    }
                    else if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 4096 } text &&
                        (datatype == "external-id" || group.Name == "P854" &&
                            Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0))
                    {
                        values.Add(new WikidataReferenceValue(group.Name, text));
                    }
                }
            }

            references.Add(new WikidataReference(hash, values));
        }

        return references.ToArray();
    }

    private static string? ReadQid(JsonElement snak)
    {
        var id = StringField(SnakValue(snak), "id");
        return id is { Length: > 1 and <= 17 } && id[0] == 'Q' && id[1] != '0' &&
            id.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 ? id : null;
    }

    private static JsonElement SnakValue(JsonElement snak) =>
        StringField(snak, "snaktype") == "value" ? Field(Field(snak, "datavalue"), "value") : default;

    private static JsonElement Field(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static string? StringField(JsonElement element, string property) =>
        Field(element, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IEnumerable<JsonElement> ArrayField(JsonElement element, string property) =>
        Field(element, property) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    [GeneratedRegex(@"\A[+-][0-9]{4,16}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z\z")]
    private static partial Regex WikibaseTime();

    private sealed record Selection(string BiographyId, string Qid, string BiographyUrl);
}

internal sealed record WikidataSnapshot(string BiographyId, string Qid, string BiographyUrl, long Revision, SourceDocument Document,
    IReadOnlyList<WikidataStatement> Statements);

internal sealed record WikidataStatement(string Id, string Property, string ValueQid, string Rank, string Locator,
    IReadOnlyList<WikidataDate> StartsAt, IReadOnlyList<WikidataDate> EndsAt, IReadOnlyList<string> Degrees,
    IReadOnlyList<WikidataReference> References);

internal sealed record WikidataDate(string Value, string Precision, string Calendar);

internal sealed record WikidataReference(string Hash, IReadOnlyList<WikidataReferenceValue> Values);

internal sealed record WikidataReferenceValue(string Property, string Value);
