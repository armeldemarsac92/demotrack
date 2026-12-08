using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class ProviderIdentityProjection
{
    public static async Task<bool> RefreshHatvpParliamentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token)
    {
        if (source is not (AssembleeConnector.Source or AssembleeConnector.ArchiveSource or SenatConnector.Source
            or HatvpConnector.Source or CanonicalHatvpParliamentIdentity.Source))
            return false;

        const string method = IdentityResolution.HatvpParliamentDeclaration;
        const int version = 1;
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + Prepare, transaction: transaction,
            cancellationToken: token));
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadClaimants,
            new { method, version }, transaction, cancellationToken: token))).ToArray();
        if (affected.Length == 0)
            return false;

        var candidates = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
            new { affected }, transaction, cancellationToken: token));
        await IdentityResolution.RefreshAsync(connection, transaction, method, version, affected, candidates.AsList(), token);

        await connection.ExecuteAsync(new CommandDefinition(RecordProofs + ProjectProofs, new { affected, method, version },
            transaction, cancellationToken: token));

        return true;
    }

    private const string Prepare = """

        CREATE TEMP TABLE hatvp_identity_evidence ON COMMIT DROP AS
        SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
               declaration_observation_id, xml_document_id
        FROM read_model.hatvp_parliament_identity_candidate;
        """;

    private const string ReadClaimants = """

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
        ), changed AS (
            (SELECT * FROM staged EXCEPT SELECT * FROM published)
            UNION
            (SELECT * FROM published EXCEPT SELECT * FROM staged)
        ), decision_scope AS (
            SELECT canonical_id, alias_id FROM changed
            UNION
            SELECT decision.claimant_id, decision.subject_id FROM knowledge.identity_candidate AS decision
            WHERE (decision.method, decision.rule_version) = (@method, @version) AND decision.state <> 'superseded'
              AND NOT EXISTS (
                  SELECT FROM staged AS proof
                  WHERE (proof.canonical_observation_id, proof.alias_observation_id) =
                        (decision.claim_observation_id, decision.decision_observation_id)
              )
        )
        SELECT canonical_id FROM decision_scope
        UNION
        SELECT staged.canonical_id FROM staged JOIN decision_scope USING (alias_id)
        UNION
        SELECT decision.claimant_id
        FROM knowledge.identity_candidate AS decision JOIN decision_scope AS affected ON affected.alias_id = decision.subject_id
        WHERE (decision.method, decision.rule_version) = (@method, @version) AND decision.state <> 'superseded';
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, min(reference_id) AS ReferenceId,
               NULL::bigint AS ContradictionObservationId
        FROM hatvp_identity_evidence
        WHERE canonical_id = ANY(@affected)
        GROUP BY canonical_id, alias_id, canonical_observation_id, alias_observation_id;
        """;

    private const string RecordProofs = """
        INSERT INTO knowledge.hatvp_parliament_decision_evidence (
            canonical_observation_id, alias_observation_id, reference_id, declaration_observation_id, xml_document_id, transition_id
        )
        SELECT proof.canonical_observation_id, proof.alias_observation_id, proof.reference_id,
               proof.declaration_observation_id, proof.xml_document_id, transition.id
        FROM hatvp_identity_evidence AS proof
        CROSS JOIN LATERAL (
            SELECT event.id FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.rule_version, event.method) =
                  (proof.canonical_observation_id, proof.alias_observation_id, @version, @method)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition
        WHERE proof.canonical_id = ANY(@affected)
        ON CONFLICT DO NOTHING;
        """;

    private const string ProjectProofs = """
        CREATE TEMP TABLE hatvp_confirmed_evidence ON COMMIT DROP AS
        SELECT proof.* FROM hatvp_identity_evidence AS proof
        JOIN knowledge.identity_candidate AS decision
            ON (decision.claimant_id, decision.subject_id, decision.claim_observation_id, decision.decision_observation_id) =
               (proof.canonical_id, proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id)
        WHERE proof.canonical_id = ANY(@affected) AND decision.state = 'confirmed'
          AND (decision.method, decision.rule_version) = (@method, @version);

        DELETE FROM knowledge.hatvp_parliament_identity_link AS published
        WHERE published.canonical_id = ANY(@affected) AND NOT EXISTS (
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
        WHERE (published.canonical_id, published.alias_id, published.canonical_observation_id, published.alias_observation_id,
               published.declaration_observation_id, published.xml_document_id) IS DISTINCT FROM
              (EXCLUDED.canonical_id, EXCLUDED.alias_id, EXCLUDED.canonical_observation_id, EXCLUDED.alias_observation_id,
               EXCLUDED.declaration_observation_id, EXCLUDED.xml_document_id);
        """;
}
