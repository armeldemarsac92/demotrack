using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityReconciliationRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal Task<IdentitySweep?> ClaimAsync(bool localOnly) =>
        db.QuerySingleOrDefaultAsync<IdentitySweep>(Command("""
            SELECT coalesce(started_at, transaction_timestamp()) AS "StartedAt",
                   CASE WHEN started_at IS NULL THEN knowledge.identity_review_inputs(@ConsumerName)
                        ELSE inputs END AS "Inputs",
                   local_proofs AS "LocalProofs", phase AS "Phase", last_key AS "LastKey", changed AS "Changed",
                   provider_sources AS "ProviderSources", offices AS "Offices", holder_names AS "HolderNames"
            FROM knowledge.identity_reconciliation_progress
            WHERE (NOT @localOnly OR local_proofs)
              AND (NOT local_proofs OR started_at IS NOT NULL OR (SELECT active FROM knowledge.declaration_review_window))
              AND (started_at IS NOT NULL OR next_run_at <= statement_timestamp()
                   OR inputs IS DISTINCT FROM knowledge.identity_review_inputs(@ConsumerName)
                   OR (local_proofs AND knowledge.pending_declaration_checks() IS NOT NULL))
            ORDER BY next_run_at, local_proofs DESC LIMIT 1 FOR UPDATE SKIP LOCKED
            """, new { IdentityProjection.ConsumerName, localOnly }));

    internal Task BeginProofReviewAsync() => db.ExecuteAsync(Command("""
        UPDATE knowledge.identity_reconciliation_progress SET pending = knowledge.pending_declaration_checks()
        WHERE local_proofs AND started_at IS NULL
        """));

    internal Task SaveAsync(IdentitySweep sweep) => db.ExecuteAsync(Command("""
        UPDATE knowledge.identity_reconciliation_progress
        SET inputs = @Inputs, started_at = @StartedAt, phase = @Phase, last_key = @LastKey,
            changed = @Changed, provider_sources = @ProviderSources, offices = @Offices, holder_names = @HolderNames
        WHERE local_proofs = @LocalProofs
        """, sweep));

    internal async Task FinishAsync(IdentitySweep sweep, bool scheduled)
    {
        if (sweep.LocalProofs)
        {
            await db.ExecuteAsync(Command("""
                SELECT knowledge.complete_declaration_checks(pending)
                FROM knowledge.identity_reconciliation_progress WHERE local_proofs;

                UPDATE knowledge.identity_reconciliation_progress
                SET inputs = @Inputs, next_run_at = least(statement_timestamp() + interval '1 day',
                        knowledge.next_declaration_expiry(@StartedAt)),
                    started_at = NULL, last_key = NULL, changed = false, pending = NULL
                WHERE local_proofs
                """, sweep));
            return;
        }

        await db.ExecuteAsync(Command("""
            INSERT INTO knowledge.identity_reconciliation_run
                (started_at, scheduled, changed, provider_sources, offices, holder_names)
            VALUES (@StartedAt, @scheduled, @Changed, @ProviderSources, @Offices, @HolderNames)
            """, new { sweep.StartedAt, scheduled, sweep.Changed, sweep.ProviderSources, sweep.Offices, sweep.HolderNames }));
        if (scheduled)
            await db.ExecuteAsync(Command("""
                UPDATE knowledge.identity_reconciliation_progress
                SET inputs = @Inputs, next_run_at = statement_timestamp() + interval '1 day',
                    started_at = NULL, phase = 'Identifiers', last_key = NULL, changed = false,
                    provider_sources = 0, offices = 0, holder_names = 0
                WHERE NOT local_proofs
                """, sweep));
    }

    internal async Task<bool> LockAsync(bool scheduled)
    {
        if (scheduled)
            return await db.ExecuteScalarAsync<bool>(Command("SELECT pg_try_advisory_xact_lock(501794120947239668)"));
        await db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));
        return true;
    }

    internal Task StartAsync() => db.ExecuteAsync(Command(
        "SELECT set_config('demotrack.fact_origin','startup_recheck',true)"));

    internal Task<bool> ChangedAsync() => db.ExecuteScalarAsync<bool>(Command("""
        SELECT EXISTS (SELECT FROM knowledge.identity_candidate WHERE changed_in = pg_current_xact_id_if_assigned())
            OR EXISTS (SELECT FROM knowledge.government_dossier_resolution WHERE changed_in = pg_current_xact_id_if_assigned())
        """));

    internal async Task<string[]> KeysAsync(IdentitySweep sweep, int size)
    {
        var query = sweep.Phase switch
        {
            IdentitySweep.Identifiers => """
                SELECT reference_id COLLATE "C" FROM knowledge.provider_reference_key
                WHERE @LastKey::text IS NULL OR reference_id COLLATE "C" > @LastKey
                ORDER BY 1 LIMIT @size
                """,
            IdentitySweep.Declarations => """
                SELECT alias_id::text FROM knowledge.declaration_review_key
                WHERE @LastKey::uuid IS NULL OR alias_id > @LastKey::uuid
                ORDER BY alias_id LIMIT @size
                """,
            IdentitySweep.Careers => """
                SELECT anchor::text FROM knowledge.registry_career_review_key
                WHERE @LastKey::uuid IS NULL OR anchor > @LastKey::uuid
                ORDER BY anchor LIMIT @size
                """,
            IdentitySweep.Assignments => """
                SELECT DISTINCT representative COLLATE "C" FROM knowledge.reconciliation_candidate_evidence
                WHERE (visibility_scope, target_kind, block_kind) = ('public','assignment','cited-assignment')
                  AND (@LastKey::text IS NULL OR representative COLLATE "C" > @LastKey)
                ORDER BY 1 LIMIT @size
                """,
            IdentitySweep.Holders => """
                SELECT DISTINCT normalized_name COLLATE "C" FROM ingestion.official_holder_attestation
                WHERE @LastKey::text IS NULL OR normalized_name COLLATE "C" > @LastKey
                ORDER BY 1 LIMIT @size
                """,
            _ => throw new InvalidOperationException("Étape de réexamen des identités inconnue.")
        };
        return (await db.QueryAsync<string>(Command(query, new { sweep.LastKey, size }))).ToArray();
    }

    internal Task<int> ProviderSourcesAsync() => db.ExecuteScalarAsync<int>(Command("""
        SELECT count(DISTINCT b.source) FROM knowledge.maintained_batch b WHERE b.scope = ''
          AND EXISTS (SELECT FROM ingestion.person_observation p
                      WHERE p.batch_id = b.id AND p.identifier_authority IS NOT NULL)
        """));

    internal Task ReconcileReferencesAsync(string[] keys) =>
        db.ExecuteAsync(Command("SELECT knowledge.reconcile_provider_references(@keys)", new { keys }));

    internal Task RecheckDeclarationsAsync(string[] keys) =>
        db.ExecuteAsync(Command("SELECT knowledge.recheck_declaration_links('startup_recheck', @keys::uuid[])", new { keys }));

    internal Task RecheckAssignmentsAsync(string[] keys) =>
        db.ExecuteAsync(Command("SELECT knowledge.reconcile_assignments(@keys)", new { keys }));

    internal Task RecheckHoldersAsync(string[] keys) =>
        db.ExecuteAsync(Command("SELECT knowledge.reconcile_holders(@keys, 'startup_recheck')", new { keys }));

    internal Task RecheckCareersAsync(string[] keys) =>
        db.ExecuteAsync(Command("SELECT knowledge.recheck_registry_career_units('startup_recheck', @keys::uuid[])", new { keys }));

    internal Task RecheckAffectedCareersAsync() => db.ExecuteAsync(Command("""
        SELECT knowledge.recheck_registry_career_units('startup_recheck', array_agg(anchor))
        FROM knowledge.changed_registry_career_anchor HAVING count(*) > 0
        """));
}
