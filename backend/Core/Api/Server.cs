using Dapper;
using Demotrack.Core.Sources;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Llm;
using Npgsql;

namespace Demotrack.Core.Api;

// L'API en lecture seule et le minuteur de la nuit, dans un seul programme.
internal static class Server
{
    internal static WebApplication Create(string[] args, NpgsqlDataSource database, IReadOnlyList<Source> sources, TimeProvider clock)
    {
        var builder = WebApplication.CreateBuilder(args);
        Telemetry.Configure(builder, "demotrack");
        var configuration = builder.Configuration;
        builder.Services.AddSingleton<IHostedService>(services => new Night(database, FileStore.Open(configuration), Fetcher.Client(configuration), sources,
            clock, configuration.GetValue("Demotrack:Night", new TimeOnly(3, 0)), services.GetRequiredService<ILogger<Night>>()) { Pairs = Golden.Read(configuration, "Golden", "paires-journal-officiel.md"), Checked = Golden.Read(configuration, "Attachments", "rattachements-organismes.md"), Expected = Golden.Read(configuration, "Appointments", "nominations.csv"), Llm = OpenAi.Create(Fetcher.Client(configuration), configuration) });
        var app = builder.Build();
        app.MapGet("/api/etat", (CancellationToken token) => StateAsync(database, token));
        app.MapGet("/api/passages", (string? sens, string? type, string? niveau, Guid? organisme, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Passages.ReadAsync(db, new(sens, type is { Length: > 0 } ? type : null, niveau, Sought(q, de, a), organisme), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/chemin", (Guid de, Guid a, int? depuis, int? jusqua, string[]? type, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Paths.ReadAsync(db, de, a, new(depuis, jusqua, type), token)));
        app.MapGet("/api/liens/{id:guid}", (Guid id, int? depuis, int? jusqua, string[]? type, int? page, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Links.ReadAsync(db, id, new(depuis, jusqua, type), Math.Clamp(page ?? 1, 1, 10_000), token)));
        app.MapGet("/api/liens/{id:guid}/communs/{other:guid}", (Guid id, Guid other, int? depuis, int? jusqua, string[]? type, int? page, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Links.CommonAsync(db, id, other, new(depuis, jusqua, type), Math.Clamp(page ?? 1, 1, 10_000), token)));
        app.MapGet("/api/croisements", (string? premier, string? second, int? depuis, int? jusqua, int? page, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Crossings.ReadAsync(db, premier, second, depuis, jusqua, Math.Clamp(page ?? 1, 1, 10_000), token)));
        app.MapGet("/api/recherche", (string? q, string? type, int? de, int? a, int? limite, HttpContext http) => AnswerAsync(database, http,
            async (db, token) => await Search.RunAsync(db, q is { Length: > LongestSearch } ? q[..LongestSearch] : q ?? "", new(type, de, a), Math.Clamp(limite ?? 20, 1, 50), token)));
        app.MapGet("/api/personnes/{id:guid}", (Guid id, HttpContext http) => AnswerAsync(database, http, (db, token) => PersonReads.ReadAsync(db, id, token)));
        app.MapGet("/api/personnes/{id:guid}/collegues", (Guid id, HttpContext http) => AnswerAsync(database, http, (db, token) => Colleagues.ReadAsync(db, id, token)));
        app.MapGet("/api/personnes/{id:guid}/amendements", (Guid id, string? role, string? sort, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Amendments.ReadAsync(db, id, role == AmendementsAssemblee.Cosigner, sort, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/personnes/{id:guid}/presences", (Guid id, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Presences.ReadAsync(db, id, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/personnes/{id:guid}/questions", (Guid id, bool? attente, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Questions.ReadAsync(db, id, attente == true, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), DateOnly.FromDateTime(clock.GetLocalNow().DateTime), token)));
        app.MapGet("/api/personnes/{id:guid}/interventions", (Guid id, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => EuropeanWorks.ReadAsync(db, id, [Speeches.Speaker], null, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/personnes/{id:guid}/travaux-europeens", (Guid id, string? role, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => EuropeanWorks.ReadAsync(db, id, EuropeanWorks.Roles, role, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/personnes/{id:guid}/votes", (Guid id, string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Votes.ReadAsync(db, id, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/organismes/{id:guid}/comptes", (Guid id, HttpContext http) => AnswerAsync(database, http, (db, token) => Accounts.ReadAsync(db, id, token)));
        app.MapGet("/api/organismes/{id:guid}/groupe", (Guid id, HttpContext http) => AnswerAsync(database, http, (db, token) => Groups.ReadAsync(db, id, token)));
        app.MapGet("/api/organismes/{id:guid}/lobbying", (Guid id, string? role, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Lobby.ReadAsync(db, id, role == Lobbying.Client, Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/organismes/{id:guid}/registre-europeen", (Guid id, HttpContext http) => AnswerAsync(database, http, (db, token) => Brussels.ReadAsync(db, id, token)));
        app.MapGet("/api/{kind:regex(^(personnes|organismes)$)}/{id:guid}/{nature:regex(^(rencontres|auditions|agendas|contacts)$)}", (string kind, Guid id, string nature, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Meetings.ReadAsync(db, id, kind == "personnes" ? "person" : "org", nature switch { "auditions" => Meetings.Hearings, "agendas" => Meetings.Diaries, "contacts" => Meetings.All, _ => Meetings.Commission }, Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/organismes/{id:guid}/marches", (Guid id, string? role, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            (db, token) => Contracts.ReadAsync(db, id, role == Marches.Holder, Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/organismes/{id:guid}", (Guid id, int? page, HttpContext http) => AnswerAsync(database, http,
            (db, token) => OrganizationReads.ReadAsync(db, id, Math.Clamp(page ?? 1, 1, 10_000), token)));
        app.MapGet("/api/preuves/{id:guid}", (Guid id, HttpContext http) => AnswerAsync(database, http, (db, token) => EvidenceReads.ReadAsync(db, id, token),
            "Cette pièce n'est plus en ligne : elle a été retirée, ou remplacée par une version plus récente."));
        app.MapGet("/api/textes", (string? q, int? de, int? a, int? page, int? limite, HttpContext http) => AnswerAsync(database, http,
            async (db, token) => await Bills.ListAsync(db, Sought(q, de, a), Math.Clamp(page ?? 1, 1, 10_000), Math.Clamp(limite ?? 50, 1, 50), token)));
        app.MapGet("/api/textes/{key}", (string key, HttpContext http) => AnswerAsync(database, http, (db, token) => Bills.ReadAsync(db, key, token), "Ce texte n'est pas dans nos données."));
        app.MapGet("/api/scrutins/{key}", (string key, HttpContext http) => AnswerAsync(database, http, (db, token) => Ballots.ReadAsync(db, key, token), "Ce scrutin n'est pas dans nos données."));
        return app;
    }

    private const int LongestSearch = 300;

    private static Wanted Sought(string? text, int? from, int? to) => new(text is { Length: > LongestSearch } ? text[..LongestSearch] : text, from, to);

    // Le numéro du calcul accompagne chaque réponse. Un retrait change aussi l'étiquette : le navigateur ne garde pas une donnée retirée.
    private static async Task<IResult> AnswerAsync<T>(NpgsqlDataSource database, HttpContext http, Func<NpgsqlConnection, CancellationToken, Task<T?>> read,
        string missing = "Cette fiche n'existe pas, ou plus.") where T : class
    {
        var token = http.RequestAborted;
        await using var db = await database.OpenConnectionAsync(token);
        // Une publication pendant la lecture ne mélange pas deux calculs.
        await using var transaction = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var (build, withdrawals) = await db.QueryFirstOrDefaultAsync<(long, long)>(new CommandDefinition(
            "SELECT id, (SELECT count(*) FROM core.withdrawal) FROM core.build WHERE state = 'publié'", cancellationToken: token));
        if (build == 0)
            return Results.Json(new { message = "Aucune version n'est encore publiée." }, statusCode: 503);
        var tag = $"\"{build}-{withdrawals}\"";
        (http.Response.Headers.ETag, http.Response.Headers.CacheControl) = (tag, "no-cache");
        if (http.Request.Headers.IfNoneMatch.Contains(tag))
            return Results.StatusCode(304);
        return await read(db, token) is { } data ? Results.Ok(new { build, data }) : Results.NotFound(new { build, message = missing });
    }

    internal sealed record State(BuildState? LastBuild, BuildState? Online, Figures? Figures, SourceState[] Sources);
    // Les mesures de la version en ligne, sans les exemples nominatifs.
    internal sealed record Figures(long People, long Organizations, long Unidentified, long Episodes, double? Precision, double? Recall, double? ManualPrecision, int? ManualPairs, long? Associations, long? Numbered);
    internal sealed record BuildState(long Id, DateTime StartedAt, DateTime? FinishedAt, string State, string? Message);
    internal sealed record SourceState(string Source, string License, DateTime CheckedAt, DateOnly? Since, DateOnly? PublishedOn)
    {
        public long? Rows { get; init; }
    }

    private static async Task<State> StateAsync(NpgsqlDataSource database, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        const string build = "SELECT id, started_at AS StartedAt, finished_at AS FinishedAt, state, message FROM core.build";
        var measures = Measures.FromJson(await db.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT measures::text FROM core.build WHERE state = 'publié'", cancellationToken: token)));
        var sources = await db.QueryAsync<SourceState>(new CommandDefinition("""
            SELECT source, min(license) AS License, max(checked_at) AS CheckedAt, min(published_on) AS Since, max(published_on) AS PublishedOn
            FROM core.document GROUP BY source ORDER BY source
            """, cancellationToken: token));
        return new(
            await db.QueryFirstOrDefaultAsync<BuildState>(new CommandDefinition($"{build} ORDER BY id DESC LIMIT 1", cancellationToken: token)),
            await db.QueryFirstOrDefaultAsync<BuildState>(new CommandDefinition($"{build} WHERE state = 'publié'", cancellationToken: token)),
            measures is null ? null : new(measures.People, measures.Organizations, measures.Unidentified ?? 0, measures.Episodes, measures.Matching?.Value, measures.Matching?.Recall,
                measures.Manual?.Precision, measures.Manual?.Answered, measures.Associations, measures.Numbered),
            [.. sources.Select(s => s with { Rows = measures?.Volumes.TryGetValue(s.Source, out var rows) == true ? rows : null })]);
    }
}
