using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class WikidataConnector(IHttpClientFactory clients, TimeProvider clock, IConfiguration configuration)
{
    public const string Source = "wikidata";
    public const string EnabledKey = "Wikidata:Enabled";
    private const string Api = "https://www.wikidata.org/w/api.php";
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly string[] Properties = ["P39", "P108", "P106", "P69", "P512"];
    public bool Enabled => configuration.GetValue<bool>(EnabledKey);

    public IReadOnlyList<WikidataSelection> Selections()
    {
        if (!Enabled)
            return [];

        var selections = configuration.GetSection("Wikidata:Selections").GetChildren().Select(item => new WikidataSelection(
            item["BiographyId"] ?? "", item["Qid"] ?? "", item["BiographyUrl"] ?? "",
            item["NoticeSource"], item["NoticePersonKey"])).ToArray();
        if (selections.Length is 0 or > 50 || selections.Any(selection =>
            string.IsNullOrWhiteSpace(selection.BiographyId) || !IsQid(selection.Qid) ||
            (selection.NoticeSource is not null || selection.NoticePersonKey is not null) &&
                (string.IsNullOrWhiteSpace(selection.NoticeSource) || string.IsNullOrWhiteSpace(selection.NoticePersonKey)) ||
            !Uri.TryCreate(selection.BiographyUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.HostNameType != UriHostNameType.Dns || url.IsLoopback || url.UserInfo.Length != 0) ||
            selections.Select(selection => selection.Qid).Distinct(StringComparer.Ordinal).Count() != selections.Length)
            throw new InvalidDataException("La sélection Wikidata doit identifier des notices officielles HTTPS et des QID distincts.");
        return selections;
    }

    public async Task<IReadOnlyList<WikidataSnapshot>> ReadAsync(CancellationToken token)
    {
        var selections = Selections();
        if (selections.Count == 0)
            throw new InvalidOperationException("Une sélection Wikidata autorisée doit être configurée.");
        var (snapshots, errors) = await ReadAsync(selections, token);
        if (errors.Count != 0)
            throw errors[0];
        return snapshots;
    }

    public async Task<(IReadOnlyList<WikidataSnapshot> Snapshots, IReadOnlyList<InvalidDataException> Errors)> ReadAsync(
        IReadOnlyList<WikidataSelection> selections, CancellationToken cancellationToken)
    {
        var snapshots = new List<WikidataSnapshot>(selections.Count);
        var errors = new List<InvalidDataException>();
        await foreach (var part in ReadBatchesAsync(selections, cancellationToken))
        {
            snapshots.AddRange(part.Items);
            errors.AddRange(part.Errors);
        }
        return (snapshots, errors);
    }

    public async IAsyncEnumerable<CollectionPart<WikidataSnapshot>> ReadBatchesAsync(
        IReadOnlyList<WikidataSelection> selections, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (selections.Count == 0)
            yield break;
        var authorized = Selections();
        if (selections.Any(selection => !authorized.Contains(selection)))
            throw new InvalidOperationException("Une sélection Wikidata autorisée doit être configurée.");

        using var client = clients.CreateClient(Source);
        var pending = new Stack<IReadOnlyList<WikidataSelection>>();
        pending.Push(selections);
        while (pending.TryPop(out var batch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ids = string.Join("%7C", batch.Select(selection => selection.Qid));
            var (payload, collectedAt) = await DownloadAsync(client, EntityUrl(ids), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (payload is not null)
            {
                yield return ParseBatch(batch, payload, collectedAt);
                continue;
            }

            // Only a size overflow can divide the request. The left half is
            // consumed before asking for the right, including any nested split.
            if (batch.Count == 1)
            {
                yield return new([], [new InvalidDataException($"La réponse Wikidata dépasse la limite de taille pour {batch[0].Qid}.")]);
                continue;
            }
            var midpoint = batch.Count / 2;
            pending.Push(batch.Skip(midpoint).ToArray());
            pending.Push(batch.Take(midpoint).ToArray());
        }
    }

    private static CollectionPart<WikidataSnapshot> ParseBatch(IReadOnlyList<WikidataSelection> batch,
        byte[] payload, DateTimeOffset collectedAt)
    {
        var snapshots = new List<WikidataSnapshot>(batch.Count);
        var errors = new List<InvalidDataException>();
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        using var json = ParsePayload(payload);
        var entities = Field(json.RootElement, "entities");
        var success = Field(json.RootElement, "success");
        if (entities.ValueKind != JsonValueKind.Object || success.ValueKind != JsonValueKind.Number ||
            !success.TryGetInt32(out var status) || status != 1 ||
            Field(json.RootElement, "error").ValueKind != JsonValueKind.Undefined ||
            Field(json.RootElement, "errors").ValueKind != JsonValueKind.Undefined)
        {
            throw new InvalidDataException("Wikidata n’a pas confirmé le résultat de la collecte.");
        }

        foreach (var selection in batch)
        {
            try
            {
                snapshots.Add(ReadSnapshot(selection, Field(entities, selection.Qid), collectedAt));
            }
            catch (InvalidDataException error)
            {
                errors.Add(error);
            }
        }
        return new(snapshots, errors);
    }

    // A redirect no longer supplies statements for the original selected QID.
    private static string EntityUrl(string ids) =>
        $"{Api}?action=wbgetentities&ids={ids}&props=claims%7Cinfo&redirects=no&format=json";

    private static JsonDocument ParsePayload(byte[] payload)
    {
        try
        {
            return JsonDocument.Parse(payload);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("La réponse Wikidata ne contient pas de JSON valide.", error);
        }
    }

    private async Task<(byte[]? Payload, DateTimeOffset CollectedAt)> DownloadAsync(HttpClient client, string url,
        CancellationToken cancellationToken)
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
                var collectedAt = clock.GetUtcNow();
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                PublicationRateLimitedException.ThrowIfLimited(response, clock);
                var transient = response.StatusCode is HttpStatusCode.RequestTimeout
                    or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                if (!transient || attempt >= 3)
                {
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != new Uri(url) ||
                        response.Content.Headers.ContentType?.MediaType != "application/json")
                    {
                        throw new InvalidDataException("Wikidata n’a pas renvoyé directement la réponse JSON attendue.");
                    }

                    try
                    {
                        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
                    }
                    catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
                    {
                        // Only the body size limit triggers subdivision, with no transport retry.
                        return (null, collectedAt);
                    }
                    var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", Source));
                    return (payload, collectedAt);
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

    private static WikidataSnapshot ReadSnapshot(WikidataSelection selection, JsonElement entity, DateTimeOffset collectedAt)
    {
        if (StringField(entity, "id") != selection.Qid)
            throw new InvalidDataException($"Réponse Wikidata inattendue pour {selection.Qid}.");

        var missing = Field(entity, "missing");
        if (missing.ValueKind == JsonValueKind.String && missing.GetString() == "" && entity.EnumerateObject().Count() == 2)
            return BuildSnapshot(selection, entity, collectedAt, revision: null, []);

        var claims = Field(entity, "claims");
        var version = Field(entity, "lastrevid");
        if (missing.ValueKind != JsonValueKind.Undefined ||
            claims.ValueKind != JsonValueKind.Object ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt64(out var revision) || revision <= 0)
        {
            throw new InvalidDataException($"Réponse Wikidata inattendue pour {selection.Qid}.");
        }

        var statements = Properties.SelectMany(property => ReadStatements(claims, selection.Qid, property)).ToArray();
        if (statements.Select(statement => statement.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != statements.Length)
            throw new InvalidDataException("Une déclaration Wikidata apparaît plusieurs fois.");
        return BuildSnapshot(selection, entity, collectedAt, revision, statements);
    }

    private static WikidataSnapshot BuildSnapshot(WikidataSelection selection, JsonElement entity, DateTimeOffset collectedAt,
        long? revision, IReadOnlyList<WikidataStatement> statements)
    {
        var version = revision?.ToString(CultureInfo.InvariantCulture);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entity.GetRawText())));
        var document = new SourceDocument($"{Source}:{selection.Qid}:{version ?? "missing"}:{hash}",
            "Wikidata", "Déclarations structurées Wikibase", version is null ? "missing" : $"{selection.Qid}:{version}",
            version is null ? EntityUrl(selection.Qid) : $"https://www.wikidata.org/w/index.php?oldid={version}",
            $"{selection.Qid} · {version ?? "entité indisponible"}", collectedAt.ToString("O", CultureInfo.InvariantCulture),
            null, $"{selection.Qid}-{version ?? "missing"}.json", "CC0 1.0", hash);
        return new WikidataSnapshot(selection.BiographyId, selection.Qid, selection.BiographyUrl, revision ?? 0, document, statements);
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

            if (StringField(snak, "snaktype") is "somevalue" or "novalue")
            {
                continue;
            }

            var valueQid = ReadQid(snak)
                ?? throw new InvalidDataException($"Valeur de déclaration Wikidata invalide pour {qid}/{property}.");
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
        return IsQid(id) ? id : null;
    }

    private static bool IsQid(string? id) => id is { Length: > 1 and <= 17 } && id[0] == 'Q' && id[1] != '0' &&
        id.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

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
}

internal sealed record WikidataSelection(string BiographyId, string Qid, string BiographyUrl,
    string? NoticeSource = null, string? NoticePersonKey = null);

internal sealed record WikidataSnapshot(string BiographyId, string Qid, string BiographyUrl, long Revision, SourceDocument Document,
    IReadOnlyList<WikidataStatement> Statements);

internal sealed record WikidataStatement(string Id, string Property, string ValueQid, string Rank, string Locator,
    IReadOnlyList<WikidataDate> StartsAt, IReadOnlyList<WikidataDate> EndsAt, IReadOnlyList<string> Degrees,
    IReadOnlyList<WikidataReference> References);

internal sealed record WikidataDate(string Value, string Precision, string Calendar);

internal sealed record WikidataReference(string Hash, IReadOnlyList<WikidataReferenceValue> Values);

internal sealed record WikidataReferenceValue(string Property, string Value);
