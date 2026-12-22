using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record RecordedLobbyingClient
{
    public required long ObservationId { get; init; }
    public required long RegistrantObservationId { get; init; }
    public required string OrganizationKey { get; init; }
    public required string IdentifierType { get; init; }
    public required string Identifier { get; init; }
    public required string Source { get; init; }
    public required string Scope { get; init; }
    public required string Mode { get; init; }
    public required string ExternalId { get; init; }
    public string? ClientRecordId { get; init; }
    public required string Locator { get; init; }
    public required string ClientAssertion { get; init; }
    public required string ClientVisibility { get; init; }
    public required string RegistrantKind { get; init; }
    public required string RegistrantExternalId { get; init; }
    public string? RegistrantRecordId { get; init; }
    public required string RegistrantLocator { get; init; }
    public string[]? RegistrantLocators { get; init; }
    public required string RegistrantAssertion { get; init; }
    public required string RegistrantVisibility { get; init; }
    public required long DocumentId { get; init; }
    public required long RegistrantDocumentId { get; init; }
    public required string DocumentSource { get; init; }
    public required string DocumentUrl { get; init; }
    public required string BatchUrl { get; init; }
}

internal static class LobbyingClientIdentifiers
{
    private sealed record Claim(RecordedLobbyingClient Record, AttestationOrigin Origin);

    // Both proofs must identify the exact declaration in the same receipt.
    private const string Read = """
        SELECT client.observation_id AS "ObservationId", registrant.observation_id AS "RegistrantObservationId",
               client.organization_key AS "OrganizationKey", client.identifier_type AS "IdentifierType",
               client.identifier AS "Identifier", batch.source AS "Source", batch.publication_scope AS "Scope",
               batch.publication_mode AS "Mode", proof.external_id AS "ExternalId", proof.source_record_id AS "ClientRecordId",
               proof.locator AS "Locator", proof.assertion_kind AS "ClientAssertion", proof.visibility AS "ClientVisibility",
               registrant.organization_kind AS "RegistrantKind", declaration.external_id AS "RegistrantExternalId",
               declaration.source_record_id AS "RegistrantRecordId", declaration.locator AS "RegistrantLocator",
               registrant.lobbying_locators AS "RegistrantLocators", declaration.assertion_kind AS "RegistrantAssertion",
               declaration.visibility AS "RegistrantVisibility", document.id AS "DocumentId",
               coalesce(registrant_piece.document_id, batch.document_id) AS "RegistrantDocumentId",
               document.source AS "DocumentSource", document.url AS "DocumentUrl", batch_document.url AS "BatchUrl"
        FROM ingestion.lobbying_client_observation client
        JOIN ingestion.observation proof ON (proof.id, proof.batch_id) = (client.observation_id, client.batch_id)
        JOIN ingestion.batch batch ON batch.id = client.batch_id
        JOIN ingestion.document batch_document ON batch_document.id = batch.document_id
        JOIN ingestion.organization_observation registrant ON (registrant.batch_id, registrant.source_entity_id) =
            (client.batch_id, client.organization_key)
        JOIN ingestion.observation declaration ON (declaration.id, declaration.batch_id) = (registrant.observation_id, batch.id)
        LEFT JOIN ingestion.observation_document client_piece ON client_piece.observation_id = proof.id
        LEFT JOIN ingestion.observation_document registrant_piece ON registrant_piece.observation_id = declaration.id
        JOIN ingestion.document document ON document.id = coalesce(client_piece.document_id, batch.document_id)
        WHERE client.identifier_type = 'SIREN'
        """;

    internal static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        ObservationSnapshot snapshot, CancellationToken token)
    {
        var origins = snapshot.Observations.OfType<LobbyingClientObservation>()
            .Where(item => item.IdentifierOrigin is not null)
            .ToDictionary(item => item.Evidence.ExternalId, item => item.IdentifierOrigin!);
        if (origins.Count == 0)
            return;

        var rows = await connection.QueryAsync<RecordedLobbyingClient>(new CommandDefinition(
            Read + " AND client.batch_id = @batchId", new { batchId }, transaction, cancellationToken: token));
        var claims = new List<Claim>();
        foreach (var row in rows)
            if (origins.GetValueOrDefault(row.ExternalId) is { } origin && IsEligible(row, origin))
                claims.Add(new(row, origin));

        await SaveClaimsAsync(connection, transaction, claims, token);
    }

    internal static async Task BackfillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var rows = await connection.QueryAsync<RecordedLobbyingClient>(new CommandDefinition(Read,
            transaction: transaction, commandTimeout: 120, cancellationToken: token));
        var claims = new List<Claim>();
        foreach (var row in rows)
            if (LobbyingPeopleObservations.RestoreClientOrigin(row) is { } origin && IsEligible(row, origin))
                claims.Add(new(row, origin));

        await SaveClaimsAsync(connection, transaction, claims, token);
        if (claims.Count == 0)
            return;

        var aliases = claims.SelectMany(claim => LobbyingPeopleObservations.ClientWithdrawalAliases(claim.Record)
            .Select(alias => (claim.Record.ObservationId, Alias: alias))).ToArray();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id)
            SELECT observation_id, 'observation', alias FROM unnest(@ids, @aliases) keys(observation_id, alias)
            ON CONFLICT DO NOTHING
            """, new
        {
            ids = aliases.Select(item => item.ObservationId).ToArray(),
            aliases = aliases.Select(item => item.Alias).ToArray()
        }, transaction, commandTimeout: 120, cancellationToken: token));
    }

    internal static bool IsEligible(RecordedLobbyingClient record, AttestationOrigin? origin) =>
        origin is { IsDirect: true } && record.IdentifierType == "SIREN" && BusinessNumbers.IsSiren(record.Identifier) &&
        record.Scope == "" && record.Mode == "snapshot" && record.RegistrantKind == "registered_interest_organization" &&
        record.ClientAssertion == "declaration" && record.RegistrantAssertion == "declaration" &&
        record.ClientVisibility == "public" && record.RegistrantVisibility == "public" &&
        record.DocumentSource == record.Source && record.DocumentId == record.RegistrantDocumentId;

    private static async Task SaveClaimsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<Claim> claims, CancellationToken token)
    {
        if (claims.Count == 0)
            return;

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.lobbying_client_siren_claim
                (observation_id, registrant_observation_id, document_id, siren, original_authority, original_reference)
            SELECT * FROM unnest(@ids, @registrants, @documents, @sirens, @authorities, @references)
            ON CONFLICT (observation_id) DO NOTHING
            """, new
        {
            ids = claims.Select(claim => claim.Record.ObservationId).ToArray(),
            registrants = claims.Select(claim => claim.Record.RegistrantObservationId).ToArray(),
            documents = claims.Select(claim => claim.Record.DocumentId).ToArray(),
            sirens = claims.Select(claim => claim.Record.Identifier).ToArray(),
            authorities = claims.Select(claim => claim.Origin.Authority).ToArray(),
            references = claims.Select(claim => claim.Origin.Reference).ToArray()
        }, transaction, commandTimeout: 120, cancellationToken: token));
    }
}
