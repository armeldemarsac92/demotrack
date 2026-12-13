using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class NominalDecisionProjection
{
    public static async Task ApplyBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid importId, string source, long revision, string mode, Guid baselineId, long baselineRevision,
        long? publishedThroughRevision, CancellationToken token)
    {
        var incremental = mode != "snapshot";
        var parameters = new
        {
            importId,
            source,
            revision,
            incremental,
            baselineId,
            scope = "",
            previousRevision = revision,
            publishedThroughRevision
        };
        if (mode == "stock_articles")
        {
            await connection.ExecuteAsync(new CommandDefinition(SelectStockArticles + ReplaceTouchedDecisions,
                parameters, transaction, cancellationToken: token));
            return;
        }

        if (mode == "incremental")
        {
            if (source == JorfConnector.Source)
            {
                if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                        HasProviderRemovals, parameters, transaction, cancellationToken: token)))
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        CaptureProviderRemovals + CaptureWithdrawnDecisionInputs + QueueWithdrawnCabinetAppointments +
                        QueueProviderRemovalDatedPositions,
                        parameters, transaction, cancellationToken: token));
                }

                if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                        SelectStockArticlesForTextVersions, parameters, transaction, cancellationToken: token)))
                {
                    await connection.ExecuteAsync(new CommandDefinition(ReplaceTouchedDecisions,
                        new { importId = baselineId, source, revision = baselineRevision, incremental },
                        transaction, cancellationToken: token));
                }
            }
            await connection.ExecuteAsync(new CommandDefinition(
                SelectTouchedArticles + AdvanceTextVersions + CaptureCabinetCoverageChanges + ReplaceTouchedDecisions,
                parameters, transaction, cancellationToken: token));
            return;
        }

        await IndexReferencesAsync(connection, transaction, importId, token);
        await connection.ExecuteAsync(new CommandDefinition(
            CaptureScopeClaims + CaptureScopeClaimants + CaptureSourceReferences + CaptureDecisionNames +
            RemoveSnapshot + WriteDecisions + IndexAppointmentDecisions + WriteReferenceClaims + WriteDatedClaims +
            CaptureScopeClaims + CaptureSourceReferences + CaptureDecisionNames,
            parameters, transaction, cancellationToken: token));
    }

    public static async Task<bool> StageScopeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid importId, string source, string scope, long revision, long previousRevision, CancellationToken token)
    {
        var parameters = new { importId, source, scope, revision, previousRevision, incremental = false };
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasScopedNominalWork,
                parameters, transaction, cancellationToken: token)))
            return false;

        await BeginAsync(connection, transaction, token);
        await IndexReferencesAsync(connection, transaction, importId, token);
        await connection.ExecuteAsync(new CommandDefinition(
            CaptureScopeClaims + CaptureScopeClaimants + CaptureScopedDecisions +
            ReplaceScopeClaims + RemoveScopedDecisions + WriteDecisions + IndexAppointmentDecisions + WriteReferenceClaims + WriteDatedClaims +
            CaptureScopeClaims + CaptureScopedDecisions, parameters, transaction, cancellationToken: token));
        return true;
    }

    public static async Task<bool> RefreshWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string scope, string key, CancellationToken token, bool requireAffectedEvidence = false)
    {
        var parameters = new { source, scope, key };
        if (requireAffectedEvidence && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                HasAffectedWithdrawal, parameters, transaction, cancellationToken: token)))
            return false;

        await BeginAsync(connection, transaction, token);
        await connection.ExecuteAsync(new CommandDefinition(
            CaptureWithdrawal + (source == JorfConnector.Source ? QueueWithdrawnCabinetAppointments : ""),
            parameters, transaction, cancellationToken: token));
        if (source == EthicsConnector.Source)
            await connection.ExecuteAsync(new CommandDefinition(CatalogueWithdrawal + CaptureDependentClaims,
                new { scope, key }, transaction, cancellationToken: token));
        return await NominalIdentityResolution.ResolveAsync(connection, transaction, token);
    }

    public static Task CaptureCatalogueEditionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long previousRevision, long revision, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition(CatalogueEdition + CaptureDependentClaims + CaptureMobilityPublication,
            new { previousRevision, revision }, transaction, cancellationToken: token));

    public static async Task BeginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        // Different sources can change the same official reference. Keep candidate updates serial,
        // while observations and source projections continue to be written in parallel.
        await connection.ExecuteAsync(new CommandDefinition(
            IdentityResolution.Lock + """

            CREATE TEMP TABLE nominal_changed_reference (id text PRIMARY KEY) ON COMMIT DROP;
            CREATE TEMP TABLE nominal_changed_name (name text PRIMARY KEY) ON COMMIT DROP;
            CREATE TEMP TABLE nominal_changed_claimant (id uuid PRIMARY KEY) ON COMMIT DROP;
            CREATE TEMP TABLE nominal_touched_article (text_id text, article_id text, PRIMARY KEY (text_id, article_id)) ON COMMIT DROP;
            """, transaction: transaction, cancellationToken: token));
    }

    private static async Task IndexReferencesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid importId, CancellationToken token)
    {
        var rows = await connection.QueryAsync<ReferenceArray>(new CommandDefinition(
            """
            SELECT observation.id, observation.document_references AS References
            FROM ingestion.position_observation AS position
            JOIN ingestion.observation AS observation ON observation.id = position.observation_id
            WHERE position.batch_id = @importId AND observation.visibility = 'public'
              AND observation.observed_on IS NOT NULL AND NOT position.temporal_conflict
              AND (position.temporal_status = 'observed_current' OR (
                   position.temporal_status = 'ended' AND position.effective_from < position.effective_to
                   AND position.effective_from_precision = 'day' AND position.effective_to_precision = 'day'
                   AND position.effective_to <= observation.observed_on
              ))
              AND observation.assertion_kind = 'official_record' AND cardinality(observation.document_references) > 0
            """, new { importId }, transaction, cancellationToken: token));
        var links = rows.SelectMany(row => row.References.Cast<string>().Select(NominalDocumentRule.ReferenceId)
            .OfType<string>().Distinct().Select(reference => (row.Id, Reference: reference))).ToArray();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM ingestion.observation_reference AS reference USING ingestion.observation AS observation
            WHERE observation.batch_id = @importId AND observation.id = reference.observation_id;
            INSERT INTO ingestion.observation_reference (observation_id, reference_id)
            SELECT * FROM unnest(@ids, @references)
            """, new { importId, ids = links.Select(link => link.Id).ToArray(),
                references = links.Select(link => link.Reference).ToArray() },
            transaction, cancellationToken: token));
    }

    private sealed record ReferenceArray(long Id, Array References);

    private const string HasScopedNominalWork = """
        SELECT EXISTS (
            SELECT FROM ingestion.batch AS batch
            JOIN ingestion.nominal_decision_observation AS decision ON decision.batch_id = batch.id
            WHERE batch.source = @source AND batch.publication_scope = @scope
              AND batch.revision IN (@previousRevision, @revision)
            UNION ALL
            SELECT FROM ingestion.position_observation AS position
            JOIN ingestion.observation AS proof ON proof.id = position.observation_id
            WHERE position.batch_id = @importId AND (cardinality(proof.document_references) > 0 OR EXISTS (
                SELECT FROM knowledge.dated_appointment_claim_input AS claim
                WHERE claim.observation_id = position.observation_id
            ))
            UNION ALL
            SELECT FROM ingestion.batch AS batch
            JOIN ingestion.position_observation AS position ON position.batch_id = batch.id
            WHERE batch.source = @source AND batch.publication_scope = @scope AND batch.revision = @previousRevision
              AND (EXISTS (SELECT FROM knowledge.identity_reference_claim AS claim WHERE claim.observation_id = position.observation_id)
                OR EXISTS (SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.observation_id = position.observation_id))
        );
        """;

    private const string CaptureSourceReferences = """
        INSERT INTO nominal_changed_reference (id)
        SELECT DISTINCT reference.id
        FROM read_model.projected_nominal_decision AS decision
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (decision.source, decision.revision)
        CROSS JOIN LATERAL (VALUES (decision.text_id), (decision.article_id),
            (decision.text_id || '#' || NULLIF(decision.article_id, ''))) AS reference(id)
        WHERE decision.source = @source AND batch.publication_scope = '' AND reference.id <> ''
        ON CONFLICT DO NOTHING;
        """;

    private const string CaptureScopedDecisions = """
        WITH decisions AS MATERIALIZED (
            SELECT decision.text_id, decision.article_id, decision.normalized_name, detail.decision_kind
            FROM ingestion.batch AS batch
            JOIN ingestion.nominal_decision_observation AS detail ON detail.batch_id = batch.id
            JOIN read_model.projected_nominal_decision AS decision ON decision.observation_id = detail.observation_id
            WHERE batch.source = @source AND batch.publication_scope = @scope
              AND batch.revision IN (@previousRevision, @revision)
        ), captured_references AS (
            INSERT INTO nominal_changed_reference (id)
            SELECT DISTINCT reference.id
            FROM decisions AS decision
            CROSS JOIN LATERAL (VALUES (decision.text_id), (decision.article_id),
                (decision.text_id || '#' || NULLIF(decision.article_id, ''))) AS reference(id)
            WHERE reference.id <> ''
            ON CONFLICT DO NOTHING
        )
        INSERT INTO nominal_changed_name (name)
        SELECT DISTINCT decision.normalized_name
        FROM decisions AS decision
        WHERE decision.decision_kind = 'fin_fonctions' OR EXISTS (
            SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.normalized_name = decision.normalized_name
        )
        ON CONFLICT DO NOTHING;
        """;

    private const string CaptureScopeClaims = """
        INSERT INTO nominal_changed_reference (id)
        SELECT claim.reference_id
        FROM knowledge.identity_reference_claim AS claim
        JOIN ingestion.observation AS observation ON observation.id = claim.observation_id
        JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
        WHERE claim.source = @source AND batch.source = @source AND batch.publication_scope = @scope
          AND (@scope = '' OR batch.revision IN (@previousRevision, @revision))
        ON CONFLICT DO NOTHING;
        """;

    private const string CaptureScopeClaimants = """
        INSERT INTO nominal_changed_claimant (id)
        SELECT claim.claimant_id
        FROM (
            SELECT claimant_id, observation_id FROM knowledge.identity_reference_claim WHERE source = @source
            UNION
            SELECT claimant_id, observation_id FROM knowledge.dated_appointment_claim WHERE source = @source
        ) AS claim
        JOIN ingestion.observation AS observation ON observation.id = claim.observation_id
        JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
        WHERE batch.source = @source AND batch.publication_scope = @scope
          AND (@scope = '' OR batch.revision IN (@previousRevision, @revision))
        ON CONFLICT DO NOTHING;
        """;

    private const string CatalogueEdition = """
        WITH entries AS MATERIALIZED (
            SELECT batch.revision, proof.external_id, opinion.reference_url, opinion.opinion_on, opinion.category
            FROM ingestion.batch AS batch
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.batch_id = batch.id
            JOIN ingestion.observation_visible_at_source AS proof ON proof.id = opinion.observation_id
            WHERE batch.source = 'ethics' AND batch.revision IN (@previousRevision, @revision)
        ), changed AS (
            (SELECT external_id, reference_url, opinion_on, category FROM entries WHERE revision = @previousRevision
             EXCEPT
             SELECT external_id, reference_url, opinion_on, category FROM entries WHERE revision = @revision)
            UNION
            (SELECT external_id, reference_url, opinion_on, category FROM entries WHERE revision = @revision
             EXCEPT
             SELECT external_id, reference_url, opinion_on, category FROM entries WHERE revision = @previousRevision)
        )
        """;

    private const string CatalogueWithdrawal = """
        WITH changed AS (
            SELECT entry.external_id
            FROM knowledge.source_projection AS projection
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.batch_id = batch.id
            JOIN ingestion.observation AS entry ON entry.id = opinion.observation_id
            WHERE projection.source = 'ethics' AND (
                (@scope = 'observation' AND @key IN (entry.external_id, entry.source_record_id))
                OR (@scope = 'document' AND EXISTS (
                    SELECT FROM ingestion.withdrawn_document AS withdrawal
                    WHERE withdrawal.id = batch.document_id AND withdrawal.source = 'ethics' AND withdrawal.withdrawal_key = @key
                ))
                OR EXISTS (
                    SELECT FROM ingestion.observation_withdrawal_key AS alias
                    WHERE alias.observation_id = entry.id AND (alias.scope, alias.external_id) = (@scope, @key)
                )
            )
        )
        """;

    private const string CaptureDependentClaims = """
        , dependent_entries AS MATERIALIZED (
            SELECT entry.id
            FROM changed
            JOIN knowledge.scope_projection AS projection ON projection.scope = changed.external_id
                AND projection.source = 'hatvp-mobility-opinions'
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
            JOIN ingestion.observation AS entry ON entry.batch_id = batch.id
        ), captured_references AS (
            INSERT INTO nominal_changed_reference (id)
            SELECT DISTINCT claim.reference_id
            FROM dependent_entries AS entry
            JOIN knowledge.identity_reference_claim AS claim ON claim.observation_id = entry.id
            ON CONFLICT DO NOTHING
        )
        INSERT INTO nominal_changed_claimant (id)
        SELECT DISTINCT claim.claimant_id
        FROM dependent_entries AS entry
        JOIN knowledge.dated_appointment_claim AS claim ON claim.observation_id = entry.id
        ON CONFLICT DO NOTHING;
        """;

    // Accepting a catalogue edition temporarily hides the scoped observations, even for entry rows that are unchanged.
    private const string CaptureMobilityPublication = """
        INSERT INTO nominal_changed_claimant (id)
        SELECT DISTINCT claimant_id FROM knowledge.dated_appointment_claim WHERE source = 'hatvp-mobility-opinions'
        ON CONFLICT DO NOTHING;
        """;

    private const string ReplaceScopeClaims = """
        DELETE FROM knowledge.identity_reference_claim AS claim
        USING ingestion.observation AS observation, ingestion.batch AS batch
        WHERE claim.source = @source AND claim.observation_id = observation.id
          AND batch.id = observation.batch_id AND batch.source = @source AND batch.publication_scope = @scope
          AND (@scope = '' OR batch.revision = @previousRevision);

        DELETE FROM knowledge.dated_appointment_claim AS claim
        USING ingestion.observation AS observation, ingestion.batch AS batch
        WHERE claim.source = @source AND claim.observation_id = observation.id
          AND batch.id = observation.batch_id AND batch.source = @source AND batch.publication_scope = @scope
          AND (@scope = '' OR batch.revision = @previousRevision);
        """;

    private const string CaptureDecisionNames = """
        INSERT INTO nominal_changed_name (name)
        SELECT DISTINCT decision.normalized_name
        FROM read_model.projected_nominal_decision AS decision
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (decision.source, decision.revision)
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        WHERE decision.source = @source AND batch.publication_scope = '' AND (detail.decision_kind = 'fin_fonctions' OR EXISTS (
            SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.normalized_name = decision.normalized_name
        ))
        ON CONFLICT DO NOTHING;
        """;

    private const string CaptureTouchedDecisionNames = """
        INSERT INTO nominal_changed_name (name)
        SELECT DISTINCT decision.normalized_name
        FROM nominal_touched_article AS article
        JOIN read_model.projected_nominal_decision AS decision ON decision.text_id = article.text_id
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (decision.source, decision.revision)
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        WHERE decision.source = @source AND batch.publication_scope = ''
          AND ((detail.decision_kind = 'fin_fonctions' AND decision.article_id = article.article_id)
            OR ((decision.article_id = article.article_id OR detail.government_act_silent) AND EXISTS (
                SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.normalized_name = decision.normalized_name
            )))
        ON CONFLICT DO NOTHING;
        """;

    private const string AffectedWithdrawalClaims = """
        WITH claims AS (
            SELECT observation_id, source, reference_id, NULL::uuid AS claimant_id FROM knowledge.identity_reference_claim
            UNION ALL
            SELECT observation_id, source, NULL::text, claimant_id FROM knowledge.dated_appointment_claim
        )
        SELECT claim.reference_id, claim.claimant_id
        FROM claims AS claim
        JOIN read_model.projected_position AS assignment ON assignment.observation_id = claim.observation_id
        JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
        JOIN ingestion.batch AS edition ON edition.id = detail.batch_id
        WHERE claim.source = @source AND EXISTS (
            SELECT FROM (
                SELECT assignment.observation_id
                UNION ALL
                SELECT local.observation_id
                FROM knowledge.identity_evidence AS local
                JOIN ingestion.observation AS endpoint ON (endpoint.id, endpoint.batch_id) = (local.observation_id, edition.id)
                WHERE local.entity_id IN (assignment.person_id, assignment.organization_id)
                UNION ALL
                SELECT representative.observation_id
                FROM read_model.projected_identity AS representative
                JOIN ingestion.batch AS represented ON (represented.source, represented.revision) =
                    (representative.source, representative.revision) AND represented.publication_scope = ''
                WHERE edition.publication_scope = ''
                  AND representative.entity_id IN (assignment.person_id, assignment.organization_id)
            ) AS supporting
            JOIN ingestion.observation AS proof ON proof.id = supporting.observation_id
            JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
            WHERE (@scope = 'document' AND EXISTS (
                      SELECT FROM ingestion.withdrawn_document AS withdrawal
                      WHERE withdrawal.id IN (batch.document_id, linked.document_id)
                        AND withdrawal.source = @source AND withdrawal.withdrawal_key = @key
                  ))
               OR (@scope = 'observation' AND @key IN (proof.external_id, proof.source_record_id))
               OR EXISTS (
                   SELECT FROM ingestion.observation_withdrawal_key AS alias
                   WHERE alias.observation_id = proof.id AND (alias.scope, alias.external_id) = (@scope, @key)
               )
        )
        """;

    private const string AffectedWithdrawalDecisions = """
        SELECT decision.observation_id, decision.subject_id, decision.text_id, decision.article_id,
               decision.normalized_name, detail.decision_kind
        FROM read_model.projected_nominal_decision AS decision
        LEFT JOIN read_model.projected_identity AS subject ON subject.entity_id = decision.subject_id
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        WHERE decision.source = @source AND (
            (@scope = 'document' AND (@key IN (decision.text_id, decision.article_id)
            OR @key = ANY(detail.government_act_article_ids) OR EXISTS (
                SELECT FROM ingestion.withdrawn_document AS withdrawal
                WHERE withdrawal.id IN (decision.document_id, subject.document_id)
                  AND withdrawal.source = @source AND withdrawal.withdrawal_key = @key
            ) OR EXISTS (
                SELECT FROM ingestion.document AS edition
                WHERE decision.source = 'jorf' AND edition.id = decision.document_id
                  AND ingestion.jorf_stock_withdrawal_applies(@key, edition.version, edition.sha256, detail.published_on)
            )))
            OR (@scope = 'observation' AND @key IN (
                decision.external_id, decision.source_record_id, subject.external_id, subject.source_record_id))
            OR EXISTS (
                SELECT FROM ingestion.observation_withdrawal_key AS alias
                WHERE alias.observation_id IN (decision.observation_id, subject.observation_id)
                  AND (alias.scope, alias.external_id) = (@scope, @key)
            )
            OR EXISTS (
                SELECT FROM ingestion.batch AS batch
                JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (batch.id, detail.person_key)
                JOIN ingestion.observation AS endpoint ON endpoint.id = person.observation_id
                WHERE batch.id = detail.batch_id AND batch.publication_scope <> '' AND (
                    (@scope = 'observation' AND @key IN (endpoint.external_id, endpoint.source_record_id))
                    OR EXISTS (
                        SELECT FROM ingestion.observation_withdrawal_key AS alias
                        WHERE alias.observation_id = endpoint.id AND (alias.scope, alias.external_id) = (@scope, @key)
                    )
                    OR (@scope = 'document' AND EXISTS (
                        SELECT FROM ingestion.observation_document AS linked
                        JOIN ingestion.withdrawn_document AS withdrawal ON withdrawal.id = linked.document_id
                        WHERE linked.observation_id IN (decision.observation_id, endpoint.id)
                          AND (withdrawal.source, withdrawal.withdrawal_key) = (@source, @key)
                    ))
                )
            )
        )
        """;

    private const string HasAffectedWithdrawal = "SELECT EXISTS (SELECT FROM (\n" + AffectedWithdrawalClaims +
        ") AS claim UNION ALL SELECT FROM (\n" + AffectedWithdrawalDecisions + ") AS decision);";

    private const string CaptureWithdrawal = "WITH affected AS MATERIALIZED (\n" + AffectedWithdrawalClaims + """
        ), captured_references AS (
            INSERT INTO nominal_changed_reference (id)
            SELECT reference_id FROM affected WHERE reference_id IS NOT NULL
            ON CONFLICT DO NOTHING
        )
        INSERT INTO nominal_changed_claimant (id)
        SELECT claimant_id FROM affected WHERE claimant_id IS NOT NULL
        UNION ALL
        SELECT identity.id FROM knowledge.identity AS identity
        WHERE @source = 'dila' AND @scope = 'observation'
          AND starts_with(@key, 'canonical:person:')
          AND (identity.source, identity.kind, identity.source_entity_id) =
              (@source, 'person', substr(@key, length('canonical:person:') + 1))
        ON CONFLICT DO NOTHING;

        CREATE TEMP TABLE nominal_withdrawn_decision ON COMMIT DROP AS
        """ + "\n" + AffectedWithdrawalDecisions + ";\n" + CaptureWithdrawnDecisionInputs;

    private const string HasProviderRemovals = """
        SELECT EXISTS (SELECT FROM ingestion.jorf_removed_nominal_object WHERE batch_id = @importId);
        """;

    private const string CaptureProviderRemovals = """
        -- Direct references can be waiting for proof even when no decision was projected for the object.
        INSERT INTO nominal_changed_reference (id)
        SELECT DISTINCT object_id
        FROM ingestion.jorf_removed_nominal_object
        WHERE batch_id = @importId
        ON CONFLICT DO NOTHING;

        -- Capture affected projected evidence before article replacement changes the projection.
        CREATE TEMP TABLE nominal_withdrawn_decision ON COMMIT DROP AS
        WITH removals AS MATERIALIZED (
            SELECT object_kind, object_id
            FROM ingestion.jorf_removed_nominal_object
            WHERE batch_id = @importId
        ), affected AS (
            SELECT decision.observation_id
            FROM removals
            JOIN read_model.projected_nominal_decision AS decision
                ON decision.source = @source AND decision.text_id = removals.object_id
            WHERE removals.object_kind IN ('text_structure', 'text_version')
            UNION
            SELECT decision.observation_id
            FROM removals
            JOIN read_model.projected_nominal_decision AS decision
                ON decision.source = @source AND decision.article_id = removals.object_id
            WHERE removals.object_kind = 'article'
            UNION
            -- A removed sibling article can invalidate the signature proof for the complete act.
            SELECT detail.observation_id
            FROM removals
            JOIN ingestion.nominal_decision_observation AS detail
                ON detail.government_act_article_ids @> ARRAY[removals.object_id] AND detail.government_act_silent
            WHERE removals.object_kind = 'article'
        )
        SELECT decision.observation_id, decision.subject_id, decision.text_id, decision.article_id,
               decision.normalized_name, detail.decision_kind
        FROM affected
        JOIN read_model.projected_nominal_decision AS decision ON decision.observation_id = affected.observation_id
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        JOIN ingestion.batch AS proof ON proof.id = detail.batch_id
        JOIN ingestion.batch AS removal ON removal.id = @importId
        WHERE decision.source = @source
          AND coalesce(proof.edition_order, detail.published_on::timestamp) <= removal.edition_order;

        """;

    private const string CaptureWithdrawnDecisionInputs = """
        SELECT knowledge.refresh_reconciliation_appointments(ARRAY(
            SELECT observation_id FROM nominal_withdrawn_decision
        ));

        INSERT INTO nominal_changed_reference (id)
        SELECT reference.id
        FROM nominal_withdrawn_decision AS decision
        CROSS JOIN LATERAL (VALUES (decision.text_id), (decision.article_id),
            (decision.text_id || '#' || NULLIF(decision.article_id, ''))) AS reference(id)
        WHERE reference.id <> ''
        ON CONFLICT DO NOTHING;

        INSERT INTO nominal_changed_name (name)
        SELECT decision.normalized_name FROM nominal_withdrawn_decision AS decision
        WHERE decision_kind = 'fin_fonctions' OR EXISTS (
            SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.normalized_name = decision.normalized_name
        )
        ON CONFLICT DO NOTHING;
        """;

    private const string QueueWithdrawnCabinetAppointments = """

        -- Visibility can change even when arbitration keeps the same recorded decision.
        SELECT knowledge.queue_cabinet_position_members(ARRAY(
            SELECT subject_id FROM nominal_withdrawn_decision
            UNION
            SELECT position.person_id
            FROM nominal_withdrawn_decision AS decision
            JOIN knowledge.position_fact_evidence AS proof
                ON proof.supporting_observation_id = decision.observation_id AND proof.kind = 'appointment'
            JOIN knowledge.position AS position ON position.observation_id = proof.position_observation_id
            UNION
            SELECT member.person_id
            FROM nominal_withdrawn_decision AS decision
            JOIN read_model.cabinet_position_corroboration AS member ON member.appointment_id = decision.observation_id
        ));
        """;

    private const string QueueProviderRemovalDatedPositions = """

        SELECT knowledge.queue_dated_positions_for_people(ARRAY(
            SELECT DISTINCT subject_id FROM nominal_withdrawn_decision
        ), true) WHERE EXISTS (SELECT FROM nominal_withdrawn_decision);

        DROP TABLE nominal_withdrawn_decision;
        """;

    private const string ReplaceTouchedDecisions =
        CaptureTouchedReferences + CaptureTouchedDecisionNames + RemoveTouchedDecisions +
        WriteDecisions + PublishTouchedPeople + IndexAppointmentDecisions + CaptureTouchedDecisionNames;

    private const string SelectStockArticles = """
        DELETE FROM nominal_touched_article;
        INSERT INTO nominal_touched_article (text_id, article_id)
        SELECT article.text_id, article.article_id
        FROM ingestion.nominal_article_scope AS article
        JOIN ingestion.batch AS patch ON patch.id = article.batch_id
        WHERE article.batch_id = @importId AND NOT ingestion.jorf_article_has_later_daily_update(
            article.text_id, article.article_id, patch.edition_order, @publishedThroughRevision);
        """;

    // A provider text-version update displaces scoped interpretations of that text.
    // Its article replacements are handled by the regular daily article projection.
    private const string SelectStockArticlesForTextVersions = """
        DELETE FROM nominal_touched_article;
        INSERT INTO nominal_touched_article (text_id, article_id)
        SELECT DISTINCT scope.text_id, scope.article_id
        FROM ingestion.nominal_text_scope AS version
        JOIN ingestion.batch AS daily ON daily.id = version.batch_id
        JOIN ingestion.batch AS patch ON patch.jorf_stock_article_base_id = @baselineId
            AND patch.publication_mode = 'stock_articles' AND patch.revision < daily.revision
            AND patch.edition_order < daily.edition_order
        JOIN ingestion.nominal_article_scope AS scope ON (scope.batch_id, scope.text_id) = (patch.id, version.text_id)
        WHERE daily.id = @importId
          AND NOT EXISTS (
              SELECT FROM knowledge.nominal_text_revision AS previous
              WHERE (previous.source, previous.text_id) = (@source, scope.text_id)
                AND previous.edition_order > patch.edition_order
          )
          AND NOT EXISTS (
              SELECT FROM ingestion.nominal_article_scope AS replacement
              JOIN ingestion.batch AS official ON official.id = replacement.batch_id
              WHERE replacement.article_id = scope.article_id AND official.source = @source
                AND official.publication_mode = 'incremental' AND official.publication_scope = ''
                AND official.edition_order > patch.edition_order AND official.revision <= daily.revision
          );
        SELECT EXISTS (SELECT FROM nominal_touched_article);
        """;

    private const string SelectTouchedArticles = """
        DELETE FROM nominal_touched_article;

        WITH advanced AS (
            INSERT INTO knowledge.nominal_article_revision AS current (source, text_id, article_id, edition_order, batch_id)
            SELECT @source, article.text_id, article.article_id, batch.edition_order, batch.id
            FROM ingestion.nominal_article_scope AS article
            JOIN ingestion.batch AS batch ON batch.id = article.batch_id
            JOIN ingestion.batch AS baseline ON baseline.id = @baselineId
            WHERE article.batch_id = @importId AND (
                batch.edition_order > baseline.edition_order
                OR (article.published_on NOT BETWEEN baseline.coverage_start AND baseline.coverage_end
                    -- Keep decisions withdrawn by later undated legacy scopes hidden during replay.
                    AND NOT EXISTS (
                        SELECT FROM ingestion.nominal_article_scope AS later_article
                        JOIN ingestion.batch AS later_batch ON later_batch.id = later_article.batch_id
                        WHERE (later_article.text_id, later_article.article_id) = (article.text_id, article.article_id)
                          AND later_article.published_on IS NULL AND later_batch.source = @source AND later_batch.publication_scope = ''
                          AND later_batch.revision < baseline.revision
                          AND later_batch.edition_order > batch.edition_order
                          AND later_batch.edition_order <= baseline.edition_order
                    ))
            )
            ON CONFLICT (source, text_id, article_id) DO UPDATE
            SET edition_order = EXCLUDED.edition_order, batch_id = EXCLUDED.batch_id
            WHERE EXCLUDED.edition_order > current.edition_order OR (
                EXCLUDED.edition_order = current.edition_order AND EXISTS (
                    SELECT FROM ingestion.batch AS previous
                    WHERE previous.id = current.batch_id AND previous.revision < @revision
                )
            )
            RETURNING text_id, article_id, edition_order
        ), current_articles AS (
            SELECT advanced.* FROM advanced
            WHERE @source <> 'jorf' OR NOT EXISTS (
                SELECT FROM ingestion.nominal_article_scope AS replacement
                JOIN knowledge.nominal_article_revision AS published
                  ON (published.source, published.text_id, published.article_id, published.batch_id)
                   = (@source, replacement.text_id, replacement.article_id, replacement.batch_id)
                JOIN ingestion.batch AS edition ON edition.id = published.batch_id
                WHERE replacement.article_id = advanced.article_id AND replacement.text_id <> advanced.text_id
                  AND (published.edition_order, edition.revision) > (advanced.edition_order, @revision)
            )
        )
        INSERT INTO nominal_touched_article (text_id, article_id)
        SELECT text_id, article_id FROM current_articles
        UNION
        -- The official article can keep its identifier while changing its text.
        SELECT previous.text_id, previous.article_id
        FROM current_articles
        JOIN read_model.projected_nominal_decision AS previous ON previous.article_id = current_articles.article_id
            AND previous.text_id <> current_articles.text_id AND previous.source = @source
        JOIN ingestion.batch AS proof ON (proof.source, proof.revision) = (previous.source, previous.revision)
        WHERE @source = 'jorf' AND proof.publication_scope = ''
          AND (proof.edition_order, proof.revision) < (current_articles.edition_order, @revision);
        """;

    private const string AdvanceTextVersions = """
        WITH advanced AS (
            INSERT INTO knowledge.nominal_text_revision AS current (source, text_id, edition_order, batch_id)
            SELECT @source, version.text_id, batch.edition_order, batch.id
            FROM ingestion.nominal_text_scope AS version
            JOIN ingestion.batch AS batch ON batch.id = version.batch_id
            JOIN ingestion.batch AS baseline ON baseline.id = @baselineId
            WHERE version.batch_id = @importId AND (
                batch.edition_order > baseline.edition_order
                OR version.published_on NOT BETWEEN baseline.coverage_start AND baseline.coverage_end
            )
            ON CONFLICT (source, text_id) DO UPDATE
            SET edition_order = EXCLUDED.edition_order, batch_id = EXCLUDED.batch_id
            WHERE EXCLUDED.edition_order > current.edition_order OR (
                EXCLUDED.edition_order = current.edition_order AND EXISTS (
                    SELECT FROM ingestion.batch AS previous WHERE previous.id = current.batch_id AND previous.revision < @revision
                )
            )
            RETURNING text_id
        )
        INSERT INTO nominal_changed_name (name)
        SELECT DISTINCT decision.normalized_name
        FROM advanced
        JOIN read_model.projected_nominal_decision AS decision ON decision.source = @source AND decision.text_id = advanced.text_id
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (decision.source, decision.revision)
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        WHERE batch.publication_scope = '' AND detail.cabinet_issuer IS NOT NULL AND EXISTS (
            SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.normalized_name = decision.normalized_name
        )
        ON CONFLICT DO NOTHING;
        """;

    // A legacy daily archive may have revised only a version file. Revisit earlier
    // issuer proofs when such an archive arrives or is remapped with complete scope.
    private const string CaptureCabinetCoverageChanges = """
        INSERT INTO nominal_changed_name (name)
        SELECT DISTINCT decision.normalized_name
        FROM ingestion.batch AS edition
        JOIN read_model.projected_nominal_decision AS decision ON decision.source = edition.source
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        JOIN ingestion.batch AS proof ON proof.id = detail.batch_id
        WHERE edition.id = @importId AND edition.source = 'jorf' AND proof.publication_scope = '' AND detail.cabinet_issuer IS NOT NULL
          AND (edition.edition_order, edition.revision) > (proof.edition_order, proof.revision)
          AND (NOT edition.nominal_text_scope_complete OR EXISTS (
              SELECT FROM ingestion.batch AS legacy
              WHERE legacy.source = edition.source AND legacy.edition_order = edition.edition_order
                AND legacy.publication_scope = '' AND legacy.publication_mode = 'incremental' AND NOT legacy.nominal_text_scope_complete
          ))
          AND EXISTS (
              SELECT FROM knowledge.dated_appointment_claim AS claim WHERE claim.normalized_name = decision.normalized_name
          )
        ON CONFLICT DO NOTHING;
        """;

    private const string CaptureTouchedReferences = """
        INSERT INTO nominal_changed_reference (id)
        SELECT DISTINCT reference.id
        FROM nominal_touched_article AS article
        CROSS JOIN LATERAL (VALUES (article.text_id), (article.article_id),
            (article.text_id || '#' || NULLIF(article.article_id, ''))) AS reference(id)
        WHERE reference.id <> ''
        ON CONFLICT DO NOTHING;
        """;

    // Both deletes read the same snapshot. Exclude the retired decisions when checking for remaining whole-source support.
    private const string RemoveTouchedDecisions = """
        WITH removed AS (
            DELETE FROM read_model.projected_nominal_decision AS decision
            USING nominal_touched_article AS article, ingestion.batch AS batch
            WHERE decision.source = @source
              AND (decision.text_id, decision.article_id) = (article.text_id, article.article_id)
              AND (batch.source, batch.revision) = (decision.source, decision.revision) AND batch.publication_scope = ''
            RETURNING decision.observation_id, decision.subject_id
        ), retired AS (
            DELETE FROM read_model.projected_identity AS person
            USING ingestion.batch AS batch
            WHERE person.source = @source AND person.entity_id IN (SELECT subject_id FROM removed)
              AND (batch.source, batch.revision) = (person.source, person.revision) AND batch.publication_scope = ''
              AND NOT EXISTS (
                  SELECT FROM read_model.projected_nominal_decision AS decision
                  JOIN ingestion.batch AS proof ON (proof.source, proof.revision) = (decision.source, decision.revision)
                  WHERE decision.subject_id = person.entity_id AND proof.publication_scope = ''
                    AND NOT EXISTS (SELECT FROM removed WHERE removed.observation_id = decision.observation_id)
              )
              AND NOT EXISTS (
                  SELECT FROM read_model.projected_position AS position
                  JOIN ingestion.batch AS proof ON (proof.source, proof.revision) = (position.source, position.revision)
                  WHERE position.person_id = person.entity_id AND proof.publication_scope = ''
              )
            RETURNING person.entity_id
        )
        INSERT INTO removed_source_representative (id)
        SELECT entity_id FROM retired
        WHERE EXISTS (SELECT FROM knowledge.scope_projection WHERE source = @source)
        ON CONFLICT DO NOTHING;
        """;

    private const string RemoveScopedDecisions = """
        DELETE FROM read_model.projected_nominal_decision AS decision
        USING ingestion.batch AS batch, ingestion.nominal_decision_observation AS detail
        WHERE (batch.source, batch.publication_scope, batch.revision) = (@source, @scope, @previousRevision)
          AND detail.batch_id = batch.id AND decision.observation_id = detail.observation_id;
        """;

    private const string RemoveSnapshot = ReplaceScopeClaims + """
        DELETE FROM read_model.projected_nominal_decision AS decision
        USING ingestion.batch AS batch
        WHERE (batch.source, batch.revision) = (decision.source, decision.revision)
          AND decision.source = @source AND batch.publication_scope = '';
        DELETE FROM knowledge.nominal_article_revision WHERE source = @source;
        DELETE FROM knowledge.nominal_text_revision WHERE source = @source;
        """;

    private const string WriteDecisions = """
        INSERT INTO knowledge.nominal_decision (observation_id, subject_id)
        SELECT detail.observation_id, subject.id
        FROM ingestion.nominal_decision_observation AS detail
        JOIN LATERAL (
            SELECT id FROM knowledge.identity
            WHERE source = @source AND kind = 'person' AND source_entity_id = detail.person_key
            LIMIT 1
        ) AS subject ON true
        WHERE detail.batch_id = @importId
          AND (NOT @incremental OR EXISTS (
              SELECT FROM nominal_touched_article AS article
              WHERE (article.text_id, article.article_id) = (detail.text_id, detail.article_id)
          ))
        ON CONFLICT (observation_id) DO NOTHING;

        INSERT INTO read_model.projected_nominal_decision (
            observation_id, subject_id, normalized_name, text_id, article_id, document_id,
            document_key, source_record_id, external_id, source, revision)
        SELECT canonical.observation_id, canonical.subject_id, person.normalized_name, detail.text_id, detail.article_id,
               document.id, document.external_id, observation.source_record_id, observation.external_id, @source, @revision
        FROM ingestion.nominal_decision_observation AS detail
        JOIN knowledge.nominal_decision AS canonical ON canonical.observation_id = detail.observation_id
        JOIN ingestion.observation AS observation ON observation.id = detail.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        JOIN LATERAL (
            SELECT normalized_name FROM ingestion.person_observation
            WHERE (batch_id, source_entity_id) = (detail.batch_id, detail.person_key)
            LIMIT 1
        ) AS person ON true
        WHERE detail.batch_id = @importId AND observation.visibility = 'public'
          AND (NOT @incremental OR EXISTS (
              SELECT FROM nominal_touched_article AS article
              WHERE (article.text_id, article.article_id) = (detail.text_id, detail.article_id)
          ));
        """;

    private const string PublishTouchedPeople = """
        INSERT INTO read_model.projected_identity AS present (
            entity_id, kind, display_name, normalized_name, observation_id, external_id, source_record_id,
            source, source_entity_id, revision, document_id, document_key)
        SELECT DISTINCT projected.subject_id, 'person', btrim(concat_ws(' ', person.given_name, person.family_name)),
               person.normalized_name, observation.id, observation.external_id, observation.source_record_id,
               projected.source, person.source_entity_id, projected.revision, projected.document_id, projected.document_key
        FROM ingestion.nominal_decision_observation AS detail
        JOIN nominal_touched_article AS article USING (text_id, article_id)
        JOIN read_model.projected_nominal_decision AS projected ON projected.observation_id = detail.observation_id
        JOIN ingestion.person_observation AS person ON person.batch_id = detail.batch_id AND person.source_entity_id = detail.person_key
        JOIN ingestion.observation AS observation ON observation.id = person.observation_id
        WHERE detail.batch_id = @importId AND observation.visibility = 'public'
        ON CONFLICT (entity_id) DO UPDATE
        SET display_name = EXCLUDED.display_name, normalized_name = EXCLUDED.normalized_name,
            observation_id = EXCLUDED.observation_id, external_id = EXCLUDED.external_id,
            source_record_id = EXCLUDED.source_record_id, revision = EXCLUDED.revision,
            document_id = EXCLUDED.document_id, document_key = EXCLUDED.document_key
        WHERE EXISTS (
            SELECT FROM ingestion.batch AS batch
            WHERE (batch.source, batch.revision) = (present.source, present.revision) AND batch.publication_scope <> ''
        ) AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = EXCLUDED.observation_id);
        """;

    private const string IndexAppointmentDecisions = """
        SELECT knowledge.refresh_reconciliation_appointments(ARRAY(
            SELECT detail.observation_id FROM ingestion.nominal_decision_observation AS detail
            WHERE detail.batch_id = @importId AND detail.decision_kind = 'nomination'
              AND (NOT @incremental OR EXISTS (
                  SELECT FROM nominal_touched_article AS article
                  WHERE (article.text_id, article.article_id) = (detail.text_id, detail.article_id)
              ))
        ));
        """;

    private const string WriteReferenceClaims = """
        INSERT INTO knowledge.identity_reference_claim (
            observation_id, reference_id, claimant_id, normalized_name, source, rule_version)
        SELECT assignment.observation_id, reference.reference_id, assignment.person_id, names.normalized_name, @source, 2
        FROM read_model.projected_position AS assignment
        JOIN ingestion.observation_reference AS reference ON reference.observation_id = assignment.observation_id
        JOIN read_model.position_documentary_names AS names ON names.observation_id = assignment.observation_id
        JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
        WHERE assignment.source = @source AND detail.batch_id = @importId AND names.normalized_name IS NOT NULL;
        """;

    private const string WriteDatedClaims = """
        INSERT INTO knowledge.dated_appointment_claim (observation_id, claimant_id, normalized_name, source, starts_on)
        SELECT claim.observation_id, claim.claimant_id, claim.normalized_name, claim.source, claim.starts_on
        FROM ingestion.position_observation AS detail
        CROSS JOIN LATERAL (
            SELECT * FROM knowledge.dated_appointment_claim_input AS input
            WHERE input.observation_id = detail.observation_id LIMIT 1
        ) AS claim
        WHERE detail.batch_id = @importId AND claim.source = @source
          AND detail.position_kind IN ('administrative_assignment', 'ministerial_cabinet')
          AND detail.temporal_status = 'ended';
        """;
}
