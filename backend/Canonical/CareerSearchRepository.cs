using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record CareerCandidate(Guid Id, bool Expand);

internal sealed record CareerHolder(Guid Id, string Name, Guid[] Identities);

internal sealed class CareerSearchRepository(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    private CommandDefinition Command(string sql, object? parameters, CancellationToken token) =>
        new(sql, parameters, transaction, commandTimeout: 15, cancellationToken: token);

    internal const string InstitutionalCandidates = """
        SELECT person_id, observation_id FROM read_model.career_search_fact
        WHERE position_kind = ANY(@kinds) AND organization_id IS NOT NULL
          AND assertion_kind IN ('official_record', 'official_decision')
        """;

    // Search only plausible holders. The candidate index can include stale
    // or excluded aliases. ReadHoldersAsync verifies the root and its members.
    internal Task OpenAsync(string mode, string needle, string? terms, Guid? after, string[]? sources, Guid[]? organizations, CancellationToken token)
    {
        const string institutional = InstitutionalCandidates + "\n" + """
              AND (@sources::text[] IS NULL OR source = ANY(@sources))
              AND (@organizations::uuid[] IS NULL OR organization_id = ANY(@organizations))
            """;
        const string privateRole = """
            SELECT person_id, observation_id FROM read_model.career_search_fact
            WHERE sector = 'private'
            UNION ALL
            SELECT role.person_id, role.observation_id FROM ingestion.bodacc_mandate_check proof
            JOIN ingestion.batch edition ON edition.id = proof.batch_id
            JOIN read_model.projected_position role ON role.external_id = edition.publication_scope
            """;
        const string lobbying = """
            SELECT person_id, observation_id FROM read_model.career_search_fact
            WHERE position_kind = 'lobbying_representative' AND effective_from IS NOT NULL
            """;
        var seeds = mode switch
        {
            "institutional" => institutional,
            "collaboration-to-lobbying" => lobbying,
            "cabinet-to-lobbying" => lobbying + "\nUNION ALL SELECT canonical_id, NULL::bigint FROM knowledge.career_piece WHERE appointment IS NOT NULL",
            _ => privateRole
        };
        var sql = $$"""
            DECLARE career_ids NO SCROLL CURSOR FOR
            WITH seeds AS MATERIALIZED ({{seeds}}),
            owners AS (
                SELECT person_id AS id, observation_id FROM seeds
                UNION ALL
                SELECT link.canonical_id, seeds.observation_id FROM seeds
                JOIN knowledge.public_link_candidate link ON link.alias_id = seeds.person_id
            ), names AS MATERIALIZED (
                SELECT entity_id FROM read_model.projected_identity named
                WHERE @terms::text IS NOT NULL AND named.kind = 'person' AND
                  (strpos(named.normalized_name, @needle) > 0 OR
                   to_tsvector('simple', named.normalized_name) @@ to_tsquery('simple', @terms))
            )
            SELECT id, @terms::text IS NOT NULL OR count(observation_id) > 0 AS Expand
            FROM owners WHERE (@after::uuid IS NULL OR id > @after)
              AND (@terms::text IS NULL OR id IN (
                  SELECT entity_id FROM names
                  UNION ALL
                  SELECT link.canonical_id FROM names JOIN knowledge.public_link_candidate link ON link.alias_id = names.entity_id))
            GROUP BY id
            {{(mode == "institutional" ? "HAVING count(DISTINCT observation_id) > 1" : "")}}
            ORDER BY id
            """;
        return connection.ExecuteAsync(Command(sql, new { needle, terms, after, sources, organizations, kinds = CareerRole.InstitutionalKinds }, token));
    }

    internal async Task<CareerCandidate[]> NextAsync(int count, CancellationToken token) =>
        (await connection.QueryAsync<CareerCandidate>(Command(FormattableString.Invariant($"FETCH FORWARD {count} FROM career_ids"), null, token))).ToArray();

    // A documented transition already identifies its participants. Name searches
    // and ordinary chronological pairs also need the other public aliases.
    internal async Task<List<CareerHolder>> ReadHoldersAsync(CareerCandidate[] candidates, string needle, string? terms,
        ILookup<Guid, CareerSupport> supports, CancellationToken token)
    {
        const string sql = """
            SELECT person.entity_id, person.display_name, incidence.members
            FROM unnest(@ids::uuid[], @expand::boolean[]) WITH ORDINALITY AS candidate(id, expand, ordinal)
            CROSS JOIN LATERAL read_model.resolve_public_graph_node((SELECT id FROM knowledge.identity WHERE id = candidate.id AND kind = 'person')) person
            LEFT JOIN LATERAL read_model.graph_incidence(
                CASE WHEN candidate.expand THEN person.entity_id END, 'person', 0) incidence ON true
            WHERE (person.entity_id, person.kind) = (candidate.id, 'person')
              AND (NOT candidate.expand OR incidence.members IS NOT NULL)
              AND (@terms::text IS NULL OR EXISTS (
                  SELECT FROM read_model.projected_identity named
                  WHERE named.entity_id = ANY(incidence.members) AND named.kind = 'person'
                    AND (strpos(named.normalized_name, @needle) > 0 OR
                         to_tsvector('simple', named.normalized_name) @@ to_tsquery('simple', @terms))
                    AND EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = named.entity_id LIMIT 1)))
            ORDER BY candidate.ordinal
            """;
        var ids = candidates.Select(candidate => candidate.Id).ToArray();
        var expand = candidates.Select(candidate => candidate.Expand).ToArray();
        var rows = await connection.QueryAsync<(Guid Id, string Name, Guid[]? Members)>(Command(sql, new { ids, expand, needle, terms }, token));
        return rows.Select(row => new CareerHolder(row.Id, row.Name,
            row.Members ?? supports[row.Id].Select(link => link.Alias).Prepend(row.Id).Distinct().ToArray())).ToList();
    }

    internal async Task<List<CareerRole>> RolesAsync(Guid[] members, bool institutional, CancellationToken token)
    {
        const string sql = """
            SELECT observation_id AS Id, person_id AS PersonId, organization_id AS OrganizationId, organization_key AS OrganizationKey,
                   original_type AS OfficeType, normalized_title AS NormalizedTitle, position_kind AS Kind, temporal_status AS Status,
                   assertion_kind AS Assertion, source, external_id AS SourceKey, sector AS OfficeSector, effective_from::timestamp AS "Start",
                   effective_to::timestamp AS "End", effective_from_precision AS StartPrecision, effective_to_precision AS EndPrecision,
                   effective_from_raw AS StartRaw, effective_to_raw AS EndRaw, temporal_conflict AS Conflict,
                   observed_on::timestamp AS Observed, declared_retained AS Retained
            FROM read_model.career_search_fact
            WHERE person_id = ANY(@members) AND (NOT @institutional OR position_kind = ANY(@kinds))
            """;
        return (await connection.QueryAsync<CareerRole>(Command(sql, new { members, institutional, kinds = CareerRole.InstitutionalKinds }, token))).AsList();
    }

    // Only a published episode on a public member of this identity can establish
    // responsibility. An index hit or a name match is insufficient.
    internal async Task<Dictionary<Guid, CareerRole>> PublicOfficesAsync(Guid[] people, CancellationToken token)
    {
        if (people.Length == 0)
            return [];

        var members = (await connection.QueryAsync<(Guid Holder, Guid Member)>(Command("""
            SELECT holder.id, member.id FROM unnest(@people::uuid[]) holder(id)
            CROSS JOIN LATERAL read_model.graph_incidence(holder.id, 'person', 0) graph
            CROSS JOIN LATERAL unnest(graph.members) member(id)
            WHERE EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = member.id LIMIT 1)
            """, new { people }, token))).ToArray();
        var roles = await RolesAsync(members.Select(pair => pair.Member).Distinct().ToArray(), true, token);
        var offices = roles.Where(role => role.Usable && role.Institutional).ToArray();
        if (offices.Length == 0)
            return [];

        var institutions = await InstitutionsAsync(offices.Select(role => role.OrganizationId!.Value).Distinct().ToArray(), token);
        var verified = offices.Where(role => institutions.ContainsKey(role.OrganizationId!.Value)).ToArray();
        var visible = new HashSet<long>();
        foreach (var chunk in verified.Select(role => role.Id).Chunk(100))
            visible.UnionWith(await PositionPublication.VisibleObservationIdsAsync(connection, transaction, chunk, token));

        return members.Join(verified.Where(role => visible.Contains(role.Id)), pair => pair.Member, role => role.PersonId,
                (pair, role) => (pair.Holder, Role: role))
            .GroupBy(pair => pair.Holder)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Role)
                .OrderBy(role => role.Source, StringComparer.Ordinal).ThenBy(role => role.SourceKey, StringComparer.Ordinal).First());
    }

    internal async Task<Dictionary<Guid, Guid>> InstitutionsAsync(Guid[] ids, CancellationToken token) =>
        (await new GraphIdentityReads(connection, transaction, token).ResolveAsync(ids))
            .Where(item => item.Value.Kind == "organization").ToDictionary(item => item.Key, item => item.Value.Id);

    internal Task<IEnumerable<CareerSupport>> CabinetSupportsAsync(Guid[] ids, CancellationToken token) =>
        connection.QueryAsync<CareerSupport>(Command("""
            SELECT DISTINCT p.canonical_id AS Holder, p.alias_id AS Alias, p.former, p.employment,
                   p.registry_role AS Registry, unit.canonical_id AS LegalUnit
            FROM knowledge.career_piece p
            LEFT JOIN read_model.lobbying_legal_unit_identity_evidence unit
              ON (unit.canonical_observation_id, unit.alias_observation_id) = (p.registration, p.registry_org)
            WHERE p.canonical_id = ANY(@ids) AND p.appointment IS NOT NULL
              AND read_model.territorial_link_allowed(p.canonical_id, p.alias_id)
              AND NOT EXISTS (SELECT FROM read_model.person_representatives(p.alias_id, p.canonical_id))
              AND EXISTS (SELECT FROM read_model.published_identity alias WHERE alias.entity_id = p.alias_id AND alias.kind = 'person' LIMIT 1)
              AND EXISTS (SELECT FROM read_model.career_identity current
                  WHERE (current.canonical_id, current.alias_id, current.canonical_observation_id, current.alias_observation_id) =
                        (p.canonical_id, p.alias_id, p.canonical_observation_id, p.alias_observation_id))
              AND NOT EXISTS (
                  SELECT FROM unnest(ARRAY[p.canonical_observation_id, p.alias_observation_id, p.witness,
                      p.employer, p.registry_org, p.former, p.appointment, p.branch, p.registrant]) AS piece(id)
                  WHERE piece.id IS NOT NULL AND NOT EXISTS (
                      SELECT FROM ingestion.public_observation WHERE id = piece.id OFFSET 0))
              AND (p.plan IS NULL OR (knowledge.career_lead_current(p.plan) AND knowledge.career_lead_current(p.plan_org)))
              AND (p.registration IS NULL OR unit.canonical_id IS NOT NULL)
            """, new { ids }, token));
}
