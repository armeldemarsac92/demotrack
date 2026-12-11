using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class EthicsObservations(EthicsConnector connector) : ISourceConnector
{
    public string SourceKey => EthicsConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var opinions = await connector.ReadAsync(cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var catalogue = opinions[0].Document;
        var collectedAt = PreventionDocuments.CollectedAt(catalogue);
        var html = PreventionDocuments.From(catalogue, catalogue.Sha256);
        var observations = opinions.Select(opinion =>
        {
            var date = PreventionDocuments.Date(opinion.OpinionDate);
            var evidence = new ObservationEvidence(opinion.Id, opinion.Locator, "official_record", date,
                [opinion.ReferenceUrl], WithdrawalKeys: [new("document", opinion.ReferenceUrl)], Document: html);
            return new EthicsOpinionObservation(evidence, opinion.Number, date, opinion.Category, opinion.Outcome,
                opinion.ReferenceUrl, opinion.NominalSubjectName is { } name ? ObservationNames.Normalize(name) : null,
                opinion.PublicationFormat);
        }).ToArray();

        // Version the collection of public references, independent of changes elsewhere on the HTML page.
        var references = observations.OrderBy(opinion => opinion.Evidence.ExternalId, StringComparer.Ordinal).Select(opinion => new
        {
            Id = opinion.Evidence.ExternalId, opinion.Number, opinion.OpinionOn, opinion.Category, opinion.Outcome,
            opinion.ReferenceUrl, opinion.NormalizedSubjectName, opinion.PublicationFormat
        });
        var document = new ObservationDocument("ethics:catalogue", "rules:3",
            catalogue.Producer, catalogue.Title + " – références d’avis", catalogue.Url, catalogue.License, collectedAt,
            PublishedOn: null, PreventionDocuments.Digest(new { catalogue.Producer, catalogue.Title, catalogue.License, references }));
        return new ObservationSnapshot(SourceKey, document, observations, opinions.Count, 0,
            new Dictionary<string, int> { ["ethics_opinion"] = 1 });
    }
}

internal sealed class RecusalObservations(RecusalConnector connector, NpgsqlDataSource dataSource) : ISourceConnector
{
    public string SourceKey => RecusalConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var register = await connector.ReadAsync(cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var received = register.Decrees.Length + register.Duplicates + register.Rejected;
        if (register.Decrees.Length == 0 || register.Rejected > received * 0.2)
            throw new InvalidDataException("La couverture du registre des déports est anormalement réduite.");

        var knownKeys = await RecusalLegacyKeys.ReadAsync(dataSource, cancellationToken);
        var source = register.Decrees[0].Document;
        var updatedAt = register.ProviderUpdatedAt.ToUniversalTime();
        var document = new ObservationDocument(
            source.ExternalId, updatedAt.ToString("O", CultureInfo.InvariantCulture) + ":rules:2", source.Producer,
            source.Title, source.Url, source.License, PreventionDocuments.CollectedAt(source),
            PublishedOn: null, source.Sha256, updatedAt);
        var observations = register.Decrees.Select(decree =>
        {
            var signedOn = PreventionDocuments.Date(decree.SignedAt);
            var key = knownKeys.GetValueOrDefault((decree.ActNumber, signedOn), decree.Id);
            var evidence = new ObservationEvidence(key, decree.Locator, "official_record", DateOnly.FromDateTime(updatedAt.UtcDateTime),
                [decree.ReferenceUrl], WithdrawalKeys: RecusalLegacyKeys.WithdrawalAliases(key, decree.Id));
            return new RecusalObservation(evidence, decree.ActNumber, decree.Role, signedOn, decree.ReferenceUrl);
        }).ToArray();
        return new ObservationSnapshot(SourceKey, document, observations, received, register.Rejected,
            new Dictionary<string, int> { ["recusal"] = 1 });
    }
}

internal sealed class RecusalArchiveObservations(RecusalConnector connector, NpgsqlDataSource dataSource) : ISourceConnector
{
    public const string Source = "recusals-stock";
    public string SourceKey => Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var archiveRead = await connector.ReadHistoricalAsync(cancellationToken);
        var measures = archiveRead.Measures;
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        if (measures.Count == 0 || measures.Count + archiveRead.Ambiguous + archiveRead.Missing + archiveRead.Unsupported !=
            archiveRead.RegisteredEligible)
            throw new InvalidDataException("Aucun ensemble cohérent de déports n’a pu être documenté dans le stock JORF.");

        var knownKeys = await RecusalLegacyKeys.ReadAsync(dataSource, cancellationToken);
        var firstArticle = measures[0].Document;
        var archive = archiveRead.ArchiveName;
        var version = archive + ":rules:2:" + archiveRead.RegisterSha256;
        var manifest = measures.OrderBy(measure => measure.Document.ExternalId, StringComparer.Ordinal)
            .Select(measure => new { measure.Document.ExternalId, measure.Document.Sha256 });
        var document = new ObservationDocument("recusals-stock:manifest", version, firstArticle.Producer,
            "JORF – articles de déport vérifiés dans le stock", JorfConnector.ExportBaseUrl + archive,
            firstArticle.License, DateTimeOffset.Parse(archiveRead.CollectedAt, CultureInfo.InvariantCulture),
            DateOnly.FromDateTime(archiveRead.EditionOrder), PreventionDocuments.Digest(manifest), archiveRead.ProviderUpdatedAt);
        var observations = measures.Select(measure =>
        {
            var signedOn = PreventionDocuments.Date(measure.SignedAt);
            var key = knownKeys.GetValueOrDefault((measure.ActNumber, signedOn), measure.Id);
            var article = PreventionDocuments.From(measure.Document, version);
            var articleId = new Uri(article.Url).Segments[^1];
            var evidence = new ObservationEvidence(key, measure.Locator, "official_decision", article.PublishedOn,
                [measure.ReferenceUrl, measure.RegisteredReferenceUrl],
                WithdrawalKeys: RecusalLegacyKeys.WithdrawalAliases(key, measure.Id, RecusalConnector.Source + ":" + articleId),
                Document: article);
            return new RecusalObservation(evidence, measure.ActNumber, measure.Role, signedOn,
                article.Url, measure.Scope, measure.TransferTo, PreventionDocuments.OptionalDate(measure.EffectiveAt),
                measure.Passage);
        }).ToArray();
        return new ObservationSnapshot(SourceKey, document, observations, archiveRead.RegisteredEligible,
            archiveRead.Ambiguous + archiveRead.Missing + archiveRead.Unsupported,
            new Dictionary<string, int> { ["recusal"] = 1 }, EditionOrder: archiveRead.EditionOrder);
    }
}

internal static class RecusalLegacyKeys
{
    public static async Task<IReadOnlyDictionary<(string ActNumber, DateOnly SignedOn), string>> ReadAsync(
        NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        // Old public IDs remain valid even if the source observation that introduced one was withdrawn.
        var rows = await connection.QueryAsync<LegacyKey>(new CommandDefinition("""
            SELECT detail.act_number AS ActNumber, detail.signed_on AS SignedOn,
                   min(observation.external_id) AS ExternalId
            FROM ingestion.recusal_observation AS detail
            JOIN ingestion.observation AS observation ON observation.id = detail.observation_id
            JOIN ingestion.batch AS batch ON batch.id = observation.batch_id AND batch.source IN ('recusals', 'recusals-stock')
            WHERE observation.external_id ~ '^recusals:JORFARTI[0-9]{12}$'
            GROUP BY detail.act_number, detail.signed_on
            HAVING count(DISTINCT observation.external_id) = 1
            """, cancellationToken: token));
        return rows.ToDictionary(row => (row.ActNumber, row.SignedOn), row => row.ExternalId);
    }

    public static ObservationWithdrawalKey[] WithdrawalAliases(string publicKey, params string[] aliases) =>
        aliases.Where(alias => alias != publicKey).Distinct(StringComparer.Ordinal)
            .Select(alias => new ObservationWithdrawalKey("observation", alias)).ToArray();

    private sealed record LegacyKey(string ActNumber, DateOnly SignedOn, string ExternalId);
}

internal static class PreventionDocuments
{
    public static ObservationDocument From(SourceDocument document, string version, DateTimeOffset? providerUpdatedAt = null) =>
        new(document.ExternalId, version, document.Producer, document.Title, document.Url, document.License,
            CollectedAt(document), OptionalDate(document.PublishedAt), document.Sha256, providerUpdatedAt);

    public static DateTimeOffset CollectedAt(SourceDocument document) =>
        DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);

    public static DateOnly Date(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateOnly? OptionalDate(string? value) => value is null ? null : Date(value);

    public static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
