using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

// Les fiches de la veille : la fiche de chaque mention, et les anciennes adresses déjà renvoyées.
internal sealed record Yesterday(ILookup<Guid, Guid> Members, IReadOnlyDictionary<Guid, Guid> Redirects)
{
    internal static async Task<Yesterday> LoadAsync(NpgsqlConnection db, string kind, CancellationToken token) => new(
        // Une ligne relue par un nouveau lecteur change d'identifiant, pas de clé : elle compte pour chaque fiche où sa clé était la veille.
        (await db.QueryAsync<(Guid Mention, Guid Card)>(new CommandDefinition($"""
            SELECT DISTINCT coalesce(same.id, again.id, y.mention_id), y.{kind}_id FROM {Database.Live}.{kind}_member y
            LEFT JOIN core.{kind}_mention same ON same.id = y.mention_id
            LEFT JOIN core.{kind}_mention again ON same.id IS NULL AND (again.source, again.record_key) = (y.source, y.record_key)
            """, commandTimeout: 0, cancellationToken: token))).ToLookup(m => m.Mention, m => m.Card),
        (await db.QueryAsync<(Guid, Guid)>(new CommandDefinition($"SELECT old_id, {kind}_id FROM {Database.Live}.{kind}_redirect",
            commandTimeout: 0, cancellationToken: token))).ToDictionary(r => r.Item1, r => r.Item2));
}

// Une fiche garde l'adresse de la fiche de la veille avec laquelle elle partage le plus de mentions.
// À égalité, la plus petite adresse. Les adresses abandonnées renvoient à la fiche qui a repris le plus de leurs mentions.
internal static class Addresses
{
    internal static (Guid[] Ids, (Guid Old, Guid Card)[] Redirects) Assign(IReadOnlyList<Guid[]> cards, Yesterday yesterday)
    {
        var smallest = cards.Select(mentions => mentions.Min()).ToArray();
        var shared = new Dictionary<(int Card, Guid Old), int>();
        for (var card = 0; card < cards.Count; card++)
            foreach (var mention in cards[card])
                foreach (var old in yesterday.Members[mention])
                    shared[(card, old)] = shared.GetValueOrDefault((card, old)) + 1;
        var ranked = shared.OrderByDescending(s => s.Value).ThenBy(s => s.Key.Old).ThenBy(s => smallest[s.Key.Card]).ToArray();

        var ids = new Guid[cards.Count];
        var used = new HashSet<Guid>();
        var heirs = new Dictionary<Guid, int>();
        foreach (var ((card, old), _) in ranked)
        {
            heirs.TryAdd(old, card);
            if (ids[card] == default && used.Add(old))
                ids[card] = old;
        }

        // Une fiche neuve tire son adresse de sa plus petite mention, sans jamais reprendre une adresse déjà donnée.
        used.UnionWith(yesterday.Members.SelectMany(cards => cards));
        used.UnionWith(yesterday.Redirects.Keys);
        foreach (var card in Enumerable.Range(0, cards.Count).Where(c => ids[c] == default).OrderBy(c => smallest[c]))
            for (var attempt = 0; ids[card] == default; attempt++)
                if (Ids.From("fiche", smallest[card].ToString(), attempt.ToString()) is var fresh && used.Add(fresh))
                    ids[card] = fresh;

        var online = ids.ToHashSet();
        var abandoned = yesterday.Redirects.Concat(heirs.Keys.Select(old => KeyValuePair.Create(old, old)))
            .Where(r => !online.Contains(r.Key) && heirs.ContainsKey(r.Value))
            .Select(r => (r.Key, ids[heirs[r.Value]])).OrderBy(r => r.Key).ToArray();
        return (ids, abandoned);
    }
}
