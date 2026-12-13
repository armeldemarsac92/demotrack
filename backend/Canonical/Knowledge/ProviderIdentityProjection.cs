using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class ProviderIdentityProjection
{
    public static Task<Guid[]> RefreshHatvpParliamentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token, bool rebuild = false) =>
        RefreshHatvpParliamentAsync(connection, transaction, source, rebuild, null, null, publishChecks: false, token);

    public static Task<Guid[]> RefreshHatvpParliamentWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string scope, string key, CancellationToken token) =>
        source == CanonicalHatvpParliamentIdentity.Source
            ? RefreshHatvpParliamentAsync(connection, transaction, source, false, scope, key, publishChecks: false, token)
            : RefreshHatvpParliamentAsync(connection, transaction, source, token);

    public static Task<Guid[]> PublishHatvpParliamentChecksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token, bool rebuild) =>
        RefreshHatvpParliamentAsync(connection, transaction, CanonicalHatvpParliamentIdentity.Source,
            rebuild, null, null, publishChecks: true, token);

    private static async Task<Guid[]> RefreshHatvpParliamentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, bool rebuild, string? scope, string? key, bool publishChecks, CancellationToken token)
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
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction,
            cancellationToken: token));
        if (rebuild && await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM knowledge.hatvp_parliament_recheck)
            """, transaction: transaction, cancellationToken: token)))
            return [];

        var scopeQuery = publishChecks ? ReadPendingChecks : key is not null ? ReadWithdrawalScope : null;
        ProofScope? proofScope = null;
        if (scopeQuery is not null)
        {
            proofScope = await connection.QuerySingleAsync<ProofScope>(new CommandDefinition(scopeQuery,
                new { scope, key, method, version, rebuild }, transaction, cancellationToken: token));
            if (!proofScope.WholeCatalogue && proofScope.Subjects.Length == 0)
                return [];
        }

        var parameters = new
        {
            Method = method, Version = version, rebuild, chamberScoped, chamberSources,
            scoped = chamberScoped || proofScope is { WholeCatalogue: false },
            proofSubjects = proofScope is { WholeCatalogue: false } ? proofScope.Subjects : [],
            actorPrefix = source == SenatConnector.Source ? "senat:person:" : "assemblee:person:PA"
        };
        await connection.ExecuteAsync(new CommandDefinition(Prepare, parameters,
            transaction, cancellationToken: token));
        var affected = await connection.QuerySingleAsync<ResolutionScope>(new CommandDefinition(ReadScope, parameters,
            transaction, cancellationToken: token));
        // A renewal or the withdrawal of a competing reference can restore the same archived proof.
        var dependentSubjects = proofScope?.Subjects ?? [];
        if (affected.Subjects.Length == 0)
            return dependentSubjects;

        var subjects = affected.Subjects;
        var candidates = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
            new { subjects }, transaction, cancellationToken: token));
        var collectionOrigin = publishChecks ? proofScope?.CollectionOrigin : null;
        if (collectionOrigin is not null)
            await SetProofCollectionOriginAsync(connection, transaction, collectionOrigin, token);

        await IdentityResolution.RefreshAsync(connection, transaction, method, version, affected.Claimants, candidates.AsList(),
            token, affectedSubjects: subjects);

        if (collectionOrigin is not null)
            await SetProofCollectionOriginAsync(connection, transaction, "", token);

        await connection.ExecuteAsync(new CommandDefinition(RecordProofs, new { subjects, method, version },
            transaction, cancellationToken: token));

        return dependentSubjects.Length == 0 ? subjects : subjects.Union(dependentSubjects).ToArray();
    }

    // Npgsql exposes array columns as System.Array when Dapper matches constructor parameters.
    private sealed class ResolutionScope
    {
        public Guid[] Subjects { get; set; } = [];
        public Guid[] Claimants { get; set; } = [];
    }

    private sealed class ProofScope
    {
        public bool WholeCatalogue { get; set; }
        public Guid[] Subjects { get; set; } = [];
        public string? CollectionOrigin { get; set; }
    }

    private static Task SetProofCollectionOriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string origin, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition(
        "SELECT set_config('demotrack.proof_collection_origin', @origin, true)", new { origin },
        transaction, cancellationToken: token));

    private const string ReadWithdrawalScope = """
        WITH touched_references AS (
            SELECT reference.id FROM ingestion.hatvp_parliament_reference AS reference
            WHERE @scope = 'observation' AND @key IN (reference.id, reference.actor_key, 'canonical:person:' || reference.actor_key)
            UNION
            SELECT xml.reference_id FROM ingestion.hatvp_parliament_xml_proof AS xml
            JOIN ingestion.hatvp_parliament_reference AS reference ON reference.id = xml.reference_id
            JOIN ingestion.document AS document ON document.id = xml.document_id
            WHERE @scope = 'document' AND @key = ANY(ingestion.hatvp_parliament_xml_withdrawal_keys(
                document.external_id, reference.xml_filename, document.sha256, xml.declaration_id, xml.declaration_version))
        )
        SELECT EXISTS (
            SELECT FROM ingestion.hatvp_parliament_index AS catalogue
            JOIN ingestion.document AS document ON document.id = catalogue.document_id
            WHERE @scope = 'document' AND document.external_id = @key
        ) AS WholeCatalogue, ARRAY(
            SELECT * FROM knowledge.hatvp_parliament_reference_subjects(ARRAY(SELECT id FROM touched_references))
        ) AS Subjects;
        """;

    private const string ReadPendingChecks = """
        WITH pending AS (
            DELETE FROM knowledge.hatvp_parliament_recheck WHERE NOT @rebuild
            RETURNING reference_id, collection_origin
        ), expired AS MATERIALIZED (
            SELECT proof.reference_id FROM knowledge.hatvp_parliament_active_decision_evidence AS proof
            JOIN ingestion.hatvp_parliament_reference AS reference ON reference.id = proof.reference_id
            WHERE reference.valid_until <= statement_timestamp()
        ), catalogue AS (
            SELECT @rebuild OR EXISTS (SELECT FROM pending WHERE reference_id IS NULL) AS whole
        )
        SELECT whole AS WholeCatalogue,
               CASE WHEN whole THEN ARRAY(
                   SELECT DISTINCT subject_id FROM knowledge.identity_candidate
                   WHERE (method, rule_version) = (@method, @version) AND state <> 'superseded'
               ) ELSE ARRAY(
                   SELECT * FROM knowledge.hatvp_parliament_reference_subjects(ARRAY(
                       SELECT reference_id FROM pending WHERE reference_id IS NOT NULL
                       UNION SELECT reference_id FROM expired
                   ))
               ) END AS Subjects,
               CASE WHEN NOT @rebuild AND NOT EXISTS (SELECT FROM expired) THEN (
                   SELECT min(collection_origin) FROM pending
                   HAVING count(collection_origin) = count(*) AND count(DISTINCT collection_origin) = 1
               ) END AS CollectionOrigin
        FROM catalogue;
        """;

    private const string Prepare = """

        CREATE TEMP TABLE hatvp_identity_subjects ON COMMIT DROP AS
        WITH RECURSIVE chamber_subjects(alias_id) AS (
            SELECT proof.alias_id FROM read_model.hatvp_parliament_identity_candidate AS proof
            WHERE @chamberScoped AND starts_with(proof.actor_key, @actorPrefix)
            UNION
            SELECT decision.subject_id FROM knowledge.identity_candidate AS decision
            JOIN knowledge.identity AS canonical ON canonical.id = decision.claimant_id
            WHERE @chamberScoped AND canonical.source = ANY(@chamberSources)
              AND (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state <> 'superseded'
        ), subject_scope(alias_id) AS (
            (
                SELECT alias_id FROM chamber_subjects
                UNION SELECT unnest(@proofSubjects::uuid[])
            )
            UNION
            -- A corrected XML can move a reference to another declarant before the collector publishes links.
            SELECT moved.alias_id FROM subject_scope AS current
            CROSS JOIN LATERAL (
                SELECT previous.alias_id
                FROM read_model.hatvp_parliament_identity_candidate AS proof
                JOIN knowledge.hatvp_parliament_active_reference_subjects AS previous USING (reference_id)
                WHERE proof.alias_id = current.alias_id AND previous.alias_id <> current.alias_id
                UNION
                SELECT proof.alias_id
                FROM knowledge.hatvp_parliament_active_reference_subjects AS previous
                JOIN read_model.hatvp_parliament_identity_candidate AS proof USING (reference_id)
                WHERE previous.alias_id = current.alias_id AND proof.alias_id <> current.alias_id
            ) AS moved
        )
        SELECT alias_id FROM subject_scope;

        -- Every live parliamentary anchor can compete for a declarant in scope.
        CREATE TEMP TABLE hatvp_identity_evidence ON COMMIT DROP AS
        SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
               declaration_observation_id, xml_document_id, index_document_id
        FROM read_model.hatvp_parliament_identity_candidate
        WHERE NOT @scoped OR alias_id IN (SELECT alias_id FROM hatvp_identity_subjects);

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
        ), recorded AS (
            SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
                   declaration_observation_id, xml_document_id
            FROM knowledge.hatvp_parliament_active_decision_evidence
            WHERE state = 'confirmed' AND (NOT @scoped OR alias_id IN (SELECT alias_id FROM hatvp_identity_subjects))
        ), active_candidates AS (
            SELECT claimant_id, subject_id, claim_observation_id, decision_observation_id, state, competition_scope
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
              AND (NOT @scoped OR subject_id IN (SELECT alias_id FROM hatvp_identity_subjects))
        ), evaluated_candidates AS (
            SELECT canonical_id AS claimant_id, alias_id AS subject_id,
                   canonical_observation_id AS claim_observation_id, alias_observation_id AS decision_observation_id,
                   proof_fingerprint, NULL::text AS competition_scope, @rebuild AS force_recheck
            FROM hatvp_identity_candidates
        ), expected AS (
            SELECT staged.* FROM staged
            JOIN active_candidates AS decision
                ON (decision.claim_observation_id, decision.decision_observation_id) =
                   (staged.canonical_observation_id, staged.alias_observation_id)
            WHERE decision.state = 'confirmed'
        ), changed_archived_evidence AS (
            (SELECT * FROM expected EXCEPT SELECT * FROM recorded)
            UNION
            (SELECT * FROM recorded EXCEPT SELECT * FROM expected)
        )
        """ + IdentityResolution.DocumentaryCandidateChanges + """
        , affected AS (
            SELECT alias_id FROM changed_archived_evidence
            UNION
            SELECT subject_id FROM changed_documentary_candidates
        )
        SELECT ARRAY(SELECT alias_id FROM affected) AS Subjects,
               ARRAY(
                   SELECT canonical_id FROM staged JOIN affected USING (alias_id)
                   UNION
                   SELECT canonical_id FROM recorded JOIN affected USING (alias_id)
                   UNION
                   SELECT decision.claimant_id FROM active_candidates AS decision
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
        CROSS JOIN LATERAL knowledge.identity_proof_transition(@Method, @Version,
            proof.canonical_observation_id, proof.alias_observation_id, candidate.proof_fingerprint) AS transition
        WHERE proof.alias_id = ANY(@subjects)
        ON CONFLICT DO NOTHING;
        """;
}
