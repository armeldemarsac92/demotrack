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

    private static bool UsesSource(string source) => source is
        LobbyingConnector.Source or HistoricalManualSources.DocumentedTransitions or JorfConnector.Source
        or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or AssembleeVotes.Source
        or DilaConnector.Source or HatvpConnector.Source or SenatConnector.Source or SenatVotes.Source
        or EthicsConnector.Source or HatvpMobilityOpinionObservations.Source or AssembleeHearingConnector.Source
        or EntrepriseConnector.Source or EmployerAffiliationConnector.Source;

    public static async Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, long previousRevision, bool upstreamChanged,
        CancellationToken token, bool rebuild = false)
    {
        if (upstreamChanged || (scope.Length == 0 && UsesSource(message.Source)))
        {
            await RefreshAsync(connection, transaction, token, rebuild);
            return;
        }

        var changes = await connection.QuerySingleAsync<PublicationChanges>(new CommandDefinition(ReadPublicationChanges,
            new { message.ImportId, message.Source, message.Revision, scope, previousRevision, Method, Version, EmployerLookupPriority },
            transaction, cancellationToken: token));
        if (changes.Recheck)
            await RefreshAsync(connection, transaction, token, rebuild);
        else if (changes.MentionObservationIds.Length != 0 &&
            await HasMatchingDocumentaryMentionsAsync(connection, transaction, changes.MentionObservationIds,
                previousRevision != 0, token))
            await RefreshAsync(connection, transaction, token, rebuild,
                new ReportPublication(message.Source, scope, message.Revision, previousRevision, changes.MentionObservationIds));
    }

    private static async Task<bool> HasMatchingDocumentaryMentionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] mentions, bool replacesEdition, CancellationToken token)
    {
        // A concurrent opinion may have projected the applicant while this report was being published.
        // Under Read Committed, the query after the lock takes a new snapshot.
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasMatchingDocumentaryMentions,
            new { mentions, replacesEdition }, transaction, cancellationToken: token));
    }

    public static async Task RefreshSourceChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] sources, bool upstreamChanged, CancellationToken token)
    {
        if (upstreamChanged || sources.Any(UsesSource) ||
            await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasDocumentaryAffiliations,
                new { sources }, transaction, cancellationToken: token)))
            await RefreshAsync(connection, transaction, token);
    }

    public static async Task RefreshParliamentaryProofChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        bool governmentDependency, bool parliamentaryChange, CancellationToken token)
    {
        // A government dossier can change the appointment anchor. A parliamentary edge is also
        // evidence for exclusion reachability when a manual identity exclusion is active.
        if (governmentDependency || parliamentaryChange &&
            await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL)",
                transaction: transaction, cancellationToken: token)))
            await RefreshAsync(connection, transaction, token, rebuild: false, publication: null,
                governmentRefresh: governmentDependency);
    }

    public static Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token,
        bool rebuild = false) => RefreshAsync(connection, transaction, token, rebuild, null);

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token, bool rebuild, ReportPublication? publication, bool governmentRefresh = false)
    {
        var parameters = new
        {
            Method, Version, EmployerLookupPriority, EmployerAffiliationConnector.Source,
            PublicationSource = publication?.Source,
            PublicationScope = publication?.Scope,
            PublicationRevision = publication?.Revision ?? 0,
            PreviousRevision = publication?.PreviousRevision ?? 0,
            Mentions = publication?.Mentions ?? [],
            governmentRefresh
        };
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        using (var stage = Telemetry.Activities.StartActivity("canonical.resolve.documentary_candidates"))
        {
            var counts = await connection.QuerySingleAsync<StagedProofCounts>(new CommandDefinition(
                StageProofs, parameters, transaction, cancellationToken: token));
            stage?.SetTag("demotrack.resolution.method", Method);
            stage?.SetTag("demotrack.resolution.staged_candidates", counts.StagedCandidates);
            stage?.SetTag("demotrack.resolution.missing_candidate_legal_proofs", counts.MissingCandidateLegalProofs);
            stage?.SetTag("demotrack.resolution.missing_attested_legal_proofs", counts.MissingAttestedLegalProofs);
            stage?.SetTag("demotrack.resolution.employer_leads", counts.EmployerLeads);
            stage?.SetTag("demotrack.resolution.company_requests_scoped", counts.CompanyRequestsScoped);
        }
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadAffected,
            parameters, transaction, cancellationToken: token))).ToArray();
        Guid[] searchApplicants = [];
        if (affected.Length > 0)
        {
            searchApplicants = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadSearchApplicants,
                new { affected, Method, Version }, transaction, cancellationToken: token))).ToArray();
            using var evaluated = await connection.QueryMultipleAsync(new CommandDefinition(ReadCandidates,
                new { affected }, transaction, cancellationToken: token));
            var candidates = (await evaluated.ReadAsync<EvaluatedIdentityCandidate>()).AsList();
            var competitionScopes = (await evaluated.ReadAsync<(long ClaimId, long DecisionId, string? CompetitionScope)>())
                .ToDictionary(row => (row.ClaimId, row.DecisionId), row => row.CompetitionScope);
            await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, candidates, token, competitionScopes);
            var affiliationAliases = (await connection.QueryAsync<Guid>(new CommandDefinition(RecordProofs + PrepareProofs,
                parameters, transaction, cancellationToken: token))).ToArray();
            await connection.ExecuteAsync(new CommandDefinition(PublishProofs,
                parameters, transaction, cancellationToken: token));
            await OfficialPositionAffiliationRule.RefreshCompetingLinksAsync(connection, transaction, affiliationAliases, token);
        }

        await connection.ExecuteAsync(new CommandDefinition(RefreshSearchRequests,
            new { searchApplicants }, transaction, cancellationToken: token));

        if (rebuild)
            await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.repair_graph_documentary_position_pairs()",
                transaction: transaction, cancellationToken: token));
    }

    private sealed class PublicationChanges
    {
        public bool Recheck { get; set; }
        public long[] MentionObservationIds { get; set; } = [];
    }

    private sealed record ReportPublication(string Source, string Scope, long Revision, long PreviousRevision, long[] Mentions);
    private sealed record StagedProofCounts(long StagedCandidates, long MissingCandidateLegalProofs,
        long MissingAttestedLegalProofs, long EmployerLeads, bool CompanyRequestsScoped);

    private const string ReadPublicationChanges = """
        WITH editions AS MATERIALIZED (
            SELECT @ImportId::uuid AS id
            UNION
            SELECT batch.id FROM ingestion.batch AS batch
            WHERE (batch.source, batch.publication_scope) = (@Source, @scope)
              AND (batch.revision = @previousRevision OR (@Source = 'entreprises'
                   AND batch.revision > @previousRevision AND batch.revision < @Revision))
        ), career_roles AS MATERIALIZED (
            SELECT role.observation_id,
                   @scope <> '' AND @Source NOT IN ('documented-transitions', 'hatvp-mobility-opinions', 'employer-affiliation')
                       AND role.affiliation_identity_role IS NOT DISTINCT FROM 'mention'
                       AND role.position_kind IN ('institutional_relations', 'professional_affiliation')
                       AND role.temporal_status IN ('unknown', 'observed_current') AS documentary_mention
            FROM editions
            JOIN ingestion.position_observation AS role ON role.batch_id = editions.id
            WHERE role.position_kind IN ('ministerial_cabinet', 'institutional_relations',
                                         'lobbying_representative', 'registered_management')
               OR (role.position_kind = 'professional_affiliation' AND role.temporal_status IN ('planned', 'observed_current'))
               OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'unknown'
                   AND role.affiliation_identity_role = 'mention' AND role.source_published_on IS NOT NULL
                   AND EXISTS (SELECT FROM ingestion.observation AS assertion
                               WHERE assertion.id = role.observation_id AND assertion.assertion_kind = 'declaration'))
               OR (role.affiliation_identity_role = 'mention' AND role.affiliation_hearing_on IS NOT NULL
                   AND role.position_kind = 'professional_affiliation'
                   AND role.normalized_title IN ('directeur general', 'directrice generale'))
        ), usage_name_changes AS MATERIALIZED (
            SELECT registry.alias_observation_id, registry.canonical_observation_id, registry.siren,
                   unit.normalized_name AS changed_legal_name,
                   read_model.mobility_employer_label_key(registration.usage_name) AS label
            FROM editions
            JOIN ingestion.organization_observation AS unit ON unit.batch_id = editions.id
                AND unit.organization_kind = 'legal_unit' AND unit.registry_identifiers = ARRAY['siren:' || @scope]
            JOIN ingestion.organization_observation AS registration ON registration.organization_kind = 'registered_interest_organization'
                AND registration.usage_name IS NOT NULL AND (
                    registration.registry_identifiers = unit.registry_identifiers OR
                    read_model.mobility_employer_label_key(registration.usage_name) = read_model.mobility_employer_label_key(unit.display_name)
                )
            JOIN read_model.lobbying_legal_unit_identity_evidence AS registry ON registry.alias_observation_id = registration.observation_id
            WHERE @Source = 'entreprises'
        )
        SELECT (EXISTS (
            SELECT FROM career_roles AS role WHERE role.documentary_mention IS NOT TRUE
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
        ) OR EXISTS (
            SELECT FROM editions
            JOIN ingestion.organization_observation AS unit ON unit.batch_id = editions.id
                AND unit.organization_kind = 'legal_unit'
            JOIN ingestion.organization_observation AS planned ON planned.acronym IN (unit.acronym, upper(unit.normalized_name))
                AND planned.organization_kind = 'documented_organization'
            JOIN ingestion.batch AS opinion ON opinion.id = planned.batch_id AND opinion.source = 'hatvp-mobility-opinions'
            WHERE read_model.graph_scope_is_current(opinion.source, opinion.publication_scope, opinion.revision)
        ) OR EXISTS (
            SELECT FROM usage_name_changes AS changed
            CROSS JOIN LATERAL (
                SELECT FROM knowledge.lobbying_mobility_leads() AS lead
                JOIN knowledge.dated_mobility_affiliation AS report ON report.person_name = lead.normalized_name
                JOIN ingestion.position_observation AS position ON position.observation_id = report.observation_id
                JOIN ingestion.organization_observation AS employer ON employer.observation_id = report.organization_observation_id
                    AND (employer.batch_id, employer.source_entity_id) = (position.batch_id, position.organization_key)
                WHERE (lead.registry_organization_proof, lead.legal_organization_observation_id) =
                      (changed.alias_observation_id, changed.canonical_observation_id)
                  AND (changed.siren <> @scope OR changed.changed_legal_name = lead.company_name)
                  AND employer.normalized_name <> lead.company_name
                  AND report.attested_on > greatest(lead.opinion_date, lead.cabinet_end)
                  AND (knowledge.mobility_title_key(report.normalized_title) = lead.proposed_title
                       OR (report.professional_publication AND EXISTS (
                           SELECT FROM ingestion.position_observation AS planned
                           WHERE planned.observation_id = lead.planned_role
                             AND knowledge.professional_mobility_title_matches(
                                 report.normalized_title, planned.normalized_title, lead.registry_title)
                       )))
                  AND read_model.mobility_employer_label_key(position.affiliation_organization_label) = changed.label
                LIMIT 1
            ) AS affected
        )))) AS Recheck,
        ARRAY(SELECT observation_id FROM career_roles WHERE documentary_mention) AS MentionObservationIds;
        """;

    private const string HasMatchingDocumentaryMentions = """
        WITH mentions AS MATERIALIZED (
            SELECT role.observation_id, mentioned.normalized_name
            FROM ingestion.position_observation AS role
            LEFT JOIN ingestion.person_observation AS mentioned
                ON (mentioned.batch_id, mentioned.source_entity_id) = (role.batch_id, role.person_key)
            WHERE role.observation_id = ANY(@mentions)
        ), applicants AS MATERIALIZED (
            SELECT DISTINCT applicant.entity_id
            FROM mentions
            JOIN read_model.projected_identity AS applicant ON applicant.normalized_name = mentions.normalized_name
            WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        )
        -- A replacement can remove a competing proof that never became a decision.
        -- An archived proof or an exclusion can still affect links after the opinion disappears.
        SELECT EXISTS (
            SELECT FROM mentions WHERE normalized_name IS NULL
        ) OR EXISTS (
            SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL
        ) OR EXISTS (
            SELECT FROM knowledge.lobbying_documented_decision_evidence AS archived
            WHERE (archived.proof).publisher_position_observation_id = ANY(@mentions)
        ) OR (@replacesEdition AND EXISTS (SELECT FROM applicants)) OR EXISTS (
            SELECT FROM applicants
            CROSS JOIN LATERAL knowledge.lobbying_mobility_report_candidates(applicants.entity_id) AS evidence
            JOIN mentions ON mentions.observation_id = (evidence.proof).publisher_position_observation_id
        );
        """;

    private const string HasDocumentaryAffiliations = """
        SELECT EXISTS (
            SELECT FROM ingestion.batch AS batch
            JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
            WHERE batch.source = ANY(@sources) AND role.affiliation_identity_role = 'mention'
              AND ((role.position_kind = 'institutional_relations'
                    AND (role.affiliation_hearing_on IS NOT NULL OR role.source_published_on IS NOT NULL))
                   OR (role.position_kind = 'professional_affiliation' AND role.affiliation_hearing_on IS NOT NULL
                       AND role.normalized_title IN ('directeur general', 'directrice generale'))
                   OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'observed_current'
                       AND role.source_published_on IS NOT NULL)
                   OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'unknown'
                       AND EXISTS (SELECT FROM ingestion.observation AS assertion
                                   WHERE assertion.id = role.observation_id AND assertion.assertion_kind = 'declaration')
                       AND role.source_published_on IS NOT NULL))
        )
        """;

    private const string StageProofs = """
        CREATE TEMP TABLE lobbying_documentary_evidence ON COMMIT DROP AS
        SELECT proof.evidence AS proof, (proof.evidence).canonical_id, (proof.evidence).alias_id,
               (proof.evidence).canonical_observation_id, (proof.evidence).alias_observation_id,
               (proof.evidence).siren, proof.competition_scope,
               proof.planned_position_observation_id, proof.planned_organization_observation_id,
               proof.legal_organization_observation_id, proof.branch_relationship_observation_id,
               knowledge.lobbying_identity_proof_fingerprint(proof.evidence, proof.planned_position_observation_id,
                   proof.planned_organization_observation_id, proof.legal_organization_observation_id,
                   proof.branch_relationship_observation_id) AS proof_fingerprint
        FROM knowledge.stage_lobbying_career_candidates(
            @PublicationSource, @PublicationScope, @PublicationRevision, @PreviousRevision, @Mentions,
            @governmentRefresh, scope_government_requests => true) AS proof;

        WITH request_scope AS MATERIALIZED (
            SELECT scope.*, CASE WHEN scope.stage_is_current AND stage.arbitration_initialized
                                 THEN stage.government_request_keys END AS government_request_keys
            FROM knowledge.lobbying_employer_request_scope() AS scope
            LEFT JOIN knowledge.lobbying_report_projection_state AS stage ON stage.singleton
        ), roster_names AS MATERIALIZED (
            SELECT names.normalized_name FROM request_scope AS scope
            CROSS JOIN LATERAL knowledge.lobbying_roster_names_for_sirens(scope.sirens) AS names
            WHERE scope.sirens IS NOT NULL
        ), applicants AS MATERIALIZED (
            SELECT DISTINCT applicant.entity_id
            FROM roster_names AS roster
            JOIN read_model.projected_identity AS applicant USING (normalized_name)
            WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        ), mobility_leads AS MATERIALIZED (
            SELECT lead.* FROM knowledge.lobbying_mobility_leads() AS lead
            WHERE EXISTS (SELECT FROM request_scope WHERE sirens IS NULL)
            UNION ALL
            SELECT lead.*
            FROM applicants CROSS JOIN request_scope AS scope
            CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicants.entity_id) AS lead
            WHERE lead.siren = ANY(scope.sirens)
        ), employer_lookup AS MATERIALIZED (
            SELECT lead.*, request.key AS request_key
            FROM mobility_leads AS lead
            CROSS JOIN LATERAL (VALUES (knowledge.employer_affiliation_request_key(lead.plan_key, lead.siren,
                lead.website_origin, lead.registry_title, lead.proposed_title, lead.legal_organization_observation_id))) AS request(key)
            WHERE request.key IS NOT NULL
        ), request_evidence AS MATERIALIZED (
            SELECT staged.proof, staged.canonical_id, staged.alias_id, staged.siren, staged.planned_position_observation_id,
                   staged.legal_organization_observation_id, staged.branch_relationship_observation_id
            FROM lobbying_documentary_evidence AS staged
            WHERE EXISTS (SELECT FROM request_scope WHERE stage_is_current)
            UNION ALL
            SELECT live.evidence, live.canonical_id, live.alias_id, live.siren, live.planned_position_observation_id,
                   live.legal_organization_observation_id, live.branch_relationship_observation_id
            FROM knowledge.lobbying_documented_candidate AS live
            WHERE EXISTS (SELECT FROM request_scope WHERE NOT stage_is_current)
        ), employer_affiliation_to_check AS MATERIALIZED (
            SELECT request_key, siren, registry_document_id, planned_role, registry_organization_proof, registry_position_proof,
                   legal_organization_observation_id
            FROM employer_lookup AS lead
            WHERE NOT EXISTS (
                SELECT FROM request_evidence AS evidence
                JOIN ingestion.observation AS publisher ON publisher.id = (evidence.proof).publisher_position_observation_id
                JOIN ingestion.batch AS publication ON publication.id = publisher.batch_id
                WHERE ((evidence.planned_position_observation_id, evidence.siren) = (lead.planned_role, lead.siren)
                       AND publication.source <> @Source)
                   OR (publication.source = 'hatvp-mobility-opinions' AND
                       (evidence.canonical_id, evidence.alias_id, (evidence.proof).cabinet_decision_observation_id,
                        (evidence.proof).registry_position_observation_id) =
                       (lead.canonical_id, lead.registry_person, lead.appointment_proof, lead.registry_position_proof))
            )
        ), attested_positions AS MATERIALIZED (
            SELECT DISTINCT assignment.observation_id
            FROM read_model.projected_position AS assignment
            JOIN ingestion.position_observation AS employment ON employment.observation_id = assignment.observation_id
                AND employment.position_kind = 'professional_affiliation' AND employment.temporal_status = 'observed_current'
            JOIN ingestion.person_observation AS applicant ON (applicant.batch_id, applicant.source_entity_id) =
                (employment.batch_id, employment.person_key)
            JOIN roster_names AS roster USING (normalized_name)
            WHERE assignment.source = 'hatvp-mobility-opinions'
        ), attested_leads AS (
            SELECT lead.* FROM knowledge.lobbying_attested_employment_leads() AS lead
            WHERE EXISTS (SELECT FROM request_scope WHERE sirens IS NULL)
            UNION ALL
            SELECT lead.*
            FROM attested_positions AS position CROSS JOIN request_scope AS scope
            CROSS JOIN LATERAL knowledge.lobbying_attested_employment_leads(position.observation_id) AS lead
            WHERE (lead.proof).siren = ANY(scope.sirens)
        ), attested_employment_missing_legal_unit AS MATERIALIZED (
            SELECT (lead.proof).siren, lead.registry_document_id,
                   ARRAY[(lead.proof).publisher_position_observation_id, (lead.proof).registry_organization_observation_id,
                         (lead.proof).registry_position_observation_id] AS proofs
            FROM attested_leads AS lead
            WHERE (lead.proof).publisher_organization_observation_id IS NULL
        ), missing_legal_acronyms AS MATERIALIZED (
            SELECT lead.siren, lead.registry_document_id,
                   ARRAY[lead.planned_role, lead.registry_organization_proof, lead.registry_position_proof,
                         lead.legal_organization_observation_id] AS proofs
            FROM mobility_leads AS lead
            JOIN ingestion.organization_observation AS planned ON planned.observation_id = lead.planned_company
            JOIN ingestion.organization_observation AS legal ON legal.observation_id = lead.legal_organization_observation_id
            WHERE planned.acronym IS NOT NULL AND legal.acronym IS NULL
        ), missing_legal_units AS (
            SELECT candidate.siren, batch.document_id,
                   array_remove(ARRAY[candidate.planned_position_observation_id, organization.observation_id,
                         (candidate.proof).registry_position_observation_id, candidate.branch_relationship_observation_id],
                       NULL) AS proofs
            FROM request_evidence AS candidate
            CROSS JOIN request_scope AS scope
            JOIN ingestion.organization_observation AS organization
                ON organization.observation_id = (candidate.proof).registry_organization_observation_id
            JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
            WHERE candidate.planned_position_observation_id IS NOT NULL AND candidate.legal_organization_observation_id IS NULL
              AND (scope.sirens IS NULL OR candidate.siren = ANY(scope.sirens))
            UNION ALL
            SELECT siren, registry_document_id, ARRAY[planned_role, registry_organization_proof, registry_position_proof]
            FROM mobility_leads
            WHERE legal_organization_observation_id IS NULL
            UNION ALL
            SELECT siren, registry_document_id, proofs FROM attested_employment_missing_legal_unit
            UNION ALL
            SELECT siren, registry_document_id, proofs FROM missing_legal_acronyms
        ), inputs AS MATERIALIZED (
            SELECT 'entreprises' AS kind, siren AS request_key, document_id, proofs FROM missing_legal_units
            UNION ALL
            SELECT @Source, request_key, registry_document_id,
                   ARRAY[planned_role, registry_organization_proof, registry_position_proof, legal_organization_observation_id]
            FROM employer_affiliation_to_check WHERE legal_organization_observation_id IS NOT NULL
        ), admitted AS (
            INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority, documentary_input)
            SELECT kind, request_key, max(document_id), @EmployerLookupPriority,
                   sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8'))
            FROM inputs GROUP BY kind, request_key ORDER BY kind, request_key
            ON CONFLICT (kind, request_key) DO UPDATE
            SET (documentary_input, documentary_generation, priority, input_revision, next_attempt_at, attempts, outcome) = (
                SELECT EXCLUDED.documentary_input, existing.documentary_generation + 1,
                       GREATEST(existing.priority, EXCLUDED.priority), GREATEST(existing.input_revision, EXCLUDED.input_revision),
                       CASE WHEN restart THEN statement_timestamp() ELSE existing.next_attempt_at END,
                       CASE WHEN restart OR existing.lease_token IS NOT NULL THEN 0 ELSE existing.attempts END,
                       CASE WHEN restart THEN NULL ELSE existing.outcome END
                FROM (VALUES (existing.lease_token IS NULL AND (
                    existing.next_attempt_at IS NULL OR existing.outcome = 'unattested' OR (
                        existing.kind = 'entreprises' AND existing.outcome = 'checked'
                        AND EXISTS (SELECT FROM missing_legal_acronyms AS pending WHERE pending.siren = existing.request_key)
                    )
                ))) AS admission(restart)
            )
            WHERE existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input
              AND existing.outcome IS DISTINCT FROM 'withdrawn'
        ), cleared AS (
            -- A shared SIREN request can still be needed by another source.
            UPDATE knowledge.enrichment_request AS existing
            SET documentary_input = NULL,
                documentary_generation = documentary_generation + (kind = @Source)::integer,
                next_attempt_at = CASE WHEN kind = @Source AND lease_token IS NULL THEN NULL ELSE next_attempt_at END,
                attempts = CASE WHEN kind = @Source THEN 0 ELSE attempts END,
                outcome = CASE WHEN kind = @Source AND lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
            FROM request_scope AS scope
            WHERE existing.kind IN ('entreprises', @Source) AND existing.documentary_input IS NOT NULL
              AND existing.outcome IS DISTINCT FROM 'withdrawn'
              AND (scope.sirens IS NULL OR CASE WHEN existing.kind = 'entreprises' THEN existing.request_key = ANY(scope.sirens)
                                              ELSE EXISTS (SELECT FROM employer_lookup AS lead
                                                           WHERE lead.request_key = existing.request_key)
                                                OR EXISTS (SELECT FROM unnest(scope.government_request_keys) AS key
                                                           WHERE key.employer_request_key = existing.request_key) END)
              AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key))
        ), invalidated AS (
            -- A live queue refresh may consume a different evidence edition than the staged arbitration.
            UPDATE knowledge.lobbying_report_projection_state
            SET arbitration_initialized = false, request_keys_initialized = false, scoped_applicants = NULL,
                employer_request_sirens = NULL, government_request_keys = NULL
            WHERE singleton AND EXISTS (SELECT FROM request_scope WHERE NOT stage_is_current)
        ), missing_proofs AS (
            DELETE FROM lobbying_documentary_evidence
            WHERE planned_position_observation_id IS NOT NULL AND legal_organization_observation_id IS NULL
            RETURNING 1
        )
        SELECT (SELECT count(*) FROM lobbying_documentary_evidence) AS StagedCandidates,
               (SELECT count(*) FROM missing_proofs) AS MissingCandidateLegalProofs,
               (SELECT count(*) FROM attested_employment_missing_legal_unit) AS MissingAttestedLegalProofs,
               (SELECT count(*) FROM employer_affiliation_to_check WHERE legal_organization_observation_id IS NOT NULL) AS EmployerLeads,
               (SELECT sirens IS NOT NULL FROM request_scope) AS CompanyRequestsScoped;
        """;

    private const string ReadAffected = """
        WITH active AS MATERIALIZED (
            SELECT claimant_id, claim_observation_id, decision_observation_id, state, competition_scope
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        )
        SELECT staged.canonical_id FROM lobbying_documentary_evidence AS staged
        LEFT JOIN active AS decision ON (decision.claim_observation_id, decision.decision_observation_id) =
            (staged.canonical_observation_id, staged.alias_observation_id)
        WHERE decision.claimant_id IS NULL
           OR decision.competition_scope IS DISTINCT FROM staged.competition_scope
           OR knowledge.identity_proof_needs_revision(@Method, @Version, staged.canonical_observation_id,
                staged.alias_observation_id, staged.proof_fingerprint)
           OR (decision.state = 'confirmed' AND NOT EXISTS (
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
               NULL::bigint AS ContradictionObservationId, proof_fingerprint AS ProofFingerprint
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);

        SELECT canonical_observation_id, alias_observation_id, competition_scope
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);
        """;

    private const string ReadSearchApplicants = """
        WITH claimants AS MATERIALIZED (
            SELECT unnest(@affected) AS id
            WHERE EXISTS (SELECT FROM knowledge.lobbying_report_projection_state WHERE scoped_applicants IS NOT NULL)
        ), endpoints AS MATERIALIZED (
            SELECT id FROM claimants
            UNION
            SELECT staged.alias_id FROM lobbying_documentary_evidence AS staged
            WHERE staged.canonical_id IN (SELECT id FROM claimants)
            UNION
            SELECT prior.subject_id FROM knowledge.identity_candidate AS prior
            WHERE (prior.method, prior.rule_version) = (@Method, @Version) AND prior.state <> 'superseded'
              AND prior.claimant_id IN (SELECT id FROM claimants)
        )
        SELECT id FROM claimants
        UNION
        SELECT staged.canonical_id FROM lobbying_documentary_evidence AS staged
        WHERE staged.canonical_id IN (SELECT id FROM endpoints) OR staged.alias_id IN (SELECT id FROM endpoints)
        UNION
        SELECT prior.claimant_id FROM knowledge.identity_candidate AS prior
        WHERE (prior.method, prior.rule_version) = (@Method, @Version) AND prior.state <> 'superseded'
          AND (prior.claimant_id IN (SELECT id FROM endpoints) OR prior.subject_id IN (SELECT id FROM endpoints));
        """;

    private const string RefreshSearchRequests = """
        SELECT knowledge.refresh_staged_professional_affiliation_search_requests(
            ARRAY(
                SELECT ROW((staged.proof).*, staged.proof, staged.competition_scope, staged.planned_position_observation_id,
                           staged.planned_organization_observation_id, staged.legal_organization_observation_id,
                           staged.branch_relationship_observation_id)::knowledge.lobbying_documented_candidate
                FROM lobbying_documentary_evidence AS staged
            ), @searchApplicants
        );
        """;

    private const string RecordProofs = """
        CREATE TEMP TABLE lobbying_documentary_transitions ON COMMIT DROP AS
        SELECT transition.id, staged.*
        FROM lobbying_documentary_evidence AS staged
        CROSS JOIN LATERAL (
            SELECT event.id, event.current_state, event.proof_fingerprint
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
                  (staged.canonical_observation_id, staged.alias_observation_id, @Method, @Version)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition
        WHERE transition.current_state IN ('confirmed', 'ambiguous')
          AND transition.proof_fingerprint = staged.proof_fingerprint;

        INSERT INTO knowledge.lobbying_documented_decision_evidence (transition_id, proof)
        SELECT id, proof FROM lobbying_documentary_transitions
        ON CONFLICT DO NOTHING;

        INSERT INTO knowledge.lobbying_mobility_decision_evidence
            (transition_id, planned_position_observation_id, planned_organization_observation_id,
             legal_organization_observation_id, branch_relationship_observation_id)
        SELECT id, planned_position_observation_id, planned_organization_observation_id,
               legal_organization_observation_id, branch_relationship_observation_id
        FROM lobbying_documentary_transitions
        WHERE legal_organization_observation_id IS NOT NULL
        ON CONFLICT DO NOTHING;
        """;

    private const string PrepareProofs = """
        CREATE TEMP TABLE lobbying_documentary_confirmed ON COMMIT DROP AS
        SELECT staged.proof, staged.canonical_id, staged.alias_id
        FROM lobbying_documentary_evidence AS staged
        JOIN knowledge.identity_candidate AS decision
            ON (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) =
               (staged.canonical_observation_id, staged.alias_observation_id, staged.canonical_id, staged.alias_id)
        WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state = 'confirmed';

        SELECT changed.alias_id FROM (
            SELECT published.alias_id FROM knowledge.lobbying_documented_identity_link AS published
            WHERE NOT EXISTS (
                SELECT FROM lobbying_documentary_confirmed AS staged
                WHERE (staged.canonical_id, staged.alias_id) = (published.canonical_id, published.alias_id)
                  AND staged.proof = published
            )
            UNION
            SELECT staged.alias_id FROM lobbying_documentary_confirmed AS staged
            WHERE NOT EXISTS (
                SELECT FROM knowledge.lobbying_documented_identity_link AS published
                WHERE (staged.canonical_id, staged.alias_id) = (published.canonical_id, published.alias_id)
                  AND staged.proof = published
            )
        ) AS changed
        WHERE EXISTS (
            SELECT FROM knowledge.official_public_position_input AS position
            WHERE position.person_id = changed.alias_id AND position.affiliation_identity_role = 'mention'
        ) OR EXISTS (
            SELECT FROM knowledge.identity_candidate AS candidate
            WHERE candidate.subject_id = changed.alias_id AND candidate.method = 'official_position_affiliation'
              AND candidate.state <> 'superseded'
        );
        """;

    private const string PublishProofs = """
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
