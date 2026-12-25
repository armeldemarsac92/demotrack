using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using Demotrack.Core.Llm;
using Npgsql;

namespace Demotrack.Core.Build;

// Un nom d'organisme que plusieurs organismes du répertoire portent. Seuls ces noms et des données publiques du répertoire sont envoyés.
internal sealed record Dilemma(string[] Labels, Organization[] Candidates)
{
    internal const int Most = 5;
    internal const string Reason = "choisi par un modèle de langage entre des organismes du même nom";
    private const string Version = "organisme-1";
    private const string Nobody = "aucun";
    private const string Instructions = """
        Un document public cite un organisme par le nom donné dans « noms ». Plusieurs organismes du répertoire SIRENE portent ce nom.
        Dis lequel est cité : son numéro SIREN dans « choix », ou « aucun ».
        Ces noms viennent de déclarations d'intérêts d'élus et de responsables publics : employeurs, clients, sociétés dirigées ou détenues, associations.
        Choisis un candidat seulement si un indice le distingue nettement des autres : la forme juridique ou le lieu écrits dans le nom, l'écriture exacte, une notoriété nationale, un candidat fermé depuis longtemps.
        Si deux candidats restent plausibles, réponds « aucun ». Une erreur coûte bien plus qu'une absence de réponse.
        Nature juridique, premiers chiffres : 3 droit étranger, 4 établissement public industriel et commercial, 5 société commerciale, 6 autre personne morale privée, 7 administration ou organisme public, 8 organisme privé spécialisé, 9 association ou fondation.
        """;
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal Question Question { get; } = new(Version, Instructions, JsonSerializer.Serialize(new
    {
        noms = Labels,
        candidats = Candidates.Select(c => new
        {
            siren = c.Identifiers[0].Value, nom = c.Label, nature = c.Attributes.GetValueOrDefault("nature_juridique"), commune = c.Attributes.GetValueOrDefault("commune"),
            etat = c.Attributes.GetValueOrDefault("etat") == "A" ? "ouvert" : "fermé", fermeture = c.Attributes.GetValueOrDefault(Organizations.Closed)
        })
    }, Plain), $$"""
        {"type":"object","properties":{"choix":{"type":"string","enum":{{JsonSerializer.Serialize(Candidates.Select(c => c.Identifiers[0].Value).Append(Nobody))}} } },"required":["choix"],"additionalProperties":false}
        """, 1_000);

    // Les réponses déjà payées. Le calcul ne pose aucune question : mêmes entrées, mêmes sorties.
    internal static async Task<Func<Dilemma, string?>> LoadAsync(NpgsqlConnection db, CancellationToken token)
    {
        var known = (await db.QueryAsync<(string Sha, string? Choice)>(new CommandDefinition(
            "SELECT DISTINCT ON (input_sha256) input_sha256, answer->>'choix' FROM core.llm_answer WHERE prompt_version = @Version AND state = 'répondu' ORDER BY input_sha256, answered_at DESC, model",
            new { Version }, cancellationToken: token))).ToDictionary(r => r.Sha, r => r.Choice);
        return dilemma => known.GetValueOrDefault(dilemma.Question.Sha256) is { } choice && choice != Nobody ? choice : null;
    }

    internal static async Task<Asked> AskAsync(NpgsqlDataSource database, IBatchProvider provider, TimeProvider clock, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var inputs = await Inputs.LoadAsync(db, token);
        var found = new List<Dilemma>();
        Organizations.Build(inputs.Organizations, await Overrides.LoadAsync(db, token), dilemma =>
        {
            found.Add(dilemma);
            return null;
        });
        return await new Batches(database, provider, clock).AskAsync([.. found.Select(d => d.Question)], token);
    }
}
