using System.Threading.RateLimiting;
using Demotrack.Graph;

namespace Demotrack;

internal static class PublicApi
{
    public static void AddApiServices(this IServiceCollection services)
    {
        services.AddOpenApi();
        services.AddProblemDetails();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetConcurrencyLimiter(
                    "public-api", _ => new ConcurrencyLimiterOptions { PermitLimit = 16, QueueLimit = 4 }));
        });
    }

    public static void MapPublicApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/search", (GraphStore graph, string? q, string? kind, int? page, int? pageSize, string? career,
            string? organizationId, [AsParameters] CareerSearchFilters filters, CancellationToken token) =>
            SearchAsync(graph, q, kind, false, page, pageSize, token, career: career, organizationId: organizationId, careerFilters: filters));
        api.MapGet("/persons", (GraphStore graph, int? page, int? pageSize, CancellationToken token) =>
            SearchAsync(graph, null, "person", false, page, pageSize, token));
        api.MapGet("/organizations", (GraphStore graph, bool? roots, int? page, int? pageSize, string? source, CancellationToken token) =>
            SearchAsync(graph, null, "organization", roots.GetValueOrDefault(), page, pageSize, token, source));
        api.MapGet("/search/export", async (GraphStore graph, string? q, string? kind, string? career, string? organizationId,
            string? format, [AsParameters] CareerSearchFilters filters, CancellationToken token) =>
        {
            if (!ValidSearch(q, kind, career, organizationId) || !filters.IsValid || (career is null && !filters.IsEmpty))
            {
                return Results.BadRequest(new { message = "Recherche ou type invalide." });
            }

            if (format is not (null or "json" or "csv"))
            {
                return Results.BadRequest(new { message = "Format d’export invalide." });
            }

            const int resultLimit = 100;
            var criteria = new
            {
                q = SearchTerm(q), kind = kind ?? (career is null ? null : "person"), career, organizationId,
                source = filters.Source, sector = filters.Sector, roleKind = filters.RoleKind, proofNature = filters.ProofNature,
                fromYear = filters.FromYear, toYear = filters.ToYear
            };
            var matches = await graph.SearchAsync(criteria.q, criteria.kind, false, 0, resultLimit + 1, token,
                career: career, organizationId: organizationId, careerFilters: filters);
            var items = matches.Take(resultLimit).ToArray();
            var truncated = matches.Length > resultLimit;
            var generatedAt = DateTimeOffset.UtcNow;
            var scope = career switch
            {
                null => "public-entity-search",
                "institutional" => "institutional-functions-search",
                _ => "public-career-search"
            };
            return format == "csv"
                ? SearchExport.Csv(items, criteria, generatedAt, scope, resultLimit, truncated, includeObservation: career == "institutional")
                : Results.Ok(new { items, truncated, criteria, generatedAt, scope, resultLimit });
        });
        api.MapGet("/organizations/{id}", async (GraphStore graph, string id, CancellationToken token) =>
            ValidId(id) ? Found(await graph.OrganizationAsync(id, token)) : InvalidId());
        api.MapGet("/organizations/{id}/career", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            OrganizationPageAsync(graph, id, page, pageSize, graph.OrganizationCareersAsync, token));
        api.MapGet("/organizations/{id}/contracts", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            OrganizationPageAsync(graph, id, page, pageSize, graph.ContractsAsync, token));
        api.MapGet("/organizations/{id}/lobbying", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            OrganizationPageAsync(graph, id, page, pageSize, graph.LobbyingActivitiesAsync, token));
        api.MapGet("/organizations/{id}/lobbying/exercises", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            OrganizationPageAsync(graph, id, page, pageSize, graph.LobbyingExercisesAsync, token));
        api.MapGet("/organizations/{id}/lobbying/clients", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            OrganizationPageAsync(graph, id, page, pageSize, graph.LobbyingClientsAsync, token));
        api.MapGet("/persons/{id}", async (GraphStore graph, string id, CancellationToken token) =>
            ValidId(id) ? Found(await graph.PersonAsync(id, token)) : InvalidId());
        api.MapGet("/persons/{id}/verified-identity", async (GraphStore graph, string id, CancellationToken token) =>
            ValidId(id) ? Found(await graph.ReadCanonicalIdentityAsync(id, token)) : InvalidId());
        api.MapGet("/persons/{id}/career", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            ParliamentPageAsync(graph, id, page, pageSize, graph.CareerAsync, token));
        api.MapGet("/persons/{id}/declared-collaborations", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            ValidAssemblyPersonId(id)
                ? ParliamentPageAsync(graph, id, page, pageSize, graph.DeclaredCollaborationsAsync, token)
                : Task.FromResult(InvalidId()));
        api.MapGet("/persons/{id}/decisions", async (GraphStore graph, string id, CancellationToken token) =>
        {
            if (!ValidId(id))
            {
                return InvalidId();
            }

            var person = await graph.PersonAsync(id, token);
            return person is null
                ? Results.NotFound()
                : Results.Ok(person.TryGetValue("decisions", out var decisions) ? decisions : Array.Empty<object>());
        });
        api.MapGet("/persons/{id}/votes", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            ParliamentPageAsync(graph, id, page, pageSize, graph.VotesAsync, token));
        api.MapGet("/persons/{id}/collaborations", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            ParliamentPageAsync(graph, id, page, pageSize, graph.ParliamentaryCollaborationsAsync, token));
        api.MapGet("/collaborations", async (GraphStore graph, string? q, string? mode, int? page, int? pageSize, CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (query.Length is < 2 or > 120)
                return Results.BadRequest(new { message = "Indiquez un nom de 2 à 120 caractères." });

            if (mode is not (null or "declared"))
                return InvalidCollaborationMode();

            if (!TryPage(page, pageSize, out var number, out var size))
                return InvalidPage();

            return Page(await SearchCollaborationsAsync(graph, query, mode, (number - 1) * size, size + 1, token), number, size);
        });
        api.MapGet("/collaborations/export", async (GraphStore graph, string? q, string? mode, string? format, CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (query.Length is < 2 or > 120)
                return Results.BadRequest(new { message = "Indiquez un nom de 2 à 120 caractères." });

            if (mode is not (null or "declared"))
                return InvalidCollaborationMode();

            if (format is not (null or "json" or "csv"))
                return Results.BadRequest(new { message = "Format d’export invalide." });

            const int resultLimit = 100;
            var declared = mode == "declared";
            var scope = declared ? "declared-parliamentary-collaboration-search" : "assemblee-collaboration-search";
            object criteria = declared ? new { q = query, mode } : new { q = query };
            var matches = await SearchCollaborationsAsync(graph, query, mode, 0, resultLimit + 1, token);
            var items = matches.Take(resultLimit).ToArray();
            var truncated = matches.Length > resultLimit;
            var generatedAt = DateTimeOffset.UtcNow;
            if (format != "csv")
                return Results.Ok(new { items, truncated, criteria, generatedAt, scope, resultLimit });

            return declared
                ? SearchExport.DeclaredCollaborationsCsv(items, criteria, generatedAt, scope, resultLimit, truncated)
                : SearchExport.CollaborationsCsv(items, criteria, generatedAt, scope, resultLimit, truncated);
        });
        api.MapGet("/shared-employers", async (GraphStore graph, string? q, int? page, int? pageSize, CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (query.Length is 1 or > 120)
                return Results.BadRequest(new { message = "Indiquez un terme de 2 à 120 caractères ou laissez la recherche vide." });

            if (!TryPage(page, pageSize, out var number, out var size))
                return InvalidPage();

            return Page(await graph.SharedEmployersAsync(query, (number - 1) * size, size + 1, token), number, size);
        });
        api.MapGet("/shared-employers/export", async (GraphStore graph, string? q, string? format, CancellationToken token) =>
        {
            var query = SearchTerm(q);
            if (query.Length is 1 or > 120)
                return Results.BadRequest(new { message = "Indiquez un terme de 2 à 120 caractères ou laissez la recherche vide." });

            if (format is not (null or "json" or "csv"))
                return Results.BadRequest(new { message = "Format d’export invalide." });

            const int resultLimit = 100;
            const string scope = "shared-employer-search";
            var criteria = new { q = query };
            var matches = await graph.SharedEmployersAsync(query, 0, resultLimit + 1, token);
            var items = matches.Take(resultLimit).ToArray();
            var truncated = matches.Length > resultLimit;
            var generatedAt = DateTimeOffset.UtcNow;
            return format == "csv"
                ? SearchExport.SharedEmployersCsv(items, criteria, generatedAt, scope, resultLimit, truncated)
                : Results.Ok(new { items, truncated, criteria, generatedAt, scope, resultLimit });
        });
        api.MapGet("/persons/{id}/amendments", (GraphStore graph, string id, int? page, int? pageSize, CancellationToken token) =>
            ParliamentPageAsync(graph, id, page, pageSize, graph.AmendmentsAsync, token));
        api.MapGet("/statistics", async (GraphStore graph, CancellationToken token) =>
            Results.Ok(await graph.StatisticsAsync(token)));
        api.MapGet("/data-freshness", async (GraphStore graph, CancellationToken token) =>
            Results.Ok(new { items = await graph.FreshnessAsync(token), checks = await graph.SyncChecksAsync(token) }));
        api.MapGet("/jorf/coverage", async (GraphStore graph, CancellationToken token) =>
            Results.Ok(new { items = await graph.JorfStockCoverageAsync(token) }));
        api.MapGet("/quality", async (GraphStore graph, CancellationToken token) =>
            Found(await graph.ReadGraphQualityAsync(token)));
        api.MapGet("/prevention", async (GraphStore graph, string? type, int? page, int? pageSize, CancellationToken token) =>
        {
            if (type is not (null or "avis" or "deports"))
            {
                return Results.BadRequest(new { message = "Type de mesure invalide." });
            }

            if (!TryPage(page, pageSize, out var number, out var size))
            {
                return InvalidPage();
            }

            var source = type == "avis" ? "ethics" : "recusals";
            return Page(await graph.PreventionAsync(source, (number - 1) * size, size + 1, token), number, size);
        });
        api.MapGet("/sources/{id}", async (GraphStore graph, string id, CancellationToken token) =>
            ValidId(id) ? Found(await graph.SourceAsync(id, token)) : InvalidId());
        api.MapGet("/sources", async (GraphStore graph, int? page, int? pageSize, CancellationToken token) =>
        {
            if (!TryPage(page, pageSize, out var number, out var size))
            {
                return InvalidPage();
            }

            var records = await graph.SourcesAsync((number - 1) * size, size + 1, token);
            return Page(records, number, size);
        });
        api.MapGet("/graph", GraphAsync);
    }

    private static async Task<IResult> SearchAsync(
        GraphStore graph, string? query, string? kind, bool roots, int? page, int? pageSize, CancellationToken token,
        string? source = null, string? career = null, string? organizationId = null, CareerSearchFilters? careerFilters = null)
    {
        if (!ValidSearch(query, kind, career, organizationId) || source is not (null or "dila" or "hatvp")
            || careerFilters is { IsValid: false } || (career is null && careerFilters is { IsEmpty: false }))
        {
            return Results.BadRequest(new { message = "Recherche ou type invalide." });
        }

        if (!TryPage(page, pageSize, out var number, out var size))
        {
            return InvalidPage();
        }

        var matches = await graph.SearchAsync(SearchTerm(query), kind, roots, (number - 1) * size, size + 1, token,
            source, career, organizationId, careerFilters);
        return Page(matches, number, size);
    }

    private static async Task<IResult> GraphAsync(
        GraphStore graph, string kind, string id, string? type, int? from, int? to, CancellationToken token)
    {
        if (kind is not ("person" or "organization") || !ValidId(id) ||
            type is not (null or "person" or "organization") || from is < 1000 or > 9999 ||
            to is < 1000 or > 9999 || from > to)
        {
            return Results.BadRequest(new { message = "Type ou identifiant invalide." });
        }

        var root = kind == "person"
            ? await graph.PersonAsync(id, token)
            : await graph.OrganizationAsync(id, token);
        if (root is null)
        {
            return Results.NotFound();
        }

        static Dictionary<string, object?> Node(IDictionary<string, object?> entity) => new()
        {
            ["id"] = entity["id"], ["name"] = entity["name"], ["kind"] = entity["kind"],
            ["subtitle"] = entity.TryGetValue("subtitle", out var subtitle) ? subtitle : null
        };

        var nodes = new Dictionary<string, Dictionary<string, object?>> { [id] = Node(root) };
        var edges = new List<object>();
        var truncated = false;
        void Link(IDictionary<string, object?> other, string label, object? sources, bool outgoing = true)
        {
            if (type is not null && !Equals(other["kind"], type))
            {
                return;
            }

            if ((from.HasValue || to.HasValue) && (sources is not IEnumerable<object> evidence ||
                !evidence.Cast<IDictionary<string, object?>>().Any(proof =>
                    proof.TryGetValue("publishedAt", out var date) && date is string { Length: >= 4 } text &&
                    int.TryParse(text.AsSpan(0, 4), out var year) && year >= (from ?? 1000) && year <= (to ?? 9999))))
            {
                return;
            }

            var otherId = (string)other["id"]!;
            if (edges.Count >= 30)
            {
                truncated = true;
                return;
            }

            nodes.TryAdd(otherId, Node(other));
            edges.Add(new { from = outgoing ? id : otherId, to = outgoing ? otherId : id, label, sources });
        }

        if (kind == "organization")
        {
            foreach (var parent in Entries(root, "parents"))
            {
                Link(parent, HierarchyLabel(parent), parent["sources"]);
            }

            foreach (var child in Entries(root, "children"))
            {
                Link(child, HierarchyLabel(child), child["sources"], outgoing: false);
            }
        }

        foreach (var position in Entries(root, "positions"))
        {
            position.TryGetValue(kind == "person" ? "organization" : "person", out var neighbor);
            if (kind == "person" && position.TryGetValue("employer", out var employer) && employer is not null)
            {
                neighbor = employer;
            }
            if (neighbor is IDictionary<string, object?> entity)
            {
                Link(entity, (string)position["title"]!, position["sources"], outgoing: kind == "person");
            }
        }

        return Results.Ok(new { nodes = nodes.Values, edges, truncated });
    }

    private static string HierarchyLabel(IDictionary<string, object?> related) =>
        related["directoryGrouping"] is true ? "Classé dans l’annuaire sous" : "Relève de";

    private static Task<Dictionary<string, object?>[]> SearchCollaborationsAsync(GraphStore graph,
        string query, string? mode, int skip, int limit, CancellationToken token) =>
        mode == "declared"
            ? graph.SearchDeclaredCollaborationsAsync(query, skip, limit, token)
            : graph.SearchParliamentaryCollaborationsAsync(query, skip, limit, token);

    private static IResult InvalidCollaborationMode() =>
        Results.BadRequest(new { message = "Mode de recherche des collaborations invalide." });

    private static async Task<IResult> OrganizationPageAsync(
        GraphStore graph, string id, int? page, int? pageSize,
        Func<string, int, int, CancellationToken, Task<Dictionary<string, object?>[]>> read,
        CancellationToken token)
    {
        if (!ValidId(id))
        {
            return InvalidId();
        }

        if (!TryPage(page, pageSize, out var number, out var size))
        {
            return InvalidPage();
        }

        if (!await graph.OrganizationExistsAsync(id, token))
        {
            return Results.NotFound();
        }

        return Page(await read(id, (number - 1) * size, size + 1, token), number, size);
    }

    private static async Task<IResult> ParliamentPageAsync(
        GraphStore graph, string id, int? page, int? pageSize,
        Func<string, int, int, CancellationToken, Task<Dictionary<string, object?>[]>> read,
        CancellationToken token)
    {
        if (!ValidId(id))
        {
            return InvalidId();
        }

        if (!TryPage(page, pageSize, out var number, out var size))
        {
            return InvalidPage();
        }

        if (await graph.PersonAsync(id, token) is null)
        {
            return Results.NotFound();
        }

        return Page(await read(id, (number - 1) * size, size + 1, token), number, size);
    }

    private static IEnumerable<IDictionary<string, object?>> Entries(Dictionary<string, object?> root, string key) =>
        ((IEnumerable<object>)root[key]!).Cast<IDictionary<string, object?>>();

    private static bool ValidId(string id) =>
        id.Length is > 0 and <= 128 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_' or ' ');

    private static bool ValidAssemblyPersonId(string id)
    {
        const string prefix = "assemblee:person:PA";
        return id.Length > prefix.Length && id.StartsWith(prefix, StringComparison.Ordinal)
            && id.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool ValidSearch(string? query, string? kind, string? career, string? organizationId) =>
        (query?.Length ?? 0) <= 120 && kind is null or "person" or "organization"
        && career is null or "mixed" or "private-to-public" or "public-to-private" or "institutional"
        && (organizationId is null || career is not null && ValidId(organizationId));

    private static string SearchTerm(string? query) => query?.Trim().ToLowerInvariant() ?? "";

    private static bool TryPage(int? page, int? pageSize, out int number, out int size)
    {
        number = page ?? 1;
        size = pageSize ?? 25;
        return number is >= 1 and <= 2000 && size is >= 1 and <= 100;
    }

    private static IResult Page(Dictionary<string, object?>[] items, int number, int size) =>
        Results.Ok(new { items = items.Take(size), page = number, pageSize = size, hasMore = items.Length > size });

    private static IResult Found(object? item) => item is null ? Results.NotFound() : Results.Ok(item);
    private static IResult InvalidId() => Results.BadRequest(new { message = "Identifiant invalide." });
    private static IResult InvalidPage() => Results.BadRequest(new { message = "Pagination invalide." });
}
