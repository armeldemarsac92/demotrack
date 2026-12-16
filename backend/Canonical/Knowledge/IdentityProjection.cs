using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityProjection(NpgsqlDataSource dataSource)
{
    internal const string ConsumerName = "canonical_identity";

    public async Task ProjectAsync(ObservationBatchAccepted message, CancellationToken token, long? deliveryGeneration = null)
    {
        if (message.ContractVersion != ObservationBatchAccepted.CurrentVersion)
            throw new InvalidOperationException("Version de l’événement d’import non prise en charge.");

        using var activity = Telemetry.Activities.StartActivity("canonical.project");
        activity?.SetTag("source", message.Source);
        activity?.SetTag("messaging.message.id", message.EventId);

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        CommandDefinition Command(string sql, object parameters) =>
            new(sql, parameters, transaction, cancellationToken: token);

        var parameters = new
        {
            message.EventId,
            message.ImportId,
            message.Source,
            message.Revision,
            message.ContractVersion,
            EventType = ObservationBatchAccepted.EventType,
            SnapshotContractVersion = ObservationSnapshot.ContractVersion
        };

        // A superseded delivery can only receive a receipt. Do not queue it behind
        // the source lock of a long projection. Recheck eligibility after acquiring the lock.
        var (scope, locked) = await connection.QuerySingleOrDefaultAsync<(string?, bool)>(Command("""
            SELECT batch.publication_scope, CASE WHEN EXISTS (
                SELECT FROM ingestion.batch newer
                WHERE newer.source = batch.source AND newer.publication_scope = batch.publication_scope
                  AND newer.revision > batch.revision
            ) THEN false ELSE EXISTS (
                SELECT FROM ingestion.source WHERE key = batch.source FOR NO KEY UPDATE
            ) END
            FROM ingestion.batch AS batch
            JOIN events.event_journal AS journal ON journal.import_id = batch.id
            WHERE batch.source = @Source AND batch.id = @ImportId AND batch.revision = @Revision
              AND batch.contract_version = @SnapshotContractVersion
              AND journal.event_id = @EventId AND journal.event_type = @EventType
              AND journal.source = batch.source AND journal.revision = batch.revision
              AND journal.contract_version = @ContractVersion
            """, parameters));
        if (scope is null)
            throw new InvalidOperationException("Aucun lot accepté ne correspond à l’événement du journal.");

        var edition = new { message.ImportId, message.Source, message.Revision, Scope = scope, Consumer = ConsumerName, message.EventId };
        var (apply, previousImport) = !locked ? default : await connection.QuerySingleAsync<(bool, Guid?)>(Command("""
            SELECT NOT EXISTS (
                SELECT FROM knowledge.published_revision WHERE source = @Source AND scope = @Scope AND revision >= @Revision
            ) AND CASE WHEN @Scope = '' THEN NOT EXISTS (
                SELECT FROM ingestion.batch
                WHERE source = @Source AND publication_scope = '' AND revision > @Revision
            ) ELSE EXISTS (
                SELECT FROM ingestion.source_scope WHERE (source, scope, revision) = (@Source, @Scope, @Revision)
            ) END AND NOT EXISTS (
                SELECT FROM events.consumer_receipts WHERE consumer_name = @Consumer AND event_id = @EventId
            ), (SELECT batch.id FROM knowledge.published_revision AS published
                JOIN ingestion.batch AS batch USING (source, revision)
                WHERE published.source = @Source AND published.scope = @Scope)
            """, edition));
        if (apply)
            await PublishAsync(connection, transaction,
                new PublishedEdition(edition.ImportId, edition.Source, edition.Revision, edition.Scope, previousImport), token);

        await connection.ExecuteAsync(Command("""
            INSERT INTO events.consumer_receipts (consumer_name, event_id, applied_projection_generation)
            VALUES (@Consumer, @EventId, @AppliedProjectionGeneration) ON CONFLICT DO NOTHING
            """, new { Consumer = ConsumerName, message.EventId, AppliedProjectionGeneration = apply ? deliveryGeneration : null }));

        await transaction.CommitAsync(token);
        activity?.SetTag("demotrack.projection.applied", apply);
    }

    public Task<bool> RebuildAsync(string source, CancellationToken token) => RebuildAsync(source, null, token);

    internal Task<bool> RebuildLegalUnitAsync(string siren, CancellationToken token)
    {
        if (!EntrepriseConnector.IsSiren(siren))
            throw new ArgumentException("Un SIREN valide de neuf chiffres est requis.", nameof(siren));

        return RebuildAsync(EntrepriseConnector.Source, siren, token);
    }

    private async Task<bool> RebuildAsync(string source, string? scope, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // Read the published revision after acquiring the same lock as delivery and withdrawal.
        // An accepted edition can still be waiting for its first delivery.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT revision FROM ingestion.source WHERE key = @source FOR NO KEY UPDATE",
            new { source }, transaction, cancellationToken: token));
        var editions = (await connection.QueryAsync<PublishedEdition>(new CommandDefinition("""
            SELECT live.id AS "ImportId", live.source AS "Source", live.revision AS "Revision", live.scope AS "Scope",
                   live.id AS "PreviousImport"
            FROM knowledge.maintained_batch live
            LEFT JOIN ingestion.overlapping_edition edition ON edition.id = live.id
            WHERE live.source = @source AND (CAST(@scope AS text) IS NULL OR live.scope = @scope)
              AND edition.replayable IS NOT FALSE
            ORDER BY live.scope
            """, new { source, scope }, transaction, cancellationToken: token))).AsList();
        foreach (var edition in editions)
            await PublishAsync(connection, transaction, edition, token);

        // Cross-scope proofs must see all editions, including the last one.
        var (careers, citations) = scope is not null ? (false, false) : await connection.QuerySingleAsync<(bool, bool)>(new CommandDefinition("""
            SELECT knowledge.rebuild_lobbying_proofs(@source), knowledge.rebuild_document_citations(@source)
            """, new { source }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return editions.Count != 0 || careers || citations;
    }

    private sealed record PublishedEdition(Guid ImportId, string Source, long Revision, string Scope, Guid? PreviousImport);

    private static async Task PublishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PublishedEdition edition, CancellationToken token)
    {
        // Keep the receipt and all writes atomic. Each set operation has its own ordinary command timeout.
        foreach (var sql in Projection)
            await connection.ExecuteAsync(new CommandDefinition(sql, edition, transaction, cancellationToken: token));
    }

    private static readonly string[] Projection =
    [
        """
        WITH identity_keys AS (
            SELECT kind, source_entity_id,
                   left(encode(sha256(convert_to(jsonb_build_array(
                       'demotrack.identity.v1', @Source, kind, source_entity_id
                   )::text, 'UTF8')), 'hex'), 32) AS uuid_hex
            FROM knowledge.identity_observation
            WHERE batch_id = @ImportId
        )
        INSERT INTO knowledge.identity (id, source, kind, source_entity_id)
        -- Retain the stable version 8 UUID for the same source identity.
        SELECT overlay(overlay(uuid_hex placing '8' from 13) placing '8' from 17)::uuid,
               @Source, kind, source_entity_id
        FROM identity_keys
        ON CONFLICT (source, kind, source_entity_id) DO NOTHING;

        -- Match each accepted key once, even when the new source is absent from table statistics.
        INSERT INTO knowledge.identity_evidence (observation_id, entity_id)
        SELECT detail.observation_id, identity.id
        FROM knowledge.identity_observation AS detail
        CROSS JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, detail.kind, detail.source_entity_id)
            LIMIT 1
        ) AS identity
        WHERE detail.batch_id = @ImportId
        ON CONFLICT (observation_id) DO NOTHING;
        """,
        """
        INSERT INTO knowledge.position (
            observation_id, person_id, organization_id, employer_person_id, employer_position_observation_id)
        SELECT position.observation_id, person.id, organization.id, employer.id, mandate.observation_id
        FROM ingestion.position_observation AS position
        CROSS JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, 'person', position.person_key)
            LIMIT 1
        ) AS person
        LEFT JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, 'organization', position.organization_key)
            LIMIT 1
        ) AS organization ON true
        LEFT JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, 'person', position.employer_person_key)
            LIMIT 1
        ) AS employer ON true
        LEFT JOIN LATERAL (
            SELECT id FROM ingestion.observation
            WHERE (batch_id, external_id) = (position.batch_id, position.employer_position_key)
            LIMIT 1
        ) AS reference ON true
        LEFT JOIN ingestion.position_observation AS mandate ON mandate.observation_id = reference.id
            AND mandate.person_key = position.employer_person_key AND mandate.organization_key = position.organization_key
        WHERE position.batch_id = @ImportId
          AND (position.organization_key IS NULL OR organization.id IS NOT NULL)
          AND (position.employer_person_key IS NULL OR employer.id IS NOT NULL)
          AND (position.employer_position_key IS NULL OR mandate.observation_id IS NOT NULL)
        ON CONFLICT (observation_id) DO NOTHING;

        INSERT INTO knowledge.declaration (observation_id, person_id)
        SELECT filing.observation_id, person.id
        FROM ingestion.declaration_observation AS filing
        CROSS JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, 'person', filing.person_key)
            LIMIT 1
        ) AS person
        WHERE filing.batch_id = @ImportId
        ON CONFLICT (observation_id) DO NOTHING;

        INSERT INTO knowledge.relationship (observation_id, subject_id, object_id)
        SELECT link.observation_id, child.id, parent.id
        FROM ingestion.relationship_observation link
        CROSS JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, 'organization', link.subject_key)
            LIMIT 1
        ) AS child
        CROSS JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) = (@Source, 'organization', link.object_key)
            LIMIT 1
        ) AS parent
        WHERE link.batch_id = @ImportId
        ON CONFLICT (observation_id) DO NOTHING;
        """,
        """
        -- A missing field is not a correction. Only an explicit change of author
        -- or a row reassigned to another person invalidates a verified declaration.
        UPDATE knowledge.document_support AS s SET withdrawn_at = transaction_timestamp(), approved = NULL
        FROM ingestion.position_observation AS original
        JOIN ingestion.observation AS proof ON proof.id = original.observation_id
        JOIN ingestion.person_observation AS author
            ON (author.batch_id, author.source_entity_id) = (original.batch_id, original.person_key)
        WHERE @Scope = '' AND s.source = @Source AND s.withdrawn_at IS NULL
          AND s.original_observation_id = original.observation_id AND (
              EXISTS (SELECT FROM ingestion.person_observation AS current
                      WHERE (current.batch_id, current.source_entity_id) = (@ImportId, original.person_key)
                        AND (current.given_name, current.family_name) IS DISTINCT FROM (author.given_name, author.family_name))
              OR EXISTS (SELECT FROM ingestion.observation AS row
                         JOIN ingestion.position_observation AS current ON current.observation_id = row.id
                         WHERE (row.batch_id, row.external_id) = (@ImportId, proof.external_id)
                           AND current.person_key <> original.person_key));

        DELETE FROM knowledge.reconciliation_candidate_evidence AS entry
        USING ingestion.observation AS observed, ingestion.batch AS batch
        WHERE entry.observation_id = observed.id AND observed.batch_id = batch.id
          AND entry.target_kind IN ('person', 'organization', 'concept', 'episode')
          AND entry.visibility_scope = 'public'
          AND (batch.source, batch.publication_scope) = (@Source, @Scope)
          AND batch.revision = (
              SELECT revision FROM knowledge.published_revision WHERE source = @Source AND scope = @Scope
          );

        DELETE FROM read_model.projected_relationship
        WHERE source = @Source AND revision = (
            SELECT revision FROM knowledge.published_revision WHERE source = @Source AND scope = @Scope
        );
        DELETE FROM read_model.projected_position
        WHERE source = @Source AND revision = (
            SELECT revision FROM knowledge.published_revision WHERE source = @Source AND scope = @Scope
        );
        DELETE FROM read_model.projected_identity
        WHERE source = @Source AND revision = (
            SELECT revision FROM knowledge.published_revision WHERE source = @Source AND scope = @Scope
        );

        -- Delete the previous projection first. Scoped proof checks need the incoming
        -- revision while inserting its rows, in the same transaction as the receipt.
        INSERT INTO knowledge.scope_projection (source, scope, revision)
        SELECT @Source, @Scope, @Revision WHERE @Scope <> ''
        ON CONFLICT (source, scope) DO UPDATE SET revision = EXCLUDED.revision;
        """,
        """
        -- A second window can supply a still-valid proof for a revoked stock entry.
        DELETE FROM read_model.projected_identity previous
        USING knowledge.identity_evidence evidence, ingestion.observation incoming
        WHERE EXISTS (SELECT FROM ingestion.overlapping_edition WHERE id = @ImportId AND replayable)
          AND previous.source = @Source AND incoming.batch_id = @ImportId
          AND evidence.observation_id = incoming.id AND evidence.entity_id = previous.entity_id
          AND NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = previous.observation_id);

        INSERT INTO read_model.projected_identity (
            entity_id, kind, display_name, normalized_name, observation_id, external_id, source_record_id,
            source, source_entity_id, revision, document_id, document_key)
        SELECT evidence.entity_id, detail.kind, btrim(detail.display_name), detail.normalized_name, observation.id,
               observation.external_id, observation.source_record_id, @Source, detail.source_entity_id, @Revision,
               document.id, document.external_id
        FROM knowledge.identity_observation AS detail
        JOIN knowledge.identity_evidence AS evidence ON evidence.observation_id = detail.observation_id
        CROSS JOIN LATERAL (
            SELECT id, external_id, source_record_id FROM ingestion.public_observation
            WHERE id = detail.observation_id LIMIT 1
        ) AS observation
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE detail.batch_id = @ImportId AND (batch.publication_mode <> 'overlapping' OR NOT EXISTS (
            SELECT FROM read_model.projected_identity previous WHERE previous.entity_id = evidence.entity_id
        ));

        SELECT read_model.project_nominal_decisions(@ImportId)
        WHERE EXISTS (SELECT FROM ingestion.nominal_decision_observation WHERE batch_id = @ImportId);
        """,
        """
        INSERT INTO read_model.projected_position (
            observation_id, person_id, organization_id, source, revision, document_id, document_key, external_id, source_record_id,
            employer_person_id, employer_position_observation_id)
        SELECT position.observation_id, position.person_id, position.organization_id,
               @Source, @Revision, document.id, document.external_id, observation.external_id, observation.source_record_id,
               position.employer_person_id, position.employer_position_observation_id
        FROM ingestion.position_observation AS detail
        JOIN knowledge.position AS position ON position.observation_id = detail.observation_id
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id
        LEFT JOIN read_model.projected_identity AS organization ON organization.entity_id = position.organization_id
        CROSS JOIN LATERAL (
            SELECT id, external_id, source_record_id FROM ingestion.public_observation
            WHERE id = detail.observation_id LIMIT 1
        ) AS observation
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE detail.batch_id = @ImportId
          AND (detail.organization_key IS NULL OR organization.entity_id IS NOT NULL);
        """,
        """
        INSERT INTO read_model.projected_relationship (
            observation_id, subject_id, object_id, source, revision, document_id, document_key, external_id, source_record_id)
        SELECT link.observation_id, link.subject_id, link.object_id, @Source, @Revision, document.id,
               document.external_id, proof.external_id, proof.source_record_id
        FROM ingestion.relationship_observation detail
        JOIN knowledge.relationship link USING (observation_id)
        JOIN read_model.projected_identity child ON child.entity_id = link.subject_id
        JOIN read_model.projected_identity parent ON parent.entity_id = link.object_id
        JOIN ingestion.observation proof ON proof.id = link.observation_id AND proof.visibility = 'public'
        JOIN ingestion.batch batch ON batch.id = detail.batch_id
        JOIN ingestion.document document ON document.id = batch.document_id
        WHERE detail.batch_id = @ImportId;

        INSERT INTO knowledge.source_projection (source, revision)
        SELECT @Source, @Revision WHERE @Scope = ''
        ON CONFLICT (source) DO UPDATE SET revision = EXCLUDED.revision;

        -- A replacement revision is absent from the previous statistics until commit.
        DO $projection$
        BEGIN
            IF EXISTS (
                SELECT FROM pg_stat_xact_user_tables AS changes
                JOIN pg_class AS relation ON relation.oid = changes.relid
                WHERE changes.relid IN ('read_model.projected_identity'::regclass, 'read_model.projected_position'::regclass)
                  AND changes.n_tup_ins > current_setting('autovacuum_analyze_threshold')::integer
                      + greatest(relation.reltuples, 0) * current_setting('autovacuum_analyze_scale_factor')::real
            ) THEN
                -- Candidate blocks join both the incoming roles and their proofs before autovacuum may see them.
                ANALYZE ingestion.observation (id), ingestion.position_observation (batch_id, temporal_status),
                        ingestion.person_observation (batch_id, source_entity_id),
                        ingestion.organization_observation (batch_id, source_entity_id), ingestion.withdrawal,
                        read_model.projected_identity, read_model.projected_position, read_model.projected_relationship;
            END IF;
        END $projection$;
        """,
        """
        SELECT knowledge.reconcile_provider_people(@Source) WHERE @Scope = '';
        SELECT knowledge.recheck_provider_links('observation_batch') WHERE @Scope = '';
        SELECT knowledge.index_candidates(@ImportId);
        SELECT knowledge.index_assignments(@ImportId, @PreviousImport);
        SELECT knowledge.reconcile_assignments(array_agg(DISTINCT proof.office))
        FROM knowledge.attachment_claim item
        JOIN ingestion.assignment_proof proof ON proof.observation_id = item.claim
        WHERE item.batch_id = @ImportId HAVING count(*) > 0;

        SELECT knowledge.refresh_legal_units(ARRAY[@ImportId, CAST(@PreviousImport AS uuid)],
            NULLIF(@ImportId, CAST(@PreviousImport AS uuid)));

        SELECT knowledge.refresh_lobbying_client_relations(unit.siren)
        FROM ingestion.legal_unit_observation AS unit
        WHERE unit.batch_id = @ImportId AND EXISTS (
            SELECT FROM ingestion.lobbying_client_observation AS client
            WHERE client.identifier_type = 'SIREN' AND client.identifier = unit.siren);

        SELECT knowledge.reconcile_mandates(ARRAY[CASE WHEN NOT EXISTS (
            SELECT FROM knowledge.registry_followup job
            JOIN events.event_journal event USING (event_id)
            WHERE job.kind = 'careers' AND event.import_id = @ImportId AND @ImportId IS DISTINCT FROM @PreviousImport
        ) THEN @ImportId END, CAST(@PreviousImport AS uuid)]);
        """,
        """
        SELECT read_model.refresh_declared_employment_graph_keys(@ImportId) WHERE @Source = 'hatvp';

        SELECT CASE WHEN @Scope = '' THEN read_model.refresh_source_graph_edges(@Source)
                    ELSE read_model.refresh_scoped_graph_edges(@Source, @Revision,
                        (SELECT revision FROM ingestion.batch WHERE id = @PreviousImport))
               END
        FROM knowledge.published_revision
        WHERE (source, scope, revision) = (@Source, @Scope, @Revision) AND visible;
        """
    ];
}
