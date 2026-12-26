using Dapper;
using Npgsql;

namespace Demotrack.Core.Api;

// Une fiche dont le rattachement à une pièce n'est que probable, et pourquoi.
internal sealed record Doubt(Guid Id, string Name, string[] Reasons);

internal static class Doubts
{
    private sealed record Row(Guid Proof, Guid Id, string Name, Array? Reasons);

    // proofs : des activités ou des affirmations. Rien n'est rendu pour une fiche que la pièce nomme aussi de façon certaine.
    internal static async Task<ILookup<Guid, Doubt>> ReadAsync(NpgsqlConnection db, IEnumerable<Guid> proofs, IEnumerable<Guid> cards, CancellationToken token) =>
        (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH said AS (SELECT activity_id AS proof, person_id, org_id FROM core.participation WHERE activity_id = ANY (@proofs) AND {Ballots.Published}
                UNION ALL SELECT id, person_id, org_id FROM core.claim WHERE id = ANY (@proofs) UNION ALL SELECT id, other_person_id, other_org_id FROM core.claim WHERE id = ANY (@proofs)),
            named AS (SELECT s.proof, k.person_id AS id, p.name, k.level, k.reasons, k.mention_id FROM said s JOIN {Database.Live}.person_member k ON k.mention_id = s.person_id JOIN {Database.Live}.person p ON p.id = k.person_id
                UNION ALL SELECT s.proof, k.org_id, o.name, k.level, k.reasons, k.mention_id FROM said s JOIN {Database.Live}.org_member k ON k.mention_id = s.org_id JOIN {Database.Live}.org o ON o.id = k.org_id)
            SELECT proof, id, name, reasons FROM (SELECT DISTINCT ON (proof, id) * FROM named WHERE id = ANY (@cards) ORDER BY proof, id, level = 'établi' DESC, mention_id) n WHERE level = 'probable' ORDER BY name, id
            """, new { proofs = proofs.Distinct().ToArray(), cards = cards.Distinct().ToArray() }, cancellationToken: token)))
            .ToLookup(r => r.Proof, r => new Doubt(r.Id, r.Name, r.Reasons is string[] reasons ? reasons : []));
}
