using System.Globalization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalWikidataObservations(WikidataConnector connector, NpgsqlDataSource dataSource)
{
    public async Task<(IReadOnlyList<ObservationSnapshot> Snapshots, IReadOnlyList<InvalidDataException> Errors)> ReadAsync(
        CancellationToken token)
    {
        var eligible = new List<WikidataSelection>();
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            foreach (var selection in WikidataConnector.Selections)
            {
                if (await HasPublicBiographyAsync(connection, transaction: null, selection, token))
                    eligible.Add(selection);
            }
        }

        if (eligible.Count == 0)
            throw new InvalidOperationException("La collecte Wikidata attend une notice biographique officielle publiée.");

        var (snapshots, errors) = await connector.ReadAsync(eligible, token);
        return (snapshots.Select(Build).ToArray(), errors);
    }

    public static Task<bool> HasPublicBiographyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string qid, CancellationToken token) =>
        WikidataConnector.Selections.SingleOrDefault(selection => selection.Qid == qid) is { } selection
            ? HasPublicBiographyAsync(connection, transaction, selection, token)
            : Task.FromResult(false);

    private static Task<bool> HasPublicBiographyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        WikidataSelection selection, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition(
        """
        SELECT ingestion.wikidata_biography_is_public(@personKey, @BiographyUrl)
        """, new { personKey = $"biographies:person:{selection.BiographyId}", selection.BiographyUrl },
        transaction, cancellationToken: token));

    private static ObservationSnapshot Build(WikidataSnapshot snapshot)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var source = snapshot.Document;
        var collectedAt = DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture);
        var document = new ObservationDocument(source.Id, source.ExternalId, source.Producer, source.Title,
            source.Url, source.License, collectedAt, PublishedOn: null, source.Sha256);
        var collectionKey = $"{WikidataConnector.Source}:{snapshot.Qid}";
        ObservationWithdrawalKey[] withdrawalKeys =
        [
            new("document", snapshot.Qid), new("document", collectionKey), new("document", document.Url),
            new("observation", snapshot.Qid), new("observation", collectionKey)
        ];

        var observations = new List<Observation>(snapshot.Statements.Count);
        foreach (var statement in snapshot.Statements)
        {
            // External references are leads for review, so they live only in ClaimReferences.
            var evidence = new ObservationEvidence($"{WikidataConnector.Source}:{statement.Id}",
                $"{document.Url}#{statement.Id}", "assertion", DateOnly.FromDateTime(collectedAt.UtcDateTime), [],
                IsPublic: false, SourceRecordId: statement.Id, WithdrawalKeys: withdrawalKeys);
            observations.Add(new WikidataClaimObservation(evidence, snapshot.Qid, statement.Property, statement.ValueQid,
                statement.Rank, snapshot.BiographyId, snapshot.BiographyUrl, statement.StartsAt, statement.EndsAt,
                statement.Degrees, statement.References));
        }

        return new ObservationSnapshot(WikidataConnector.Source, document, observations, observations.Count, Rejected: 0,
            new Dictionary<string, int>(), PublicationScope: snapshot.Qid, ProviderRevision: snapshot.Revision);
    }
}
