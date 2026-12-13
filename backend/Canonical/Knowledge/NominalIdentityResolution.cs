using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal enum AppointmentRejectionReason
{
    MissingDocumentReference,
    MissingEffectiveDate,
    IncompatibleClaim,
    UnidentifiedCabinet,
    UnverifiedSignedCabinetAppointment,
    UnverifiedGovernmentAppointment,
    UncorroboratedAppointment,
    UnresolvedCabinetRole
}

internal static class NominalIdentityResolution
{
    private const int CandidateBudget = 32;

    public static async Task<bool> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        (await ResolveAsync(connection, transaction, includePending: true, token)).Affected;

    public static async Task<bool> RecheckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        (await ResolveAsync(connection, transaction, includePending: false, token)).DecisionsChanged;

    private static async Task<(bool Affected, bool DecisionsChanged)> ResolveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, bool includePending, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.resolve.nominal_reference");
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(Prepare, new { includePending }, transaction,
            cancellationToken: token))).ToArray();
        if (affected.Length == 0)
            return default;

        var deferred = await connection.QuerySingleAsync<long>(new CommandDefinition(
            """
            ANALYZE pg_temp.nominal_affected_claimant;
            SELECT knowledge.stage_nominal_candidate_evidence(@CandidateBudget)
            """,
            new { CandidateBudget }, transaction, cancellationToken: token));
        if (deferred > 0)
        {
            activity?.SetTag("demotrack.resolution.new_deferrals", deferred);
            Telemetry.ResolutionDeferrals.Add(deferred,
                new KeyValuePair<string, object?>("method", IdentityResolution.NominalDocument),
                new KeyValuePair<string, object?>("cause", "candidate_budget"));
        }

        var candidates = await connection.QueryAsync<NominalDocumentCandidate>(new CommandDefinition(ReadCandidates,
            transaction: transaction, cancellationToken: token));
        var datedCandidates = await connection.QueryAsync<DatedAppointmentCandidate>(new CommandDefinition(ReadDatedCandidates,
            transaction: transaction, cancellationToken: token));
        var evaluation = Evaluate(candidates, datedCandidates);
        // NominalDecisionProjection.BeginAsync holds the resolver lock through both writes.
        var previousTransitionId = evaluation.CabinetProofs.Length == 0 ? 0 : await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT coalesce(max(id), 0) FROM knowledge.identity_resolution_transition",
                transaction: transaction, cancellationToken: token));
        var changed = await IdentityResolution.RefreshAsync(connection, transaction, IdentityResolution.NominalDocument, 2,
            affected, evaluation.Candidates, token, evaluation.CompetitionScopes, evidenceRejections: evaluation.Rejections,
            reviseUnfingerprintedProofs: false);
        if (evaluation.CabinetProofs.Length > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(RecordCabinetProofs, new
            {
                previousTransitionId,
                ClaimIds = evaluation.CabinetProofs.Select(proof => proof.ClaimObservationId).ToArray(),
                DecisionIds = evaluation.CabinetProofs.Select(proof => proof.DecisionObservationId).ToArray(),
                HatvpPersonIds = evaluation.CabinetProofs.Select(proof => proof.HatvpPersonObservationId).ToArray(),
                HatvpCabinetIds = evaluation.CabinetProofs.Select(proof => proof.HatvpCabinetObservationId).ToArray(),
                JorfPersonIds = evaluation.CabinetProofs.Select(proof => proof.JorfPersonObservationId).ToArray(),
                CatalogueIds = evaluation.CabinetProofs.Select(proof => proof.CatalogueObservationId).ToArray()
            }, transaction, cancellationToken: token));
        }
        return (true, changed);
    }

    internal static (
        EvaluatedIdentityCandidate[] Candidates,
        IReadOnlyDictionary<(long ClaimId, long DecisionId), string?> CompetitionScopes,
        RejectedIdentityEvidence[] Rejections,
        DatedAppointmentCandidate[] CabinetProofs) Evaluate(
        IEnumerable<NominalDocumentCandidate> citations, IEnumerable<DatedAppointmentCandidate> datedCandidates)
    {
        var evaluated = new Dictionary<(long ClaimId, long DecisionId), EvaluatedIdentityCandidate>();
        var rejected = new Dictionary<(long ClaimId, long DecisionId), RejectedIdentityEvidence>();
        var competitionScopes = new Dictionary<(long ClaimId, long DecisionId), string?>();
        var cabinetProofs = new List<DatedAppointmentCandidate>();

        foreach (var claim in citations.GroupBy(candidate => candidate.ClaimObservationId))
        {
            var cessations = claim.Where(candidate => candidate.DecisionKind == "fin_fonctions").ToArray();
            // The same act can be cited with and without its article. Prefer the article.
            var nominations = claim.Where(candidate => candidate.DecisionKind == "nomination")
                .OrderByDescending(candidate => candidate.ReferenceId.Contains("JORFARTI", StringComparison.Ordinal))
                .ThenByDescending(candidate => candidate.KeepsPreviousCitation)
                .ThenBy(candidate => candidate.ReferenceId, StringComparer.Ordinal);
            foreach (var nomination in nominations)
            {
                var pair = (nomination.ClaimObservationId, nomination.DecisionObservationId);
                if (evaluated.ContainsKey(pair))
                    continue;

                if (NominalDocumentRule.RejectionReason(nomination) is { } reason)
                {
                    rejected.TryAdd(pair, Rejected(nomination.ClaimantId, pair, "document_reference", reason));
                    continue;
                }

                var contradiction = cessations.Where(candidate =>
                    NominalDocumentRule.Contradicts(candidate, nomination.EffectiveOn!.Value))
                    .OrderBy(candidate => candidate.DecisionObservationId).FirstOrDefault();
                evaluated.Add(pair, new EvaluatedIdentityCandidate(nomination.ClaimantId, nomination.SubjectId,
                    pair.ClaimObservationId, pair.DecisionObservationId, nomination.ReferenceId,
                    contradiction?.DecisionObservationId));
            }
        }

        // A documented appointment can support a pair without a qualifying direct citation.
        foreach (var claim in datedCandidates.GroupBy(candidate => candidate.ClaimObservationId))
        {
            var contradiction = claim.Where(DatedAppointmentRule.Contradicts)
                .OrderBy(candidate => candidate.DecisionObservationId).FirstOrDefault();
            foreach (var appointment in claim.Where(candidate => candidate.DecisionKind == "nomination"))
            {
                var pair = (appointment.ClaimObservationId, appointment.DecisionObservationId);
                if (evaluated.ContainsKey(pair))
                    continue;

                if (DatedAppointmentRule.RejectionReason(appointment, out var usesCabinetSignature) is { } reason)
                {
                    rejected.TryAdd(pair, Rejected(appointment.ClaimantId, pair, "independent_appointment", reason));
                    continue;
                }

                var fingerprint = usesCabinetSignature ? appointment.CabinetProofFingerprint : null;
                evaluated.Add(pair, new EvaluatedIdentityCandidate(appointment.ClaimantId, appointment.SubjectId,
                    pair.ClaimObservationId, pair.DecisionObservationId, string.Empty, contradiction?.DecisionObservationId, fingerprint));
                if (fingerprint is not null)
                    cabinetProofs.Add(appointment);
                competitionScopes.Add(pair, appointment.ClaimedStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }

        // Record only pairs for which no known path provided qualifying evidence.
        return (evaluated.Values.ToArray(), competitionScopes,
            rejected.Where(pair => !evaluated.ContainsKey(pair.Key)).Select(pair => pair.Value).ToArray(),
            cabinetProofs.ToArray());
    }

    private static RejectedIdentityEvidence Rejected(Guid claimantId, (long ClaimId, long DecisionId) pair,
        string basis, AppointmentRejectionReason reason) =>
        new(claimantId, pair.ClaimId, pair.DecisionId, basis, JsonNamingPolicy.SnakeCaseLower.ConvertName(reason.ToString()));

    private const string Prepare = """
        CREATE TEMP TABLE nominal_affected_claimant (id uuid PRIMARY KEY) ON COMMIT DROP;

        WITH pending AS (
            DELETE FROM knowledge.nominal_candidate_budget_recheck WHERE @includePending RETURNING claimant_id
        )
        INSERT INTO nominal_changed_claimant (id)
        SELECT claimant_id FROM pending ON CONFLICT DO NOTHING;

        WITH pending AS (
            UPDATE knowledge.dated_appointment_claim SET pending = false WHERE pending AND @includePending
            RETURNING normalized_name
        )
        INSERT INTO nominal_changed_name (name)
        SELECT DISTINCT normalized_name FROM pending ON CONFLICT DO NOTHING;

        INSERT INTO nominal_affected_claimant (id)
        SELECT claim.claimant_id
        FROM nominal_changed_reference AS changed
        JOIN knowledge.identity_reference_claim AS claim ON claim.reference_id = changed.id
        UNION
        SELECT claim.claimant_id
        FROM nominal_changed_name AS changed
        JOIN knowledge.identity_reference_claim AS claim ON claim.normalized_name = changed.name
        UNION
        SELECT claim.claimant_id
        FROM nominal_changed_name AS changed
        JOIN knowledge.dated_appointment_claim AS claim ON claim.normalized_name = changed.name
        UNION
        SELECT id FROM nominal_changed_claimant
        UNION
        SELECT candidate.claimant_id
        FROM nominal_changed_reference AS changed
        JOIN knowledge.identity_candidate AS candidate ON candidate.reference_id = changed.id
        WHERE candidate.method = 'nominal_document' AND candidate.state <> 'superseded';

        -- Reconsider every claim that could compete with a deferred namesake.
        WITH RECURSIVE related(id) AS (
            SELECT id FROM nominal_affected_claimant
            UNION
            SELECT peer.claimant_id FROM related
            CROSS JOIN LATERAL (
                SELECT normalized_name FROM knowledge.identity_reference_claim WHERE claimant_id = related.id
                UNION
                SELECT normalized_name FROM knowledge.dated_appointment_claim WHERE claimant_id = related.id
                UNION
                SELECT normalized_name FROM knowledge.identity_resolution_deferral WHERE claimant_id = related.id
                  AND method = 'nominal_document' AND closed_at IS NULL
            ) AS names
            CROSS JOIN LATERAL (
                SELECT claimant_id FROM knowledge.identity_reference_claim WHERE normalized_name = names.normalized_name
                UNION
                SELECT claimant_id FROM knowledge.dated_appointment_claim WHERE normalized_name = names.normalized_name
            ) AS peer
        )
        INSERT INTO nominal_affected_claimant (id)
        SELECT id FROM related
        ON CONFLICT DO NOTHING;

        INSERT INTO nominal_changed_claimant (id)
        SELECT id FROM nominal_affected_claimant ON CONFLICT DO NOTHING;

        SELECT affected.id FROM nominal_affected_claimant AS affected
        WHERE EXISTS (SELECT FROM read_model.projected_nominal_decision)
           OR EXISTS (
               SELECT FROM knowledge.identity_candidate AS candidate
               WHERE candidate.claimant_id = affected.id AND candidate.method = 'nominal_document'
                 AND candidate.state <> 'superseded'
           )
           OR EXISTS (
               SELECT FROM knowledge.identity_resolution_deferral AS deferred
               WHERE deferred.claimant_id = affected.id AND deferred.method = 'nominal_document'
                 AND deferred.closed_at IS NULL
           )
           OR EXISTS (
               SELECT FROM knowledge.identity_evidence_rejection AS rejected
               WHERE rejected.claimant_id = affected.id AND rejected.method = 'nominal_document'
                 AND rejected.closed_at IS NULL
           )
        """;

    private const string ReadCandidates = """
        SELECT DISTINCT claim.claimant_id AS ClaimantId, decision.subject_id AS SubjectId,
               claim.observation_id AS ClaimObservationId, decision.observation_id AS DecisionObservationId,
               claim.citation AS ReferenceId, names.person_name AS ClaimantName, decision.subject_name AS SubjectName,
               assignment.title AS ClaimedRole, names.organization_name AS ClaimedOrganization,
               assignment.observed_on AS ObservedOn, decision.decision_kind AS DecisionKind, decision.excerpt,
               decision.published_on AS PublishedOn, decision.effective_on AS EffectiveOn,
               CASE WHEN assignment.temporal_status = 'ended' THEN assignment.effective_from END AS ClaimedStart,
               CASE WHEN assignment.temporal_status = 'ended' THEN assignment.effective_to END AS ClaimedEnd,
               coalesce(previous.reference_id = claim.citation, false) AS KeepsPreviousCitation
        FROM nominal_candidate_evidence AS claim
        CROSS JOIN LATERAL (
            SELECT organization_id, title, observed_on, temporal_status, effective_from, effective_to
            FROM read_model.position
            WHERE observation_id = claim.observation_id AND person_id = claim.claimant_id
            LIMIT 1
        ) AS assignment
        -- Keep the documentary names lookup keyed to the staged observation.
        CROSS JOIN LATERAL (
            SELECT names.person_name, names.organization_name
            FROM read_model.position_documentary_names AS names
            WHERE names.observation_id = claim.observation_id
            OFFSET 0
        ) AS names
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision WHERE observation_id = claim.decision_id LIMIT 1
        ) AS decision
        LEFT JOIN knowledge.identity_candidate AS previous
            ON (previous.claim_observation_id, previous.decision_observation_id, previous.method, previous.rule_version) =
               (claim.observation_id, claim.decision_id, 'nominal_document', 2)
        WHERE NOT claim.dated AND NOT EXISTS (
            SELECT FROM nominal_candidate_blocked AS blocked WHERE blocked.observation_id = claim.observation_id
        )
        """;

    private const string ReadDatedCandidates = """
        SELECT candidate.claimant_id AS ClaimantId, decision.subject_id AS SubjectId,
               candidate.observation_id AS ClaimObservationId, candidate.decision_id AS DecisionObservationId,
               names.person_name AS ClaimantName, decision.subject_name AS SubjectName,
               assignment.title AS ClaimedRole, names.organization_name AS ClaimedOrganization,
               assignment.position_kind AS PositionKind, claim.starts_on AS ClaimedStart,
               assignment.effective_to AS ClaimedEnd, assignment.observed_on AS ObservedOn,
               decision.decision_kind AS DecisionKind, decision.article_id AS ArticleId,
               decision.title, decision.excerpt, decision.locator, decision.context_excerpt AS ContextExcerpt,
               decision.context_locator AS ContextLocator, decision.published_on AS PublishedOn, decision.signed_on AS SignedOn,
               decision.effective_on AS EffectiveOn, detail.government_act_silent AND EXISTS (
                   SELECT FROM read_model.dated_appointment_signature AS signature
                   WHERE signature.observation_id = candidate.decision_id
               ) AS GovernmentActSilent, decision.text_id AS TextId,
               issuer.cabinet_issuer->>'authorityExcerpt' AS AuthorityExcerpt,
               issuer.cabinet_issuer->>'authorityLocator' AS AuthorityLocator,
               issuer.cabinet_issuer->>'signatureExcerpt' AS SignatureExcerpt,
               issuer.cabinet_issuer->>'signatureLocator' AS SignatureLocator,
               proof.hatvp_person_observation_id AS HatvpPersonObservationId,
               proof.hatvp_cabinet_observation_id AS HatvpCabinetObservationId,
               proof.jorf_person_observation_id AS JorfPersonObservationId,
               proof.catalogue_observation_id AS CatalogueObservationId,
               knowledge.nominal_cabinet_proof_fingerprint(candidate.observation_id, candidate.decision_id,
                   proof.hatvp_person_observation_id, proof.hatvp_cabinet_observation_id,
                   proof.jorf_person_observation_id, proof.catalogue_observation_id) AS CabinetProofFingerprint
        FROM nominal_candidate_evidence AS candidate
        JOIN knowledge.dated_appointment_claim AS claim ON claim.observation_id = candidate.observation_id
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = candidate.decision_id
        CROSS JOIN LATERAL (
            SELECT names.person_name, names.organization_name
            FROM read_model.position_documentary_names AS names
            WHERE names.observation_id = candidate.observation_id
            OFFSET 0
        ) AS names
        CROSS JOIN LATERAL (
            SELECT position.title, position.position_kind, position.effective_to, position.observed_on
            FROM read_model.position AS position
            WHERE position.observation_id = candidate.observation_id AND position.person_id = candidate.claimant_id
            LIMIT 1
        ) AS assignment
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = candidate.decision_id
            LIMIT 1
        ) AS decision
        LEFT JOIN LATERAL (
            SELECT cabinet_issuer FROM read_model.cabinet_appointment_issuer
            WHERE observation_id = candidate.decision_id LIMIT 1
        ) AS issuer ON true
        LEFT JOIN LATERAL (
            -- Follow the same edition-local names as the evaluator reads above.
            SELECT person.observation_id AS hatvp_person_observation_id,
                   cabinet.observation_id AS hatvp_cabinet_observation_id,
                   CASE WHEN decision.publication_scope = '' THEN subject.observation_id
                        ELSE appointee.observation_id END AS jorf_person_observation_id,
                   catalogue.observation_id AS catalogue_observation_id
            FROM ingestion.position_observation AS position
            JOIN ingestion.batch AS opinion ON opinion.id = position.batch_id AND opinion.publication_scope <> ''
            JOIN ingestion.observation AS observed ON observed.id = position.observation_id
                AND observed.assertion_kind = 'official_record'
            JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
                (position.batch_id, position.person_key)
            JOIN ingestion.organization_observation AS cabinet ON (cabinet.batch_id, cabinet.source_entity_id) =
                (position.batch_id, position.organization_key)
            LEFT JOIN read_model.projected_identity AS subject ON subject.entity_id = decision.subject_id
                AND decision.publication_scope = ''
            LEFT JOIN ingestion.person_observation AS appointee ON (appointee.batch_id, appointee.source_entity_id) =
                (detail.batch_id, detail.person_key) AND decision.publication_scope <> ''
            JOIN LATERAL (
                SELECT min(witness.id) AS observation_id
                FROM ingestion.mobility_opinion_catalogue_witnesses(
                    opinion.publication_scope, opinion.document_id, opinion.revision, observed.observed_on) AS witness(id)
                HAVING count(*) = 1
            ) AS catalogue ON true
            WHERE position.observation_id = candidate.observation_id AND claim.source = 'hatvp-mobility-opinions'
              AND position.position_kind = 'ministerial_cabinet' AND decision.source = 'jorf'
              AND issuer.cabinet_issuer IS NOT NULL
        ) AS proof ON true
        WHERE candidate.dated AND NOT EXISTS (
            SELECT FROM nominal_candidate_blocked AS blocked WHERE blocked.observation_id = candidate.observation_id
        )
        """;

    private const string RecordCabinetProofs = """
        INSERT INTO knowledge.nominal_cabinet_decision_evidence (
            transition_id, hatvp_person_observation_id, hatvp_cabinet_observation_id,
            jorf_person_observation_id, catalogue_observation_id)
        SELECT transition.id, proof.hatvp_person_observation_id, proof.hatvp_cabinet_observation_id,
               proof.jorf_person_observation_id, proof.catalogue_observation_id
        FROM unnest(@ClaimIds, @DecisionIds, @HatvpPersonIds::bigint[], @HatvpCabinetIds::bigint[],
                    @JorfPersonIds::bigint[], @CatalogueIds::bigint[])
            AS proof(claim_id, decision_id, hatvp_person_observation_id, hatvp_cabinet_observation_id,
                     jorf_person_observation_id, catalogue_observation_id)
        CROSS JOIN LATERAL knowledge.identity_proof_transition('nominal_document', 2, proof.claim_id, proof.decision_id,
            knowledge.nominal_cabinet_proof_fingerprint(proof.claim_id, proof.decision_id,
                proof.hatvp_person_observation_id, proof.hatvp_cabinet_observation_id, proof.jorf_person_observation_id,
                proof.catalogue_observation_id)) AS transition
        WHERE transition.id > @previousTransitionId
        ON CONFLICT DO NOTHING;
        """;
}
