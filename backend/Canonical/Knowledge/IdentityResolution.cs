using System.Diagnostics;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed record EvaluatedIdentityCandidate(
    Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId, string ReferenceId,
    long? ContradictionObservationId = null, byte[]? ProofFingerprint = null)
{
    // Dapper also materializes candidates whose two endpoints carry all the proof.
    public EvaluatedIdentityCandidate(
        Guid claimantId, Guid subjectId, long claimObservationId, long decisionObservationId, string referenceId,
        long? contradictionObservationId)
        : this(claimantId, subjectId, claimObservationId, decisionObservationId, referenceId, contradictionObservationId, null)
    {
    }
}

internal sealed record RejectedIdentityEvidence(
    Guid ClaimantId, long ClaimObservationId, long DecisionObservationId, string EvidenceBasis, string Reason);

internal static class IdentityResolution
{
    public const string NominalDocument = "nominal_document";
    public const string HatvpParliamentDeclaration = "exact_hatvp_parliament_declaration";
    public const string GovernmentAppointment = "government_appointment";
    public const string DocumentedLobbyingCareer = "documented_lobbying_career";
    public const string OfficialPositionAffiliation = "official_position_affiliation";
    public const string NamedDocumentCitation = "named_document_citation";

    // Callers acquire the lock before reading evidence from multiple editions.
    private const string AdvisoryLockKey = "501794120947239668";
    public const string Lock = $"SELECT pg_advisory_xact_lock({AdvisoryLockKey});";
    public const string TryLock = $"SELECT pg_try_advisory_xact_lock({AdvisoryLockKey});";

    // Documentary rules supply the evaluated and active candidates for the same
    // complete scope. The rules still check their own archived supporting pieces.
    public const string DocumentaryCandidateChanges = """
        , changed_documentary_candidates AS (
            SELECT coalesce(evidence.claimant_id, decision.claimant_id) AS claimant_id,
                   coalesce(evidence.subject_id, decision.subject_id) AS subject_id
            FROM evaluated_candidates AS evidence
            FULL JOIN active_candidates AS decision USING (claim_observation_id, decision_observation_id)
            WHERE decision.claim_observation_id IS NULL
               OR evidence.claim_observation_id IS NULL
               OR evidence.force_recheck
               OR decision.competition_scope IS DISTINCT FROM evidence.competition_scope
               OR knowledge.identity_proof_needs_revision(@Method, @Version,
                    evidence.claim_observation_id, evidence.decision_observation_id, evidence.proof_fingerprint)
        )
        """;

    public static async Task<bool> RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string method, int version, Guid[] affectedClaimants, IReadOnlyList<EvaluatedIdentityCandidate> candidates,
        CancellationToken token,
        IReadOnlyDictionary<(long ClaimId, long DecisionId), string?>? competitionScopes = null,
        Guid[]? affectedSubjects = null,
        Guid[]? deferredClaimants = null,
        IReadOnlyCollection<RejectedIdentityEvidence>? evidenceRejections = null,
        bool reviseUnfingerprintedProofs = true)
    {
        if (affectedClaimants.Length == 0 || affectedSubjects is { Length: 0 })
            return false;

        await RequireRegisteredRuleAsync(connection, transaction, method, version, evidenceRejections is not null, token);

        var started = Stopwatch.GetTimestamp();
        using var activity = Telemetry.Activities.StartActivity("canonical.resolve.identity");
        activity?.SetTag("demotrack.resolution.method", method);
        activity?.SetTag("demotrack.resolution.claimants", affectedClaimants.Length);
        var evaluatedCount = candidates.Count + (evidenceRejections?.Count ?? 0);
        activity?.SetTag("demotrack.resolution.candidates", evaluatedCount);
        activity?.SetTag("demotrack.resolution.rejections", evidenceRejections?.Count);
        var transitions = await connection.QueryAsync<TransitionCount>(new CommandDefinition(
            Prepare + UpdateCandidates + DetermineState + RecordTransitions,
            new
            {
                method, version, affectedClaimants, reviseUnfingerprintedProofs,
                SubjectScoped = affectedSubjects is not null,
                AffectedSubjects = affectedSubjects ?? [],
                DeferredClaimants = deferredClaimants ?? [],
                Claimants = candidates.Select(candidate => candidate.ClaimantId).ToArray(),
                Subjects = candidates.Select(candidate => candidate.SubjectId).ToArray(),
                ClaimIds = candidates.Select(candidate => candidate.ClaimObservationId).ToArray(),
                DecisionIds = candidates.Select(candidate => candidate.DecisionObservationId).ToArray(),
                References = candidates.Select(candidate => candidate.ReferenceId).ToArray(),
                Contradictions = candidates.Select(candidate => candidate.ContradictionObservationId).ToArray(),
                ProofFingerprints = candidates.Select(candidate => candidate.ProofFingerprint).ToArray(),
                CompetitionScopes = candidates.Select(candidate => competitionScopes?.GetValueOrDefault(
                    (candidate.ClaimObservationId, candidate.DecisionObservationId))).ToArray()
            }, transaction, cancellationToken: token));
        if (activity is not null)
        {
            foreach (var transition in transitions)
                activity.AddEvent(new ActivityEvent("canonical.resolve.transition", tags: new ActivityTagsCollection
                {
                    { "previous.state", transition.PreviousState ?? "new" },
                    { "current.state", transition.CurrentState },
                    { "count", transition.Count }
                }));
        }

        if (evidenceRejections is not null)
            await RefreshEvidenceRejectionsAsync(connection, transaction, method, version, affectedClaimants, evidenceRejections, token);

        var rule = new KeyValuePair<string, object?>("method", method);
        Telemetry.ResolutionCandidates.Add(evaluatedCount, rule);
        Telemetry.ResolutionDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, rule);
        return transitions.Any();
    }

    private static Task RefreshEvidenceRejectionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string method, int version, Guid[] affectedClaimants, IReadOnlyCollection<RejectedIdentityEvidence> rejections,
        CancellationToken token)
    {
        // Close changed episodes before applying the unique index for open pairs.
        return connection.ExecuteAsync(new CommandDefinition(RejectionSnapshot + CloseEvidenceRejections +
            RejectionSnapshot + OpenEvidenceRejections, new
            {
                method, version, affectedClaimants,
                Claimants = rejections.Select(rejection => rejection.ClaimantId).ToArray(),
                ClaimIds = rejections.Select(rejection => rejection.ClaimObservationId).ToArray(),
                DecisionIds = rejections.Select(rejection => rejection.DecisionObservationId).ToArray(),
                EvidenceBases = rejections.Select(rejection => rejection.EvidenceBasis).ToArray(),
                Reasons = rejections.Select(rejection => rejection.Reason).ToArray()
            }, transaction, cancellationToken: token));
    }

    private static async Task RequireRegisteredRuleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string method, int version, bool recordsRejections, CancellationToken token)
    {
        var current = await connection.QuerySingleOrDefaultAsync<bool?>(new CommandDefinition("""
            SELECT NOT @recordsRejections OR NOT EXISTS (
                SELECT FROM knowledge.identity_resolution_rule AS newer
                WHERE newer.method = rule.method AND newer.rule_version > rule.rule_version
            )
            FROM knowledge.identity_resolution_rule AS rule
            WHERE (rule.method, rule.rule_version) = (@method, @version)
            FOR SHARE OF rule
            """, new { method, version, recordsRejections }, transaction, cancellationToken: token));
        if (current is null)
            throw new InvalidOperationException($"La règle d’identité {method} version {version} n’est pas enregistrée.");
        if (current is false)
            throw new InvalidOperationException($"La règle d’identité {method} version {version} est remplacée.");
    }

    private const string RejectionSnapshot = """
        WITH evaluated_rejection AS (
            SELECT rejection.*
            FROM unnest(@Claimants, @ClaimIds, @DecisionIds, @EvidenceBases, @Reasons)
                AS rejection(claimant_id, claim_observation_id, decision_observation_id, evidence_basis, reason)
            WHERE rejection.claimant_id = ANY(@affectedClaimants)
        )

        """;

    private const string CloseEvidenceRejections = """
        UPDATE knowledge.identity_evidence_rejection AS episode
        SET closed_at = clock_timestamp()
        WHERE episode.closed_at IS NULL
          AND episode.method = @method AND episode.rule_version <= @version
          AND episode.claimant_id = ANY(@affectedClaimants)
          AND (episode.rule_version < @version OR NOT EXISTS (
              SELECT FROM evaluated_rejection AS evidence
              WHERE (evidence.claimant_id, evidence.claim_observation_id, evidence.decision_observation_id,
                     evidence.evidence_basis, evidence.reason) =
                    (episode.claimant_id, episode.claim_observation_id, episode.decision_observation_id,
                     episode.evidence_basis, episode.reason)
          ));

        """;

    private const string OpenEvidenceRejections = """
        INSERT INTO knowledge.identity_evidence_rejection (
            claimant_id, claim_observation_id, decision_observation_id, method, rule_version, evidence_basis, reason
        )
        SELECT claimant_id, claim_observation_id, decision_observation_id, @method, @version, evidence_basis, reason
        FROM evaluated_rejection
        ON CONFLICT (method, rule_version, claim_observation_id, decision_observation_id)
            WHERE closed_at IS NULL DO NOTHING;
        """;

    private sealed record TransitionCount(string? PreviousState, string CurrentState, long Count);

    private const string Prepare = """
        CREATE TEMP TABLE resolution_evaluated ON COMMIT DROP AS
        SELECT evidence.*
        FROM unnest(@Claimants, @Subjects, @ClaimIds, @DecisionIds, @References, @Contradictions::bigint[],
                    @CompetitionScopes::text[], @ProofFingerprints::bytea[])
            AS evidence(claimant_id, subject_id, claim_observation_id, decision_observation_id,
                        reference_id, contradiction_observation_id, competition_scope, proof_fingerprint);

        CREATE UNIQUE INDEX ON resolution_evaluated (claim_observation_id, decision_observation_id);

        CREATE TEMP TABLE resolution_affected ON COMMIT DROP AS
        SELECT unnest(@affectedClaimants) AS id WHERE NOT @SubjectScoped
        UNION SELECT subject_id FROM resolution_evaluated WHERE NOT @SubjectScoped
        UNION
        SELECT candidate.subject_id
        FROM knowledge.identity_candidate AS candidate
        WHERE NOT @SubjectScoped AND (candidate.method, candidate.rule_version) = (@method, @version)
          AND candidate.claimant_id = ANY(@affectedClaimants) AND candidate.state <> 'superseded';

        CREATE TEMP TABLE resolution_previous ON COMMIT DROP AS
        SELECT claim_observation_id, decision_observation_id, rule_version, state, contradiction_observation_id, reference_id
        FROM knowledge.identity_candidate AS candidate
        WHERE candidate.method = @method AND candidate.state <> 'superseded'
          AND (
              (candidate.rule_version = @version AND (
                  candidate.subject_id = ANY(@AffectedSubjects)
                  OR candidate.claimant_id IN (SELECT id FROM resolution_affected)
                  OR candidate.subject_id IN (SELECT id FROM resolution_affected)
              ))
              OR (candidate.rule_version < @version AND candidate.claimant_id = ANY(@affectedClaimants)
                  AND (NOT @SubjectScoped OR candidate.subject_id = ANY(@AffectedSubjects)))
          )
        UNION ALL
        SELECT candidate.claim_observation_id, candidate.decision_observation_id, candidate.rule_version,
               candidate.state, candidate.contradiction_observation_id, candidate.reference_id
        FROM resolution_evaluated AS evidence
        JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id)
        WHERE (candidate.method, candidate.rule_version) = (@method, @version) AND candidate.state = 'superseded';
        """;

    private const string UpdateCandidates = """
        UPDATE knowledge.identity_candidate AS candidate
        SET state = 'superseded', contradiction_observation_id = NULL, evaluated_at = clock_timestamp()
        WHERE candidate.method = @method AND candidate.rule_version <= @version
          AND candidate.claimant_id = ANY(@affectedClaimants) AND candidate.state <> 'superseded'
          AND (NOT @SubjectScoped OR candidate.subject_id = ANY(@AffectedSubjects))
          AND (candidate.rule_version < @version OR NOT EXISTS (
              SELECT FROM resolution_evaluated AS evidence
              WHERE (evidence.claim_observation_id, evidence.decision_observation_id) =
                    (candidate.claim_observation_id, candidate.decision_observation_id)
          ));

        INSERT INTO knowledge.identity_candidate AS candidate (
            claimant_id, subject_id, claim_observation_id, decision_observation_id, reference_id,
            contradiction_observation_id, competition_scope, method, rule_version, state)
        SELECT claimant_id, subject_id, claim_observation_id, decision_observation_id, reference_id,
               contradiction_observation_id, competition_scope, @method, @version,
               CASE WHEN contradiction_observation_id IS NULL THEN 'eligible' ELSE 'contradicted' END
        FROM resolution_evaluated AS evidence
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method) DO UPDATE
        SET state = CASE WHEN EXCLUDED.state = 'eligible' AND candidate.state IN ('confirmed', 'ambiguous')
                         THEN candidate.state ELSE EXCLUDED.state END,
            reference_id = EXCLUDED.reference_id, contradiction_observation_id = EXCLUDED.contradiction_observation_id,
            competition_scope = EXCLUDED.competition_scope,
            evaluated_at = clock_timestamp()
        WHERE candidate.reference_id IS DISTINCT FROM EXCLUDED.reference_id
           OR candidate.contradiction_observation_id IS DISTINCT FROM EXCLUDED.contradiction_observation_id
           OR candidate.competition_scope IS DISTINCT FROM EXCLUDED.competition_scope
           OR candidate.state IN ('superseded', 'contradicted') AND candidate.state <> EXCLUDED.state;
        """;

    private const string DetermineState = """
        WITH resolutions AS (
            SELECT candidate.claim_observation_id, candidate.decision_observation_id,
                   CASE WHEN knowledge.identity_resolution_has_unenumerated_competitor(
                           candidate.method, candidate.rule_version, candidate.claimant_id, candidate.subject_id,
                           candidate.competition_scope)
                       OR EXISTS (
                       SELECT FROM knowledge.identity_candidate AS other
                       WHERE (other.method, other.rule_version) = (candidate.method, candidate.rule_version)
                         AND other.state IN ('eligible', 'confirmed', 'ambiguous') AND (
                           (other.claimant_id = candidate.claimant_id AND other.subject_id <> candidate.subject_id
                               AND (rule.claimant_competition = 'all' OR other.competition_scope = candidate.competition_scope
                                 OR (rule.claimant_competition = 'matching_scope_or_unscoped' AND (other.competition_scope IS NULL
                                     OR candidate.competition_scope IS NULL))))
                           OR (other.subject_id = candidate.subject_id AND other.claimant_id <> candidate.claimant_id)
                           OR other.claimant_id = candidate.subject_id OR other.subject_id = candidate.claimant_id)
                   ) THEN 'ambiguous' ELSE 'confirmed' END AS state
            FROM knowledge.identity_candidate AS candidate
            JOIN knowledge.identity_resolution_rule AS rule
                ON (rule.method, rule.rule_version) = (candidate.method, candidate.rule_version)
            WHERE (candidate.method, candidate.rule_version) = (@method, @version)
              AND candidate.state IN ('eligible', 'confirmed', 'ambiguous')
              AND candidate.claimant_id <> ALL(@DeferredClaimants)
              AND (candidate.subject_id = ANY(@AffectedSubjects)
                   OR candidate.claimant_id IN (SELECT id FROM resolution_affected)
                   OR candidate.subject_id IN (SELECT id FROM resolution_affected))
        )
        UPDATE knowledge.identity_candidate AS candidate
        SET state = resolution.state, evaluated_at = clock_timestamp()
        FROM resolutions AS resolution
        WHERE (candidate.method, candidate.rule_version) = (@method, @version)
          AND (candidate.claim_observation_id, candidate.decision_observation_id) =
              (resolution.claim_observation_id, resolution.decision_observation_id)
          AND (candidate.state <> resolution.state OR (
              @method = 'official_position_affiliation' AND candidate.claimant_id = ANY(@affectedClaimants)
              AND EXISTS (
                  SELECT FROM knowledge.identity_resolution_deferral AS report
                  WHERE report.regional_block_value IS NOT NULL AND report.closed_at > candidate.evaluated_at
              )
          ));
        """;

    private const string RecordTransitions = """
        WITH tracked AS (
            SELECT claim_observation_id, decision_observation_id, rule_version FROM resolution_previous
            UNION
            SELECT claim_observation_id, decision_observation_id, @version AS rule_version FROM resolution_evaluated
        ), recorded AS (
            INSERT INTO knowledge.identity_resolution_transition (
                claim_observation_id, decision_observation_id, method, rule_version, previous_state, current_state,
                contradiction_observation_id, evidence_basis, proof_fingerprint)
            SELECT candidate.claim_observation_id, candidate.decision_observation_id, candidate.method,
                   candidate.rule_version, previous.state, candidate.state, candidate.contradiction_observation_id,
                   CASE WHEN candidate.reference_id = '' THEN rule.unreferenced_evidence_basis
                        ELSE rule.referenced_evidence_basis END,
                   CASE WHEN candidate.rule_version = @version AND candidate.state IN ('confirmed', 'ambiguous')
                        THEN coalesce(evidence.proof_fingerprint,
                            knowledge.identity_latest_proof_fingerprint(candidate.method, candidate.rule_version,
                                candidate.claim_observation_id, candidate.decision_observation_id)) END
            FROM tracked
            JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id, rule_version)
            LEFT JOIN resolution_previous AS previous USING (claim_observation_id, decision_observation_id, rule_version)
            LEFT JOIN resolution_evaluated AS evidence USING (claim_observation_id, decision_observation_id)
            JOIN knowledge.identity_resolution_rule AS rule
                ON (rule.method, rule.rule_version) = (candidate.method, candidate.rule_version)
            WHERE candidate.method = @method
              AND (candidate.state IS DISTINCT FROM previous.state
                   OR candidate.contradiction_observation_id IS DISTINCT FROM previous.contradiction_observation_id
                   OR (rule.referenced_evidence_basis IS NOT NULL AND candidate.reference_id IS DISTINCT FROM previous.reference_id)
                   OR (candidate.rule_version = @version AND candidate.state IN ('confirmed', 'ambiguous')
                       AND (@reviseUnfingerprintedProofs OR knowledge.identity_latest_proof_fingerprint(
                           candidate.method, candidate.rule_version, candidate.claim_observation_id,
                           candidate.decision_observation_id) IS NOT NULL)
                       AND knowledge.identity_proof_needs_revision(candidate.method, candidate.rule_version,
                           candidate.claim_observation_id, candidate.decision_observation_id, evidence.proof_fingerprint)))
            RETURNING previous_state, current_state
        )
        SELECT previous_state AS PreviousState, current_state AS CurrentState, count(*) AS Count
        FROM recorded
        GROUP BY previous_state, current_state;

        DROP TABLE resolution_evaluated, resolution_affected, resolution_previous;
        """;
}
