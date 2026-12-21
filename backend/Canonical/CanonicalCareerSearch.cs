using System.Data;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    internal static bool ValidCareerOrganization(string? identity) => identity is { Length: > 0 and <= 200 } &&
        identity.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_' or ' ');

    internal static async Task<IResult> SearchCareerAsync(NpgsqlDataSource dataSource, CanonicalSearch.Query query,
        string needle, string? terms, int page, int size, bool legacy, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan",
            transaction: transaction, cancellationToken: token));
        var organization = query.OrganizationId is null ? null :
            await ResolveCareerOrganizationAsync(connection, transaction, query.OrganizationId, token);
        if (query.OrganizationId is not null && organization is null)
            return Results.NotFound();
        var offices = organization is null ? null : await connection.QuerySingleAsync<Guid[]>(new CommandDefinition("""
            SELECT members FROM read_model.graph_incidence(@id, 'organization', 0)
            """, new { organization.Id }, transaction, cancellationToken: token));

        var repository = new CareerSearchRepository(connection, transaction);
        var selection = new CareerSelection(query, offices);
        await repository.OpenAsync(query.Career!, needle, terms, query.After, selection.Sources, offices, token);
        var skip = (page - 1) * size;
        var hits = new List<CareerResult>();
        while (hits.Count <= size)
        {
            var next = await repository.NextAsync(PositionPageSize, token);
            if (next.Length == 0)
                break;
            var proofs = query.Career == "cabinet-to-lobbying"
                ? await repository.CabinetSupportsAsync(next.Select(candidate => candidate.Id).ToArray(), token)
                : [];
            var supports = proofs.ToLookup(link => link.Holder);
            var holders = await repository.ReadHoldersAsync(next, needle, terms, supports, token);
            if (holders.Count == 0)
                continue;
            var roles = await SearchRolesAsync(connection, transaction, repository, holders, query.Career!, token);
            var roleIds = roles.SelectMany(group => group.Select(role => role.Id)).Distinct().ToArray();
            var episodes = await PositionEpisodes.ForObservationsAsync(connection, transaction, roleIds, token);
            foreach (var holder in holders)
            {
                var candidates = holder.Identities.SelectMany(id => roles[id]).ToArray();
                if (candidates.Length < 2)
                    continue;
                var match = selection.Find(candidates.Select(role => role with
                {
                    Episode = episodes.GetValueOrDefault(role.Id)?.Id ?? role.Id
                }), supports[holder.Id].Where(s => holder.Identities.Contains(s.Alias)));
                if (match is null)
                    continue;
                if (skip > 0)
                {
                    skip--;
                    continue;
                }
                var hitEpisodes = match.Roles.Where(role => episodes.ContainsKey(role.Id))
                    .ToDictionary(role => role.Id, role => episodes[role.Id]);
                hits.Add(new(holder.Id, holder.Name, match, hitEpisodes));
                if (hits.Count > size)
                    break;
            }
        }

        var visible = hits.Take(size).ToArray();
        var ids = visible.SelectMany(hit => hit.Match.Roles).Select(role => role.Id).Distinct().ToArray();
        var witnesses = visible.SelectMany(hit => hit.Witnesses).ToDictionary(link => link.Key, link => link.Value);
        var positions = await CareerPositionDetailsAsync(connection, transaction, ids, witnesses, token);
        var byId = positions.ToDictionary(position => position.EvidenceId);
        var results = new List<object>(visible.Length);
        foreach (var hit in visible)
        {
            var roles = hit.Match.Roles.Select(role => byId[role.Id] with { Sector = role.Sector }).ToArray();
            results.Add(new
            {
                hit.Id,
                kind = "person",
                hit.Name,
                hit.Match.Corroborated,
                positions = legacy ? roles.Select(role => ProfilePosition(role)).ToArray() : (object)roles,
                matchedFacts = Array.Empty<object>()
            });
        }
        await transaction.CommitAsync(token);
        return legacy
            ? Results.Ok(new { items = results, page, pageSize = size, hasMore = hits.Count > size })
            : Results.Ok(new { items = results, next = hits.Count > size ? visible[^1].Id : (Guid?)null });
    }

    private static async Task<ILookup<Guid, CareerRole>> SearchRolesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CareerSearchRepository repository, List<CareerHolder> holders,
        string mode, CancellationToken token)
    {
        var identities = holders.SelectMany(holder => holder.Identities).Distinct().ToArray();
        var candidates = await repository.RolesAsync(identities, mode == "institutional", token);
        var roles = candidates.Where(role => role.Usable).ToArray();
        var visible = new HashSet<long>();
        foreach (var ids in roles.Select(role => role.Id).Chunk(100))
            visible.UnionWith(await PositionPublication.VisibleObservationIdsAsync(connection, transaction, ids, token));
        roles = roles.Where(role => visible.Contains(role.Id)).ToArray();

        var management = roles.Where(role => role is { Kind: "management", Retained: not false }).Select(role => role.Id).ToArray();
        var mandates = await CorporateMandatesAsync(connection, transaction, management, token);
        var offices = mode == "institutional" ? roles.Where(role => role.Institutional)
            .Select(role => role.OrganizationId!.Value).Distinct().ToArray() : [];
        var institutions = offices.Length == 0 ? [] : await repository.InstitutionsAsync(offices, token);
        return roles.Select(role =>
        {
            if (mandates.TryGetValue(role.Id, out var mandate))
                return role with
                {
                    OfficeSector = role.OfficeSector is null or "unknown" ? mandate.Sector ?? role.OfficeSector : role.OfficeSector,
                    LegalUnit = mandate.CorporateMandateOrganization?.LegalUnitId
                };
            if (role.OrganizationId is { } id && institutions.TryGetValue(id, out var institution))
                return role with { Institution = institution };
            return role;
        }).ToLookup(role => role.PersonId);
    }

    private static async Task<IResult> SearchOrganizationAsync(string? identity, NpgsqlDataSource dataSource, CancellationToken token)
    {
        if (!ValidCareerOrganization(identity))
            return Results.BadRequest();
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var organization = await ResolveCareerOrganizationAsync(connection, null, identity!, token);
        return organization is null ? Results.NotFound() : Results.Ok(organization);
    }

    private static async Task<CareerOrganization?> ResolveCareerOrganizationAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, string identity, CancellationToken token)
    {
        const string prefix = "canonical:organization:";
        var key = identity.StartsWith(prefix, StringComparison.Ordinal) ? identity[prefix.Length..] : identity;
        var rows = (await connection.QueryAsync<CareerOrganization>(new CommandDefinition("""
            SELECT DISTINCT visible.entity_id AS Id, visible.kind, visible.display_name AS Name
            FROM knowledge.identity candidate
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(candidate.id) visible
            WHERE candidate.kind = 'organization' AND visible.kind = 'organization'
              AND (candidate.id = @id OR (@id::uuid IS NULL AND candidate.source_entity_id = @key))
            LIMIT 2
            """, new { key, id = Guid.TryParse(key, out var guid) ? guid : (Guid?)null }, transaction,
            commandTimeout: 5, cancellationToken: token))).AsList();
        return rows.Count == 1 ? rows[0] : null;
    }

    private sealed record CareerOrganization(Guid Id, string Kind, string Name);
    private sealed record CareerResult(Guid Id, string Name, CareerMatch Match, Dictionary<long, PositionEpisode> Witnesses);
}
