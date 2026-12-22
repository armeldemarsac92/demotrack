using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class PositionPublication
{
    // Bind both participants before checking visibility. An observation id alone lets the
    // planner evaluate identity restrictions across the whole corpus.
    internal const string PositionEvidence = """
        JOIN ingestion.observation AS evidence ON evidence.id = position.observation_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = position.observation_id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (position.source, coalesce(linked.document_id, position.document_id))
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.projected_identity
            WHERE (entity_id, source) = (position.person_id, position.source)
              AND (revision = position.revision OR EXISTS (
                  SELECT FROM knowledge.document_support s
                  WHERE s.source = position.source AND s.external_id = position.external_id
                    AND s.original_observation_id IS NOT NULL AND s.withdrawn_at IS NULL))
            LIMIT 1
        ) AS person
        CROSS JOIN LATERAL (
            SELECT display_name, observation_id FROM read_model.projected_identity
            WHERE (entity_id, source, revision) = (position.organization_id, position.source, position.revision)
            UNION ALL
            SELECT NULL, NULL WHERE position.organization_id IS NULL
            LIMIT 1
        ) AS organization
        """;

    internal const string VisiblePosition = """
        FROM candidate
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.position
            WHERE (observation_id, person_id) = (candidate.id, candidate.person_id)
              AND organization_id IS NOT DISTINCT FROM candidate.organization_id
            LIMIT 1
        ) AS position
        """ + "\n" + PositionEvidence + "\n" + """
        -- The position already requires a public observation. Check the published edition
        -- and its accepted scope together, retaining the individual exception for released pieces.
        WHERE CASE WHEN EXISTS (
            SELECT FROM read_model.directory_current_revision AS edition
            JOIN ingestion.batch AS batch USING (source, revision)
            WHERE (edition.source, edition.revision) = (position.source, position.revision)
              AND (batch.publication_scope = '' OR EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  WHERE (accepted.source, accepted.scope, accepted.revision) =
                        (batch.source, batch.publication_scope, batch.revision)))
        ) THEN true ELSE read_model.observation_is_published(position.observation_id) END
        """;

    // A re-reading may have its own organization key. Follow the attested episode
    // and validate each supporting observation against its own public participants.
    internal static async Task<ILookup<long, long>> VisibleSupportsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, (long Primary, long Member)[] members, CancellationToken token)
    {
        var secondary = (await connection.QueryAsync<(long Primary, long Support)>(new CommandDefinition("""
            SELECT primary_observation_id, observation_id FROM read_model.secondary_document_position
            WHERE primary_observation_id = ANY(@owners)
            """, new { owners = members.Select(item => item.Member).Distinct().ToArray() },
            transaction, commandTimeout: 2, cancellationToken: token))).ToLookup(link => link.Primary, link => link.Support);
        var pairs = members.SelectMany(link => secondary[link.Member].Prepend(link.Member)
                .Where(id => id != link.Primary).Select(id => (link.Primary, Support: id)))
            .Distinct().ToArray();
        var witnesses = pairs.Select(pair => pair.Support).Distinct().ToArray();
        var visible = witnesses.Length == 0 ? [] : await VisibleObservationIdsAsync(connection, transaction, witnesses, token, includeSecondary: true);
        return pairs.Where(pair => visible.Contains(pair.Support)).ToLookup(pair => pair.Primary, pair => pair.Support);
    }

    internal static async Task<HashSet<long>> VisibleObservationIdsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] ids, CancellationToken token, bool includeSecondary = false)
    {
        const string candidate = """
            WITH candidate AS MATERIALIZED (
                SELECT observation_id AS id, person_id, organization_id FROM read_model.projected_position
                WHERE observation_id = ANY(@ids)
            ) SELECT position.observation_id
            """;
        return (await connection.QueryAsync<long>(new CommandDefinition(candidate + "\n" +
            (includeSecondary ? VisiblePositionProof : VisiblePosition), new { ids }, transaction,
            commandTimeout: 2, cancellationToken: token))).ToHashSet();
    }

    // The ordinary position list hides redundant readings. Their exact public
    // documentary observations are still addressable while that support exists.
    internal static readonly string VisiblePositionProof = VisiblePosition.Replace("FROM read_model.position", "FROM read_model.supported_position", StringComparison.Ordinal)
        + """

        AND (EXISTS (SELECT FROM read_model.position visible WHERE visible.observation_id = position.observation_id)
             OR EXISTS (SELECT FROM read_model.secondary_document_position support WHERE support.observation_id = position.observation_id))
        """;
}
