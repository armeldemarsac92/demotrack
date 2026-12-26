using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Demotrack.Core.Llm;

// Une question : la consigne et sa version, le texte à lire, la forme JSON attendue et la longueur maximale de la réponse.
internal sealed record Question(string PromptVersion, string Instructions, string Input, string Schema, int MaxOutputTokens)
{
    // L'effort de raisonnement, payé comme du texte écrit. Vide : celui du modèle.
    internal string? Effort { get; init; }
    internal string Sha256 { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Input)));
}

// Une réponse payée. Answer est vide quand elle n'est pas du JSON.
internal sealed partial record Reply(string QuestionId, string? Answer, decimal Cost)
{
    // PostgreSQL refuse un caractère nul ou une moitié de caractère. Un signe de remplacement prend sa place : le reste de la réponse est gardé.
    internal string? Storable => Answer is null ? null : Refused().Replace(Answer, @"\ufffd");

    [GeneratedRegex(@"(?<=(?<!\\)(?:\\\\)*)\\u(?:0000|d[89ab][0-9a-f]{2}(?!\\ud[c-f])|(?<!\\ud[89ab][0-9a-f]{2}\\u)d[c-f][0-9a-f]{2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Refused();
}

// Ce qu'est devenu un lot chez le fournisseur.
internal sealed record Lot(bool Finished, IReadOnlyList<Reply> Replies, string? Problem = null);

// Le seul contrat à remplir pour changer de LLM.
internal interface IBatchProvider
{
    string Model { get; }

    // Le coût le plus élevé possible d'une question.
    decimal Bound(Question question);

    Task SubmitAsync(Guid lot, IReadOnlyDictionary<string, Question> questions, CancellationToken token);

    // Vide quand ce lot n'a jamais été créé.
    Task<Lot?> FindAsync(Guid lot, CancellationToken token);
}

internal sealed record Asked(IReadOnlyDictionary<Question, JsonElement> Answers, int Sent, int Waiting, IReadOnlyList<string> Problems)
{
    internal string Report() => string.Join(" ", [$"LLM : {Answers.Count} réponse(s), {Sent} question(s) envoyée(s), {Waiting} en attente.", .. Problems]);
}

// Le seul point d'entrée vers le LLM. Rend les réponses déjà connues, relève les lots terminés et envoie ce qui manque.
// Une question est réservée en base avant l'envoi, avec un coût prudent : ni un arrêt ni une panne ne la font payer deux fois.
internal sealed class Batches(NpgsqlDataSource database, IBatchProvider provider, TimeProvider clock)
{
    private const int LotSize = 1_000;

    // Le coût maximal théorique vaut près de dix fois le coût réel. Après assez de réponses à une même consigne, la réservation vaut deux fois leur coût moyen.
    private const int Enough = 500;
    private const decimal Margin = 2;
    private const long Lock = 7_310_348;

    // Un lot introuvable peut avoir été créé à l'instant. Passé ce délai, il n'est jamais parti.
    private static readonly TimeSpan Lost = TimeSpan.FromHours(1);

    internal async Task<Asked> AskAsync(IReadOnlyCollection<Question> questions, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var held = await SessionLock.TakeAsync(db, Lock, token) ?? throw new InvalidOperationException("Un envoi au LLM est déjà en cours.");

        var problems = await CollectAsync(db, token);
        var known = await KnownAsync(db, questions, token);
        var missing = questions.Where(q => !known.ContainsKey(Key(q))).DistinctBy(Key).ToArray();
        var sent = 0;
        foreach (var lot in missing.Chunk(LotSize))
        {
            await provider.SubmitAsync(await ReserveAsync(db, lot, token), lot.ToDictionary(Name), token);
            sent += lot.Length;
        }

        return new(questions.Distinct().Where(q => known.GetValueOrDefault(Key(q)).Answer is not null)
                .ToDictionary(q => q, q => JsonElement.Parse(known[Key(q)].Answer!)),
            sent, sent + known.Values.Count(k => k.State == "envoyé"), problems);
    }

    // Relève les lots terminés, sans rien demander.
    internal async Task CollectAsync(CancellationToken token) => await AskAsync([], token);

    // Les réponses « choix » d'une consigne, par empreinte du texte lu.
    internal static async Task<Dictionary<string, string?>> ChoicesAsync(NpgsqlConnection db, string version, CancellationToken token) =>
        (await db.QueryAsync<(string Sha, string? Choice)>(new CommandDefinition(
            "SELECT DISTINCT ON (input_sha256) input_sha256, answer->>'choix' FROM core.llm_answer WHERE prompt_version = @version AND state = 'répondu' ORDER BY input_sha256, answered_at DESC, model",
            new { version }, cancellationToken: token))).ToDictionary(r => r.Sha, r => r.Choice);

    // Relève les lots terminés. Une question restée sans réponse n'a pas été payée : elle pourra être reposée.
    private async Task<List<string>> CollectAsync(NpgsqlConnection db, CancellationToken token)
    {
        var problems = new List<string>();
        foreach (var (id, since) in (await db.QueryAsync<(string, DateTime)>(new CommandDefinition(
            "SELECT batch_id, min(requested_at) FROM core.llm_answer WHERE state = 'envoyé' AND model = @Model GROUP BY batch_id ORDER BY 2, 1",
            new { provider.Model }, cancellationToken: token))).ToArray())
        {
            var lot = await provider.FindAsync(Guid.Parse(id), token);
            if (lot is null ? clock.GetUtcNow() - since < Lost : !lot.Finished)
                continue;
            if (lot?.Problem is { } problem)
                problems.Add(problem);
            await using var transaction = await db.BeginTransactionAsync(token);
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE core.llm_answer SET state = CASE WHEN r.answer IS NULL THEN 'illisible' ELSE 'répondu' END,
                    answer = r.answer::jsonb, cost_usd = r.cost, answered_at = @now
                FROM unnest(@ids, @answers, @costs) AS r (id, answer, cost)
                WHERE batch_id = @id AND state = 'envoyé' AND prompt_version || ':' || input_sha256 = r.id
                """, new
            {
                id, now = clock.GetUtcNow(), ids = lot?.Replies.Select(r => r.QuestionId).ToArray() ?? [],
                answers = lot?.Replies.Select(r => r.Storable).ToArray() ?? [], costs = lot?.Replies.Select(r => r.Cost).ToArray() ?? []
            }, transaction, cancellationToken: token));
            await db.ExecuteAsync(new CommandDefinition("DELETE FROM core.llm_answer WHERE batch_id = @id AND state = 'envoyé'",
                new { id }, transaction, cancellationToken: token));
            await transaction.CommitAsync(token);
        }
        return problems;
    }

    private async Task<Dictionary<(string, string), (string State, string? Answer)>> KnownAsync(NpgsqlConnection db, IReadOnlyCollection<Question> questions, CancellationToken token) =>
        (await db.QueryAsync<(string Sha, string Version, string State, string? Answer)>(new CommandDefinition("""
            SELECT input_sha256, prompt_version, state, answer::text FROM core.llm_answer WHERE model = @Model AND input_sha256 = ANY (@shas) AND prompt_version = ANY (@versions)
            """, new { provider.Model, shas = questions.Select(q => q.Sha256).Distinct().ToArray(), versions = questions.Select(q => q.PromptVersion).Distinct().ToArray() },
            commandTimeout: 0, cancellationToken: token))).ToDictionary(r => (r.Sha, r.Version), r => (r.State, r.Answer));

    // Une question en attente compte pour le coût réservé.
    private async Task<Guid> ReserveAsync(NpgsqlConnection db, Question[] lot, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var usual = (await db.QueryAsync<(string Version, decimal Cost)>(new CommandDefinition(
            "SELECT prompt_version, avg(cost_usd) FROM core.llm_answer WHERE model = @Model AND answered_at IS NOT NULL GROUP BY 1 HAVING count(*) >= @Enough",
            new { provider.Model, Enough }, cancellationToken: token))).ToDictionary(v => v.Version, v => v.Cost * Margin);
        var costs = lot.Select(q => Math.Min(provider.Bound(q), usual.GetValueOrDefault(q.PromptVersion, decimal.MaxValue))).ToArray();
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO core.llm_answer (input_sha256, prompt_version, model, batch_id, state, cost_usd, requested_at)
            SELECT q.sha, q.version, @Model, @id, 'envoyé', q.cost, @now FROM unnest(@shas, @versions, @costs) AS q (sha, version, cost)
            """, new
        {
            provider.Model, id = id.ToString(), now, shas = lot.Select(q => q.Sha256).ToArray(),
            versions = lot.Select(q => q.PromptVersion).ToArray(), costs
        }, cancellationToken: token));
        return id;
    }

    private static (string, string) Key(Question question) => (question.Sha256, question.PromptVersion);
    private static string Name(Question question) => $"{question.PromptVersion}:{question.Sha256}";
}
