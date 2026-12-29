using System.Text.Json;
using Dapper;
using Demotrack.Core.Collect;
using Npgsql;

namespace Demotrack.Core.Build;

internal sealed record MentionIdentifier(string Authority, string Value);

// Une mention de personne telle que le calcul la reçoit. Source et Key ne servent qu'à relier la preuve, jamais à rapprocher.
internal sealed record Person(Guid Id, string Source, string Key, string RawName, string GivenNames, string FamilyName, string? UsageName,
    string? Civility, string? Birth, MentionIdentifier[] Identifiers, IReadOnlyDictionary<string, string> Attributes,
    DateOnly FirstSeen, DateOnly LastSeen)
{
    public override string ToString() => $"Person {Id}";
}

internal sealed record Organization(Guid Id, string Source, string Key, string Label, string? Kind, MentionIdentifier[] Identifiers,
    IReadOnlyDictionary<string, string> Attributes)
{
    internal DateOnly FirstSeen { get; init; }
    internal DateOnly LastSeen { get; init; }
    // Le début de la dernière fonction exercée sous cette mention.
    internal DateOnly? Held { get; init; }
    // L'accord d'envoi au LLM, pour un employeur déclaré. Une écriture du Journal officiel changerait la question, et la réponse déjà payée serait perdue.
    // Citing : les noms de famille des personnes qui déclarent cet employeur : ils ne sont jamais envoyés. Vide pour les autres sources.
    internal bool Sendable { get; init; }
    internal string[]? Citing { get; init; }

    // Un de ces textes contient-il le nom d'une personne qui cite l'un de ces organismes ?
    internal static bool Names(IEnumerable<Organization> cited, IEnumerable<string> texts)
    {
        var words = texts.SelectMany(t => Build.Names.Label(t).Split(' ')).ToHashSet();
        return cited.SelectMany(m => m.Citing ?? []).Any(name => Build.Names.Label(name).Split(' ').All(words.Contains));
    }
}

internal sealed record Fact(Guid Id, string Source, string Key, string Kind, Guid? PersonId, Guid? OrgId, Guid? OtherPersonId, Guid? OtherOrgId, string? Title,
    string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision,
    IReadOnlyDictionary<string, string> Attributes, DateOnly FirstSeen, DateOnly LastSeen)
{
    // Où la pièce énonce ce fait.
    internal Guid Document { get; init; }
    internal string Locator { get; init; } = "";
    internal string Excerpt { get; init; } = "";
}

// Tout ce que le calcul lit, dans un ordre fixe. Les clés retirées n'y sont plus.
internal sealed record Inputs(IReadOnlyList<Person> People, IReadOnlyList<Organization> Organizations, IReadOnlyList<Fact> Facts)
{
    // Les mentions sans nom, qui ne donnent qu'un identifiant officiel. Elles ne se rapprochent pas : elles suivent la fiche qui porte cet identifiant.
    internal IReadOnlyList<Person> Nameless { get; init; } = [];
    internal IReadOnlyList<Organization> NamelessOrganizations { get; init; } = [];

    // Une ligne de la dernière édition est encore présente à la date du dernier contrôle du fichier. Celle d'une édition remplacée ne l'est plus.
    private const string LastSeen = "CASE WHEN d.latest THEN greatest(m.last_seen, (d.checked_at AT TIME ZONE 'UTC')::date) ELSE m.last_seen END";
    private const string From = """
        m JOIN (SELECT id, checked_at, published_on IS NOT DISTINCT FROM max(published_on) OVER (PARTITION BY source, external_id) AS latest FROM core.document) d
            ON d.id = m.document_id ORDER BY m.id
        """;

    internal static async Task<Inputs> LoadAsync(NpgsqlConnection db, CancellationToken token)
    {
        // Un même texte revient des milliers de fois : page, titre d'acte, date, nom de champ. Il n'est gardé qu'une fois.
        var known = new HashSet<string>();
        var people = await ReadAsync(db, $"""
            SELECT m.id, m.source, record_key, raw_name, given_names, family_name, usage_name, civility, birth_raw, identifiers, attributes,
                first_seen, {LastSeen} FROM core.person_mention {From}
            """,
            r => new Person(r.GetGuid(0), Share(r.GetString(1), known), Share(r.GetString(2), known), Share(r.GetString(3), known),
                Share(r.GetString(4), known), Share(r.GetString(5), known), Text(r, 6, known), Text(r, 7, known), Text(r, 8, known),
                Identifiers(r, 9, known), Attributes(r, 10, known), Date(r, 11)!.Value, Date(r, 12)!.Value), token);
        var sendable = Registry.Sources.Where(s => s.Sendable).Select(s => s.Name).ToHashSet();
        var declared = $"{{{string.Join(',', Registry.Sources.Where(s => s.Employers).Select(s => s.Name))}}}";
        var organizations = await ReadAsync(db, $"""
            SELECT m.id, m.source, record_key, label, kind, identifiers, attributes, first_seen, {LastSeen}, (SELECT max(starts_on) FROM core.claim WHERE org_id = m.id),
                CASE WHEN m.source = ANY ('{declared}') THEN ARRAY(SELECT DISTINCT n FROM core.claim c JOIN core.person_mention p ON p.id = c.person_id
                    CROSS JOIN unnest(ARRAY[p.family_name, p.usage_name]) n WHERE c.org_id = m.id AND n <> '' ORDER BY 1) END
                FROM core.org_mention {From}
            """,
            r => new Organization(r.GetGuid(0), Share(r.GetString(1), known), Share(r.GetString(2), known), Share(r.GetString(3), known), Text(r, 4, known),
                Identifiers(r, 5, known), Attributes(r, 6, known))
            {
                FirstSeen = Date(r, 7)!.Value, LastSeen = Date(r, 8)!.Value, Held = Date(r, 9), Sendable = sendable.Contains(r.GetString(1)),
                Citing = r.IsDBNull(10) ? null : r.GetFieldValue<string[]>(10)
            }, token);
        var facts = await ReadAsync(db, $"""
            SELECT m.id, m.source, record_key, kind, person_id, org_id, other_person_id, other_org_id, title, starts_raw, starts_on, starts_precision,
                ends_raw, ends_on, ends_precision, attributes, first_seen, {LastSeen}, document_id, locator, excerpt FROM core.claim {From}
            """,
            r => new Fact(r.GetGuid(0), Share(r.GetString(1), known), Share(r.GetString(2), known), Share(r.GetString(3), known),
                Id(r, 4), Id(r, 5), Id(r, 6), Id(r, 7), Text(r, 8, known), Text(r, 9, known),
                Date(r, 10), Text(r, 11, known), Text(r, 12, known), Date(r, 13), Text(r, 14, known), Attributes(r, 15, known), Date(r, 16)!.Value,
                Date(r, 17)!.Value) { Document = r.GetGuid(18), Locator = Share(r.GetString(19), known), Excerpt = r.GetString(20) }, token);
        return new([.. people.Where(p => p.RawName != "")], [.. organizations.Where(o => o.Label != "")], facts)
        {
            Nameless = [.. people.Where(p => p.RawName == "")], NamelessOrganizations = [.. organizations.Where(o => o.Label == "")]
        };
    }

    private static async Task<List<T>> ReadAsync<T>(NpgsqlConnection db, string sql, Func<NpgsqlDataReader, T> map, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, db) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<T>();
        while (await reader.ReadAsync(token))
            rows.Add(map(reader));
        return rows;
    }

    private static string Share(string text, HashSet<string> known)
    {
        if (known.TryGetValue(text, out var same))
            return same;
        known.Add(text);
        return text;
    }

    private static string? Text(NpgsqlDataReader r, int i, HashSet<string> known) => r.IsDBNull(i) ? null : Share(r.GetString(i), known);
    private static Guid? Id(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);
    private static DateOnly? Date(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateOnly>(i);
    private static MentionIdentifier[] Identifiers(NpgsqlDataReader r, int i, HashSet<string> known) =>
        [.. JsonSerializer.Deserialize<MentionIdentifier[]>(r.GetString(i), JsonSerializerOptions.Web)!
            .Select(n => new MentionIdentifier(Share(n.Authority, known), Share(n.Value, known)))];
    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();
    private static IReadOnlyDictionary<string, string> Attributes(NpgsqlDataReader r, int i, HashSet<string> known) =>
        r.GetString(i) is var json && json == "{}" ? None
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json)!.ToDictionary(a => Share(a.Key, known), a => Share(a.Value, known));
}
