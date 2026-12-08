using System.Globalization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class NominalIdentityResolution
{
    public static async Task<bool> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.resolve.nominal_reference");
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(Prepare, transaction: transaction,
            cancellationToken: token))).ToArray();
        if (affected.Length == 0)
            return false;

        var candidates = await connection.QueryAsync<NominalDocumentCandidate>(new CommandDefinition(ReadCandidates,
            transaction: transaction, cancellationToken: token));
        var datedCandidates = await connection.QueryAsync<DatedAppointmentCandidate>(new CommandDefinition(ReadDatedCandidates,
            transaction: transaction, cancellationToken: token));
        // A direct citation remains the basis for a pair supported by both paths.
        var evaluated = Evaluate(candidates)
            .ToDictionary(candidate => (candidate.ClaimObservationId, candidate.DecisionObservationId));
        var proofEvaluations = new Dictionary<(long ClaimId, long DecisionId), IdentityProofEvaluation>();
        foreach (var (candidate, startsOn) in EvaluateDated(datedCandidates))
        {
            var pair = (candidate.ClaimObservationId, candidate.DecisionObservationId);
            if (evaluated.TryAdd(pair, candidate))
                proofEvaluations.Add(pair, new IdentityProofEvaluation(false,
                    startsOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }
        await IdentityResolution.RefreshAsync(connection, transaction, IdentityResolution.NominalDocument, 2,
            affected, evaluated.Values.ToArray(), token, proofEvaluations);
        return true;
    }

    private static IEnumerable<(EvaluatedIdentityCandidate Candidate, DateOnly StartsOn)> EvaluateDated(
        IEnumerable<DatedAppointmentCandidate> candidates)
    {
        foreach (var claim in candidates.GroupBy(candidate => candidate.ClaimObservationId))
        {
            var contradiction = claim.Where(DatedAppointmentRule.Contradicts)
                .OrderBy(candidate => candidate.DecisionObservationId).FirstOrDefault();
            foreach (var appointment in claim.Where(DatedAppointmentRule.Corroborates))
            {
                yield return (new EvaluatedIdentityCandidate(appointment.ClaimantId, appointment.SubjectId,
                    appointment.ClaimObservationId, appointment.DecisionObservationId, string.Empty,
                    contradiction?.DecisionObservationId), appointment.ClaimedStart);
            }
        }
    }

    private static IEnumerable<EvaluatedIdentityCandidate> Evaluate(
        IEnumerable<NominalDocumentCandidate> candidates)
    {
        foreach (var claim in candidates.GroupBy(candidate => candidate.ClaimObservationId))
        {
            var cessations = claim.Where(candidate => candidate.DecisionKind == "fin_fonctions").ToArray();
            // A directory may cite both the act and its article. Keep the more precise citation.
            var nominations = claim.Where(NominalDocumentRule.Corroborates)
                .OrderByDescending(candidate => candidate.ReferenceId.Contains("JORFARTI", StringComparison.Ordinal))
                .DistinctBy(candidate => candidate.DecisionObservationId);
            foreach (var nomination in nominations)
            {
                var contradiction = cessations.Where(candidate =>
                    NominalDocumentRule.Contradicts(candidate, nomination.EffectiveOn!.Value))
                    .OrderBy(candidate => candidate.DecisionObservationId).FirstOrDefault();
                yield return new EvaluatedIdentityCandidate(nomination.ClaimantId, nomination.SubjectId,
                    nomination.ClaimObservationId, nomination.DecisionObservationId, nomination.ReferenceId,
                    contradiction?.DecisionObservationId);
            }
        }
    }

    private const string Prepare = """
        CREATE TEMP TABLE nominal_affected_claimant (id uuid PRIMARY KEY) ON COMMIT DROP;

        WITH pending AS (
            UPDATE knowledge.dated_appointment_claim SET pending = false WHERE pending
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

        SELECT affected.id FROM nominal_affected_claimant AS affected
        WHERE EXISTS (SELECT FROM read_model.projected_nominal_decision)
           OR EXISTS (
               SELECT FROM knowledge.identity_candidate AS candidate
               WHERE candidate.claimant_id = affected.id AND candidate.method = 'nominal_document'
                 AND candidate.state <> 'superseded'
           )
        """;

    private const string ReadCandidates = """
        WITH claims AS MATERIALIZED (
            SELECT claim.observation_id, claim.reference_id, claim.claimant_id, claim.normalized_name, claim.source
            FROM nominal_affected_claimant AS affected
            JOIN knowledge.identity_reference_claim AS claim ON claim.claimant_id = affected.id
            WHERE claim.rule_version = 2
        ), claims_and_decisions AS MATERIALIZED (
            SELECT claim.*, target.observation_id AS decision_id, claim.reference_id AS citation
            FROM claims AS claim
            JOIN LATERAL (
                SELECT observation_id FROM read_model.projected_nominal_decision
                WHERE text_id = claim.reference_id AND normalized_name = claim.normalized_name
                UNION ALL
                SELECT observation_id FROM read_model.projected_nominal_decision
                WHERE article_id = claim.reference_id AND normalized_name = claim.normalized_name
                UNION ALL
                SELECT observation_id FROM read_model.projected_nominal_decision
                WHERE text_id = split_part(claim.reference_id, '#', 1)
                  AND article_id = split_part(claim.reference_id, '#', 2)
                  AND article_id <> '' AND normalized_name = claim.normalized_name
            ) AS target ON true
            UNION ALL
            SELECT claim.*, target.observation_id, ''
            FROM claims AS claim
            JOIN read_model.projected_nominal_decision AS target ON target.normalized_name = claim.normalized_name
            JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = target.observation_id
            WHERE detail.decision_kind = 'fin_fonctions'
        )
        SELECT DISTINCT claim.claimant_id AS ClaimantId, decision.subject_id AS SubjectId,
               claim.observation_id AS ClaimObservationId, decision.observation_id AS DecisionObservationId,
               claim.citation AS ReferenceId, names.person_name AS ClaimantName, decision.subject_name AS SubjectName,
               assignment.title AS ClaimedRole, names.organization_name AS ClaimedOrganization,
               assignment.observed_on AS ObservedOn, decision.decision_kind AS DecisionKind, decision.excerpt,
               decision.published_on AS PublishedOn, decision.effective_on AS EffectiveOn,
               CASE WHEN assignment.temporal_status = 'ended' THEN assignment.effective_from END AS ClaimedStart,
               CASE WHEN assignment.temporal_status = 'ended' THEN assignment.effective_to END AS ClaimedEnd
        FROM claims_and_decisions AS claim
        CROSS JOIN LATERAL (
            SELECT organization_id, title, observed_on, temporal_status, effective_from, effective_to
            FROM read_model.position
            WHERE observation_id = claim.observation_id AND person_id = claim.claimant_id
            LIMIT 1
        ) AS assignment
        JOIN read_model.position_documentary_names AS names ON names.observation_id = claim.observation_id
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision WHERE observation_id = claim.decision_id LIMIT 1
        ) AS decision
        WHERE names.person_name IS NOT NULL AND names.organization_name IS NOT NULL
          AND claim.source <> decision.source AND claim.claimant_id <> decision.subject_id
          AND (claim.citation <> '' OR decision.effective_on <= assignment.observed_on)
        """;

    private const string ReadDatedCandidates = """
        WITH claims AS MATERIALIZED (
            SELECT claim.*, assignment.title, assignment.position_kind, assignment.effective_to, assignment.observed_on,
                   names.person_name AS claimant_name, names.organization_name
            FROM nominal_affected_claimant AS affected
            JOIN knowledge.dated_appointment_claim AS claim ON claim.claimant_id = affected.id
            CROSS JOIN LATERAL (
                SELECT position.title, position.position_kind, position.effective_to, position.observed_on, position.organization_id
                FROM read_model.position AS position
                WHERE position.observation_id = claim.observation_id AND position.person_id = claim.claimant_id
                LIMIT 1
            ) AS assignment
            JOIN read_model.position_documentary_names AS names ON names.observation_id = claim.observation_id
            WHERE names.person_name IS NOT NULL AND names.organization_name IS NOT NULL
        ), candidates AS MATERIALIZED (
            SELECT claim.*, nominal.subject_id, nominal.observation_id AS decision_id, detail.government_act_silent
            FROM claims AS claim
            JOIN read_model.projected_nominal_decision AS nominal ON nominal.normalized_name = claim.normalized_name
                AND nominal.source <> claim.source AND nominal.subject_id <> claim.claimant_id
            JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = nominal.observation_id
            WHERE detail.published_on <= claim.observed_on AND (
                (detail.decision_kind = 'nomination' AND (detail.effective_on = claim.starts_on
                    OR (detail.government_act_silent AND detail.signed_on = claim.starts_on)))
                OR (detail.decision_kind = 'fin_fonctions' AND detail.effective_on >= claim.starts_on
                    AND detail.effective_on < claim.effective_to)
            )
        )
        SELECT candidate.claimant_id AS ClaimantId, candidate.subject_id AS SubjectId,
               candidate.observation_id AS ClaimObservationId, candidate.decision_id AS DecisionObservationId,
               candidate.claimant_name AS ClaimantName, decision.subject_name AS SubjectName,
               candidate.title AS ClaimedRole, candidate.organization_name AS ClaimedOrganization,
               candidate.position_kind AS PositionKind, candidate.starts_on AS ClaimedStart,
               candidate.effective_to AS ClaimedEnd, candidate.observed_on AS ObservedOn,
               decision.decision_kind AS DecisionKind, decision.article_id AS ArticleId,
               decision.title, decision.excerpt, decision.locator, decision.context_excerpt AS ContextExcerpt,
               decision.context_locator AS ContextLocator, decision.published_on AS PublishedOn, decision.signed_on AS SignedOn,
               decision.effective_on AS EffectiveOn, candidate.government_act_silent AND EXISTS (
                   SELECT FROM read_model.dated_appointment_signature AS signature
                   WHERE signature.observation_id = candidate.decision_id
               ) AS GovernmentActSilent, decision.text_id AS TextId,
               issuer.cabinet_issuer->>'authorityExcerpt' AS AuthorityExcerpt,
               issuer.cabinet_issuer->>'authorityLocator' AS AuthorityLocator,
               issuer.cabinet_issuer->>'signatureExcerpt' AS SignatureExcerpt,
               issuer.cabinet_issuer->>'signatureLocator' AS SignatureLocator
        FROM candidates AS candidate
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = candidate.decision_id AND EXISTS (
                SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id
            )
            LIMIT 1
        ) AS decision
        LEFT JOIN LATERAL (
            SELECT cabinet_issuer FROM read_model.cabinet_appointment_issuer
            WHERE observation_id = candidate.decision_id LIMIT 1
        ) AS issuer ON true
        """;

}
