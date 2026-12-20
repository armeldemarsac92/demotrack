using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record RecusalObservation(ObservationEvidence Evidence, string ActNumber, string Role, DateOnly SignedOn,
    string ReferenceUrl, string ReferenceKey, string? Scope = null, string? TransferTo = null,
    DateOnly? EffectiveOn = null, string? Excerpt = null, string? TextId = null, string? Nor = null,
    ObservationDocument? Article = null) : Observation(Evidence);

internal sealed class RecusalObservations(RecusalConnector connector, NpgsqlDataSource dataSource) : ISnapshotReader
{
    public const string MappingVersion = "recusals:1:";

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken token)
    {
        var register = await connector.ReadAsync(token);
        var received = register.Decrees.Length + register.Duplicates + register.Rejected;
        if (register.Decrees.Length == 0 || register.Rejected > received * 0.2)
            throw new InvalidDataException("La couverture du registre des déports est anormalement réduite.");

        var source = register.Document;
        var updatedAt = register.ProviderUpdatedAt.ToUniversalTime();
        var document = new ObservationDocument(source.ExternalId, MappingVersion + updatedAt.ToString("O"), source.Producer,
            source.Title, source.Url, source.License, PreventionDocuments.CollectedAt(source), null, source.Sha256, updatedAt);
        var historicalKeys = await RecusalLegacyKeys.ReadAsync(dataSource, token);
        var observations = register.Decrees.Select(decree =>
        {
            var signedOn = PreventionDocuments.Date(decree.SignedAt);
            var reference = RecusalConnector.ReferenceKey(decree.ReferenceUrl);
            var act = new RecusalActReference(0, decree.ActNumber, signedOn, reference, decree.ReferenceUrl);
            var key = RecusalLegacyKeys.Key(historicalKeys, act, decree.Id);
            return new RecusalObservation(new ObservationEvidence(key, decree.Locator, "official_record",
                DateOnly.FromDateTime(updatedAt.UtcDateTime), [decree.ReferenceUrl],
                WithdrawalAliases: RecusalLegacyKeys.Aliases(key, decree.Id, RecusalConnector.NumberedKey(decree.ActNumber)),
                DocumentAliases: act.Cid is { } cid ? [cid, "document:" + cid, decree.ReferenceUrl] : [decree.ReferenceUrl]),
                decree.ActNumber, decree.Role, signedOn, decree.ReferenceUrl, reference);
        }).ToArray();
        return new ObservationSnapshot(RecusalConnector.Source, document, observations, received, register.Rejected,
            new Dictionary<string, int> { ["recusal"] = 1 });
    }
}

internal sealed class RecusalArchiveObservations(RecusalConnector connector, NpgsqlDataSource dataSource) : ISnapshotReader
{
    public const string Source = "recusals-stock";
    public const string MappingVersion = "recusals-stock:1:";

    internal static bool Supersedes(ObservationDocument document, string priorVersion, DateTime? priorUpdate)
    {
        var incoming = ReadRecusalArchiveEdition(document.Version, document.ProviderUpdatedAt?.UtcDateTime);
        var former = ReadRecusalArchiveEdition(priorVersion, priorUpdate);
        if (incoming.Order < former.Order || incoming.RegisterUpdatedAt < former.RegisterUpdatedAt)
            return false;
        if (incoming.RegisterUpdatedAt == former.RegisterUpdatedAt && incoming.RegisterDigest != former.RegisterDigest)
            return false;
        return incoming != former || !priorVersion.StartsWith(MappingVersion, StringComparison.Ordinal);
    }

    private static RecusalArchiveEdition ReadRecusalArchiveEdition(string version, DateTime? registerUpdatedAt)
    {
        var fields = version.Split(':');
        if (fields is ["recusals-stock", "1", var archive, { Length: 64 } digest] && digest.All(Uri.IsHexDigit) &&
            JorfConnector.TryStockEditionOrder(archive, out var order) && registerUpdatedAt is { } updatedAt)
            return new RecusalArchiveEdition(order, updatedAt, digest);
        if (JorfConnector.TryStockEditionOrder(fields[0], out var oldOrder))
        {
            if (fields.Length == 1)
                return new RecusalArchiveEdition(oldOrder, null, null);
            if (fields is [_, "rules", "2", { Length: 64 } oldDigest])
                return new RecusalArchiveEdition(oldOrder, registerUpdatedAt, oldDigest);
        }
        throw new InvalidDataException("La version du stock ou du registre des déports est invalide.");
    }

    private sealed record RecusalArchiveEdition(DateTime Order, DateTime? RegisterUpdatedAt, string? RegisterDigest);

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken token)
    {
        RecusalActReference[] previous;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            previous = (await connection.QueryAsync<RecusalActReference>(new CommandDefinition(
                RecusalActReference.PublicReferences, cancellationToken: token))).ToArray();
        }
        // An omitted notice is still a valid lookup. If the published references
        // conflict, wait for an unambiguous notice or original article.
        var priorReferences = RecusalActReference.Group(previous)
            .GroupBy(group => group[0].ActNumber, StringComparer.Ordinal)
            .Where(groups => groups.Count() == 1)
            .Select(groups => groups.Single().OrderByDescending(item => item.ArticleId is not null).First())
            .Select(item => new RecusalArchiveReference(item.ActNumber, item.SignedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                item.Cid is { } cid ? $"https://www.legifrance.gouv.fr/jorf/id/{cid}" : item.ReferenceUrl)).ToArray();
        var archive = await connector.ReadHistoricalAsync(token, priorReferences);
        if (archive.Measures.Count == 0 || archive.Measures.Count + archive.Ambiguous + archive.Missing + archive.Unsupported != archive.RegisteredEligible)
            throw new InvalidDataException("Aucun ensemble cohérent de déports n’a pu être documenté dans le stock JORF.");

        var first = archive.Measures[0].Document;
        var version = MappingVersion + archive.ArchiveName + ":" + archive.RegisterSha256;
        var manifest = archive.Measures.OrderBy(measure => measure.Document.ExternalId, StringComparer.Ordinal)
            .Select(measure => new { measure.Document.ExternalId, measure.Document.Sha256 });
        var document = new ObservationDocument("recusals-stock:manifest", version, first.Producer,
            "JORF – articles de déport vérifiés dans le stock", JorfConnector.ExportBaseUrl + archive.ArchiveName,
            first.License, DateTimeOffset.Parse(archive.CollectedAt, CultureInfo.InvariantCulture),
            DateOnly.FromDateTime(archive.EditionOrder), PreventionDocuments.Digest(manifest), archive.ProviderUpdatedAt);
        var historicalKeys = await RecusalLegacyKeys.ReadAsync(dataSource, token);
        var observations = archive.Measures.Select(measure =>
        {
            var article = PreventionDocuments.From(measure.Document, archive.ArchiveName);
            var articleId = measure.Document.ExternalId;
            var articleKey = $"recusals:{articleId}";
            var legacyDocumentKey = "recusals-stock:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"1\n{archive.ArchiveName}\n{measure.Document.Id}")));
            var signedOn = PreventionDocuments.Date(measure.SignedAt);
            var reference = RecusalConnector.ReferenceKey(measure.RegisteredReferenceUrl);
            var act = new RecusalActReference(0, measure.ActNumber, signedOn, reference, measure.ReferenceUrl,
                measure.TextId, measure.Nor, articleId);
            var key = RecusalLegacyKeys.Key(historicalKeys, act, measure.Id);
            var evidence = new ObservationEvidence(key, measure.Locator, "official_decision", article.PublishedOn,
                [measure.ReferenceUrl, measure.RegisteredReferenceUrl, article.Url],
                WithdrawalAliases: RecusalLegacyKeys.Aliases(key, measure.Id, RecusalConnector.NumberedKey(measure.ActNumber), articleKey, articleId),
                DocumentAliases: [articleId, article.Url, measure.TextId, "document:" + measure.TextId,
                    measure.ReferenceUrl, measure.Document.Id, legacyDocumentKey]);
            return new RecusalObservation(evidence, measure.ActNumber, measure.Role, signedOn,
                article.Url, reference, measure.Scope, measure.TransferTo, PreventionDocuments.OptionalDate(measure.EffectiveAt),
                measure.Passage, measure.TextId, measure.Nor, article);
        }).ToArray();
        return new ObservationSnapshot(Source, document, observations, archive.RegisteredEligible,
            archive.Ambiguous + archive.Missing + archive.Unsupported, new Dictionary<string, int> { ["recusal"] = 1 });
    }

}

// A decree is identified by its number and signature date together with the
// reference actually attested by each proof. An original article supplies the
// correspondence between the legal text ID, NOR and numbered reference.
internal sealed record RecusalActReference(long ProofId, string ActNumber, DateOnly SignedOn,
    string ReferenceKey, string ReferenceUrl, string? TextId = null, string? Nor = null,
    string? ArticleId = null, string? ExternalId = null)
{
    public string? Cid => TextId ?? FromKey("cid:");
    private string? VerifiedNor => Nor ?? FromKey("nor:");
    private string? FromKey(string prefix) => ReferenceKey.StartsWith(prefix, StringComparison.Ordinal)
        ? ReferenceKey[prefix.Length..] : null;

    public IEnumerable<string> Keys()
    {
        yield return ReferenceKey;
        if (Cid is { } cid) yield return "cid:" + cid;
        if (VerifiedNor is { } nor) yield return "nor:" + nor;
        if (ArticleId is not null) yield return "number:" + ActNumber;
    }

    private bool Contradicts(RecusalActReference other) => ActNumber != other.ActNumber || SignedOn != other.SignedOn ||
        (Cid is not null && other.Cid is not null && Cid != other.Cid) ||
        (VerifiedNor is not null && other.VerifiedNor is not null && VerifiedNor != other.VerifiedNor);

    public bool Matches(RecusalActReference other) => !Contradicts(other) && Keys().Intersect(other.Keys(), StringComparer.Ordinal).Any();

    public static IReadOnlyList<List<RecusalActReference>> Group(IEnumerable<RecusalActReference> references)
    {
        var result = new List<List<RecusalActReference>>();
        foreach (var sameAct in references.GroupBy(reference => (reference.ActNumber, reference.SignedOn)))
        {
            var groups = new List<List<RecusalActReference>>();
            foreach (var reference in sameAct.OrderByDescending(item => item.ArticleId is not null).ThenBy(item => item.ProofId))
            {
                var candidates = groups.Where(group => group.All(item => !reference.Contradicts(item)) &&
                    group.Any(reference.Matches)).ToArray();
                if (candidates.Length == 1)
                    candidates[0].Add(reference);
                else
                    groups.Add([reference]);
            }
            result.AddRange(groups);
        }
        return result;
    }

    public const string PublicReferences = """
        SELECT proof.id AS ProofId, detail.act_number AS ActNumber, detail.signed_on AS SignedOn,
               detail.reference_key AS ReferenceKey, detail.reference_url AS ReferenceUrl,
               detail.text_id AS TextId, detail.nor AS Nor, detail.article_id AS ArticleId, proof.external_id AS ExternalId
        FROM read_model.prevention_proof proof
        JOIN ingestion.recusal_observation detail ON detail.observation_id = proof.id
        WHERE proof.kind = 'recusal'
        """;
}

internal static class RecusalLegacyKeys
{
    public static async Task<RecusalActReference[]> ReadAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = await connection.QueryAsync<RecusalActReference>(new CommandDefinition("""
            SELECT observation.id AS ProofId, detail.act_number AS ActNumber, detail.signed_on AS SignedOn,
                   detail.reference_key AS ReferenceKey, detail.reference_url AS ReferenceUrl,
                   detail.text_id AS TextId, detail.nor AS Nor, detail.article_id AS ArticleId, observation.external_id AS ExternalId
            FROM ingestion.recusal_observation AS detail
            JOIN ingestion.observation AS observation ON observation.id = detail.observation_id
            JOIN ingestion.batch AS batch ON batch.id = observation.batch_id AND batch.source IN ('recusals', 'recusals-stock')
            WHERE observation.external_id ~ '^recusals:JORFARTI[0-9]{12}$'
            """, cancellationToken: token));
        return rows.ToArray();
    }

    public static string Key(IEnumerable<RecusalActReference> known, RecusalActReference act, string fallback)
    {
        var matches = known.Where(act.Matches).Select(item => item.ExternalId!).Distinct(StringComparer.Ordinal).ToArray();
        return matches.Length == 1 ? matches[0] : fallback;
    }

    public static string[] Aliases(string key, params string[] aliases) => aliases
        .Where(alias => alias != key).Distinct(StringComparer.Ordinal).ToArray();
}

internal static class PreventionDocuments
{
    public static ObservationDocument From(SourceDocument document, string version) =>
        new(document.ExternalId, version, document.Producer, document.Title, document.Url, document.License,
            CollectedAt(document), OptionalDate(document.PublishedAt), document.Sha256);

    public static DateTimeOffset CollectedAt(SourceDocument document) => DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
    public static DateOnly Date(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateOnly? OptionalDate(string? value) => value is null ? null : Date(value);
    public static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
