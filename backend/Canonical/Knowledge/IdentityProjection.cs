using System.Diagnostics;
using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityProjection(NpgsqlDataSource dataSource)
{
    internal const string ConsumerName = "canonical_identity";

    public async Task<bool> PublishHatvpParliamentChecksAsync(CollectionLease? lease, CancellationToken token,
        bool rebuild = false, string? origin = null)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.project");
        activity?.SetTag("source", CanonicalHatvpParliamentIdentity.Source);
        activity?.SetTag("demotrack.projection.rebuild", rebuild);
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await CanonicalHatvpParliamentIdentity.LockInputsAsync(connection, transaction, lease, token);
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT FROM ingestion.hatvp_parliament_index WHERE source = @Source)
                """, new { CanonicalHatvpParliamentIdentity.Source }, transaction, cancellationToken: token)))
            return false;

        var reason = rebuild ? "rebuild_repair" : origin ?? (lease is null ? "manual_proof_publication" : null);
        if (reason is not null)
            await connection.ExecuteAsync(new CommandDefinition("SELECT set_config('demotrack.fact_origin', @reason, true)",
                new { reason }, transaction, cancellationToken: token));

        var subjects = await ProviderIdentityProjection.PublishHatvpParliamentChecksAsync(connection, transaction, token, rebuild);
        if (subjects.Length != 0)
        {
            var government = await GovernmentIdentityProjection.RecheckParliamentarySubjectsAsync(
                connection, transaction, subjects, token);
            await LobbyingDocumentaryIdentityProjection.RefreshParliamentaryProofChangesAsync(connection, transaction,
                government.RequiresDependentRecheck, parliamentaryChange: true, token);
        }
        await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token);
        await DatedPositionFacts.RefreshPendingAsync(connection, transaction, token);

        await transaction.CommitAsync(token);
        return true;
    }

    public async Task ProjectAsync(ObservationBatchAccepted message, CancellationToken token, bool rebuild = false,
        long? deliveryGeneration = null)
    {
        if (message.ContractVersion != ObservationBatchAccepted.CurrentVersion)
        {
            throw new InvalidOperationException("Version de l’événement d’import non prise en charge.");
        }

        var started = Stopwatch.GetTimestamp();
        using var activity = Telemetry.Activities.StartActivity("canonical.project");
        activity?.SetTag("source", message.Source);
        activity?.SetTag("messaging.message.id", message.EventId);

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var parameters = new
        {
            message.EventId,
            message.ImportId,
            message.Source,
            message.Revision,
            message.ContractVersion,
            EventType = ObservationBatchAccepted.EventType,
            Consumer = ConsumerName,
        };

        var batch = await connection.QuerySingleOrDefaultAsync<AcceptedBatch>(new CommandDefinition(
            LockBatchSource, parameters, transaction, cancellationToken: token));
        if (batch is null)
        {
            throw new InvalidOperationException("Aucun lot accepté ne correspond à l’événement du journal.");
        }

        var scope = batch.Scope;
        var publication = scope.Length == 0 ? "source" : "scope";
        activity?.SetTag("demotrack.projection.publication", publication);
        var stateSql = scope.Length == 0 ? """
            SELECT coalesce((SELECT revision FROM knowledge.source_projection WHERE source = @Source), 0) AS Revision,
                   EXISTS (SELECT FROM events.consumer_receipts WHERE consumer_name = @Consumer AND event_id = @EventId) AS Received
            """ : """
            SELECT coalesce((SELECT revision FROM knowledge.scope_projection WHERE source = @Source AND scope = @scope), 0) AS Revision,
                   EXISTS (SELECT FROM events.consumer_receipts WHERE consumer_name = @Consumer AND event_id = @EventId) AS Received
            """;
        var current = await connection.QuerySingleAsync<ProjectionState>(new CommandDefinition(
            stateSql, new { message.Source, message.EventId, Consumer = ConsumerName, scope }, transaction, cancellationToken: token));
        var apply = rebuild ? current.Revision <= message.Revision : current.Revision < message.Revision && !current.Received;
        if (apply)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT set_config('demotrack.projection_event_id', @EventId::text, true),
                       set_config('demotrack.fact_origin', @Origin, true)
                """, new { message.EventId, Origin = rebuild ? "batch_rebuild" : "observation_batch" },
                transaction, cancellationToken: token));
            Guid[] projectedBatchIds = [];
            if (scope.Length != 0)
            {
                await ProjectScopeAsync(connection, transaction, message, scope, current.Revision, token, rebuild);
            }
            else
            {
                // Typed parliamentary imports use the validated edition without rewriting public entities.
                var projectsIdentities = message.Source is not (AssembleeVotes.Source or SenatVotes.Source or SenatAgasConnector.Source);
                if (projectsIdentities)
                    projectedBatchIds = await ProjectIdentitiesAsync(connection, transaction, message, current.Revision, rebuild, token);
                var refreshReferences = projectedBatchIds.Length > 0;
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO knowledge.source_projection (source, revision) VALUES (@Source, @Revision)
                    ON CONFLICT (source) DO UPDATE SET revision = EXCLUDED.revision
                    """, parameters, transaction, cancellationToken: token));
                if (projectsIdentities)
                    await connection.ExecuteAsync(new CommandDefinition("""
                        SELECT read_model.refresh_scoped_identity_projection(@Source, '', @previousRevision)
                        WHERE EXISTS (SELECT FROM knowledge.scope_projection WHERE source = @Source);
                        """, new { message.Source, previousRevision = current.Revision }, transaction, cancellationToken: token));
                if (refreshReferences)
                    await connection.ExecuteAsync(new CommandDefinition(RestoreScopedRepresentatives,
                        transaction: transaction, cancellationToken: token));
                await ExactIdentityResolution.RefreshPublicationAsync(connection, transaction, message.Source, scope, token);

                var nominalAffected = false;
                if (refreshReferences)
                {
                    if (message.Source == EthicsConnector.Source)
                        await NominalDecisionProjection.CaptureCatalogueEditionAsync(connection, transaction,
                            current.Revision, message.Revision, token);
                    nominalAffected = await NominalIdentityResolution.ResolveAsync(connection, transaction, token);
                }
                if (projectsIdentities)
                    await connection.ExecuteAsync(new CommandDefinition("""
                        SELECT read_model.refresh_graph_edges(@Source);
                        SELECT read_model.refresh_career_facts(@Source);
                        """, parameters, transaction, cancellationToken: token));
                await DeclaredParliamentaryEmployment.RefreshPublicationAsync(connection, transaction,
                    message.Source, message.Revision, current.Revision, rebuild, token);
                var parliamentarySubjects = await ProviderIdentityProjection.RefreshHatvpParliamentAsync(
                    connection, transaction, message.Source, token, rebuild);
                var governmentAffected = await GovernmentIdentityProjection.RefreshPublicationAsync(connection, transaction,
                    message, scope, current.Revision, refreshReferences, parliamentarySubjects, token, rebuild);
                await SenateBiographyIdentityProjection.RefreshAsync(connection, transaction, message.Source, token);
                await LobbyingDocumentaryIdentityProjection.RefreshPublicationAsync(connection, transaction, message, scope,
                    current.Revision, nominalAffected || parliamentarySubjects.Length != 0 || governmentAffected, token, rebuild);
            }
            await OfficialHolderIdentityProjection.RefreshAsync(connection, transaction, message.Source, token);
            await OfficialPositionAffiliationRule.RefreshPublicationAsync(connection, transaction, message, scope, token);
            await AssemblyHearingIdentityProjection.RefreshAsync(connection, transaction, message.Source, scope, token);
            if (message.Source is DilaConnector.Source or LobbyingConnector.Source or EntrepriseConnector.Source
                or HatvpConnector.Source or CanonicalBodaccMandates.Source)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    IdentityResolution.Lock + """

                    SELECT knowledge.refresh_organization_registrations(@siren) WHERE @Source IN ('dila', 'entreprises');
                    SELECT knowledge.refresh_lobbying_client_relations(@siren) WHERE @Source IN ('lobbying', 'entreprises');
                    SELECT knowledge.refresh_corporate_mandate_organizations(@positionKey, @siren)
                    WHERE @Source IN ('hatvp', 'bodacc', 'entreprises');
                    """,
                    new
                    {
                        message.Source,
                        siren = message.Source == EntrepriseConnector.Source ? scope : null,
                        positionKey = message.Source == CanonicalBodaccMandates.Source ? scope : null
                    },
                    transaction, cancellationToken: token));
            }
            var fullRegistry = message.Source == LobbyingConnector.Source && scope.Length == 0;
            var repairsDirectory = rebuild && fullRegistry && await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT FROM knowledge.registry_followup WHERE kind = 'directory')",
                transaction: transaction, cancellationToken: token));
            // The online registry path commits its follow-up requests with its receipt.
            if (repairsDirectory || (!current.Received && (rebuild || !fullRegistry)))
                await EnrichmentAdmission.QueueAsync(connection, transaction, message, current.Revision, projectedBatchIds, rebuild, token);
            if (repairsDirectory)
                await connection.ExecuteAsync(new CommandDefinition("DELETE FROM knowledge.registry_followup WHERE kind = 'directory'",
                    transaction: transaction, cancellationToken: token));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO knowledge.batch_publication (batch_id) VALUES (@ImportId)
                ON CONFLICT (batch_id) DO NOTHING
                """, parameters, transaction, cancellationToken: token));
            await NamedDocumentCitationRule.RefreshPublicationAsync(connection, transaction, message.Source, scope, rebuild, token);
            await CabinetPositionCorroboration.RefreshSourceAsync(connection, transaction, message.Source, scope, token);
            if (rebuild)
                await connection.ExecuteAsync(new CommandDefinition(
                    "SELECT knowledge.rebuild_dated_official_position_facts(@ImportId);", parameters,
                    transaction, cancellationToken: token));
            else
                await DatedPositionFacts.RefreshEditionAsync(connection, transaction, message.Source, message.Revision,
                    current.Revision, token);
        }

        if (!rebuild)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO events.consumer_receipts (consumer_name, event_id, applied_projection_generation)
                VALUES (@Consumer, @EventId, @AppliedProjectionGeneration) ON CONFLICT DO NOTHING
                """, new
            {
                parameters.Consumer,
                message.EventId,
                AppliedProjectionGeneration = apply ? deliveryGeneration : null
            }, transaction, cancellationToken: token));
        }

        await transaction.CommitAsync(token);
        activity?.SetTag("demotrack.projection.applied", apply);
        if (apply)
        {
            TagList tags = new() { { "source", message.Source }, { "publication", publication }, { "rebuild", rebuild } };
            Telemetry.ProjectionDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
            if (!rebuild)
                Telemetry.ProjectionQueueDelay.Record(batch.QueueDelaySeconds, tags);
        }
    }

    private static async Task ProjectScopeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, long previousRevision, CancellationToken token, bool rebuild)
    {
        var parameters = new { message.ImportId, message.Source, message.Revision, scope, previousRevision };
        await connection.ExecuteAsync(new CommandDefinition(WriteKnowledge + RemoveScopedProjection + PublishFacts,
            parameters, transaction, cancellationToken: token));

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO knowledge.scope_projection (source, scope, revision) VALUES (@Source, @scope, @Revision)
            ON CONFLICT (source, scope) DO UPDATE SET revision = EXCLUDED.revision;
            SELECT read_model.refresh_scoped_identity_projection(@Source, @scope, @previousRevision);
            """, parameters, transaction, cancellationToken: token));
        await ExactIdentityResolution.RefreshPublicationAsync(connection, transaction, message.Source, scope, token);

        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT read_model.refresh_scoped_graph_edges(@Source, @Revision, @previousRevision)
            WHERE EXISTS (
                SELECT FROM ingestion.batch AS batch
                JOIN ingestion.batch_coverage AS coverage ON coverage.batch_id = batch.id
                WHERE batch.source = @Source AND batch.revision IN (@Revision, @previousRevision)
                  AND coverage.kind IN ('position', 'relationship') AND coverage.observed > 0
            );
            SELECT read_model.refresh_scoped_career_facts(@Source, @Revision, @previousRevision)
            WHERE EXISTS (
                SELECT FROM ingestion.batch AS batch
                JOIN ingestion.batch_coverage AS coverage ON coverage.batch_id = batch.id
                WHERE batch.source = @Source AND batch.revision IN (@Revision, @previousRevision)
                  AND coverage.kind = 'position' AND coverage.observed > 0
            );
            """, parameters, transaction, cancellationToken: token));

        var nominalChangesStaged = await NominalDecisionProjection.StageScopeAsync(connection, transaction,
            message.ImportId, message.Source, scope, message.Revision, previousRevision, token);
        var nominalAffected = nominalChangesStaged && await NominalIdentityResolution.ResolveAsync(connection, transaction, token);
        var governmentAffected = await GovernmentIdentityProjection.RefreshPublicationAsync(connection, transaction,
            message, scope, previousRevision, nominalChangesStaged, [], token);
        await LobbyingDocumentaryIdentityProjection.RefreshPublicationAsync(connection, transaction,
            message, scope, previousRevision, nominalAffected || governmentAffected, token, rebuild);
    }

    private static async Task<Guid[]> ProjectIdentitiesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, long current, bool rebuild, CancellationToken token)
    {
        var batches = (await connection.QueryAsync<ProjectionBatch>(new CommandDefinition(
            ProjectionPlan, new { message.Source, message.Revision, Current = current, rebuild },
            transaction, cancellationToken: token))).AsList();
        if (batches.Count == 0)
            return [];

        await connection.ExecuteAsync(new CommandDefinition("""
            CREATE TEMP TABLE removed_source_representative (id uuid PRIMARY KEY) ON COMMIT DROP;
            """, transaction: transaction, cancellationToken: token));
        var nominalStarted = false;
        foreach (var batch in batches)
        {
            var parameters = new { batch.ImportId, message.Source, batch.Revision, scope = "" };
            using (Telemetry.Activities.StartActivity("canonical.consolidate"))
            {
                await connection.ExecuteAsync(new CommandDefinition(WriteKnowledge, parameters, transaction, cancellationToken: token));
            }

            if (batch.Mode == "snapshot")
            {
                await connection.ExecuteAsync(new CommandDefinition(RemoveSourceProjection + PublishSourceIdentities + PublishFacts,
                    parameters, transaction, cancellationToken: token));
            }
            if (!nominalStarted)
            {
                await NominalDecisionProjection.BeginAsync(connection, transaction, token);
                nominalStarted = true;
            }
            await NominalDecisionProjection.ApplyBatchAsync(connection, transaction, batch.ImportId,
                message.Source, batch.Revision, batch.Mode, batch.BaselineId, batch.BaselineRevision, token);
        }
        return batches.Select(batch => batch.ImportId).ToArray();
    }

    private const string LockBatchSource = """
        SELECT batch.publication_scope AS Scope,
               greatest(0, extract(epoch FROM statement_timestamp() - journal.occurred_at))::double precision AS QueueDelaySeconds
        FROM ingestion.source source
        JOIN ingestion.batch batch ON batch.source = source.key
        JOIN events.event_journal journal ON journal.import_id = batch.id
        WHERE source.key = @Source AND batch.id = @ImportId AND batch.revision = @Revision
          AND journal.event_id = @EventId AND journal.event_type = @EventType
          AND journal.source = batch.source AND journal.revision = batch.revision
          AND journal.contract_version = @ContractVersion
        FOR NO KEY UPDATE OF source
        """;

    private sealed record AcceptedBatch(string Scope, double QueueDelaySeconds);
    private sealed record ProjectionState(long Revision, bool Received);
    private sealed record ProjectionBatch(Guid ImportId, long Revision, string Mode, Guid BaselineId, long BaselineRevision);

    // A replacement snapshot resets the projection. Earlier feeds can still cover dates outside its window.
    private const string ProjectionPlan = """
        WITH baseline AS (
            SELECT id, revision FROM ingestion.batch
            WHERE source = @Source AND publication_scope = '' AND publication_mode = 'snapshot' AND revision <= @Revision
            ORDER BY revision DESC LIMIT 1
        )
        SELECT batch.id AS ImportId, batch.revision, batch.publication_mode AS Mode,
               baseline.id AS BaselineId, baseline.revision AS BaselineRevision
        FROM ingestion.batch AS batch
        CROSS JOIN baseline
        WHERE batch.source = @Source AND batch.publication_scope = '' AND batch.revision <= @Revision AND (
            (batch.id = baseline.id AND (@rebuild OR baseline.revision > @Current))
            OR (batch.publication_mode = 'stock_articles' AND batch.jorf_stock_article_base_id = baseline.id
                AND (@rebuild OR baseline.revision > @Current OR batch.revision > @Current)
                AND NOT EXISTS (
                    SELECT FROM ingestion.batch AS newer
                    WHERE newer.source = batch.source AND newer.publication_scope = ''
                      AND newer.publication_mode = 'snapshot' AND newer.revision > baseline.revision
                ))
            OR (batch.publication_mode = 'incremental'
                AND (@rebuild OR baseline.revision > @Current OR batch.revision > @Current))
        )
        ORDER BY CASE batch.publication_mode WHEN 'snapshot' THEN 0 WHEN 'stock_articles' THEN 1 ELSE 2 END,
                 batch.revision
        """;

    private const string WriteKnowledge = """
        WITH identity_keys AS (
            SELECT detail.kind, detail.source_entity_id,
                   left(encode(sha256(convert_to(jsonb_build_array(
                       'demotrack.identity.v1', @Source, detail.kind, detail.source_entity_id
                   )::text, 'UTF8')), 'hex'), 32) AS uuid_hex
            FROM knowledge.identity_observation AS detail
            WHERE detail.batch_id = @ImportId
        )
        INSERT INTO knowledge.identity (id, source, kind, source_entity_id)
        -- Keep the UUID stable across rebuilds and mark it as custom version 8.
        SELECT overlay(overlay(uuid_hex placing '8' from 13) placing '8' from 17)::uuid,
               @Source, kind, source_entity_id
        FROM identity_keys
        ON CONFLICT (source, kind, source_entity_id) DO NOTHING;

        INSERT INTO knowledge.identity_evidence (observation_id, entity_id)
        SELECT detail.observation_id, identity.id
        FROM knowledge.identity_observation detail
        JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @Source AND kind = detail.kind AND source_entity_id = detail.source_entity_id
            LIMIT 1
        ) AS identity ON true
        WHERE detail.batch_id = @ImportId
        ON CONFLICT (observation_id) DO NOTHING;

        INSERT INTO knowledge.position (
            observation_id, person_id, organization_id, employer_person_id, employer_position_observation_id)
        SELECT position.observation_id, person.id, organization.id, employer.id, mandate.observation_id
        FROM ingestion.position_observation position
        JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @Source AND kind = 'person' AND source_entity_id = position.person_key
            LIMIT 1
        ) AS person ON true
        LEFT JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @Source AND kind = 'organization' AND source_entity_id = position.organization_key
            LIMIT 1
        ) AS organization ON true
        LEFT JOIN knowledge.identity AS employer
            ON employer.source = @Source AND employer.kind = 'person' AND employer.source_entity_id = position.employer_person_key
        LEFT JOIN ingestion.observation AS mandate_evidence
            ON mandate_evidence.batch_id = position.batch_id AND mandate_evidence.external_id = position.employer_position_key
        LEFT JOIN ingestion.position_observation AS mandate
            ON mandate.observation_id = mandate_evidence.id AND mandate.person_key = employer.source_entity_id
        WHERE position.batch_id = @ImportId AND (position.organization_key IS NULL OR organization.id IS NOT NULL)
        ON CONFLICT (observation_id) DO NOTHING;

        INSERT INTO knowledge.declaration (observation_id, person_id)
        SELECT declaration.observation_id, person.id
        FROM ingestion.declaration_observation AS declaration
        JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @Source AND kind = 'person' AND source_entity_id = declaration.person_key
            LIMIT 1
        ) AS person ON true
        WHERE declaration.batch_id = @ImportId
        ON CONFLICT (observation_id) DO NOTHING;

        INSERT INTO knowledge.relationship (observation_id, subject_id, object_id)
        SELECT relationship.observation_id, subject.id, object.id
        FROM ingestion.relationship_observation relationship
        JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @Source AND kind = 'organization' AND source_entity_id = relationship.subject_key
            LIMIT 1
        ) AS subject ON true
        JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @Source AND kind = 'organization' AND source_entity_id = relationship.object_key
            LIMIT 1
        ) AS object ON true
        WHERE relationship.batch_id = @ImportId
        ON CONFLICT (observation_id) DO NOTHING;

        """;

    private const string RemoveScopedProjection = """
        DELETE FROM read_model.projected_position AS projection
        USING ingestion.batch AS batch, ingestion.observation AS observation
        WHERE batch.source = @Source AND batch.revision = @previousRevision AND batch.publication_scope = @scope
          AND observation.batch_id = batch.id AND projection.observation_id = observation.id;
        DELETE FROM read_model.projected_relationship AS projection
        USING ingestion.batch AS batch, ingestion.observation AS observation
        WHERE batch.source = @Source AND batch.revision = @previousRevision AND batch.publication_scope = @scope
          AND observation.batch_id = batch.id AND projection.observation_id = observation.id;
        """;

    private const string RemoveSourceProjection = """
        DELETE FROM read_model.projected_position AS projection
        USING ingestion.batch AS batch
        WHERE (batch.source, batch.revision) = (projection.source, projection.revision)
          AND projection.source = @Source AND batch.publication_scope = '';
        DELETE FROM read_model.projected_relationship AS projection
        USING ingestion.batch AS batch
        WHERE (batch.source, batch.revision) = (projection.source, projection.revision)
          AND projection.source = @Source AND batch.publication_scope = '';
        WITH removed AS (
            DELETE FROM read_model.projected_identity AS projection
            USING ingestion.batch AS batch
            WHERE (batch.source, batch.revision) = (projection.source, projection.revision)
              AND projection.source = @Source AND batch.publication_scope = ''
            RETURNING projection.entity_id
        )
        INSERT INTO removed_source_representative (id)
        SELECT entity_id FROM removed
        WHERE EXISTS (SELECT FROM knowledge.scope_projection WHERE source = @Source)
        ON CONFLICT DO NOTHING;
        """;

    private const string RestoreScopedRepresentatives = """
        SELECT read_model.refresh_scoped_identity_representatives(ARRAY(
            SELECT removed.id FROM removed_source_representative AS removed
            WHERE NOT EXISTS (SELECT FROM read_model.projected_identity AS present WHERE present.entity_id = removed.id)
        ))
        WHERE EXISTS (SELECT FROM removed_source_representative);
        """;

    private const string PublishSourceIdentities = """
        INSERT INTO read_model.projected_identity AS present (
            entity_id, kind, display_name, normalized_name, observation_id, external_id, source_record_id,
            source, source_entity_id, revision, document_id, document_key)
        SELECT evidence.entity_id, detail.kind, btrim(detail.display_name), detail.normalized_name, observation.id,
               observation.external_id, observation.source_record_id, @Source, detail.source_entity_id, @Revision, document.id, document.external_id
        FROM knowledge.identity_observation AS detail
        JOIN knowledge.identity_evidence AS evidence ON evidence.observation_id = detail.observation_id
        JOIN ingestion.observation AS observation ON observation.id = detail.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE detail.batch_id = @ImportId AND observation.visibility = 'public'
        ON CONFLICT (entity_id) DO UPDATE
        SET display_name = EXCLUDED.display_name, normalized_name = EXCLUDED.normalized_name,
            observation_id = EXCLUDED.observation_id, external_id = EXCLUDED.external_id,
            source_record_id = EXCLUDED.source_record_id, revision = EXCLUDED.revision,
            document_id = EXCLUDED.document_id, document_key = EXCLUDED.document_key
        WHERE EXISTS (SELECT FROM ingestion.public_observation WHERE id = EXCLUDED.observation_id);
        """;

    private const string PublishFacts = """
        INSERT INTO read_model.projected_position (
            observation_id, person_id, organization_id, source, revision, document_id, document_key, external_id, source_record_id,
            employer_person_id, employer_position_observation_id)
        SELECT position.observation_id, position.person_id, position.organization_id,
               @Source, @Revision, document.id, document.external_id, observation.external_id, observation.source_record_id,
               position.employer_person_id, position.employer_position_observation_id
        FROM ingestion.position_observation AS detail
        JOIN knowledge.position AS position ON position.observation_id = detail.observation_id
        JOIN ingestion.observation AS observation ON observation.id = detail.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE detail.batch_id = @ImportId AND observation.visibility = 'public';

        INSERT INTO read_model.projected_relationship (
            observation_id, subject_id, object_id, source, revision, document_id, document_key, external_id, source_record_id)
        SELECT relationship.observation_id, relationship.subject_id, relationship.object_id,
               @Source, @Revision, document.id, document.external_id, observation.external_id, observation.source_record_id
        FROM ingestion.relationship_observation AS detail
        JOIN knowledge.relationship AS relationship ON relationship.observation_id = detail.observation_id
        JOIN ingestion.observation AS observation ON observation.id = detail.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE detail.batch_id = @ImportId AND observation.visibility = 'public';

        """;
}
