using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalParliamentReads
{
    internal static void Map(WebApplication app, RouteGroupBuilder routes)
    {
        MapAmendments(app, routes);
        routes.MapGet("/ballots", async (string? source, long? after, string? edition, int? limit,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (source is not (null or AssembleeVotes.Source or SenatVotes.Source) || !ValidCursor(after, edition, limit))
                return Results.BadRequest();

            var size = limit ?? 25;
            var (scope, rows) = await ReadPageAsync<BallotRow>(dataSource, BrowseBallots,
                new { source, after = after ?? 0, edition, limit = size + 1 }, nameof(BallotRow.EvidenceId), token);
            return PageResult(scope, rows, size, row => (long?)row.EvidenceId);
        });

        routes.MapGet("/ballots/{source}/{id}", async (string source, string id, NpgsqlDataSource dataSource,
            CancellationToken token) =>
        {
            if (source is not (AssembleeVotes.Source or SenatVotes.Source) || id.Contains('\0'))
                return Results.BadRequest();

            var rows = await CanonicalDirectoryReads.ReadRowsAsync<BallotRow>(dataSource, BallotDetail, new { source, id }, token);
            return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
        });

        routes.MapGet("/ballots/{source}/{id}/votes", async (string source, string id, string? after, string? edition,
            int? limit, NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (source is not (AssembleeVotes.Source or SenatVotes.Source) || id.Contains('\0') || after?.Contains('\0') == true || limit is < 1 or > 100
                || (after is not null && string.IsNullOrEmpty(edition)))
                return Results.BadRequest();

            var size = limit ?? 25;
            var (scope, rows) = await ReadPageAsync<VoteRow>(dataSource, BallotVotes,
                new { source, id, after, edition, limit = size + 1 }, nameof(VoteRow.BallotId), token);
            return PageResult(scope, rows, size, row => row.ActorKey);
        });

        routes.MapGet("/entities/{id:guid}/votes", async (Guid id, long? after, string? edition, int? limit, int? page,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!ValidCursor(after, edition, limit) || page is < 1 or > 2000 || (page.HasValue && after.HasValue))
                return Results.BadRequest();

            var size = limit ?? (page.HasValue ? 24 : 25);
            var (scope, rows) = await ReadPersonVotesAsync(dataSource, id, null, after ?? 0, edition, page ?? 1, size, page.HasValue, token);
            return PageResult(scope, rows, size, row => (long?)row.BallotId);
        });

        app.MapGet("/api/persons/{id}/votes", async (string id, int? page, int? pageSize, HttpResponse response, NpgsqlDataSource dataSource,
            CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            if (!ValidPersonKey(id))
                return Results.BadRequest(new { message = "Identifiant invalide." });

            var number = page ?? 1;
            var size = pageSize ?? 25;
            if (number is < 1 or > 2000 || size is < 1 or > 100)
                return Results.BadRequest(new { message = "Pagination invalide." });

            var (uuid, sourceId) = PersonKey(id);
            var (scope, rows) = await ReadPersonVotesAsync(dataSource, uuid, sourceId, 0, null, number, size, true, token);
            return scope.ResourceExists ? Results.Ok(new
            {
                items = rows.Take(size).Select(LegacyVote),
                page = number,
                pageSize = size,
                hasMore = rows.Count > size
            }) : Results.NotFound();
        });
    }

    private static bool ValidPersonKey(string id) =>
        id.Length is >= 1 and <= 128 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_' or ' ');

    private static (Guid? Id, string SourceId) PersonKey(string id)
    {
        var uuid = Guid.TryParse(id, out var guid) ? guid : (Guid?)null;
        const string prefix = "canonical:person:";
        var sourceId = uuid is null && id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        return (uuid, sourceId);
    }

    private static bool ValidCursor(long? after, string? edition, int? limit) =>
        after is not < 0 && limit is not (< 1 or > 100) && (!after.HasValue || !string.IsNullOrEmpty(edition));

    private const string ActiveEditions = """
        WITH revisions AS MATERIALIZED (
            SELECT known.source, known.marker, known.publication, coalesce(accepted.revision, 0) AS accepted,
                   coalesce(published.revision, 0) AS published
            FROM (VALUES ('assemblee-votes', 'a', 'assemblee-votes'), ('assemblee', 'c', 'assemblee-votes'),
                         ('assemblee-archives', 'r', 'assemblee-votes'), ('senat-votes', 's', 'senat-votes'),
                         ('senat', 't', 'senat-votes')) AS known(source, marker, publication)
            LEFT JOIN ingestion.source AS accepted ON accepted.key = known.source
            LEFT JOIN knowledge.source_projection AS published ON published.source = known.source
            WHERE @source::text IS NULL OR known.publication = @source
        ), active_batch AS MATERIALIZED (
            SELECT batch.id, batch.source, batch.revision FROM revisions AS current
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (current.source, current.published)
            WHERE current.source = current.publication AND current.accepted = current.published
        )
        """;

    private const string Edition = """
        , publication AS (
            SELECT string_agg(marker || accepted::text || '-' || published::text, '.' ORDER BY marker) || '.' || (
                SELECT md5(coalesce(string_agg(jsonb_build_array(source, scope, external_id)::text, ','
                    ORDER BY source, scope, external_id), ''))
                FROM ingestion.withdrawal WHERE source IN (SELECT source FROM revisions)
            ) AS edition FROM revisions
        )
        """;

    // Read the edition and its rows in the same statement snapshot.
    private const string EditionScope = """
        , edition_scope AS MATERIALIZED (
            SELECT edition, @edition::text IS NULL OR edition = @edition AS matches FROM publication
        )
        """;

    private const string BallotProof = """

        SELECT ballot.observation_id AS EvidenceId, ballot.source, ballot.revision, ballot.external_id AS ObservationKey,
               ballot.ballot_number AS BallotNumber, ballot.title, ballot.held_on::text AS HeldOn, ballot.result, ballot.locator,
               CASE WHEN ballot.source = 'senat-votes' THEN 'calculated_from_published_tally' ELSE 'published_result' END AS ResultBasis, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.provider_updated_at AS DocumentUpdatedAt, document.license,
               (SELECT edition FROM publication) AS Edition
        FROM ballot JOIN ingestion.document AS document ON document.id = ballot.document_id

        """;

    private const string BrowseBallots = ActiveEditions + Edition + EditionScope + """
        , ballot AS MATERIALIZED (
            SELECT visible.*, active.revision
            FROM edition_scope AS request JOIN active_batch AS active ON request.matches
            CROSS JOIN LATERAL (
                SELECT visible.* FROM ingestion.parliament_ballot_observation AS candidate
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.parliament_ballot
                    WHERE (batch_id, observation_id) = (active.id, candidate.observation_id) LIMIT 1
                ) AS visible
                WHERE candidate.batch_id = active.id AND candidate.observation_id > @after
                ORDER BY candidate.observation_id LIMIT @limit
            ) AS visible
            ORDER BY visible.observation_id LIMIT @limit
        ), items AS (
        """ + BallotProof + """
        )
        SELECT request.edition, request.matches, true AS ResourceExists, item.*
        FROM edition_scope AS request LEFT JOIN items AS item ON true ORDER BY item.EvidenceId
        """;

    private const string FindBallot = """
        , ballot AS MATERIALIZED (
            SELECT visible.*, active.revision
            FROM active_batch AS active
            CROSS JOIN LATERAL (
                SELECT id FROM ingestion.observation WHERE batch_id = active.id AND external_id = @id AND kind = 'ballot' LIMIT 1
            ) AS candidate
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_ballot WHERE (batch_id, observation_id) = (active.id, candidate.id) LIMIT 1
            ) AS visible
        )
        """;

    private const string BallotDetail = ActiveEditions + Edition + FindBallot + BallotProof;

    // A provider key only identifies a holder while its official proof is public. When both exports
    // carry the key, use the current proof if the published identity decisions agree on the holder.
    private const string People = """
        , people AS MATERIALIZED (
            SELECT key.actor_key, person.entity_id, person.source, person.observation_id, person.document_id, person.anchor_id, person.display_name, person.publication
            FROM actor_keys AS key
            CROSS JOIN LATERAL (
                SELECT * FROM (
                    SELECT visible.entity_id, visible.source, visible.observation_id, visible.document_id, visible.display_name, current.publication,
                           resolved.entity_id AS anchor_id, min(resolved.entity_id::text) OVER () AS first_anchor,
                           max(resolved.entity_id::text) OVER () AS last_anchor
                    FROM knowledge.identity AS registered
                    CROSS JOIN LATERAL (
                        SELECT * FROM read_model.identity WHERE entity_id = registered.id LIMIT 1
                    ) AS visible
                    JOIN revisions AS current ON (current.source, current.published) = (visible.source, visible.revision)
                        AND current.accepted = current.published
                    JOIN ingestion.person_observation AS proof ON proof.observation_id = visible.observation_id
                        AND proof.source_entity_id = key.actor_key
                        AND (proof.identifier_authority = 'assemblee' OR
                            (visible.source = 'senat' AND key.actor_key ~ '^senat:person:[A-Za-z0-9]{6}$'))
                    CROSS JOIN LATERAL read_model.resolve_public_graph_node(CASE WHEN registered.kind = 'person' THEN visible.entity_id END) AS resolved
                    WHERE registered.source IN ('assemblee', 'assemblee-archives', 'senat') AND registered.kind = 'person'
                      AND registered.source_entity_id = key.actor_key AND resolved.kind = 'person'
                ) AS candidate
                WHERE candidate.first_anchor = candidate.last_anchor
                ORDER BY candidate.source LIMIT 1
            ) AS person
        )
        """;

    private const string VoteProof = """
        , items AS (
            SELECT ballot.observation_id AS BallotId, ballot.source, ballot.revision, ballot.external_id AS BallotKey,
                   ballot.ballot_number AS BallotNumber, ballot.title, ballot.held_on::text AS HeldOn, ballot.result,
                   CASE WHEN ballot.source = 'senat-votes' THEN 'calculated_from_published_tally' ELSE 'published_result' END AS ResultBasis, ballot.locator AS BallotLocator, vote.external_id AS ObservationKey,
                   vote.actor_key AS ActorKey, person.entity_id AS PersonId, person.source AS PersonSource,
                   person.observation_id AS PersonEvidenceId, person.display_name AS PersonName, vote.position, vote.mandate_id AS MandateId,
                   vote.by_delegation AS ByDelegation, vote.delegator_key AS DelegatorKey, vote.source_status AS SourceStatus,
                   vote.reason_code AS ReasonCode, vote.locator, document.producer, document.title AS Document,
                   document.url AS DocumentUrl, document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.provider_updated_at AS DocumentUpdatedAt, document.license,
                   document.collected_at AS DocumentCollectedAt, document.published_on::text AS DocumentPublishedAt,
                   ingestion.legacy_public_document_key(document.source, document.external_id, document.version, document.sha256) AS DocumentId,
                   ingestion.legacy_public_document_key(actor.source, actor.external_id, actor.version, actor.sha256) AS ActorDocumentId
            FROM page AS vote JOIN ballot ON ballot.observation_id = vote.ballot_id
            JOIN ingestion.document AS document ON document.id = ballot.document_id
            LEFT JOIN people AS person ON (person.publication, person.actor_key) = (ballot.source, vote.actor_key)
            LEFT JOIN ingestion.document AS actor ON actor.id = person.document_id
        )
        """;

    private const string BallotVotes = ActiveEditions + Edition + EditionScope + FindBallot + """
        , page AS MATERIALIZED (
            SELECT vote.* FROM ballot JOIN edition_scope AS request ON request.matches
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_vote
                WHERE (batch_id, ballot_id) = (ballot.batch_id, ballot.observation_id)
                  AND actor_key > coalesce(@after::text, '')
                ORDER BY actor_key LIMIT @limit
            ) AS vote
        ), actor_keys AS (SELECT actor_key FROM page)
        """ + People + VoteProof + """

        SELECT request.edition, request.matches, EXISTS (SELECT FROM ballot) AS ResourceExists, item.*
        FROM edition_scope AS request LEFT JOIN items AS item ON true ORDER BY item.ActorKey
        """;

    private const string PersonScope = """
        , entity_scope AS MATERIALIZED (
            SELECT (array_agg(DISTINCT target.entity_id))[1] AS entity_id
            FROM knowledge.identity AS registered
            CROSS JOIN LATERAL (
                SELECT entity_id FROM read_model.identity WHERE entity_id = registered.id LIMIT 1
            ) AS requested
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(CASE WHEN registered.kind = 'person' THEN requested.entity_id END) AS target
            WHERE registered.kind = 'person' AND target.kind = 'person' AND
        """;

    private static string PersonMembers(bool bySource) => PersonScope +
        (bySource ? " registered.source_entity_id = @sourceId " : " registered.id = @id ") + PersonKeys + People;

    private const string PersonKeys = """

            HAVING count(DISTINCT target.entity_id) = 1
        ), actor_keys AS (
            SELECT DISTINCT registered.source_entity_id AS actor_key
            FROM entity_scope AS anchor
            CROSS JOIN LATERAL read_model.graph_incidence(anchor.entity_id, 'person', 0) AS incidence
            CROSS JOIN LATERAL unnest(incidence.members) AS member(id)
            JOIN knowledge.identity AS registered ON registered.id = member.id
            WHERE registered.kind = 'person' AND registered.source IN ('assemblee', 'assemblee-archives', 'senat')
        )
        """;

    private const string CursorCandidates = """
        SELECT visible.* FROM read_model.parliament_vote AS visible
        WHERE (visible.batch_id, visible.actor_key) = (active.id, person.actor_key) AND visible.ballot_id > @after
        ORDER BY visible.ballot_id LIMIT @window
        """;

    // Rank the indexed keys for this actor before looking up visibility in the public view.
    private const string DateCandidates = """
        SELECT visible.*, ordered.held_on, ordered.ballot_key FROM (
            SELECT candidate.ballot_id, ballot.held_on, (active.source || ':' || proof.external_id) COLLATE "C" AS ballot_key
            FROM ingestion.parliament_vote_observation AS candidate
            JOIN ingestion.parliament_ballot_observation AS ballot ON (ballot.batch_id, ballot.observation_id) = (active.id, candidate.ballot_id)
            JOIN ingestion.observation AS proof ON proof.id = candidate.ballot_id
            WHERE (candidate.batch_id, candidate.actor_key) = (active.id, person.actor_key)
            ORDER BY ballot.held_on DESC, ballot_key OFFSET 0
        ) AS ordered
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.parliament_vote
            WHERE (batch_id, ballot_id, actor_key) = (active.id, ordered.ballot_id, person.actor_key) LIMIT 1
        ) AS visible
        ORDER BY ordered.held_on DESC, ordered.ballot_key LIMIT @window
        """;

    private const string PersonEdition = """
        , person_publication AS (
            SELECT md5(edition || '.' || (
                SELECT coalesce(string_agg(jsonb_build_array(actor_key, anchor_id, observation_id)::text, ',' ORDER BY actor_key), '')
                FROM people
            )) AS edition FROM publication
        ), edition_scope AS MATERIALIZED (
            SELECT edition, @edition::text IS NULL OR edition = @edition AS matches FROM person_publication
        )
        """;

    private static string PersonVotes(bool numberedByDate, bool identifyBySource) => ActiveEditions + Edition +
        PersonMembers(identifyBySource) + PersonEdition + """
        , page AS MATERIALIZED (
            SELECT * FROM (
                SELECT DISTINCT ON (vote.ballot_id) vote.*
                FROM edition_scope AS request JOIN active_batch AS active ON request.matches
                JOIN entity_scope AS anchor ON true JOIN people AS person ON person.anchor_id = anchor.entity_id AND person.publication = active.source
                CROSS JOIN LATERAL (
        """ + (numberedByDate ? DateCandidates : CursorCandidates) + """
                ) AS vote
                ORDER BY vote.ballot_id, vote.actor_key
            ) AS distinct_votes
            ORDER BY
        """ + (numberedByDate ? " held_on DESC, ballot_key " : " ballot_id ") + """
            LIMIT @limit OFFSET @skip
        ), ballot AS MATERIALIZED (
            SELECT visible.*, active.revision FROM page AS vote JOIN active_batch AS active ON active.id = vote.batch_id
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_ballot WHERE (batch_id, observation_id) = (vote.batch_id, vote.ballot_id) LIMIT 1
            ) AS visible
        )
        """ + VoteProof + """

        SELECT request.edition, request.matches, EXISTS (SELECT FROM entity_scope) AS ResourceExists, item.*
        FROM edition_scope AS request LEFT JOIN items AS item ON true ORDER BY
        """ + (numberedByDate ? " item.HeldOn DESC, (item.Source || ':' || item.BallotKey) COLLATE \"C\"" : " item.BallotId");

    private static Task<(PageScope Scope, List<VoteRow> Rows)> ReadPersonVotesAsync(NpgsqlDataSource dataSource, Guid? id,
        string? sourceId, long after, string? edition, int page, int size, bool numberedByDate, CancellationToken token)
    {
        var skip = (page - 1) * size;
        return ReadPageAsync<VoteRow>(dataSource, PersonVotes(numberedByDate, id is null),
            new { source = (string?)null, id, sourceId, after, edition, skip, limit = size + 1, window = skip + size + 1 }, nameof(VoteRow.BallotId), token);
    }

    private static async Task<(PageScope Scope, List<T> Rows)> ReadPageAsync<T>(NpgsqlDataSource dataSource, string sql,
        object parameters, string splitOn, CancellationToken token) where T : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
        var rows = (await connection.QueryAsync<PageScope, T?, (PageScope Scope, T? Item)>(new CommandDefinition(
            sql, parameters, transaction, commandTimeout: 2, cancellationToken: token), static (scope, item) => (scope, item), splitOn)).AsList();
        await transaction.CommitAsync(token);
        return (rows[0].Scope, rows.Select(row => row.Item).OfType<T>().ToList());
    }

    private static IResult PageResult<T, TKey>(PageScope scope, List<T> rows, int size, Func<T, TKey> cursor)
    {
        if (!scope.Matches)
            return Results.Conflict(new { scope.Edition });

        return scope.ResourceExists ? Results.Ok(new
        {
            items = rows.Take(size),
            next = rows.Count > size ? cursor(rows[size - 1]) : default,
            scope.Edition
        }) : Results.NotFound();
    }

    private static object LegacyVote(VoteRow vote)
    {
        var id = $"{vote.Source}:{vote.BallotKey}";
        var attributionId = $"{vote.Source}:attribution:{vote.BallotKey}:{NativeActorId(vote.ActorKey)}";
        var delegatorId = vote.DelegatorKey is { } delegator ? NativeActorId(delegator) : null;
        return new
        {
            id,
            versionId = $"{id}:{vote.DocumentSha256}:{vote.ActorDocumentId}",
            attributionId,
            externalId = vote.BallotKey,
            number = vote.BallotNumber,
            vote.Title,
            date = vote.HeldOn,
            vote.Result,
            vote.ActorDocumentId,
            vote.Position,
            vote.MandateId,
            vote.ByDelegation,
            delegatorId,
            vote.SourceStatus,
            positionReasonCode = vote.ReasonCode,
            sources = new[] { new
            {
                id = vote.DocumentId, vote.Producer, dataset = vote.Document, externalId = vote.BallotKey,
                url = vote.DocumentUrl, title = vote.Document, collectedAt = vote.DocumentCollectedAt,
                publishedAt = vote.Source == SenatVotes.Source ? vote.DocumentUpdatedAt?.ToString("O") : vote.DocumentPublishedAt,
                updatedAt = vote.DocumentUpdatedAt, filename = vote.DocumentVersion.Split(':', 2)[0],
                vote.License, sha256 = vote.DocumentSha256, connector = vote.Source, imported = true,
                vote.Locator, nature = "parliamentary-record", vote.ByDelegation, delegatorId, vote.SourceStatus,
                positionReasonCode = vote.ReasonCode
            } }
        };
    }

    private static string NativeActorId(string key) => key[(key.LastIndexOf(':') + 1)..];

    private sealed record PageScope(string Edition, bool Matches, bool ResourceExists);

    private sealed record BallotRow(long EvidenceId, string Source, long Revision, string ObservationKey,
        string BallotNumber, string Title, string? HeldOn, string Result, string Locator, string ResultBasis,
        string Producer, string Document, string DocumentUrl, string DocumentKey, string DocumentVersion,
        string DocumentSha256, DateTime? DocumentUpdatedAt, string License, string Edition)
    {
        public string? SourceReference => CanonicalReads.Reference("ballot", Source, Revision, ObservationKey);
    }

    private sealed record VoteRow(long BallotId, string Source, long Revision, string BallotKey, string BallotNumber,
        string Title, string? HeldOn, string Result, string ResultBasis, string BallotLocator, string ObservationKey, string ActorKey,
        Guid? PersonId, string? PersonSource, long? PersonEvidenceId, string? PersonName, string Position, string? MandateId, bool? ByDelegation,
        string? DelegatorKey, string? SourceStatus, string? ReasonCode, string Locator, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License,
        [property: JsonIgnore] DateTime DocumentCollectedAt, [property: JsonIgnore] string? DocumentPublishedAt,
        [property: JsonIgnore] string DocumentId, [property: JsonIgnore] string? ActorDocumentId)
    {
        public string? SourceReference => CanonicalReads.Reference("vote", Source, Revision, ObservationKey);
    }
}
