using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class LobbyingDocumentaryIdentityProjection
{
    private const string Method = IdentityResolution.DocumentedLobbyingCareer;
    private const int Version = 1;
    private const int EmployerLookupPriority = 90;

    public static bool UsesSource(string? source) => source is
        LobbyingConnector.Source or HistoricalManualSources.DocumentedTransitions or JorfConnector.Source
        or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or AssembleeVotes.Source
        or DilaConnector.Source or HatvpConnector.Source or SenatConnector.Source or SenatVotes.Source
        or EthicsConnector.Source or HatvpMobilityOpinionObservations.Source or AssembleeHearingConnector.Source
        or EntrepriseConnector.Source or EmployerAffiliationConnector.Source;

    public static async Task RefreshScopedChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, long previousRevision, bool nominalAffected, CancellationToken token)
    {
        if (nominalAffected || await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasScopedProofChanges,
            new { message.ImportId, message.Source, scope, previousRevision, Method, Version, EmployerLookupPriority },
            transaction, cancellationToken: token)))
            await RefreshAsync(connection, transaction, token);
    }

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token,
        bool rebuild = false)
    {
        var parameters = new { Method, Version, EmployerLookupPriority, EmployerAffiliationConnector.Source };
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        using (var stage = Telemetry.Activities.StartActivity("canonical.resolve.documentary_candidates"))
        {
            var counts = await connection.QuerySingleAsync<StagedProofCounts>(new CommandDefinition(
                StageProofs, parameters, transaction, cancellationToken: token));
            stage?.SetTag("demotrack.resolution.method", Method);
            stage?.SetTag("demotrack.resolution.staged_candidates", counts.StagedCandidates);
            stage?.SetTag("demotrack.resolution.missing_legal_proofs", counts.MissingLegalProofs);
            stage?.SetTag("demotrack.resolution.employer_leads", counts.EmployerLeads);
        }
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadAffected,
            parameters, transaction, cancellationToken: token))).ToArray();
        if (affected.Length > 0)
        {
            using var evaluated = await connection.QueryMultipleAsync(new CommandDefinition(ReadCandidates,
                new { affected }, transaction, cancellationToken: token));
            var candidates = (await evaluated.ReadAsync<EvaluatedIdentityCandidate>()).AsList();
            var proofEvaluations = (await evaluated.ReadAsync<(long ClaimId, long DecisionId, bool Changed, string? CompetitionScope)>())
                .ToDictionary(row => (row.ClaimId, row.DecisionId), row => new IdentityProofEvaluation(row.Changed, row.CompetitionScope));
            await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, candidates, token, proofEvaluations);
            await connection.ExecuteAsync(new CommandDefinition(RecordProofs + ProjectProofs,
                parameters, transaction, cancellationToken: token));
        }

        if (rebuild)
            await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.repair_graph_documentary_position_pairs()",
                transaction: transaction, cancellationToken: token));
    }

    private sealed record StagedProofCounts(long StagedCandidates, long MissingLegalProofs, long EmployerLeads);

    private const string HasScopedProofChanges = """
        WITH editions AS MATERIALIZED (
            SELECT @ImportId::uuid AS id
            UNION
            SELECT batch.id FROM ingestion.batch AS batch
            WHERE (batch.source, batch.publication_scope, batch.revision) = (@Source, @scope, @previousRevision)
        )
        SELECT EXISTS (
            SELECT FROM editions
            JOIN ingestion.position_observation AS role ON role.batch_id = editions.id
            WHERE role.position_kind IN ('ministerial_cabinet', 'institutional_relations',
                                         'lobbying_representative', 'registered_management')
               OR (role.position_kind = 'professional_affiliation' AND role.temporal_status IN ('planned', 'observed_current'))
        ) OR (EXISTS (
            SELECT FROM editions
            JOIN ingestion.organization_observation AS unit ON unit.batch_id = editions.id
            WHERE unit.organization_kind = 'legal_unit' AND unit.registry_identifiers = ARRAY['siren:' || @scope]
        ) AND (EXISTS (
            SELECT FROM knowledge.enrichment_request
            WHERE (kind, request_key) = ('entreprises', @scope) AND priority >= @EmployerLookupPriority
        ) OR EXISTS (
            SELECT FROM knowledge.identity_candidate
            WHERE (method, rule_version, reference_id) = (@Method, @Version, 'siren:' || @scope)
        )));
        """;

    private const string StageProofs = """
        CREATE TEMP TABLE lobbying_documentary_evidence ON COMMIT DROP AS
        SELECT proof.evidence AS proof, proof.canonical_id, proof.alias_id,
               proof.canonical_observation_id, proof.alias_observation_id, proof.siren, proof.competition_scope,
               proof.planned_position_observation_id, proof.planned_organization_observation_id,
               proof.legal_organization_observation_id,
               archive.transition_id IS NOT NULL AND (
                   archive.proof <> proof.evidence OR
                   (mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
                    mobility.legal_organization_observation_id) IS DISTINCT FROM
                   (proof.planned_position_observation_id, proof.planned_organization_observation_id,
                    proof.legal_organization_observation_id)
               ) AS proof_changed
        FROM knowledge.lobbying_documented_candidate AS proof
        LEFT JOIN LATERAL (
            SELECT event.id
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
                  (proof.canonical_observation_id, proof.alias_observation_id, @Method, @Version)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition ON true
        LEFT JOIN knowledge.lobbying_documented_decision_evidence AS archive ON archive.transition_id = transition.id
        LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id;

        CREATE TEMP TABLE employer_affiliation_to_check ON COMMIT DROP AS
        SELECT request_key, siren, registry_document_id, legal_organization_observation_id
        FROM knowledge.employer_affiliation_request AS lead
        WHERE NOT EXISTS (
            SELECT FROM lobbying_documentary_evidence AS evidence
            WHERE (evidence.planned_position_observation_id, evidence.siren) = (lead.planned_role, lead.siren)
        );

        WITH missing AS (
            SELECT candidate.siren, batch.document_id
            FROM lobbying_documentary_evidence AS candidate
            JOIN ingestion.organization_observation AS organization
                ON organization.observation_id = (candidate.proof).registry_organization_observation_id
            JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
            WHERE candidate.planned_position_observation_id IS NOT NULL AND candidate.legal_organization_observation_id IS NULL
            UNION ALL
            SELECT siren, registry_document_id FROM employer_affiliation_to_check
            WHERE legal_organization_observation_id IS NULL
        )
        INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority)
        SELECT 'entreprises', siren, max(document_id), @EmployerLookupPriority
        FROM missing GROUP BY siren
        ON CONFLICT (kind, request_key) DO UPDATE SET priority = EXCLUDED.priority
        WHERE existing.priority < EXCLUDED.priority;

        INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
        SELECT @Source, request_key, max(registry_document_id), @EmployerLookupPriority
        FROM employer_affiliation_to_check WHERE legal_organization_observation_id IS NOT NULL
        GROUP BY request_key
        ON CONFLICT (kind, request_key) DO NOTHING;

        WITH missing_proofs AS (
            DELETE FROM lobbying_documentary_evidence
            WHERE planned_position_observation_id IS NOT NULL AND legal_organization_observation_id IS NULL
            RETURNING 1
        )
        SELECT (SELECT count(*) FROM lobbying_documentary_evidence) AS StagedCandidates,
               (SELECT count(*) FROM missing_proofs) AS MissingLegalProofs,
               (SELECT count(*) FROM employer_affiliation_to_check WHERE legal_organization_observation_id IS NOT NULL) AS EmployerLeads;
        """;

    private const string ReadAffected = """
        WITH active AS MATERIALIZED (
            SELECT claimant_id, claim_observation_id, decision_observation_id, state
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        )
        SELECT staged.canonical_id FROM lobbying_documentary_evidence AS staged
        LEFT JOIN active AS decision ON (decision.claim_observation_id, decision.decision_observation_id) =
            (staged.canonical_observation_id, staged.alias_observation_id)
        WHERE decision.claimant_id IS NULL OR staged.proof_changed OR (decision.state = 'confirmed' AND NOT EXISTS (
            SELECT FROM knowledge.lobbying_documented_identity_link AS link
            WHERE (link.canonical_id, link.alias_id) = (staged.canonical_id, staged.alias_id) AND link = staged.proof
        ))
        UNION
        SELECT decision.claimant_id FROM active AS decision
        WHERE NOT EXISTS (
            SELECT FROM lobbying_documentary_evidence AS staged
            WHERE (staged.canonical_observation_id, staged.alias_observation_id) =
                  (decision.claim_observation_id, decision.decision_observation_id)
        );
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, 'siren:' || siren AS ReferenceId,
               NULL::bigint AS ContradictionObservationId
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);

        SELECT canonical_observation_id, alias_observation_id, proof_changed, competition_scope
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);
        """;

    private const string RecordProofs = """
        CREATE TEMP TABLE lobbying_documentary_transitions ON COMMIT DROP AS
        SELECT transition.id, staged.*
        FROM lobbying_documentary_evidence AS staged
        CROSS JOIN LATERAL (
            SELECT event.id, event.current_state
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
                  (staged.canonical_observation_id, staged.alias_observation_id, @Method, @Version)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition
        WHERE transition.current_state IN ('confirmed', 'ambiguous');

        INSERT INTO knowledge.lobbying_documented_decision_evidence (transition_id, proof)
        SELECT id, proof FROM lobbying_documentary_transitions
        ON CONFLICT DO NOTHING;

        INSERT INTO knowledge.lobbying_mobility_decision_evidence
            (transition_id, planned_position_observation_id, planned_organization_observation_id,
             legal_organization_observation_id)
        SELECT id, planned_position_observation_id, planned_organization_observation_id,
               legal_organization_observation_id
        FROM lobbying_documentary_transitions
        WHERE legal_organization_observation_id IS NOT NULL
        ON CONFLICT DO NOTHING;
        """;

    private const string ProjectProofs = """
        CREATE TEMP TABLE lobbying_documentary_confirmed ON COMMIT DROP AS
        SELECT staged.proof, staged.canonical_id, staged.alias_id
        FROM lobbying_documentary_evidence AS staged
        JOIN knowledge.identity_candidate AS decision
            ON (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) =
               (staged.canonical_observation_id, staged.alias_observation_id, staged.canonical_id, staged.alias_id)
        WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state = 'confirmed';

        -- Documentary graph pairs follow the deletion and insertion of changed proof rows.
        DELETE FROM knowledge.lobbying_documented_identity_link AS published
        WHERE NOT EXISTS (
            SELECT FROM lobbying_documentary_confirmed AS staged
            WHERE (staged.canonical_id, staged.alias_id) = (published.canonical_id, published.alias_id)
              AND staged.proof = published
        );

        INSERT INTO knowledge.lobbying_documented_identity_link
        SELECT (proof).* FROM lobbying_documentary_confirmed
        ON CONFLICT (canonical_id, alias_id) DO NOTHING;
        """;
}
