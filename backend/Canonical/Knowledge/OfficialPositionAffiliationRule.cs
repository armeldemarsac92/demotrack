using Dapper;
using Demotrack.Canonical.Messaging;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class OfficialPositionAffiliationRule
{
    private const string Method = IdentityResolution.OfficialPositionAffiliation;
    private const int Version = 1;

    public static async Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, CancellationToken token)
    {
        var edition = new { Method, Version, message.ImportId, message.Source, scope };
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasAffiliationPositions, edition,
            transaction, cancellationToken: token)))
            await RefreshAsync(connection, transaction, ChangedEdition, edition, token,
                "SELECT knowledge.refresh_reconciliation_regional_scope(@Source, @scope);");
    }

    public static Task RefreshWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, string key, CancellationToken token) => RefreshAsync(connection, transaction, """
            SELECT * FROM knowledge.official_affiliation_withdrawal_claimants(@Method, @Version, @source, @scope, @key)
            """, new { Method, Version, source, scope, key }, token);

    public static async Task RefreshPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token, bool regionalOnly = false)
    {
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT FROM knowledge.official_affiliation_link_recheck
                    WHERE NOT @regionalOnly OR (recheck_regional AND current_setting('demotrack.qualification_regional_index', true) = 'on')
                ) OR (NOT @regionalOnly AND EXISTS (SELECT FROM knowledge.official_affiliation_recheck))
                """,
                new { regionalOnly }, transaction, cancellationToken: token)))
            await RefreshAsync(connection, transaction, null, null, token);
    }

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string? affectedQuery,
        object? affectedParameters, CancellationToken token, string indexMaintenance = "")
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + "\n" + indexMaintenance,
            affectedParameters, transaction, cancellationToken: token));
        var claimants = affectedQuery is null ? [] : (await connection.QueryAsync<Guid>(new CommandDefinition(
            affectedQuery, affectedParameters, transaction, cancellationToken: token))).ToHashSet();
        var linkChanges = await connection.QuerySingleAsync<CompetingLinks>(new CommandDefinition(ReadPendingCompetingLinks,
            new { Method, Version }, transaction, cancellationToken: token));
        claimants.UnionWith(linkChanges.Claimants);
        if (claimants.Count == 0 && linkChanges.Aliases.Length == 0)
            return;

        // Check the editions and read their candidates in the same PostgreSQL snapshot.
        var evaluated = (await connection.QueryAsync<Affiliation>(new CommandDefinition(EvaluateReadyClaimants,
            new { Method, Version, claimants = claimants.ToArray(), linkChanges.Aliases }, transaction, cancellationToken: token))).AsList();
        if (evaluated.Count == 0)
            return;

        var ready = evaluated.Select(row => row.ClaimantId).Distinct().ToArray();
        var candidates = new List<EvaluatedIdentityCandidate>();
        var competitionScopes = new Dictionary<(long ClaimId, long DecisionId), string?>();
        foreach (var row in evaluated)
        {
            if (row.SubjectId is { } subject && row.ClaimObservationId is { } claim && row.DecisionObservationId is { } decision)
            {
                candidates.Add(new EvaluatedIdentityCandidate(row.ClaimantId, subject, claim, decision, ""));
                competitionScopes.Add((claim, decision), row.Scope);
            }
        }
        var deferredCompetitors = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadDeferredCompetitors,
            new { Method, Version, ready, subjects = candidates.Select(candidate => candidate.SubjectId).Distinct().ToArray() },
            transaction, cancellationToken: token))).ToArray();
        await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, ready,
            candidates, token, competitionScopes, deferredClaimants: deferredCompetitors);
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM knowledge.official_affiliation_recheck WHERE claimant_id = ANY(@ready)
            """, new { ready }, transaction, cancellationToken: token));
    }

    private sealed record Affiliation(Guid ClaimantId, Guid? SubjectId, long? ClaimObservationId, long? DecisionObservationId, string? Scope);

    private sealed class CompetingLinks
    {
        public Guid[] Aliases { get; set; } = [];
        public Guid[] Claimants { get; set; } = [];
    }

    private const string EvaluateReadyClaimants = """
        WITH RECURSIVE eligible AS MATERIALIZED (
            SELECT candidate.*
            FROM (SELECT @claimants::uuid[] AS ids WHERE cardinality(@claimants::uuid[]) > 0) AS selection
            CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(NULL, selection.ids) AS candidate
        ), registry_aliases AS MATERIALIZED (
            SELECT candidate.subject_id AS alias_id
            FROM eligible AS candidate
            WHERE knowledge.official_affiliation_waits_for_registry(candidate.subject_id)
            UNION
            SELECT candidate.subject_id FROM knowledge.identity_candidate AS candidate
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version)
              AND candidate.claimant_id = ANY(@claimants) AND candidate.state <> 'superseded'
              AND knowledge.official_affiliation_waits_for_registry(candidate.subject_id)
        ), registry_requests AS (
            INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
            SELECT alias_id FROM registry_aliases ON CONFLICT DO NOTHING
        ), waiting_aliases AS MATERIALIZED (
            SELECT alias_id FROM unnest(@Aliases) AS alias(alias_id)
            WHERE knowledge.official_affiliation_link_waits_for_projection(alias_id)
               OR knowledge.official_affiliation_waits_for_registry(alias_id)
            UNION
            SELECT alias_id FROM registry_aliases
        ), completed AS (
            DELETE FROM knowledge.official_affiliation_link_recheck AS request
            WHERE request.alias_id = ANY(@Aliases) AND NOT request.recheck_regional
              AND NOT EXISTS (SELECT FROM waiting_aliases AS retained WHERE retained.alias_id = request.alias_id)
        ), directly_waiting AS MATERIALIZED (
            SELECT pending.claimant_id FROM knowledge.official_affiliation_pending_claimants(@Method, @Version, @claimants)
                AS pending(claimant_id)
            UNION
            SELECT candidate.claimant_id FROM eligible AS candidate
            JOIN waiting_aliases ON waiting_aliases.alias_id = candidate.subject_id
            UNION
            SELECT candidate.claimant_id FROM waiting_aliases
            JOIN knowledge.identity_candidate AS candidate ON candidate.subject_id = waiting_aliases.alias_id
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version)
              AND candidate.claimant_id = ANY(@claimants) AND candidate.state <> 'superseded'
        ), waiting(claimant_id) AS (
            SELECT claimant_id FROM directly_waiting
            UNION
            -- A new competing candidate may not have a persisted decision yet.
            SELECT competitor.claimant_id
            FROM waiting
            JOIN eligible AS deferred USING (claimant_id)
            JOIN eligible AS competitor USING (subject_id)
        ), queued AS (
            INSERT INTO knowledge.official_affiliation_recheck (claimant_id)
            SELECT claimant_id FROM waiting ON CONFLICT DO NOTHING
        ), ready AS MATERIALIZED (
            SELECT requested.claimant_id FROM unnest(@claimants) AS requested(claimant_id)
            WHERE NOT EXISTS (SELECT FROM waiting WHERE waiting.claimant_id = requested.claimant_id)
        ), evaluated AS MATERIALIZED (
            SELECT candidate.* FROM eligible AS candidate JOIN ready USING (claimant_id)
            WHERE NOT knowledge.official_position_has_competing_link(candidate.claimant_id, candidate.subject_id)
        )
        SELECT ready.claimant_id AS ClaimantId, evaluated.subject_id AS SubjectId, evaluated.claim_observation_id AS ClaimObservationId,
               evaluated.decision_observation_id AS DecisionObservationId, evaluated.competition_scope AS Scope
        FROM ready LEFT JOIN evaluated USING (claimant_id)
        """;

    // The shared resolver can also change the state of competitors with a common endpoint.
    private const string ReadDeferredCompetitors = """
        WITH affected(id) AS (
            SELECT unnest(@ready)
            UNION
            SELECT unnest(@subjects)
            UNION
            SELECT subject_id FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded' AND claimant_id = ANY(@ready)
        ), competitors AS (
            SELECT DISTINCT candidate.claimant_id, candidate.subject_id
            FROM affected JOIN knowledge.identity_candidate AS candidate ON affected.id IN (candidate.claimant_id, candidate.subject_id)
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version)
              AND candidate.state IN ('eligible', 'confirmed', 'ambiguous') AND candidate.claimant_id <> ALL(@ready)
        ), registry_waiting AS MATERIALIZED (
            SELECT claimant_id, subject_id FROM competitors
            WHERE knowledge.official_affiliation_waits_for_registry(subject_id)
        ), queued_registry AS (
            INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
            SELECT DISTINCT subject_id FROM registry_waiting ON CONFLICT DO NOTHING
        ), deferred AS MATERIALIZED (
            SELECT pending.claimant_id FROM knowledge.official_affiliation_pending_claimants(
                @Method, @Version, ARRAY(SELECT claimant_id FROM competitors)) AS pending(claimant_id)
            UNION
            SELECT competitor.claimant_id FROM competitors AS competitor
            JOIN knowledge.official_affiliation_recheck AS queued USING (claimant_id)
            UNION
            SELECT claimant_id FROM registry_waiting
        ), queued AS (
            INSERT INTO knowledge.official_affiliation_recheck (claimant_id)
            SELECT claimant_id FROM deferred ON CONFLICT DO NOTHING
        )
        SELECT claimant_id FROM deferred
        """;

    private const string EditionLinks = """
        SELECT candidate.claimant_id FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.position_observation AS reference ON reference.observation_id = candidate.claim_observation_id
        JOIN ingestion.position_observation AS mention ON mention.observation_id = candidate.decision_observation_id
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
          AND EXISTS (
              SELECT FROM ingestion.batch AS batch
              WHERE (batch.source, batch.publication_scope) = (@Source, @scope)
                AND batch.id IN (reference.batch_id, mention.batch_id)
          )
        """;

    private const string HasAffiliationPositions = """
        SELECT EXISTS (
            SELECT FROM ingestion.position_observation
            WHERE batch_id = @ImportId AND affiliation_identity_role IS NOT NULL
        ) OR EXISTS (
            SELECT FROM knowledge.official_affiliation_recheck
        ) OR EXISTS (
            SELECT FROM knowledge.official_affiliation_link_recheck
        ) OR EXISTS (
            SELECT FROM ingestion.batch AS batch
            JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
            JOIN knowledge.reconciliation_candidate_evidence AS entry ON entry.observation_id = role.observation_id
            WHERE (batch.source, batch.publication_scope) = (@Source, @scope)
              AND role.affiliation_identity_role IS NOT NULL AND role.position_kind = 'elected_mandate'
              AND (entry.visibility_scope, entry.target_kind) = ('public', 'regional-mandate')
        ) OR EXISTS (
        """ + EditionLinks + ")";

    private const string ChangedEdition = """
        WITH edition AS MATERIALIZED (
            SELECT person_id, affiliation_identity_role FROM knowledge.official_public_position_input
            WHERE batch_id = @ImportId
        ), new_reference_people AS (
            SELECT array_agg(DISTINCT person_id) AS people FROM edition WHERE affiliation_identity_role = 'reference'
            HAVING count(*) > 0
        ), new_mentions AS (
            SELECT array_agg(DISTINCT person_id) AS people FROM edition WHERE affiliation_identity_role = 'mention'
            HAVING count(*) > 0
        )
        SELECT DISTINCT candidate.claimant_id FROM new_reference_people AS reference
        CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(NULL, reference.people) AS candidate
        UNION
        SELECT candidate.claimant_id FROM new_mentions AS mention
        CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(@scope, NULL, mention.people) AS candidate
        UNION
        SELECT claimant_id FROM knowledge.official_affiliation_recheck
        UNION
        """ + "\n" + EditionLinks;

    private const string ReadPendingCompetingLinks = """
        WITH pending AS MATERIALIZED (
            SELECT alias_id FROM knowledge.official_affiliation_link_recheck
        ), aliases AS MATERIALIZED (
            SELECT array_agg(alias_id) AS ids FROM pending HAVING count(*) > 0
        ), claimants AS (
            SELECT claimant_id FROM knowledge.official_affiliation_recheck
            UNION
            SELECT * FROM knowledge.refresh_changed_regional_mandate_deferrals()
            UNION
            SELECT candidate.claimant_id FROM aliases
            CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(NULL, NULL, aliases.ids) AS candidate
            UNION
            SELECT candidate.claimant_id FROM pending
            JOIN knowledge.identity_candidate AS candidate ON candidate.subject_id = pending.alias_id
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
        )
        SELECT ARRAY(SELECT alias_id FROM pending) AS Aliases,
               ARRAY(SELECT claimant_id FROM claimants) AS Claimants
        """;
}
