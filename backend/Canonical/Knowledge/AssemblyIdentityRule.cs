using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class AssemblyIdentityRule
{
    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token, string? withdrawalScope = null, string? withdrawalKey = null)
    {
        if (source is not (AssembleeConnector.Source or AssembleeConnector.ArchiveSource))
            return;

        var method = IdentityResolution.ExactProviderId;
        const int version = 1;
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(
            withdrawalScope is null ? EditionClaimants : WithdrawalClaimants,
            new { source, method, version, withdrawalScope, withdrawalKey },
            transaction, cancellationToken: token))).ToArray();
        if (affected.Length == 0)
            return;

        var candidates = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
            new { affected }, transaction, cancellationToken: token));
        await IdentityResolution.RefreshAsync(connection, transaction, method, version, affected, candidates.AsList(), token);
        await connection.ExecuteAsync(new CommandDefinition(ProjectLinks, new { affected, method, version },
            transaction, cancellationToken: token));
    }

    private const string EditionClaimants = """
        SELECT canonical.id
        FROM read_model.projected_identity AS changed
        JOIN knowledge.identity AS canonical ON canonical.source = 'assemblee' AND canonical.kind = 'person'
            AND canonical.source_entity_id = changed.source_entity_id
        WHERE changed.source = @source AND changed.kind = 'person'
          AND changed.source_entity_id ~ '^assemblee:person:PA[0-9]+$'
        UNION
        SELECT candidate.claimant_id
        FROM knowledge.identity_candidate AS candidate
        WHERE (candidate.method, candidate.rule_version) = (@method, @version)
          AND candidate.state <> 'superseded'
        """;

    private const string WithdrawalClaimants = """
        WITH successor_keys AS MATERIALIZED (
            SELECT alias.scope, alias.external_id
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
            JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id
            WHERE @withdrawalScope = 'observation' AND batch.source = @source
              AND observation.external_id = @withdrawalKey AND alias.carry_forward
        ), withdrawal_keys AS (
            SELECT @withdrawalScope AS scope, @withdrawalKey AS external_id
            UNION SELECT scope, external_id FROM successor_keys
        )
        SELECT DISTINCT candidate.claimant_id
        FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.observation AS proof ON proof.id = CASE WHEN @source = 'assemblee'
            THEN candidate.claim_observation_id ELSE candidate.decision_observation_id END
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id AND batch.source = @source
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE (candidate.method, candidate.rule_version) = (@method, @version)
          AND candidate.state <> 'superseded'
          AND (
              EXISTS (
                  SELECT FROM withdrawal_keys AS key
                  WHERE (key.scope = 'observation' AND key.external_id IN (proof.external_id, proof.source_record_id))
                     OR (key.scope = 'document' AND key.external_id = ANY(ingestion.document_withdrawal_keys(
                         document.source, document.external_id, document.version, document.sha256)))
                     OR EXISTS (
                         SELECT FROM ingestion.observation_withdrawal_key AS alias
                         WHERE alias.observation_id = proof.id
                           AND (alias.scope, alias.external_id) = (key.scope, key.external_id)
                     )
              )
              OR EXISTS (
                  SELECT FROM ingestion.observation_exclusion_group AS guarded
                  JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
                      AND withdrawn.group_key = guarded.group_key
                  JOIN ingestion.observation_exclusion_group AS requested ON requested.group_key = guarded.group_key
                  JOIN ingestion.observation AS target ON target.id = requested.observation_id
                      AND target.batch_id = proof.batch_id
                  WHERE @withdrawalScope = 'observation' AND target.external_id = @withdrawalKey
                    AND guarded.observation_id = proof.id
                    AND NOT (coalesce(guarded.member_key, proof.external_id) = ANY(withdrawn.retained_keys))
              )
          )
        """;

    private const string ReadCandidates = """
        SELECT current_actor.entity_id AS ClaimantId, archive_actor.entity_id AS SubjectId,
               current_proof.id AS ClaimObservationId, archive_proof.id AS DecisionObservationId,
               current_actor.source_entity_id AS ReferenceId, NULL::bigint AS ContradictionObservationId
        FROM read_model.projected_identity AS current_actor
        JOIN knowledge.identity AS archive_identity ON archive_identity.source = 'assemblee-archives'
            AND archive_identity.kind = 'person' AND archive_identity.source_entity_id = current_actor.source_entity_id
        JOIN read_model.projected_identity AS archive_actor ON archive_actor.entity_id = archive_identity.id
            AND archive_actor.source = 'assemblee-archives' AND archive_actor.kind = 'person'
            AND archive_actor.source_entity_id = current_actor.source_entity_id
        JOIN ingestion.person_observation AS current_person ON current_person.observation_id = current_actor.observation_id
            AND current_person.source_entity_id = current_actor.source_entity_id
        JOIN ingestion.person_observation AS archive_person ON archive_person.observation_id = archive_actor.observation_id
            AND archive_person.source_entity_id = archive_actor.source_entity_id
        CROSS JOIN LATERAL (
            SELECT id, source_record_id FROM ingestion.public_observation
            WHERE id = current_person.observation_id AND assertion_kind = 'official_record' LIMIT 1
        ) AS current_proof
        CROSS JOIN LATERAL (
            SELECT id FROM ingestion.public_observation
            WHERE id = archive_person.observation_id AND assertion_kind = 'official_record'
              AND source_record_id = current_proof.source_record_id LIMIT 1
        ) AS archive_proof
        WHERE current_actor.entity_id = ANY(@affected)
          AND current_actor.source = 'assemblee' AND current_actor.kind = 'person'
          AND current_actor.source_entity_id ~ '^assemblee:person:PA[0-9]+$'
          AND current_actor.source_entity_id = 'assemblee:person:' || current_proof.source_record_id
        """;

    private const string ProjectLinks = """
        DELETE FROM knowledge.assemblee_identity_link AS link
        WHERE link.canonical_id = ANY(@affected) AND NOT EXISTS (
            SELECT FROM knowledge.identity_candidate AS candidate
            WHERE (candidate.method, candidate.rule_version) = (@method, @version)
              AND candidate.state = 'confirmed'
              AND (candidate.claimant_id, candidate.subject_id, candidate.reference_id) =
                  (link.canonical_id, link.alias_id, link.source_entity_id)
        );

        INSERT INTO knowledge.assemblee_identity_link AS link (
            source_entity_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id)
        SELECT candidate.reference_id, candidate.claimant_id, candidate.subject_id,
               candidate.claim_observation_id, candidate.decision_observation_id
        FROM knowledge.identity_candidate AS candidate
        WHERE (candidate.method, candidate.rule_version) = (@method, @version)
          AND candidate.claimant_id = ANY(@affected) AND candidate.state = 'confirmed'
        ON CONFLICT (source_entity_id) DO UPDATE
        SET canonical_observation_id = EXCLUDED.canonical_observation_id,
            alias_observation_id = EXCLUDED.alias_observation_id
        WHERE (link.canonical_observation_id, link.alias_observation_id)
            IS DISTINCT FROM (EXCLUDED.canonical_observation_id, EXCLUDED.alias_observation_id);
        """;
}
