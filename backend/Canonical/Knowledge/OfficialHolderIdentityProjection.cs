using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class OfficialHolderIdentityProjection
{
    private const string Method = "official_holder_attestation";
    private const int Version = 1;

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string? source,
        CancellationToken token)
    {
        if (source is not (null or JorfConnector.Source or JorfAttributionObservations.Source))
            return;

        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        if (await PublicationIsPendingAsync(connection, transaction, token))
            return;

        await connection.ExecuteAsync(new CommandDefinition(StageProofGroups, transaction: transaction, cancellationToken: token));
        var candidates = (await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition("""
            SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
                   decision_observation_id AS DecisionObservationId, min(reference_id) AS ReferenceId,
                   NULL::bigint AS ContradictionObservationId,
                   knowledge.identity_proof_fingerprint(jsonb_agg(knowledge.official_holder_proof_item(
                       group_key, witness_observation_id, claim_observation_id, decision_observation_id,
                       canonical_appointment_id, alias_appointment_id,
                       canonical_role, alias_role, citation_locator) ORDER BY group_key COLLATE "C")) AS ProofFingerprint
            FROM official_holder_proof_groups
            GROUP BY claimant_id, subject_id, claim_observation_id, decision_observation_id
            """, transaction: transaction, cancellationToken: token))).AsList();
        var claimants = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT claimant_id FROM official_holder_proof_groups
            UNION
            SELECT claimant_id FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
            """, new { Method, Version }, transaction, cancellationToken: token));

        // The resolver lock serializes projections, while acceptance can still advance during the evidence reads.
        if (await PublicationIsPendingAsync(connection, transaction, token))
            return;

        if (await IdentityResolution.RefreshAsync(connection, transaction, Method, Version,
                claimants.ToArray(), candidates, token))
        {
            await connection.ExecuteAsync(new CommandDefinition(ArchiveProofGroups, new { Method, Version }, transaction,
                cancellationToken: token));
        }
    }

    private static Task<bool> PublicationIsPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token) => connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (
            SELECT FROM ingestion.source AS source
            LEFT JOIN knowledge.source_projection AS projected ON projected.source = source.key
            JOIN ingestion.batch AS accepted ON (accepted.source, accepted.publication_scope) = (source.key, '')
              AND accepted.revision > coalesce(projected.revision, 0) AND accepted.revision <= source.revision
            WHERE source.key IN ('jorf', 'jorf-attributions')
            UNION ALL
            SELECT FROM ingestion.source_scope AS accepted
            LEFT JOIN knowledge.scope_projection AS projected USING (source, scope)
            WHERE accepted.source = 'jorf' AND accepted.revision > coalesce(projected.revision, 0)
        )
        """, transaction: transaction, cancellationToken: token));

    private const string StageProofGroups = """
        CREATE TEMP TABLE official_holder_proof_groups ON COMMIT DROP AS
        SELECT DISTINCT ON (found.claim_observation_id, found.decision_observation_id, found.group_key) found.*
        FROM ingestion.source AS accepted
        JOIN knowledge.source_projection AS published
             ON (published.source, published.revision) = (accepted.key, accepted.revision)
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
        JOIN ingestion.official_holder_attestation AS holder ON holder.batch_id = batch.id
        CROSS JOIN LATERAL knowledge.official_holder_attestation_match(holder.observation_id) AS found
        WHERE accepted.key = 'jorf-attributions'
        ORDER BY found.claim_observation_id, found.decision_observation_id, found.group_key, found.witness_observation_id;
        """;

    private const string ArchiveProofGroups = """
        INSERT INTO knowledge.official_holder_decision_evidence (
            transition_id, group_key, witness_observation_id, canonical_observation_id, alias_observation_id,
            canonical_appointment_id, alias_appointment_id, canonical_role, alias_role, citation_locator
        )
        SELECT latest.id, proof.group_key, proof.witness_observation_id, proof.claim_observation_id,
               proof.decision_observation_id, proof.canonical_appointment_id, proof.alias_appointment_id,
               proof.canonical_role, proof.alias_role, proof.citation_locator
        FROM official_holder_proof_groups AS proof
        CROSS JOIN LATERAL (
            SELECT event.id, event.current_state
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.method, event.rule_version, event.claim_observation_id, event.decision_observation_id) =
                  (@Method, @Version, proof.claim_observation_id, proof.decision_observation_id)
            ORDER BY event.id DESC LIMIT 1
        ) AS latest
        WHERE latest.current_state IN ('confirmed', 'ambiguous')
        ON CONFLICT (transition_id, group_key) DO NOTHING;
        """;
}

