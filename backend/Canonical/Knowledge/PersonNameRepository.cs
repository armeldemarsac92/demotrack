using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.DirectoryVisibility;

namespace Demotrack.Canonical.Knowledge;

internal sealed class PersonNameRepository(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token,
    int? timeout = null)
{
    private CommandDefinition Command(string sql, object parameters) =>
        new(sql, parameters, transaction, commandTimeout: timeout, cancellationToken: token);

    // These keys only widen the indexed lookup. They do not prove a link.
    private const string RelatedRecords = """
        related_roots AS MATERIALIZED (
            SELECT id FROM requested
            UNION
            SELECT link.canonical_id FROM requested
            JOIN knowledge.public_link_candidate link ON link.alias_id = requested.id
        ), related AS MATERIALIZED (
            SELECT id FROM related_roots
            UNION
            SELECT link.alias_id FROM related_roots
            JOIN knowledge.public_link_candidate link ON link.canonical_id = related_roots.id
        )
        """;

    private const string ById = "SELECT unnest(@ids) AS id";

    private const string BySpelling = """
        SELECT projected.entity_id AS id
        FROM unnest(@names) AS names(name_key)
        CROSS JOIN LATERAL (
            SELECT entity_id FROM read_model.projected_identity
            WHERE kind = 'person' AND normalized_name COLLATE "C" = names.name_key
            OFFSET 0
        ) projected
        """;

    internal async Task<Dictionary<Guid, PersonNameGroup>> ForPeopleAsync(Guid[] ids) =>
        PersonNameGroup.Index(await connection.QueryAsync<PersonNameGroup.Member>(Command(Members(ById), new { ids })));

    internal async Task<Dictionary<Guid, PersonNameGroup>> ForNamesAsync(string[] names) =>
        PersonNameGroup.Index(await connection.QueryAsync<PersonNameGroup.Member>(Command(Members(BySpelling), new { names })));

    internal Task<IEnumerable<string>> NamesAsync(Guid[] ids) =>
        connection.QueryAsync<string>(Command($$"""
            WITH requested AS MATERIALIZED ({{ById}}), {{RelatedRecords}}
            SELECT DISTINCT entry.normalized_name
            FROM related
            JOIN read_model.projected_identity entry ON entry.entity_id = related.id
            WHERE entry.kind = 'person' AND entry.normalized_name IS NOT NULL
            """, new { ids }));

    // Resolve each observation independently with the public directory rules.
    // Keep the exact edition of the evidence even for a retained observation.
    private static string Members(string selection) => $$"""
        {{CurrentDirectoryRevisions}}, requested AS MATERIALIZED (
            {{selection}}
        ), {{RelatedRecords}}, eligible AS MATERIALIZED (
            SELECT person.*,
                   CASE WHEN EXISTS (
                       SELECT FROM knowledge.public_link_candidate candidate
                       WHERE candidate.alias_id = person.entity_id
                   ) THEN read_model.directory_visible_anchor(person.entity_id)
                   ELSE person.entity_id END AS anchor_id
            FROM related target
            CROSS JOIN LATERAL (
                SELECT entry.entity_id, entry.observation_id, entry.normalized_name, entry.display_name, entry.source,
                       {{PublicDirectoryEntry}} AS in_directory
                FROM read_model.projected_identity entry
                WHERE entry.entity_id = target.id AND entry.kind = 'person'
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_person_profile WHERE id = entry.entity_id)
                LIMIT 1
            ) person
        )
        SELECT m.entity_id AS Id, m.observation_id AS ObservationId, m.normalized_name AS Name,
               m.anchor_id AS RepresentativeId, m.display_name AS DisplayName, m.source AS Source,
               coalesce(origin.revision, batch.revision) AS Revision, proof.external_id AS ObservationKey,
               birth.value::timestamp AS BirthValue, birth.precision AS BirthPrecision
        FROM eligible m
        JOIN ingestion.observation proof ON proof.id = m.observation_id
        JOIN ingestion.batch batch ON batch.id = proof.batch_id
        LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = m.observation_id
        LEFT JOIN ingestion.person_birth_date birth ON birth.observation_id = coalesce(origin.origin_id, m.observation_id)
        -- A proof may be released individually without publishing its whole edition.
        -- Such a record can support its confirmed person, never a separate root.
        WHERE m.in_directory OR (m.anchor_id <> m.entity_id AND EXISTS (
            SELECT FROM read_model.published_identity individual
            WHERE individual.entity_id = m.entity_id AND individual.kind = 'person'
              AND individual.observation_id = m.observation_id
            OFFSET 0
        ))
        """;

    internal async Task<HashSet<(Guid Owner, Guid Target)>> ExcludedAsync(
        IEnumerable<(Guid Owner, Guid Target)> comparisons, Dictionary<Guid, PersonNameGroup> groups)
    {
        var pairs = comparisons.Distinct().ToArray();
        if (pairs.Length == 0)
            return [];

        var records = groups.Values.Distinct().SelectMany(group => group.Members).ToArray();
        var excluded = await connection.QueryAsync<(Guid, Guid)>(Command("""
            WITH members AS MATERIALIZED (
                SELECT * FROM unnest(@members, @roots) AS record(id, root)
            )
            SELECT DISTINCT pair.owner, pair.target
            FROM unnest(@owners, @targets) AS pair(owner, target)
            JOIN members a ON a.root = pair.owner
            JOIN members b ON b.root = pair.target
            WHERE EXISTS (SELECT FROM knowledge.identity_exclusion WHERE entity_kind = 'person' AND restored_at IS NULL)
              AND read_model.identity_link_excluded(a.id, b.id)
            """, new
        {
            members = records.Select(m => m.Id).ToArray(),
            roots = records.Select(m => m.RepresentativeId).ToArray(),
            owners = pairs.Select(p => p.Owner).ToArray(),
            targets = pairs.Select(p => p.Target).ToArray()
        }));
        return excluded.ToHashSet();
    }
}
