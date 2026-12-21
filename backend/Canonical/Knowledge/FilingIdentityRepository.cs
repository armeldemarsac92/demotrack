using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class FilingIdentityRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal Task LockAsync() => db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    internal Task<bool> HasAffectedEvidenceAsync(ProjectionChange change) =>
        db.ExecuteScalarAsync<bool>(Command("""
            SELECT active AND (
                EXISTS (SELECT FROM ingestion.person_observation p
                        JOIN ingestion.person_registration r USING (observation_id)
                        WHERE p.batch_id = ANY(@Batches))
                OR EXISTS (SELECT FROM ingestion.declaration_observation
                           WHERE batch_id = ANY(@Batches) AND filing_authority IS NOT NULL)
                OR @Scope::text IS NOT NULL AND (
                    EXISTS (SELECT FROM ingestion.registration_withdrawal_channel WHERE source = @Source)
                    OR EXISTS (SELECT FROM ingestion.filing_withdrawal_key WHERE (source, scope, external_id) =
                               (@Source, @Scope, @Key))
                    OR EXISTS (SELECT FROM ingestion.withdrawn_document d
                               WHERE d.source = @Source AND d.withdrawal_key = @Key AND (
                                   EXISTS (SELECT FROM ingestion.filing_catalogue WHERE document_id = d.id)
                                   OR EXISTS (SELECT FROM ingestion.filing_document WHERE document_id = d.id)))
                    OR EXISTS (
                        SELECT FROM ingestion.batch b WHERE b.source = @Source AND (
                            EXISTS (SELECT FROM ingestion.person_observation p
                                    JOIN ingestion.person_registration r USING (observation_id) WHERE p.batch_id = b.id)
                            OR EXISTS (SELECT FROM ingestion.declaration_observation
                                       WHERE batch_id = b.id AND filing_authority IS NOT NULL)))))
            FROM knowledge.declaration_review_window
            """, change));

    internal Task<(string? Origin, string? Pending)> DeliveryAsync(bool acknowledge) =>
        db.QuerySingleAsync<(string?, string?)>(Command("""
            SELECT CASE WHEN count(DISTINCT collection_origin) = 1 THEN min(collection_origin) END,
                   CASE WHEN @acknowledge THEN knowledge.pending_declaration_checks()::text END
            FROM knowledge.filing_recheck
            """, new { acknowledge }));

    internal Task AcknowledgeAsync(string pending) =>
        db.ExecuteAsync(Command("SELECT knowledge.complete_declaration_checks(@pending::jsonb)", new { pending }));

    internal Task<IEnumerable<FilingIdentity.Witness>> WitnessesAsync(Guid[]? aliases) =>
        db.QueryAsync<FilingIdentity.Witness>(Command("""
            SELECT i.canonical_id AS "CanonicalId", i.alias_id AS "AliasId",
                   i.canonical_observation_id AS "RegistrationId", i.alias_observation_id AS "AuthorId",
                   i.declaration_observation_id AS "DeclarationId", i.reference_id AS "ReferenceId",
                   i.index_document_id AS "IndexDocumentId", i.statement_document_id AS "StatementDocumentId",
                   i.is_primary AS "IsPrimary", i.has_mandate AS "HasMandate", i.profile_url AS "ProfileUrl",
                   i.dossier_url AS "DossierUrl", i.registered_name AS "RegisteredName", i.declared_name AS "DeclaredName",
                   i.register_authority AS "RegisterAuthority", i.filing_authority AS "FilingAuthority",
                   actor.sha256 NOT IN (declaration.sha256, directory.sha256, statement.sha256) AS "DistinctDocuments",
                   registration.profile_authority AS "ProfileAuthority"
            FROM knowledge.filing_inputs i
            JOIN ingestion.person_registration registration ON registration.observation_id = i.canonical_observation_id
            JOIN ingestion.document actor ON actor.id = i.canonical_document_id
            JOIN ingestion.document declaration ON declaration.id = i.export_document_id
            JOIN ingestion.document directory ON directory.id = i.index_document_id
            JOIN ingestion.document statement ON statement.id = i.statement_document_id
            WHERE @aliases::uuid[] IS NULL OR i.alias_id = ANY(@aliases)
            """, new { aliases }));

    internal Task RecordAsync(FilingIdentity.Decision[] decisions, Guid[]? aliases, string origin, string? collectedBy) =>
        db.ExecuteAsync(Command(Record, new
        {
            aliases,
            origin,
            collectedBy,
            claims = decisions.Select(d => d.Proof.RegistrationId).ToArray(),
            authors = decisions.Select(d => d.Proof.AuthorId).ToArray(),
            owners = decisions.Select(d => d.Proof.CanonicalId).ToArray(),
            subjects = decisions.Select(d => d.Proof.AliasId).ToArray(),
            declarations = decisions.Select(d => d.Proof.DeclarationId).ToArray(),
            references = decisions.Select(d => d.Proof.ReferenceId).ToArray(),
            indexes = decisions.Select(d => d.Proof.IndexDocumentId).ToArray(),
            statements = decisions.Select(d => d.Proof.StatementDocumentId).ToArray(),
            states = decisions.Select(d => d.State).ToArray()
        }));

    // Keep the historical fingerprint encoding so that an unchanged
    // reconstruction does not manufacture another transition.
    private const string Record = """
        WITH pieces AS MATERIALIZED (
            SELECT *, jsonb_build_array(reference_id, declaration_id, statement_id, index_id) AS piece
            FROM unnest(@claims::bigint[], @authors::bigint[], @owners::uuid[], @subjects::uuid[],
                        @declarations::bigint[], @references::text[], @indexes::bigint[], @statements::bigint[], @states::text[])
            AS proofs(claim, decision, claimant, subject, declaration_id, reference_id, index_id, statement_id, state)
        ), proposals AS (
            SELECT claim, decision, claimant, subject, state, min(reference_id) AS reference_id,
                   sha256(convert_to(jsonb_agg(DISTINCT piece ORDER BY piece)::text, 'UTF8')) AS fingerprint
            FROM pieces GROUP BY claim, decision, claimant, subject, state
        ), prior AS (
            SELECT d.claim_observation_id AS claim, d.decision_observation_id AS decision, d.claimant_id AS claimant,
                   d.subject_id AS subject, d.reference_id, d.state, latest.proof_fingerprint AS fingerprint, latest.current_state
            FROM knowledge.identity_candidate d
            LEFT JOIN LATERAL (
                SELECT proof_fingerprint, current_state FROM knowledge.identity_resolution_transition t
                WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
                      (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
                ORDER BY id DESC LIMIT 1
            ) latest ON true
            WHERE d.method = (SELECT method FROM read_model.filing_identity_method) AND d.rule_version = 1
              AND d.state <> 'superseded' AND (@aliases::uuid[] IS NULL OR d.subject_id = ANY(@aliases))
        ), changed AS MATERIALIZED (
            SELECT claim, decision, coalesce(p.claimant, d.claimant) AS claimant, coalesce(p.subject, d.subject) AS subject,
                   coalesce(p.reference_id, d.reference_id) AS reference_id, p.fingerprint, d.state AS before,
                   coalesce(p.state, 'superseded') AS after
            FROM proposals p FULL JOIN prior d USING (claim, decision)
            WHERE (d.state, d.current_state, d.fingerprint, d.reference_id) IS DISTINCT FROM
                  (p.state, p.state, p.fingerprint, p.reference_id)
               OR EXISTS (
                   SELECT FROM pieces s WHERE (s.claim, s.decision) = (p.claim, p.decision) AND NOT EXISTS (
                       SELECT FROM knowledge.current_filing_evidence e
                       WHERE (e.canonical_observation_id, e.alias_observation_id, e.reference_id,
                              e.declaration_observation_id, e.index_document_id, e.xml_document_id) =
                             (s.claim, s.decision, s.reference_id, s.declaration_id, s.index_id, s.statement_id)))
        ), decisions AS (
            INSERT INTO knowledge.identity_candidate (
                method, rule_version, claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, state)
            SELECT method, 1, claim, decision, claimant, subject, reference_id, after
            FROM changed CROSS JOIN read_model.filing_identity_method
            ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
            DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, evaluated_at = clock_timestamp()
            RETURNING method, claim_observation_id, decision_observation_id
        ), transitions AS (
            INSERT INTO knowledge.identity_resolution_transition (
                method, rule_version, claim_observation_id, decision_observation_id, previous_state, current_state,
                proof_fingerprint, origin, proof_collection_origin)
            SELECT method, 1, claim, decision, before, after, fingerprint, @origin, @collectedBy
            FROM changed JOIN decisions ON (claim_observation_id, decision_observation_id) = (claim, decision)
            RETURNING id, claim_observation_id, decision_observation_id
        )
        INSERT INTO knowledge.filing_identity_evidence (
            canonical_observation_id, alias_observation_id, declaration_observation_id, reference_id,
            xml_document_id, index_document_id, transition_id)
        SELECT claim, decision, declaration_id, reference_id, statement_id, index_id, t.id
        FROM pieces JOIN transitions t ON (t.claim_observation_id, t.decision_observation_id) = (claim, decision);
        """;
}
