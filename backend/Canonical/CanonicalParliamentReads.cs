using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalParliamentReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/ballots", async (string? source, long? after, string? edition, int? limit,
            CanonicalParliamentReads reads, CancellationToken token) =>
        {
            if (source is not (null or AssembleeVotes.Source or SenatVotes.Source) || after is < 0 || limit is < 1 or > 100
                || (after.HasValue && string.IsNullOrEmpty(edition)))
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var (scope, rows) = await reads.QueryPageAsync<BallotRow>(BrowseBallots,
                new { source, after = after ?? 0, edition, limit = size + 1 }, nameof(BallotRow.EvidenceId), token);
            return PageResult(scope, rows, size, row => (long?)row.EvidenceId);
        });

        routes.MapGet("/ballots/{source}/{id}", async (string source, string id,
            CanonicalParliamentReads reads, CancellationToken token) =>
        {
            if (source is not (AssembleeVotes.Source or SenatVotes.Source))
            {
                return Results.BadRequest();
            }

            var rows = await reads.QueryAsync<BallotRow>(BallotDetail, new { source, id }, token);
            return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
        });

        routes.MapGet("/ballots/{source}/{id}/votes", async (string source, string id, string? after, string? edition, int? limit,
            CanonicalParliamentReads reads, CancellationToken token) =>
        {
            if (source is not (AssembleeVotes.Source or SenatVotes.Source) || limit is < 1 or > 100
                || (after is not null && string.IsNullOrEmpty(edition)))
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var (scope, rows) = await reads.QueryPageAsync<VoteRow>(BallotVotes,
                new { source, id, after = after ?? "", edition, limit = size + 1 }, nameof(VoteRow.BallotId), token);
            return PageResult(scope, rows, size, row => row.ActorKey);
        });

        routes.MapGet("/entities/{id:guid}/votes", async (Guid id, long? after, string? edition, int? limit,
            CanonicalParliamentReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100 || (after.HasValue && string.IsNullOrEmpty(edition)))
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var (scope, rows) = await reads.QueryPageAsync<VoteRow>(PersonVotes,
                new { source = (string?)null, id, after = after ?? 0, edition, limit = size + 1 }, nameof(VoteRow.BallotId), token);
            return PageResult(scope, rows, size, row => (long?)row.BallotId);
        });
    }

    private const string ActiveBatches = """
        WITH source_editions AS (
            SELECT known.source, known.marker, coalesce(accepted.revision, 0) AS accepted_revision,
                   coalesce(projection.revision, 0) AS published_revision, batch.id
            FROM (VALUES ('assemblee-votes', 'a'), ('senat-votes', 's')) AS known(source, marker)
            LEFT JOIN ingestion.source AS accepted ON accepted.key = known.source
            LEFT JOIN knowledge.source_projection AS projection ON projection.source = known.source
            LEFT JOIN ingestion.batch AS batch ON batch.source = known.source AND batch.revision = projection.revision
                AND projection.revision = accepted.revision
            WHERE (@source::text IS NULL OR known.source = @source)
        ), active_batches AS (
            SELECT id, source, published_revision AS revision FROM source_editions WHERE id IS NOT NULL
        )
        """;

    // Both the cursor check and the page read use the same PostgreSQL statement snapshot.
    private const string EditionScope = """
        , edition_scope AS MATERIALIZED (
            SELECT edition, @edition::text IS NULL OR edition = @edition AS matches
            FROM (
                SELECT string_agg(marker || accepted_revision::text || '-' || published_revision::text, '.' ORDER BY marker) AS edition
                FROM source_editions
            ) AS current_edition
        )
        """;

    private const string BallotProof = """

        SELECT ballot.observation_id AS EvidenceId, ballot.source, ballot.revision, ballot.external_id AS ObservationKey,
               ballot.ballot_number AS BallotNumber, ballot.title, ballot.held_on AS HeldOn, ballot.result, ballot.locator,
               CASE WHEN ballot.source = 'senat-votes' THEN 'calculated_from_published_tally' ELSE 'published_result' END AS ResultBasis,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.provider_updated_at AS DocumentUpdatedAt, document.license
        FROM ballot
        JOIN ingestion.document AS document ON document.id = ballot.document_id

        """;

    // Read each active batch in index order and apply visibility before filling the page.
    private const string BrowseBallots = ActiveBatches + EditionScope + """
        , ballot AS MATERIALIZED (
            SELECT visible.*, active.revision
            FROM edition_scope AS request
            JOIN active_batches AS active ON request.matches
            CROSS JOIN LATERAL (
                SELECT visible.*
                FROM ingestion.parliament_ballot_observation AS candidate
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.parliament_ballot
                    WHERE batch_id = candidate.batch_id AND observation_id = candidate.observation_id
                      AND source = active.source
                    LIMIT 1
                ) AS visible
                WHERE candidate.batch_id = active.id AND candidate.observation_id > @after
                ORDER BY candidate.observation_id LIMIT @limit
            ) AS visible
            ORDER BY visible.observation_id LIMIT @limit
        ), items AS (
        """ + BallotProof + """
        )
        SELECT request.edition, request.matches, true AS ResourceExists, item.*
        FROM edition_scope AS request
        LEFT JOIN items AS item ON true
        ORDER BY item.EvidenceId
        """;

    private const string FindBallot = """
        , ballot AS MATERIALIZED (
            SELECT visible.*, active.revision
            FROM active_batches AS active
            CROSS JOIN LATERAL (
                SELECT id FROM ingestion.observation
                WHERE batch_id = active.id AND external_id = @id AND kind = 'ballot'
                LIMIT 1
            ) AS candidate
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_ballot
                WHERE batch_id = active.id AND source = active.source AND observation_id = candidate.id
                LIMIT 1
            ) AS visible
            WHERE active.source = @source
        )
        """;

    private const string BallotDetail = ActiveBatches + FindBallot + BallotProof;

    private const string VoteProof = """

        SELECT ballot.observation_id AS BallotId, ballot.source, ballot.revision, ballot.external_id AS BallotKey,
               ballot.ballot_number AS BallotNumber, ballot.title, ballot.held_on AS HeldOn, ballot.result,
               CASE WHEN ballot.source = 'senat-votes' THEN 'calculated_from_published_tally' ELSE 'published_result' END AS ResultBasis,
               ballot.locator AS BallotLocator, vote.external_id AS ObservationKey, vote.actor_key AS ActorKey,
               person.entity_id AS PersonId, person.source AS PersonSource, person.observation_id AS PersonEvidenceId,
               vote.position, vote.mandate_id AS MandateId,
               vote.by_delegation AS ByDelegation, vote.delegator_key AS DelegatorKey,
               vote.source_status AS SourceStatus, vote.reason_code AS ReasonCode, vote.locator,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.provider_updated_at AS DocumentUpdatedAt, document.license
        FROM ballot

        """;

    private const string VoteProofJoins = """

        JOIN ingestion.document AS document ON document.id = ballot.document_id
        LEFT JOIN LATERAL (
            SELECT visible.entity_id, visible.source, visible.observation_id
            FROM (VALUES ('assemblee-votes', 'assemblee', 0), ('assemblee-votes', 'assemblee-archives', 1),
                         ('senat-votes', 'senat', 0)) AS chamber(vote_source, actor_source, priority)
            JOIN knowledge.identity AS actor ON actor.source = chamber.actor_source
                AND actor.kind = 'person' AND actor.source_entity_id = vote.actor_key
            JOIN read_model.identity AS visible ON visible.entity_id = actor.id
            WHERE chamber.vote_source = ballot.source
            ORDER BY chamber.priority LIMIT 1
        ) AS person ON true

        """;

    private const string BallotVotes = ActiveBatches + EditionScope + FindBallot + """
        , items AS (
        """ + VoteProof + """
        JOIN edition_scope AS request ON request.matches
        CROSS JOIN LATERAL (
            SELECT candidate.*
            FROM ingestion.parliament_vote_observation AS candidate
            WHERE candidate.batch_id = ballot.batch_id AND candidate.ballot_id = ballot.observation_id
              AND candidate.actor_key > @after
              AND NOT ingestion.parliament_actor_withdrawn(ballot.source, candidate.actor_key)
              AND NOT coalesce(ingestion.parliament_actor_withdrawn(ballot.source, candidate.delegator_key), false)
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawal
                  WHERE withdrawal.source = ballot.source AND withdrawal.scope = 'observation'
                    AND withdrawal.external_id = candidate.external_id
              )
            ORDER BY candidate.actor_key LIMIT @limit
        ) AS vote
        """ + VoteProofJoins + """
        )
        SELECT request.edition, request.matches, EXISTS (SELECT FROM ballot) AS ResourceExists, item.*
        FROM edition_scope AS request
        LEFT JOIN items AS item ON true
        ORDER BY item.ActorKey
        """;

    // Current and archived Assembly actors use the same provider key.
    private const string PersonVotes = ActiveBatches + EditionScope + """
        , entity_scope AS (
            SELECT requested.entity_id, coalesce(anchor.canonical_id, requested.entity_id) AS canonical_id
            FROM read_model.identity AS requested
            LEFT JOIN LATERAL (
                SELECT (array_agg(canonical_id))[1] AS canonical_id
                FROM (
                    SELECT DISTINCT canonical_id
                    FROM read_model.identity_link
                    WHERE alias_id = requested.entity_id
                    LIMIT 2
                ) AS anchors
                HAVING count(*) = 1
            ) AS anchor ON true
            WHERE requested.entity_id = @id AND requested.kind = 'person'
        ), entity_members AS (
            SELECT entity_id FROM entity_scope
            UNION
            SELECT canonical_id FROM entity_scope
            UNION
            SELECT link.alias_id
            FROM entity_scope
            CROSS JOIN LATERAL (
                SELECT DISTINCT alias_id FROM read_model.identity_link
                WHERE canonical_id = entity_scope.canonical_id
            ) AS link
        ), actor_keys AS (
            SELECT DISTINCT chamber.vote_source, visible.source_entity_id AS actor_key
            FROM entity_members AS member
            CROSS JOIN LATERAL (
                SELECT source, source_entity_id FROM read_model.identity
                WHERE entity_id = member.entity_id AND kind = 'person' LIMIT 1
            ) AS visible
            JOIN (VALUES ('assemblee', 'assemblee-votes'), ('assemblee-archives', 'assemblee-votes'),
                         ('senat', 'senat-votes')) AS chamber(actor_source, vote_source) ON chamber.actor_source = visible.source
        ), page AS MATERIALIZED (
            SELECT DISTINCT ON (visible.ballot_id) visible.*, active.source, active.revision
            FROM edition_scope AS request
            JOIN actor_keys AS actor ON request.matches
            JOIN active_batches AS active ON active.source = actor.vote_source
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_vote
                WHERE batch_id = active.id AND actor_key = actor.actor_key AND ballot_id > @after
                ORDER BY ballot_id LIMIT @limit
            ) AS visible
            ORDER BY visible.ballot_id, visible.actor_key LIMIT @limit
        ), ballot AS MATERIALIZED (
            SELECT visible.*, page.revision
            FROM page
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_ballot
                WHERE batch_id = page.batch_id AND source = page.source AND observation_id = page.ballot_id
                LIMIT 1
            ) AS visible
        ), items AS (
        """ + VoteProof + """
        JOIN page AS vote ON vote.ballot_id = ballot.observation_id
        """ + VoteProofJoins + """
        )
        SELECT request.edition, request.matches, EXISTS (SELECT FROM entity_scope) AS ResourceExists, item.*
        FROM edition_scope AS request
        LEFT JOIN items AS item ON true
        ORDER BY item.BallotId
        """;

    private static IResult PageResult<T, TKey>(PageScope scope, List<T> rows, int size, Func<T, TKey> cursor)
    {
        if (!scope.Matches)
        {
            return Results.Conflict(new { scope.Edition });
        }

        return scope.ResourceExists
            ? Results.Ok(new { items = rows.Take(size), next = rows.Count > size ? cursor(rows[size - 1]) : default, scope.Edition })
            : Results.NotFound();
    }

    private async Task<(PageScope Scope, List<T> Items)> QueryPageAsync<T>(string sql, object parameters,
        string splitOn, CancellationToken cancellationToken) where T : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<PageScope, T?, (PageScope Scope, T? Item)>(new CommandDefinition(
            sql, parameters, commandTimeout: 2, cancellationToken: cancellationToken),
            static (scope, item) => (scope, item), splitOn);
        var page = rows.AsList();
        return (page[0].Scope, page.Select(row => row.Item).OfType<T>().ToList());
    }

    private async Task<List<T>> QueryAsync<T>(string sql, object parameters, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<T>(new CommandDefinition(
            sql, parameters, commandTimeout: 2, cancellationToken: cancellationToken))).AsList();
    }

    private sealed record PageScope(string Edition, bool Matches, bool ResourceExists);

    private sealed record BallotRow(long EvidenceId, string Source, long Revision, string ObservationKey,
        string BallotNumber, string Title, DateOnly? HeldOn, string Result, string Locator, string ResultBasis,
        string Producer, string Document, string DocumentUrl, string DocumentKey, string DocumentVersion,
        string DocumentSha256, DateTime? DocumentUpdatedAt, string License);

    private sealed record VoteRow(long BallotId, string Source, long Revision, string BallotKey, string BallotNumber,
        string Title, DateOnly? HeldOn, string Result, string ResultBasis, string BallotLocator, string ObservationKey, string ActorKey,
        Guid? PersonId, string? PersonSource, long? PersonEvidenceId, string Position, string? MandateId, bool? ByDelegation, string? DelegatorKey,
        string? SourceStatus, string? ReasonCode, string? Locator, string Producer, string Document, string DocumentUrl,
        string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License);
}
