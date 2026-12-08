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
        await IdentityResolution.RefreshAsync(connection, transaction, IdentityResolution.NominalDocument, 2,
            affected, Evaluate(candidates).ToArray(), token);
        return true;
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

        INSERT INTO nominal_affected_claimant (id)
        SELECT claim.claimant_id
        FROM nominal_changed_reference AS changed
        JOIN knowledge.identity_reference_claim AS claim ON claim.reference_id = changed.id
        UNION
        SELECT claim.claimant_id
        FROM nominal_changed_name AS changed
        JOIN knowledge.identity_reference_claim AS claim ON claim.normalized_name = changed.name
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
               claim.citation AS ReferenceId, claimant.display_name AS ClaimantName, decision.subject_name AS SubjectName,
               assignment.title AS ClaimedRole, organization.display_name AS ClaimedOrganization,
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
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.identity WHERE entity_id = claim.claimant_id LIMIT 1
        ) AS claimant
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.identity WHERE entity_id = assignment.organization_id LIMIT 1
        ) AS organization
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision WHERE observation_id = claim.decision_id LIMIT 1
        ) AS decision
        WHERE claim.source <> decision.source AND claim.claimant_id <> decision.subject_id
          AND (claim.citation <> '' OR decision.effective_on <= assignment.observed_on)
        """;

}
