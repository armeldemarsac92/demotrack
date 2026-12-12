using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalPublicationReads(NpgsqlDataSource dataSource)
{
    private static readonly string[] PublicSources =
    [
        DilaConnector.Source, JorfConnector.Source, HatvpConnector.Source, LobbyingConnector.Source,
        AssembleeConnector.Source, AssembleeConnector.ArchiveSource, AssembleeHearingConnector.Source, SenatConnector.Source,
        AssembleeVotes.Source, SenatVotes.Source, AmendmentsConnector.AssembleeSource, AmendmentsConnector.SenatSource,
        DecpConnector.Source, EntrepriseConnector.Source, CanonicalBodaccMandates.Source,
        HistoricalManualSources.Biographies, EcologieBiographyConnector.Source, BercyBiographyConnector.Source,
        HistoricalManualSources.DocumentedTransitions,
        EthicsConnector.Source, HatvpMobilityOpinionObservations.Source, RecusalConnector.Source,
        RecusalArchiveObservations.Source, CanonicalHatvpParliamentIdentity.Source,
        IleDeFranceCouncillorObservations.Source, RneRegionalCouncillorObservations.Source,
        MorbihanEnergiesCommitteeObservations.Source
    ];

    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/statistics", (CanonicalPublicationReads reads, CancellationToken token) => reads.ReadStatisticsAsync(token))
            .CacheOutput(CanonicalOutputCache.Policy);
        routes.MapGet("/publication-status", (CanonicalPublicationReads reads, CancellationToken token) => reads.ReadStatusAsync(token));
        routes.MapGet("/quality", (CanonicalPublicationReads reads, CancellationToken token) => reads.ReadQualityAsync(token))
            .CacheOutput(CanonicalOutputCache.Policy);
    }

    private async Task<PublicationStatus> ReadStatusAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        using var rows = await connection.QueryMultipleAsync(new CommandDefinition(PublicationSql, new
        {
            PublicSources,
            HistoricalSources = new[] { HistoricalManualSources.Biographies, HistoricalManualSources.DocumentedTransitions },
            ObservationBatchAccepted.EventType, IdentityProjection.ConsumerName
        }, commandTimeout: 5, cancellationToken: token));
        var imports = (await rows.ReadAsync<Publication>()).AsList();
        var checks = (await rows.ReadAsync<SourceCheck>()).AsList();
        var jorfCoverage = (await rows.ReadAsync<JorfCoverage>()).AsList();
        return new(imports, checks, jorfCoverage);
    }

    private async Task<Quality> ReadQualityAsync(CancellationToken token)
    {
        var statistics = await ReadStatisticsAsync(token);
        return new(statistics.CheckedAt, statistics.ContradictoryDates, statistics.UnresolvedIdentityGroups);
    }

    private async Task<Statistics> ReadStatisticsAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // These aggregates read several publication views once. Compiling all
        // their branches can exhaust the deadline before the query reads a row.
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off",
            transaction: transaction, cancellationToken: token));
        var result = await connection.QuerySingleAsync<Statistics>(new CommandDefinition(StatisticsSql, new { PublicSources }, transaction,
            commandTimeout: 15, cancellationToken: token));
        await transaction.CommitAsync(token);
        return result;
    }

    private const string PublishedHatvpProof = """
        SELECT 1
        FROM knowledge.hatvp_parliament_active_decision_evidence AS mapped
        JOIN LATERAL (
            SELECT 1 FROM read_model.hatvp_parliament_identity_proof
            WHERE reference_id = mapped.reference_id LIMIT 1
        ) AS visible ON true
        WHERE mapped.state = 'confirmed'
        LIMIT 1
        """;

    private const string StatisticsSql = $$"""
        WITH active_editions AS MATERIALIZED (
            SELECT published.source, published.revision
            FROM knowledge.source_projection AS published
            JOIN ingestion.source AS active ON (active.key, active.revision) = (published.source, published.revision)
            UNION ALL
            SELECT published.source, published.revision
            FROM knowledge.scope_projection AS published
            JOIN ingestion.source_scope AS active USING (source, scope, revision)
        ), active_positions AS MATERIALIZED (
            SELECT position.observation_id, position.source, position.person_id, position.organization_id,
                   position.employer_person_id, position.employer_position_observation_id
            FROM read_model.projected_position AS position
            JOIN active_editions AS active ON (active.source, active.revision) = (position.source, position.revision)
        ), identity_candidates AS MATERIALIZED (
            SELECT entity_id, kind, source, revision, observation_id, document_id, source_record_id,
                   identity_state, needs_public_observation
            FROM read_model.identity_document_candidate
        ), proof_ids AS (
            SELECT observation_id AS id FROM identity_candidates WHERE needs_public_observation
            UNION
            SELECT observation_id FROM active_positions
            UNION
            SELECT observation_id FROM read_model.projected_position
            WHERE source = 'hatvp' AND organization_id IS NOT NULL
            UNION
            SELECT employer_position_observation_id FROM active_positions
            WHERE employer_position_observation_id IS NOT NULL
            UNION
            SELECT observation_id FROM read_model.projected_relationship
        ), public_proofs AS MATERIALIZED (
            SELECT id FROM ingestion.public_observation
            WHERE id = ANY(ARRAY(SELECT id FROM proof_ids ORDER BY id))
        ), collaborations AS MATERIALIZED (
            SELECT person_id, document_id, observation_id FROM ingestion.public_parliamentary_collaboration
        ), declaring_positions AS MATERIALIZED (
            SELECT DISTINCT role.organization_id, role.document_id, role.source_record_id
            FROM read_model.projected_position AS role
            JOIN public_proofs AS evidence ON evidence.id = role.observation_id
            WHERE role.source = 'hatvp' AND role.organization_id IS NOT NULL
        ), legal_units AS MATERIALIZED (
            SELECT entity_id, observation_id FROM read_model.legal_unit
        ), public_entities AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.source, entry.revision
            FROM identity_candidates AS entry
            LEFT JOIN public_proofs AS proof ON proof.id = entry.observation_id AND entry.needs_public_observation
            WHERE (NOT entry.needs_public_observation OR proof.id IS NOT NULL)
              AND CASE
                WHEN entry.source = 'hatvp' AND entry.kind = 'organization' THEN
                    (entry.entity_id, entry.document_id, entry.source_record_id) IN (
                        SELECT organization_id, document_id, source_record_id FROM declaring_positions
                    )
                WHEN entry.source = 'assemblee' AND entry.identity_state = 'provisional' THEN
                    (entry.entity_id, entry.document_id) IN (SELECT person_id, document_id FROM collaborations)
                WHEN entry.source = 'entreprises' THEN
                    (entry.entity_id, entry.observation_id) IN (SELECT entity_id, observation_id FROM legal_units)
                WHEN entry.kind = 'organization' AND entry.source IN ('biographies', 'ecologie-biographies', 'bercy-biographies')
                    THEN read_model.biography_organization_proof(entry.observation_id) IS NOT NULL
                ELSE true
            END
        ), public_positions AS MATERIALIZED (
            SELECT position.observation_id, detail.temporal_conflict
            FROM active_positions AS position
            JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
            JOIN public_proofs AS proof ON proof.id = position.observation_id
            JOIN public_entities AS person ON person.entity_id = position.person_id
            LEFT JOIN public_entities AS organization ON organization.entity_id = position.organization_id
            LEFT JOIN public_entities AS employer ON employer.entity_id = position.employer_person_id
            WHERE (position.organization_id IS NULL OR organization.entity_id IS NOT NULL)
              AND (position.employer_person_id IS NULL OR employer.entity_id IS NOT NULL)
              AND (position.employer_position_observation_id IS NULL OR EXISTS (
                  SELECT FROM public_proofs AS mandate WHERE mandate.id = position.employer_position_observation_id
              ))
              AND (detail.position_kind <> 'parliamentary_collaboration' OR position.source <> 'assemblee' OR EXISTS (
                  SELECT FROM collaborations AS role WHERE role.observation_id = position.observation_id
              ))
        ), visible_entities AS MATERIALIZED (
            SELECT visible.entity_id, visible.kind
            FROM public_entities AS visible
            LEFT JOIN active_editions AS edition ON (edition.source, edition.revision) = (visible.source, visible.revision)
            WHERE edition.source IS NOT NULL OR (visible.source = 'jorf' AND EXISTS (
                SELECT FROM knowledge.source_projection WHERE source = 'jorf'
            ))
        ), alias_pairs AS MATERIALIZED (
            SELECT DISTINCT link.canonical_id, link.alias_id
            FROM knowledge.identity_publication_link AS link
            JOIN visible_entities AS person ON person.entity_id = link.alias_id AND person.kind = 'person'
            JOIN public_entities AS anchor ON anchor.entity_id = link.canonical_id
        ), collapsed_people AS (
            SELECT pair.alias_id AS entity_id
            FROM alias_pairs AS pair
            WHERE read_model.identity_link_allows_publication(pair.canonical_id, pair.alias_id)
              AND EXISTS (
                  SELECT FROM read_model.visible_identity_links_for_pair(pair.canonical_id, pair.alias_id)
              )
        ), published_sources AS (
            SELECT source FROM knowledge.source_projection WHERE source = ANY (@PublicSources)
            UNION
            SELECT source FROM knowledge.scope_projection WHERE source = ANY (@PublicSources)
            UNION
            SELECT 'hatvp-parliament-proofs' WHERE EXISTS ({{PublishedHatvpProof}})
        )
        SELECT (SELECT count(*) FROM visible_entities WHERE kind = 'organization') AS Organizations,
               (SELECT count(*) FROM visible_entities AS person WHERE person.kind = 'person'
                 AND NOT EXISTS (SELECT FROM collapsed_people WHERE entity_id = person.entity_id)) AS Persons,
               (SELECT count(*) FROM public_positions) AS Positions,
               (SELECT count(*) FROM read_model.projected_relationship AS edge
                JOIN active_editions AS active ON (active.source, active.revision) = (edge.source, edge.revision)
                JOIN ingestion.relationship_observation AS detail ON detail.observation_id = edge.observation_id
                JOIN public_proofs AS proof ON proof.id = edge.observation_id
                JOIN public_entities AS origin ON origin.entity_id = edge.subject_id
                JOIN public_entities AS destination ON destination.entity_id = edge.object_id
                WHERE detail.relationship_type IN ('PART_OF', 'DIRECTORY_GROUPING')) AS HierarchyLinks,
               (SELECT count(*) FROM published_sources) AS Sources,
               statement_timestamp() AS CheckedAt,
               (SELECT count(*) FROM public_positions WHERE temporal_conflict) AS ContradictoryDates,
               (SELECT count(DISTINCT (candidate.claimant_id, candidate.reference_id))
                FROM knowledge.identity_candidate AS candidate
                JOIN public_positions AS claim ON claim.observation_id = candidate.claim_observation_id
                JOIN LATERAL (
                    SELECT 1 FROM read_model.nominal_decision
                    WHERE observation_id = candidate.decision_observation_id LIMIT 1
                ) AS decision ON true
                WHERE candidate.state IN ('eligible', 'ambiguous')) AS UnresolvedIdentityGroups
        """;

    private const string PublicationSql = $$"""
        WITH projected AS MATERIALIZED (
            SELECT source, revision FROM knowledge.source_projection
            UNION ALL
            SELECT source, revision FROM knowledge.scope_projection
        ), published AS (
            SELECT projected.source, max(publication.published_at) AS published_at
            FROM projected
            JOIN ingestion.batch AS batch USING (source, revision)
            JOIN knowledge.batch_publication AS publication ON publication.batch_id = batch.id
            GROUP BY projected.source
        ), targets AS (
            SELECT key AS source, revision FROM ingestion.source WHERE key = ANY (@PublicSources)
            UNION
            SELECT source, revision FROM ingestion.source_scope WHERE source = ANY (@PublicSources)
        ), pending AS (
            SELECT batch.source, min(batch.accepted_at) AS since,
                   bool_or((outbox.status = 'failed' OR outbox.projection_failed_at IS NOT NULL) AND receipt.event_id IS NULL) AS failed,
                   bool_or(coalesce(outbox.status, 'pending') = 'pending') AS awaiting_send,
                   bool_or(outbox.status = 'published' AND outbox.projection_failed_at IS NULL
                       AND receipt.event_id IS NULL) AS awaiting_receipt
            FROM targets
            JOIN ingestion.batch AS batch USING (source, revision)
            LEFT JOIN events.event_journal AS journal ON journal.import_id = batch.id AND journal.event_type = @EventType
            LEFT JOIN events.outbox AS outbox ON outbox.event_id = journal.event_id
            LEFT JOIN events.consumer_receipts AS receipt
                ON receipt.event_id = journal.event_id AND receipt.consumer_name = @ConsumerName
            WHERE NOT EXISTS (SELECT FROM projected WHERE (source, revision) = (batch.source, batch.revision))
            GROUP BY batch.source
        )
        SELECT active.key AS Source, latest.accepted_at AS AcceptedAt,
               published.published_at AS PublishedAt,
               published.source IS NOT NULL AS HasPublication,
               coalesce((document.provider_updated_at AT TIME ZONE 'UTC')::date, document.published_on) AS EditionOn,
               pending.source IS NOT NULL AS ProjectionPending,
               coalesce(pending.failed, false) AS PublicationFailed,
               pending.since AS ProjectionPendingSince,
               coalesce(pending.awaiting_send, false) AS PublicationAwaitingSend,
               coalesce(pending.awaiting_receipt, false) AS ProjectionAwaitingReceipt,
               latest.received, latest.rejected
        FROM ingestion.source AS active
        JOIN ingestion.batch AS latest ON (latest.source, latest.revision) = (active.key, active.revision)
        JOIN ingestion.document AS document ON document.id = latest.document_id
        LEFT JOIN published ON published.source = active.key
        LEFT JOIN pending ON pending.source = active.key
        WHERE active.key = ANY (@PublicSources)
        UNION ALL
        SELECT source, observed_at, NULL::timestamptz, true, NULL::date, false, false, NULL::timestamptz, false, false,
               NULL::integer, NULL::integer
        FROM ingestion.hatvp_parliament_index
        WHERE EXISTS ({{PublishedHatvpProof}})
        ORDER BY Source;

        SELECT schedule.source, nullif(schedule.selector, '') AS Selector,
               schedule.last_finished_at AS CheckedAt, schedule.last_succeeded_at AS LastSuccessAt,
               CASE WHEN schedule.next_due_at IS NOT NULL
                    THEN greatest(schedule.next_due_at, provider.blocked_until) END AS NextDueAt,
               CASE WHEN schedule.lease_expires_at > statement_timestamp() THEN 'running'
                    WHEN schedule.lease_expires_at IS NOT NULL OR schedule.last_outcome = 'interrupted' THEN 'interrupted'
                    WHEN provider.blocked_until > statement_timestamp() THEN 'rate-limited'
                    WHEN schedule.last_finished_at IS NULL THEN 'pending'
                    WHEN schedule.source = 'jorf' AND schedule.selector = 'auto' AND schedule.last_outcome = 'catch-up'
                         THEN 'catch-up'
                    WHEN schedule.source = 'jorf' AND schedule.selector = 'auto'
                         AND schedule.last_outcome IN ('partial', 'invalid-edition') THEN 'incomplete'
                    WHEN schedule.last_finished_at IS DISTINCT FROM schedule.last_succeeded_at THEN 'failed'
                    WHEN schedule.next_due_at < statement_timestamp() THEN 'late'
                    ELSE 'checked' END AS Status
        FROM ingestion.collection_schedule AS schedule
        JOIN ingestion.collection_provider AS provider ON provider.provider = schedule.provider
        WHERE schedule.source = ANY (@PublicSources) AND schedule.source <> ALL (@HistoricalSources)
        ORDER BY schedule.source, schedule.selector;

        WITH stock AS (
            SELECT batch.document_id, batch.coverage_start, batch.coverage_end
            FROM ingestion.batch AS batch
            JOIN knowledge.batch_publication AS publication ON publication.batch_id = batch.id
            WHERE batch.source = 'jorf' AND batch.publication_mode = 'snapshot' AND batch.coverage_start IS NOT NULL
            ORDER BY batch.revision DESC
            LIMIT 1
        )
        SELECT document.external_id AS Filename, stock.coverage_start AS CoverageStart, stock.coverage_end AS CoverageEnd
        FROM stock
        JOIN ingestion.document AS document ON document.id = stock.document_id
        WHERE NOT EXISTS (
            SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = document.id
        );
        """;

    private sealed record Statistics(long Organizations, long Persons, long Positions, long HierarchyLinks, long Sources,
        DateTime CheckedAt, long ContradictoryDates, long UnresolvedIdentityGroups);
    private sealed record Quality(DateTime CheckedAt, long ContradictoryDates, long UnresolvedIdentityGroups);

    private sealed class Publication
    {
        public string Source { get; set; } = "";
        public DateTime AcceptedAt { get; set; }
        public DateTime? PublishedAt { get; set; }
        public bool HasPublication { get; set; }
        public DateOnly? EditionOn { get; set; }
        public bool ProjectionPending { get; set; }
        public bool PublicationFailed { get; set; }
        public DateTime? ProjectionPendingSince { get; set; }
        public bool PublicationAwaitingSend { get; set; }
        public bool ProjectionAwaitingReceipt { get; set; }
        public int? Received { get; set; }
        public int? Rejected { get; set; }
    }

    private sealed record SourceCheck(string Source, string? Selector, DateTime? CheckedAt, DateTime? LastSuccessAt,
        DateTime? NextDueAt, string Status);

    private sealed class JorfCoverage
    {
        public string Filename { get; set; } = "";
        public DateOnly CoverageStart { get; set; }
        public DateOnly CoverageEnd { get; set; }
    }

    private sealed record PublicationStatus(IReadOnlyList<Publication> Items, IReadOnlyList<SourceCheck> Checks,
        IReadOnlyList<JorfCoverage> JorfCoverage);
}
