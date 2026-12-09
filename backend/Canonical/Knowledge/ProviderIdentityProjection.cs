using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class ProviderIdentityProjection
{
    public static async Task<Guid[]> RefreshHatvpParliamentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token, bool rebuild = false)
    {
        if (source is not (AssembleeConnector.Source or AssembleeConnector.ArchiveSource or SenatConnector.Source
            or HatvpConnector.Source or CanonicalHatvpParliamentIdentity.Source))
            return [];

        const string method = IdentityResolution.HatvpParliamentDeclaration;
        const int version = 1;
        string[] chamberSources = rebuild ? [] : source switch
        {
            AssembleeConnector.Source or AssembleeConnector.ArchiveSource => [AssembleeConnector.Source, AssembleeConnector.ArchiveSource],
            SenatConnector.Source => [SenatConnector.Source],
            _ => []
        };
        var chamberScoped = chamberSources.Length > 0;
        var parameters = new
        {
            method, version, rebuild, chamberScoped, chamberSources,
            actorPrefix = source == SenatConnector.Source ? "senat:person:" : "assemblee:person:PA"
        };
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + Prepare, parameters,
            transaction, cancellationToken: token));
        var affected = await connection.QuerySingleAsync<ResolutionScope>(new CommandDefinition(ReadScope, parameters,
            transaction, cancellationToken: token));
        if (affected.Subjects.Length == 0)
            return [];

        var subjects = affected.Subjects;
        var candidates = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
            new { subjects }, transaction, cancellationToken: token));
        await IdentityResolution.RefreshAsync(connection, transaction, method, version, affected.Claimants, candidates.AsList(),
            token, affectedSubjects: subjects);

        await connection.ExecuteAsync(new CommandDefinition(RecordProofs + ProjectProofs, new { subjects, method, version },
            transaction, cancellationToken: token));

        return subjects;
    }

    // Npgsql exposes array columns as System.Array when Dapper matches constructor parameters.
    private sealed class ResolutionScope
    {
        public Guid[] Subjects { get; set; } = [];
        public Guid[] Claimants { get; set; } = [];
    }

    private const string Prepare = """

        CREATE TEMP TABLE hatvp_identity_subjects ON COMMIT DROP AS
        WITH RECURSIVE chamber_subjects(alias_id) AS (
            SELECT proof.alias_id FROM read_model.hatvp_parliament_identity_candidate AS proof
            WHERE @chamberScoped AND starts_with(proof.actor_key, @actorPrefix)
            UNION
            SELECT decision.subject_id FROM knowledge.identity_candidate AS decision
            JOIN knowledge.identity AS canonical ON canonical.id = decision.claimant_id
            WHERE @chamberScoped AND canonical.source = ANY(@chamberSources)
              AND (decision.method, decision.rule_version) = (@method, @version) AND decision.state <> 'superseded'
            UNION
            SELECT published.alias_id FROM knowledge.hatvp_parliament_identity_link AS published
            JOIN knowledge.identity AS canonical ON canonical.id = published.canonical_id
            WHERE @chamberScoped AND canonical.source = ANY(@chamberSources)
        ), subject_scope(alias_id) AS (
            SELECT alias_id FROM chamber_subjects
            UNION
            -- A corrected XML can move a reference to another declarant before the collector publishes links.
            SELECT moved.alias_id FROM subject_scope AS current
            CROSS JOIN LATERAL (
                SELECT published.alias_id
                FROM read_model.hatvp_parliament_identity_candidate AS proof
                JOIN knowledge.hatvp_parliament_identity_link AS published USING (reference_id)
                WHERE proof.alias_id = current.alias_id AND published.alias_id <> current.alias_id
                UNION
                SELECT proof.alias_id
                FROM knowledge.hatvp_parliament_identity_link AS published
                JOIN read_model.hatvp_parliament_identity_candidate AS proof USING (reference_id)
                WHERE published.alias_id = current.alias_id AND proof.alias_id <> current.alias_id
            ) AS moved
        )
        SELECT alias_id FROM subject_scope;

        -- Every live parliamentary anchor can compete for a declarant in the chamber scope.
        CREATE TEMP TABLE hatvp_identity_evidence ON COMMIT DROP AS
        SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
               declaration_observation_id, xml_document_id, index_document_id
        FROM read_model.hatvp_parliament_identity_candidate
        WHERE NOT @chamberScoped OR alias_id IN (SELECT alias_id FROM hatvp_identity_subjects);

        CREATE TEMP TABLE hatvp_identity_candidates ON COMMIT DROP AS
        SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id, min(reference_id) AS reference_id,
               knowledge.identity_proof_fingerprint(jsonb_agg(DISTINCT proof.item ORDER BY proof.item)) AS proof_fingerprint
        FROM hatvp_identity_evidence
        CROSS JOIN LATERAL (
            SELECT knowledge.hatvp_parliament_identity_proof_item(
                reference_id, declaration_observation_id, xml_document_id, index_document_id) AS item
        ) AS proof
        GROUP BY canonical_id, alias_id, canonical_observation_id, alias_observation_id;
        """;

    private const string ReadScope = """

        -- A changed document can move an existing reference, withdraw the only
        -- proof for a pair, or unblock another claimant for the same declarant.
        WITH staged AS (
            SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
                   declaration_observation_id, xml_document_id
            FROM hatvp_identity_evidence
        ), published AS (
            SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
                   declaration_observation_id, xml_document_id
            FROM knowledge.hatvp_parliament_identity_link
            WHERE NOT @chamberScoped OR alias_id IN (SELECT alias_id FROM hatvp_identity_subjects)
        ), active_decisions AS (
            SELECT claimant_id, subject_id, claim_observation_id, decision_observation_id
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@method, @version) AND state <> 'superseded'
              AND (NOT @chamberScoped OR subject_id IN (SELECT alias_id FROM hatvp_identity_subjects))
        ), changed AS (
            (SELECT * FROM staged EXCEPT SELECT * FROM published)
            UNION
            (SELECT * FROM published EXCEPT SELECT * FROM staged)
        ), affected AS (
            SELECT alias_id FROM changed
            UNION
            SELECT alias_id FROM hatvp_identity_candidates AS proof
            WHERE @rebuild OR knowledge.identity_proof_needs_revision(
                @method, @version, proof.canonical_observation_id, proof.alias_observation_id, proof.proof_fingerprint)
            UNION
            SELECT decision.subject_id FROM active_decisions AS decision
            WHERE @rebuild OR NOT EXISTS (
                SELECT FROM staged AS proof
                WHERE (proof.canonical_observation_id, proof.alias_observation_id) =
                      (decision.claim_observation_id, decision.decision_observation_id)
            )
        )
        SELECT ARRAY(SELECT alias_id FROM affected) AS Subjects,
               ARRAY(
                   SELECT canonical_id FROM staged JOIN affected USING (alias_id)
                   UNION
                   SELECT canonical_id FROM published JOIN affected USING (alias_id)
                   UNION
                   SELECT decision.claimant_id FROM active_decisions AS decision
                   JOIN affected ON affected.alias_id = decision.subject_id
               ) AS Claimants;
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, reference_id AS ReferenceId,
               NULL::bigint AS ContradictionObservationId, proof_fingerprint AS ProofFingerprint
        FROM hatvp_identity_candidates
        WHERE alias_id = ANY(@subjects);
        """;

    private const string RecordProofs = """
        INSERT INTO knowledge.hatvp_parliament_decision_evidence (
            canonical_observation_id, alias_observation_id, reference_id, declaration_observation_id, xml_document_id,
            index_document_id, transition_id
        )
        SELECT proof.canonical_observation_id, proof.alias_observation_id, proof.reference_id,
               proof.declaration_observation_id, proof.xml_document_id, proof.index_document_id, transition.id
        FROM hatvp_identity_evidence AS proof
        JOIN hatvp_identity_candidates AS candidate USING (canonical_observation_id, alias_observation_id)
        CROSS JOIN LATERAL (
            SELECT event.id, event.current_state, event.proof_fingerprint FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.rule_version, event.method) =
                  (proof.canonical_observation_id, proof.alias_observation_id, @version, @method)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition
        WHERE proof.alias_id = ANY(@subjects)
          AND transition.current_state IN ('confirmed', 'ambiguous')
          AND transition.proof_fingerprint = candidate.proof_fingerprint
        ON CONFLICT DO NOTHING;
        """;

    private const string ProjectProofs = """
        CREATE TEMP TABLE hatvp_confirmed_evidence ON COMMIT DROP AS
        SELECT proof.* FROM hatvp_identity_evidence AS proof
        JOIN knowledge.identity_candidate AS decision
            ON (decision.claimant_id, decision.subject_id, decision.claim_observation_id, decision.decision_observation_id) =
               (proof.canonical_id, proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id)
        WHERE proof.alias_id = ANY(@subjects) AND decision.state = 'confirmed'
          AND (decision.method, decision.rule_version) = (@method, @version);

        DELETE FROM knowledge.hatvp_parliament_identity_link AS published
        WHERE published.alias_id = ANY(@subjects) AND NOT EXISTS (
            SELECT FROM hatvp_confirmed_evidence AS proof WHERE proof.reference_id = published.reference_id
        );

        INSERT INTO knowledge.hatvp_parliament_identity_link AS published (
            reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
            declaration_observation_id, xml_document_id)
        SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
               declaration_observation_id, xml_document_id
        FROM hatvp_confirmed_evidence
        ON CONFLICT (reference_id) DO UPDATE SET
            canonical_id = EXCLUDED.canonical_id, alias_id = EXCLUDED.alias_id,
            canonical_observation_id = EXCLUDED.canonical_observation_id, alias_observation_id = EXCLUDED.alias_observation_id,
            declaration_observation_id = EXCLUDED.declaration_observation_id, xml_document_id = EXCLUDED.xml_document_id
        WHERE published.alias_id = ANY(@subjects)
          AND (published.canonical_id, published.alias_id, published.canonical_observation_id, published.alias_observation_id,
               published.declaration_observation_id, published.xml_document_id) IS DISTINCT FROM
              (EXCLUDED.canonical_id, EXCLUDED.alias_id, EXCLUDED.canonical_observation_id, EXCLUDED.alias_observation_id,
               EXCLUDED.declaration_observation_id, EXCLUDED.xml_document_id);
        """;
}
