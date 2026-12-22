using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed record WithdrawalKey(string Source, string Scope, string Key);
internal sealed record WithdrawalImpact(Guid BatchId, string Scope, string Key, bool IsArchive);
internal sealed record BiographyWithdrawalImpact(Guid BatchId, string Key, long OrganizationObservationId);

internal sealed class WithdrawalRecheckRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal Task<IEnumerable<WithdrawalKey>> ChangesAsync() => db.QueryAsync<WithdrawalKey>(Command("""
        SELECT source AS Source, scope AS Scope, external_id AS Key FROM ingestion.withdrawal
        WHERE changed_in = pg_current_xact_id_if_assigned()
        """));

    internal Task DisableJitAsync() => db.ExecuteAsync(Command("SET LOCAL jit = off"));

    private static object Parameters(WithdrawalKey[] removals) => new
    {
        Sources = removals.Select(r => r.Source).ToArray(),
        Scopes = removals.Select(r => r.Scope).ToArray(),
        Keys = removals.Select(r => r.Key).ToArray()
    };

    private const string Removals = """
        WITH removed AS MATERIALIZED (
            SELECT source, scope, key FROM unnest(@Sources, @Scopes, @Keys) AS r(source, scope, key)
        )
        """;

    internal Task<IEnumerable<WithdrawalImpact>> AffectedBatchesAsync(WithdrawalKey[] removals) =>
        db.QueryAsync<WithdrawalImpact>(Command(Removals + """
        , current AS MATERIALIZED (
            SELECT live.id, r.source, r.scope, r.key, d.id AS document_id, d.external_id AS document_key,
                   b.publication_mode = 'overlapping' OR EXISTS (
                       SELECT FROM ingestion.position_snapshot s WHERE s.batch_id = live.id) AS is_archive
            FROM removed r JOIN knowledge.maintained_batch live USING (source)
            JOIN ingestion.batch b ON b.id = live.id
            JOIN ingestion.document d ON d.id = b.document_id
        ), documents AS MATERIALIZED (
            SELECT r.source, r.scope, r.key, d.id
            FROM removed r JOIN ingestion.withdrawn_document d
              ON (d.source, d.withdrawal_key) = (r.source, r.key)
            WHERE r.scope = 'document'
        ), aliases AS (
            SELECT r.source, r.scope, r.key, k.observation_id
            FROM removed r JOIN ingestion.observation_withdrawal_key k ON (k.scope, k.external_id) = (r.scope, r.key)
            UNION ALL
            SELECT d.source, d.scope, d.key, linked.observation_id
            FROM documents d JOIN ingestion.observation_document linked ON linked.document_id = d.id
        )
        SELECT c.id AS BatchId, c.scope AS Scope, c.key AS Key, false AS IsArchive
        FROM current c WHERE c.scope = 'observation'
        UNION
        SELECT c.id, 'document', c.document_key, false
        FROM current c JOIN documents d ON (d.source, d.scope, d.key, d.id) = (c.source, c.scope, c.key, c.document_id)
        UNION
        SELECT c.id, 'observation',
               CASE WHEN c.scope = 'document' AND c.is_archive THEN c.document_key ELSE proof.external_id END,
               c.scope = 'document' AND c.is_archive
        FROM aliases a JOIN ingestion.observation proof ON proof.id = a.observation_id
        JOIN current c ON (c.source, c.scope, c.key, c.id) = (a.source, a.scope, a.key, proof.batch_id)
        """, Parameters(removals)));

    internal Task<IEnumerable<string>> BiographyRegistrationKeysAsync(long[] observations) =>
        db.QueryAsync<string>(Command("""
        SELECT reference_id FROM knowledge.registration_input WHERE observation_id = ANY(@observations)
        UNION
        SELECT substr(reference, 7) FROM ingestion.organization_identifier_input org
        CROSS JOIN LATERAL unnest(org.registry_identifiers) reference
        WHERE org.observation_id = ANY(@observations) AND reference ~ '^siren:[0-9]{9}$'
        UNION
        SELECT prior.reference_id FROM knowledge.identity_candidate prior
        WHERE prior.method = ANY(@methods) AND prior.rule_version = 1 AND prior.state <> 'superseded'
          AND (prior.claim_observation_id = ANY(@observations) OR prior.decision_observation_id = ANY(@observations))
        """, new { observations, methods = RegisterIdentities.Methods }));

    internal Task<IEnumerable<BiographyWithdrawalImpact>> AffectedBiographiesAsync(WithdrawalKey[] removals) =>
        db.QueryAsync<BiographyWithdrawalImpact>(Command(Removals + """
        SELECT DISTINCT p.batch_id AS BatchId, p.organization_key AS Key, employer.observation_id AS OrganizationObservationId
        FROM ingestion.biography_organization_attestation attestation
        JOIN ingestion.position_observation p ON p.observation_id = attestation.role_observation_id
        JOIN read_model.projected_position published ON published.observation_id = p.observation_id
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
        JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (p.batch_id, p.organization_key)
        WHERE EXISTS (
            SELECT FROM ingestion.withdrawn_biography_attachment hidden
            JOIN removed r ON (hidden.source, hidden.scope, hidden.external_id) = (r.source, r.scope, r.key)
            WHERE hidden.role_observation_id = p.observation_id
        ) OR (b.source IN (SELECT source FROM removed) AND EXISTS (
            SELECT FROM unnest(ARRAY[p.observation_id, holder.observation_id, employer.observation_id]) endpoint(id)
            WHERE NOT EXISTS (SELECT FROM ingestion.public_observation live WHERE live.id = endpoint.id)
        ))
        """, Parameters(removals)));
}
