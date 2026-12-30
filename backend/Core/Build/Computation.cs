using Dapper;
using Demotrack.Core.Llm;
using Demotrack.Core.Reading;
using Npgsql;

namespace Demotrack.Core.Build;

// Les fiches de personnes et leurs identifiants, dans le même ordre.
internal sealed record PeopleBuilt(Member[][] Cards, Guid[] Ids);

// Followers : les mentions sans nom, qui suivent la fiche de leur identifiant.
internal sealed record OrganizationsBuilt(IReadOnlyList<OrganizationCard> Cards, Guid[] Ids, (Organization Mention, int Card, string Reason)[] Followers)
{
    // Toutes les écritures de chaque fiche.
    internal ILookup<Guid, string> Writings { get; } =
        Cards.SelectMany((card, i) => card.Members.Select(m => (m.Mention.Label, i))).Distinct().ToLookup(x => Ids[x.i], x => x.Label);
}

// Une étape par méthode. Chacune écrit ses tables dans le schéma neuf et rend ce dont les suivantes ont besoin.
internal sealed class Computation(NpgsqlConnection db, NpgsqlTransaction transaction, string schema, Inputs inputs, Overrides overrides, CancellationToken token)
{
    private readonly HashSet<Guid> touched = overrides.Touched();
    private readonly Dictionary<Guid, Person> mentions = inputs.People.ToDictionary(p => p.Id);

    internal async Task<PeopleBuilt> PeopleAsync(Candidate[] candidates, Rarity rarity)
    {
        var matching = Matcher.Run(candidates, rarity.Of, overrides);
        var (ids, redirects) = Addresses.Assign([.. matching.Cards.Select(card => card.Select(m => m.Mention).ToArray())], await Yesterday.LoadAsync(db, "person", token));
        var people = new PeopleBuilt(matching.Cards, ids);
        await WriteAsync("person", ["id", "name", "given_names", "family_name", "usage_name", "level", "overridden"], people.Cards.Select((card, i) =>
        {
            // Le nom affiché vient de la mention la mieux identifiée.
            var shown = card.Select(m => mentions[m.Mention]).MaxBy(p => p.Identifiers.Length)!;
            return new object?[] { people.Ids[i], shown.RawName, shown.GivenNames, shown.FamilyName, shown.UsageName,
                Level(Matching.IsEstablished(card)), card.Any(m => touched.Contains(m.Mention)) };
        }));
        await WriteAsync("person_redirect", ["old_id", "person_id"], redirects.Select(r => new object?[] { r.Old, r.Card }));
        await WriteAsync("person_member", ["mention_id", "source", "record_key", "person_id", "level", "score", "reasons"],
            people.Cards.SelectMany((card, i) => card.Select(m => new object?[] { m.Mention, mentions[m.Mention].Source, mentions[m.Mention].Key, people.Ids[i],
                Level(m.Established), m.Score, m.Reasons })).Concat(Followers(people)));
        await WriteAsync("edge", ["id", "kind", "from_kind", "from_id", "to_kind", "to_id", "score", "reasons"],
            matching.Homonyms.Select(h => (From: people.Ids[h.First], To: people.Ids[h.Second], h.Score, h.Reason)).Select(h => new object?[]
                { Ids.From("homonyme", h.From.ToString(), h.To.ToString()), "homonyme possible", "personne", h.From, "personne", h.To, h.Score, new[] { h.Reason } }));
        return people;
    }

    // Une mention sans nom suit la fiche qui porte son identifiant officiel.
    private IEnumerable<object?[]> Followers(PeopleBuilt people)
    {
        var cards = people.Cards.SelectMany((card, i) => card.SelectMany(m => mentions[m.Mention].Identifiers.Select(id => (id, m.Mention, i)))).GroupBy(x => x.id)
            .ToDictionary(g => g.Key, g => people.Ids[g.MinBy(x => x.Mention).i]);
        foreach (var follower in inputs.Nameless)
            foreach (var card in follower.Identifiers.Where(cards.ContainsKey).Take(1))
                yield return [follower.Id, follower.Source, follower.Key, cards[card], Level(true), null, Array.Empty<string>()];
    }

    internal async Task<OrganizationsBuilt> OrganizationsAsync()
    {
        var cards = Organizations.Build(inputs.Organizations, overrides);
        var answers = await Batches.ChoicesAsync(db, Sectors.Version, token);
        var (ids, redirects) = Addresses.Assign([.. cards.Select(card => card.Members.Select(m => m.Mention.Id).ToArray())], await Yesterday.LoadAsync(db, "org", token));
        var built = new OrganizationsBuilt(cards, ids, [.. OrganizationCard.Follow(cards, inputs.NamelessOrganizations)]);
        await WriteAsync("org", ["id", "name", "kind", "sector", "sector_level", "sector_reason", "sector_proof", "siren", "identified", "overridden"], cards.Select((card, i) =>
        {
            var sector = Sectors.Read(card, answers);
            return new object?[] { ids[i], card.Name, card.Kind, sector?.Name, sector is null ? null : Level(sector.Established), sector?.Reason, sector?.Proof,
                card.Siren, card.Identified, card.Members.Any(m => touched.Contains(m.Mention.Id)) };
        }));
        await WriteAsync("org_redirect", ["old_id", "org_id"], redirects.Select(r => new object?[] { r.Old, r.Card }));
        await WriteAsync("org_member", ["mention_id", "source", "record_key", "org_id", "label", "level", "reasons"],
            cards.SelectMany((card, i) => card.Members.Select(m => Attached(m.Mention, i, m.Established, m.Reasons)))
                .Concat(built.Followers.Select(f => Attached(f.Mention, f.Card, true, [f.Reason]))));
        return built;

        object?[] Attached(Organization mention, int card, bool established, string[] reasons) =>
            [mention.Id, mention.Source, mention.Key, ids[card], mention.Label, Level(established), reasons];
    }

    internal async Task<Episode[]> EpisodesAsync(Candidate[] candidates, PeopleBuilt people, OrganizationsBuilt organizations)
    {
        var holders = people.Cards.SelectMany((card, i) => card.Select(m => (m, i))).ToDictionary(x => x.m.Mention, x => (Card: people.Ids[x.i], x.m.Established));
        var orgs = Placement(organizations);
        var prepared = candidates.ToDictionary(c => c.Id);
        var sirens = organizations.Cards.Select((card, i) => (card.Siren, i)).ToDictionary(x => organizations.Ids[x.i], x => x.Siren);
        var written = people.Cards.SelectMany((card, i) => card.SelectMany(m => Notices.Names(mentions[m.Mention])).Select(name => (Card: people.Ids[i], name)))
            .Distinct().ToLookup(x => x.Card, x => x.name);
        // Rangés par organisme : la page d'un organisme lit des lignes voisines sur le disque, au lieu d'une par bloc.
        Episode[] episodes = [.. Notices.Confirm(Episodes.Build(inputs.Facts.Where(f => f.PersonId is not null).Select(Place)), inputs.Facts, id => sirens[id], id => written[id])
            .OrderBy(e => e.Org)];

        await WriteAsync("episode", ["id", "person_id", "org_id", "kind", "title", "starts_raw", "starts_on", "starts_precision", "ends_raw", "ends_on", "ends_precision",
                "first_seen", "last_seen", "level", "years"],
            episodes.Select(e => new object?[] { e.Id, e.Person, e.Org, e.Kind, e.Title, e.Start?.Raw, e.Start?.On, e.Start?.Precision, e.End?.Raw, e.End?.On, e.End?.Precision,
                e.FirstSeen, e.LastSeen, Level(e.Established), Edges.Years(e) }));
        // La page exacte : celle du fait, sinon celle de la personne chez ce producteur, s'il n'en a qu'une.
        var pages = people.Cards.SelectMany((card, i) => card.Select(m => mentions[m.Mention])
                .Select(p => (Card: people.Ids[i], p.Source, Page: p.Attributes.GetValueOrDefault("page"))))
            .Where(p => p.Page is not null).Distinct().GroupBy(p => (p.Card, p.Source)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Page);
        await WriteAsync("episode_evidence", ["episode_id", "claim_id", "source", "record_key", "document_id", "page", "locator", "excerpt", "proves", "level"],
            episodes.SelectMany(e => e.Proofs.Select(p => (e, p, p.Fact))).Select(x => new object?[] { x.e.Id, x.Fact.Id, x.Fact.Source, x.Fact.Key, x.Fact.Document,
                x.Fact.Attributes.GetValueOrDefault("page") ?? pages.GetValueOrDefault((x.e.Person, x.Fact.Source)), x.Fact.Locator, x.Fact.Excerpt,
                x.p.Proves, Level(x.p.Established) }));
        return episodes;

        Placed Place(Fact fact)
        {
            var (holder, candidate) = (holders[fact.PersonId!.Value], prepared[fact.PersonId.Value]);
            var known = orgs.TryGetValue(fact.OrgId ?? Guid.Empty, out var org);
            return new(fact, holder.Card, holder.Established, known ? org.Card : null, org.Label, fact.OtherPersonId is { } other ? holders[other].Card : null,
                candidate.Acts, candidate.Ministry) { Deduced = org.Deduced };
        }
    }

    // La fiche de chaque mention d'organisme. Deduced : le rattachement de la mention est une déduction.
    private static Dictionary<Guid, (Guid Card, string Label, bool Deduced)> Placement(OrganizationsBuilt organizations) =>
        organizations.Cards.SelectMany((card, i) => card.Members.Select(m => (m.Mention, Card: i))).Concat(organizations.Followers.Select(f => (f.Mention, f.Card)))
            .ToDictionary(x => x.Mention.Id, x => (organizations.Ids[x.Card], x.Mention.Label, x.Mention.Attributes.ContainsKey(Organizations.Guessed)));

    // Rend les anciens noms de chaque fiche : ils servent aussi à la recherche.
    internal async Task<(Fact Fact, Guid Card)[]> LinksAsync(OrganizationsBuilt organizations, Episode[] episodes)
    {
        var orgs = Placement(organizations);
        var bySiren = organizations.Cards.Select((card, i) => (card.Siren, i)).Where(x => x.Siren is not null).ToLookup(x => x.Siren!, x => organizations.Ids[x.i]);
        // L'ancien nom ou l'ancien secteur d'un numéro SIREN ne vaut que pour une fiche qui porte un nom proche.
        var renamings = inputs.Facts.Where(f => f.Kind is Claim.Renaming or Claim.FormerSector).GroupBy(f => f.Attributes["siren"]).SelectMany(past =>
        {
            var names = past.Select(f => f.Attributes[Claim.NextName]).Concat(past.Where(f => f.Kind == Claim.Renaming).Select(f => f.Title!)).ToArray();
            return bySiren[past.Key].Where(card => OrgNames.Shares(organizations.Writings[card], names)).SelectMany(card => past.Select(f => (Fact: f, Card: card)));
        }).ToArray();
        var facts = inputs.Facts.Where(f => Known(f.OrgId) && Known(f.OtherOrgId));
        var edges = Edges.Build(renamings, episodes, facts, id => orgs[id].Card, number => bySiren[number].Take(2).ToArray() is [var only] ? only : null);
        await WriteAsync("edge", ["id", "kind", "from_kind", "from_id", "to_kind", "to_id", "label", "starts_on", "ends_on", "last_seen", "episode_id",
                "claim_id", "source", "record_key", "document_id", "locator", "excerpt", "years"],
            edges.Select(e => new object?[] { e.Id, e.Kind, e.FromPerson ? "personne" : "organisme", e.From, e.ToPerson ? "personne" : "organisme", e.To, e.Label, e.Start, e.End,
                e.Fact?.LastSeen, e.Episode, e.Fact?.Id, e.Fact?.Source, e.Fact?.Key, e.Fact?.Document, e.Fact?.Locator, e.Fact?.Excerpt, e.Years }));
        return [.. renamings.Where(r => r.Fact.Kind == Claim.Renaming)];

        bool Known(Guid? mention) => mention is not { } id || orgs.ContainsKey(id);
    }

    // Laisse dans la table « replaced » les versions remplacées : la publication les retire, sauf si la source les garde. Aucune ne crée de lien.
    internal async Task ActivitiesAsync(long id)
    {
        // Sans statistiques sur les rattachements, PostgreSQL met des minutes au lieu de secondes.
        await RunAsync($"ANALYZE {schema}.person_member, {schema}.org_member");
        // La version la plus récente d'une activité est celle que montre la dernière édition.
        // Entre deux fichiers encore en vigueur, l'emporte le dernier dans l'ordre des noms : l'année 2026 après 2024.
        await RunAsync($"""
            DROP TABLE IF EXISTS pg_temp.replaced;
            CREATE TEMP TABLE replaced AS SELECT id, kept FROM (
                SELECT a.id, a.details->>'{Activity.Versions}' IS NOT NULL AS kept, row_number() OVER (PARTITION BY a.source, a.record_key
                    ORDER BY CASE WHEN d.latest THEN 'infinity' ELSE a.last_seen END DESC, d.external_id DESC, a.last_seen DESC, a.since_build DESC, a.id) AS rank
                FROM (SELECT source, record_key FROM core.activity GROUP BY 1, 2 HAVING count(*) > 1) twice
                JOIN core.activity a USING (source, record_key)
                JOIN (SELECT id, external_id, published_on IS NOT DISTINCT FROM max(published_on) OVER (PARTITION BY source, external_id) AS latest FROM core.document) d
                    ON d.id = a.document_id
                WHERE a.since_build <= @id AND a.until_build IS NULL) v
            WHERE rank > 1;
            ANALYZE replaced;
            {Edges.Shared(schema, "replaced")}
            {Edges.Crowds(schema)}
            {Edges.Roles(schema)}
            """, new { id });
    }

    internal Task PassagesAsync() => RunAsync(Moves.Write(schema));

    // Une fiche se trouve par chacune de ses écritures, une personne aussi par ses fonctions.
    // Fiche par fiche : garder toutes les écritures en mémoire demandait plusieurs gigaoctets.
    internal async Task SearchAsync(PeopleBuilt people, OrganizationsBuilt organizations, Episode[] episodes, (Fact Fact, Guid Card)[] renamings)
    {
        var names = organizations.Cards.Select((card, i) => (card.Name, i)).ToDictionary(x => organizations.Ids[x.i], x => x.Name);
        var offices = episodes.ToLookup(e => e.Person);
        var former = renamings.ToLookup(past => past.Card, past => past.Fact.Title);
        var entries = people.Cards.Select((card, i) => card.Select(m => mentions[m.Mention])
                .SelectMany(p => Texts("personne", people.Ids[i], 1f, p.RawName, $"{p.GivenNames} {p.FamilyName}", p.UsageName is null ? null : $"{p.GivenNames} {p.UsageName}"))
                .Concat(offices[people.Ids[i]].SelectMany(e => Texts("personne", e.Person, 0.5f, e.Org is { } org ? $"{e.Title}, {names[org]}" : e.Title))))
            .Concat(organizations.Cards.Select((card, i) => card.Members
                .SelectMany(m => Texts("organisme", organizations.Ids[i], 1f,
                    m.Mention.Label, m.Mention.Attributes.GetValueOrDefault("sigle"), m.Mention.Attributes.GetValueOrDefault("anciens_noms")))
                .Concat(former[organizations.Ids[i]].SelectMany(title => Texts("organisme", organizations.Ids[i], 0.9f, title)))));
        await WriteAsync("search_entry", ["kind", "entity_id", "text", "normalized", "weight"],
            entries.SelectMany(card => card.Where(e => e.Normalized != "").GroupBy(e => e.Normalized)
                .Select(g => g.OrderByDescending(e => e.Weight).ThenBy(e => e.Text, StringComparer.Ordinal).First()))
                .Select(e => new object?[] { e.Kind, e.Id, e.Text, e.Normalized, e.Weight }));
        // Sans ces statistiques, les premières requêtes du matin choisiraient un mauvais plan.
        await RunAsync("ANALYZE " + string.Join(", ", new[] { "person", "person_member", "org", "org_member", "episode", "episode_evidence", "edge", "search_entry" }
            .Select(table => $"{schema}.{table}")));

        static IEnumerable<(string Kind, Guid Id, string Text, string Normalized, float Weight)> Texts(string kind, Guid id, float weight, params string?[] texts) =>
            texts.OfType<string>().Select(text => (kind, id, text, Names.Label(text), weight));
    }

    private static string Level(bool established) => established ? "établi" : "probable";

    private Task RunAsync(string sql, object? parameters = null) =>
        db.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, commandTimeout: 0, cancellationToken: token));

    private Task WriteAsync(string table, string[] columns, IEnumerable<object?[]> rows) => Database.CopyAsync(db, $"{schema}.{table}", columns, rows, token);
}
