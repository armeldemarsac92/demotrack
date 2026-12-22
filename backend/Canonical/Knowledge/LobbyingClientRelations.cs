using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// A declaration names a client. It cannot turn a registrant into its own
// client or decide between competing registrations.
internal sealed class LobbyingClientRelations(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task RefreshAsync(string[]? numbers = null)
    {
        if (numbers is { Length: 0 })
            return;

        if (numbers is not null && !await db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.lobbying_client_siren_claim WHERE siren = ANY(@numbers))
                OR EXISTS (SELECT FROM knowledge.lobbying_client_relation WHERE siren = ANY(@numbers))
            """, new { numbers })))
            return;

        var candidates = await db.QueryAsync<Claim, AttestationOrigin, AttestationOrigin, Claim>(Command("""
            WITH units AS MATERIALIZED (
                SELECT unit.siren, unit.entity_id, unit.observation_id, unit.document_sha256, unit.document_url
                FROM knowledge.legal_unit_selection selected
                JOIN read_model.legal_unit_record unit USING (siren, observation_id)
                WHERE @numbers::text[] IS NULL OR selected.siren = ANY(@numbers)
            )
            SELECT client.organization_id AS "Registrant", client.source AS "Source", client.external_id AS "Key",
                   client.observation_id AS "Observation", client.identifier AS "Siren", registrant.siren AS "OwnSiren",
                   unit.entity_id AS "Unit", unit.observation_id AS "Registration",
                   doc.sha256 AS "Hash", doc.url AS "Url", unit.document_sha256 AS "UnitHash", unit.document_url AS "UnitUrl",
                   claim.original_authority AS "Authority", claim.original_reference AS "Reference", true AS "IsOriginal",
                   issuer.original_authority AS "Authority", issuer.original_reference AS "Reference", issuer.is_original AS "IsOriginal"
            FROM units unit
            JOIN ingestion.organization_identifier_origin issuer ON issuer.observation_id = unit.observation_id
            CROSS JOIN LATERAL (
                SELECT organization_id, source, external_id, observation_id, identifier
                FROM read_model.lobbying_client_siren
                WHERE identifier = unit.siren OFFSET 0
            ) client
            JOIN ingestion.lobbying_client_siren_claim claim ON claim.observation_id = client.observation_id
            JOIN ingestion.document doc ON doc.id = claim.document_id
            LEFT JOIN ingestion.organization_siren_claim registrant ON registrant.observation_id = claim.registrant_observation_id
            """, new { numbers }), (claim, declaration, register) =>
            claim with { Independent = AttestationOrigin.Independent([declaration, register]) }, splitOn: "Authority,Authority");

        var relations = candidates.GroupBy(item => (item.Registrant, item.Siren))
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(item => item.Independent && item.Registrant != item.Unit && item.OwnSiren != item.Siren &&
                item.Hash != item.UnitHash && !string.IsNullOrWhiteSpace(item.Url) && !string.IsNullOrWhiteSpace(item.UnitUrl) &&
                item.Url != item.UnitUrl).ToArray();
        await SaveAsync(numbers, relations);
    }

    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    private Task SaveAsync(string[]? numbers, Claim[] relations) =>
        db.ExecuteAsync(Command("""
            INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type)
            SELECT source, 'lobbying_client', key, 'DECLARES_LOBBYING_CLIENT'
            FROM unnest(@sources::text[], @keys::text[]) AS claim(source, key)
            ON CONFLICT DO NOTHING;

            -- A corrected declaration keeps its edge key even when its client changes SIREN.
            DELETE FROM knowledge.lobbying_client_relation AS previous
            USING unnest(@sources::text[], @keys::text[], @observations::bigint[]) AS claim(source, key, observation)
            JOIN knowledge.graph_edge_key edge ON
                (edge.source, edge.fact_kind, edge.external_id, edge.relationship_type, edge.publication_scope)
                = (claim.source, 'lobbying_client', claim.key, 'DECLARES_LOBBYING_CLIENT', '')
            WHERE previous.edge_id = edge.edge_id AND previous.client_observation_id <> claim.observation;

            DELETE FROM knowledge.lobbying_client_relation
            WHERE (@numbers::text[] IS NULL OR siren = ANY(@numbers))
                AND NOT (client_observation_id = ANY(@observations));

            INSERT INTO knowledge.lobbying_client_relation AS stored
                (edge_id, registrant_id, legal_unit_id, siren, client_observation_id, legal_unit_observation_id)
            SELECT edge.edge_id, claim.registrant, claim.unit, claim.siren, claim.observation, claim.registration
            FROM unnest(@sources, @keys, @registrants, @units, @sirens, @observations, @registrations)
                AS claim(source, key, registrant, unit, siren, observation, registration)
            JOIN knowledge.graph_edge_key edge ON
                (edge.source, edge.fact_kind, edge.external_id, edge.relationship_type, edge.publication_scope)
                = (claim.source, 'lobbying_client', claim.key, 'DECLARES_LOBBYING_CLIENT', '')
            ON CONFLICT (registrant_id, siren) DO UPDATE SET
                edge_id = EXCLUDED.edge_id,
                legal_unit_id = EXCLUDED.legal_unit_id,
                client_observation_id = EXCLUDED.client_observation_id,
                legal_unit_observation_id = EXCLUDED.legal_unit_observation_id
            WHERE (stored.edge_id, stored.legal_unit_id, stored.client_observation_id, stored.legal_unit_observation_id)
                IS DISTINCT FROM
                (EXCLUDED.edge_id, EXCLUDED.legal_unit_id, EXCLUDED.client_observation_id, EXCLUDED.legal_unit_observation_id)
            """, new
        {
            numbers,
            sources = relations.Select(item => item.Source).ToArray(),
            keys = relations.Select(item => item.Key).ToArray(),
            registrants = relations.Select(item => item.Registrant).ToArray(),
            units = relations.Select(item => item.Unit).ToArray(),
            sirens = relations.Select(item => item.Siren).ToArray(),
            observations = relations.Select(item => item.Observation).ToArray(),
            registrations = relations.Select(item => item.Registration).ToArray()
        }));

    private sealed record Claim(Guid Registrant, string Source, string Key, long Observation, string Siren, string? OwnSiren,
        Guid Unit, long Registration, string Hash, string Url, string UnitHash, string UnitUrl)
    {
        public bool Independent { get; init; }
    }
}
