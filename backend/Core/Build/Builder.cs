using Dapper;
using Demotrack.Core.Collect;
using Demotrack.Core.Llm;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Build;

internal sealed class BuildInProgressException() : Exception("Un calcul est déjà en cours. Attendre sa fin avant d'en lancer un autre.");

internal sealed class BuildBlockedException(string[] problems) : Exception(string.Join(" ", problems));

// Recalcule tout dans un schéma neuf, puis le met en ligne d'un bloc. En cas d'échec, la version en ligne ne change pas.
internal sealed class Builder(NpgsqlDataSource database, FileStore files, TimeProvider clock)
{
    private const string Next = "next";
    private const string Previous = "previous";
    private const long Lock = 7_310_347;

    // Appelé au début de chaque étape.
    internal Action<string> Step { get; init; } = _ => { };

    // Le rapport du calcul, écrit avant de publier ou de bloquer.
    internal Action<string> Report { get; init; } = _ => { };

    // Les paires tranchées à la main, quand le fichier est là.
    internal string? Pairs { get; init; }
    internal string? Checked { get; init; }

    // Les nominations relevées à la main, quand le fichier est là.
    internal string? Expected { get; init; }

    // force : motif pour publier malgré une mesure dégradée. Il est enregistré avec le calcul.
    internal async Task<long> RunAsync(CancellationToken token, string? force = null)
    {
        var started = clock.GetUtcNow();
        await using var db = await database.OpenConnectionAsync(token);
        await using var held = await SessionLock.TakeAsync(db, Lock, token) ?? throw new BuildInProgressException();
        var id = await db.ExecuteScalarAsync<long>(new CommandDefinition("""
            UPDATE core.build SET state = 'échoué', message = 'Calcul interrompu.' WHERE state = 'en cours';
            INSERT INTO core.build (started_at, state) VALUES (@now, 'en cours') RETURNING id
            """, new { now = started }, cancellationToken: token));
        try
        {
            var (precision, lookup, confirmed) = await ComputeAsync(db, id, token);
            Step("mesurer");
            var previous = Measures.FromJson(await db.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT measures::text FROM core.build WHERE state = 'publié'", cancellationToken: token)));
            var measures = await Measures.TakeAsync(db, Next, precision, token) with
            {
                Names = lookup,
                Confirmed = confirmed,
                Manual = Pairs is null ? null : await Golden.TakeAsync(db, Next, Pairs, token),
                Attached = Checked is null ? null : await Attachments.TakeAsync(db, Next, Checked, token),
                Appointments = Expected is null ? null : await Appointments.TakeAsync(db, Expected, token)
            };
            await db.ExecuteAsync(new CommandDefinition("UPDATE core.build SET measures = @measures::jsonb WHERE id = @id",
                new { id, measures = measures.ToJson() }, cancellationToken: token));
            Report(measures.Report(previous, clock.GetUtcNow() - started));
            var problems = measures.Problems(previous);
            if (problems.Length > 0 && force is null)
                throw new BuildBlockedException(problems);

            Step("publier");
            await using var transaction = await db.BeginTransactionAsync(token);
            // Un retrait a pu arriver pendant le calcul.
            await Withdrawals.LockAsync(db, transaction, token);
            await Withdrawals.PurgeBuiltAsync(db, transaction, Next, token);
            // Une activité corrigée remplace la précédente et tout ce qui s'y rattache. L'ancienne part quand la version en ligne, bientôt la précédente, ne la montre plus.
            // Ce travail passe avant les renommages : le site n'attend pas pendant qu'il dure.
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE core.participation SET until_build = @id WHERE activity_id IN (SELECT id FROM replaced);
                UPDATE core.activity SET until_build = @id WHERE id IN (SELECT id FROM replaced);
                CREATE TEMP TABLE gone ON COMMIT DROP AS SELECT id FROM core.activity WHERE until_build <= (SELECT id FROM core.build WHERE state = 'publié');
                ANALYZE gone;
                DELETE FROM core.participation WHERE activity_id IN (SELECT id FROM gone);
                UPDATE core.activity SET parent_id = NULL WHERE parent_id IN (SELECT id FROM gone);
                DELETE FROM core.activity WHERE id IN (SELECT id FROM gone);
                """, new { id }, transaction, commandTimeout: 0, cancellationToken: token));
            await db.ExecuteAsync(new CommandDefinition($"""
                DROP SCHEMA IF EXISTS {Previous} CASCADE;
                ALTER SCHEMA {Database.Live} RENAME TO {Previous};
                ALTER SCHEMA {Next} RENAME TO {Database.Live};
                UPDATE core.build SET state = CASE state WHEN 'publié' THEN 'précédent' ELSE 'remplacé' END WHERE state IN ('publié', 'précédent');
                UPDATE core.build SET state = 'publié', finished_at = @now, message = @message WHERE id = @id;
                """, new { id, now = clock.GetUtcNow(), message = problems.Length == 0 ? null : $"Publication forcée : {force} ({string.Join(" ", problems)})" },
                transaction, cancellationToken: token));
            await transaction.CommitAsync(token);
            return id;
        }
        catch (Exception failure)
        {
            // La connexion peut être perdue ou annulée : noter l'échec sur une autre.
            await using var other = await database.OpenConnectionAsync(CancellationToken.None);
            await other.ExecuteAsync("UPDATE core.build SET state = @state, finished_at = @now, message = @message WHERE id = @id",
                new { id, state = failure is BuildBlockedException ? "bloqué" : "échoué", now = clock.GetUtcNow(), message = failure.Message });
            throw;
        }
    }

    // Remet en ligne la version précédente. Une seconde fois, revient à la plus récente.
    internal async Task RestoreAsync(CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var held = await SessionLock.TakeAsync(db, Lock, token) ?? throw new BuildInProgressException();
        await using var transaction = await db.BeginTransactionAsync(token);
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT to_regnamespace(@Previous) IS NOT NULL",
            new { Previous }, transaction, cancellationToken: token)))
            throw new InvalidOperationException("Aucune version précédente à remettre en ligne.");
        await Withdrawals.LockAsync(db, transaction, token);
        await Withdrawals.PurgeBuiltAsync(db, transaction, Previous, token);
        await db.ExecuteAsync(new CommandDefinition($"""
            DROP SCHEMA IF EXISTS {Next} CASCADE;
            ALTER SCHEMA {Database.Live} RENAME TO {Next};
            ALTER SCHEMA {Previous} RENAME TO {Database.Live};
            ALTER SCHEMA {Next} RENAME TO {Previous};
            UPDATE core.build SET state = CASE state WHEN 'publié' THEN 'précédent' ELSE 'publié' END WHERE state IN ('publié', 'précédent');
            """, transaction: transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
    }

    internal static async Task<bool> IsRunningAsync(NpgsqlConnection db, CancellationToken token) =>
        !await db.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT pg_try_advisory_lock(@Lock) AND pg_advisory_unlock(@Lock)", new { Lock }, cancellationToken: token));

    // Rend la précision mesurée du rapprochement, quand le répertoire est là, et la part de noms d'organismes identifiés.
    private async Task<(Precision?, Lookup, long)> ComputeAsync(NpgsqlConnection db, long id, CancellationToken token)
    {
        Step("lire");
        var inputs = await Inputs.LoadAsync(db, token);
        var redirects = new Dictionary<string, (Guid Old, Guid Card)[]>();
        await using var transaction = await db.BeginTransactionAsync(token);
        await db.ExecuteAsync(new CommandDefinition($"DROP SCHEMA IF EXISTS {Next} CASCADE", transaction: transaction, cancellationToken: token));
        await Database.CreateRebuiltAsync(db, transaction, Next, token);

        var overrides = await Overrides.LoadAsync(db, token);
        var touched = overrides.Touched();

        Step("personnes");
        var population = await Rarity.LoadAsync(db, files, token);
        var rarity = new Rarity(population);
        var candidates = Candidate.Prepare(inputs);
        var matching = Matcher.Run(candidates, rarity.Of, overrides);
        var mentions = inputs.People.ToDictionary(p => p.Id);
        var personIds = await AddressAsync("person", [.. matching.Cards.Select(card => card.Select(m => m.Mention).ToArray())]);
        // Le nom affiché vient de la mention la mieux identifiée.
        await WriteAsync("person", ["id", "name", "given_names", "family_name", "usage_name", "level", "overridden"],
            matching.Cards.Select((card, i) => (card, i, Shown: card.Select(m => mentions[m.Mention]).MaxBy(p => p.Identifiers.Length)!)).Select(c => new object?[]
                { personIds[c.i], c.Shown.RawName, c.Shown.GivenNames, c.Shown.FamilyName, c.Shown.UsageName, Level(Matching.IsEstablished(c.card)),
                    c.card.Any(m => touched.Contains(m.Mention)) }));
        await WriteAsync("person_member", ["mention_id", "source", "record_key", "person_id", "level", "score", "reasons"],
            matching.Cards.SelectMany((card, i) => card.Select(m => new object?[] { m.Mention, mentions[m.Mention].Source, mentions[m.Mention].Key, personIds[i],
                Level(m.Established), m.Score, m.Reasons })).Concat(Followers()));
        await WriteAsync("edge", ["id", "kind", "from_kind", "from_id", "to_kind", "to_id", "score", "reasons"],
            matching.Homonyms.Select(h => new object?[] { Ids.From("homonyme", personIds[h.First].ToString(), personIds[h.Second].ToString()), "homonyme possible",
                "personne", personIds[h.First], "personne", personIds[h.Second], h.Score, new[] { h.Reason } }));

        Step("organismes");
        var organizations = Organizations.Build(inputs.Organizations, overrides);
        var classified = await Batches.ChoicesAsync(db, Sectors.Version, token);
        var sectors = organizations.Select(card => Sectors.Read(card, classified)).ToArray();
        var orgIds = await AddressAsync("org", [.. organizations.Select(card => card.Members.Select(m => m.Mention.Id).ToArray())]);
        await WriteAsync("org", ["id", "name", "kind", "sector", "sector_level", "sector_reason", "sector_proof", "siren", "identified", "overridden"],
            organizations.Select((card, i) => new object?[] { orgIds[i], card.Name, card.Kind, sectors[i]?.Name, sectors[i] is { } sector ? Level(sector.Established) : null, sectors[i]?.Reason, sectors[i]?.Proof, card.Siren, card.Identified, card.Members.Any(m => touched.Contains(m.Mention.Id)) }));
        var followers = OrganizationCard.Follow(organizations, inputs.NamelessOrganizations).ToArray();
        await WriteAsync("org_member", ["mention_id", "source", "record_key", "org_id", "level", "reasons"],
            organizations.SelectMany((card, i) => card.Members.Select(m => new object?[] { m.Mention.Id, m.Mention.Source, m.Mention.Key, orgIds[i], Level(m.Established), m.Reasons }))
                .Concat(followers.Select(f => new object?[] { f.Mention.Id, f.Mention.Source, f.Mention.Key, orgIds[f.Card], Level(true), new[] { f.Reason } })));

        Step("épisodes");
        var people = matching.Cards.SelectMany((card, i) => card.Select(m => (m, i))).ToDictionary(x => x.m.Mention, x => (Card: personIds[x.i], x.m.Established));
        var orgs = organizations.SelectMany((card, i) => card.Members.Select(m => (m.Mention, i))).Concat(followers.Select(f => (f.Mention, i: f.Card))).ToDictionary(x => x.Mention.Id, x => (Card: orgIds[x.i], x.Mention.Label, Deduced: x.Mention.Attributes.ContainsKey(Organizations.Guessed)));
        var shownOrgs = organizations.Select((card, i) => (card.Name, i)).ToDictionary(x => orgIds[x.i], x => x.Name);
        var prepared = candidates.ToDictionary(c => c.Id);
        var episodes = Episodes.Build(inputs.Facts.Where(f => f.PersonId is not null).Select(f => new Placed(f, people[f.PersonId!.Value].Card, people[f.PersonId.Value].Established,
            f.OrgId is { } org && orgs.TryGetValue(org, out var held) ? held.Card : null, f.OrgId is { } o ? orgs.GetValueOrDefault(o).Label : null, f.OtherPersonId is { } other ? people[other].Card : null,
            prepared[f.PersonId.Value].Acts, prepared[f.PersonId.Value].Ministry) { Deduced = f.OrgId is { } d && orgs.GetValueOrDefault(d).Deduced }));
        var sirens = organizations.Select((card, i) => (card.Siren, i)).ToDictionary(x => orgIds[x.i], x => x.Siren);
        var writings = organizations.SelectMany((card, i) => card.Members.Select(m => (m.Mention.Label, i))).Distinct().ToLookup(x => orgIds[x.i], x => x.Label);
        var bySiren = sirens.Where(o => o.Value is not null).ToLookup(o => o.Value!, o => o.Key);
        var written = matching.Cards.SelectMany((card, i) => card.SelectMany(m => Notices.Names(mentions[m.Mention])).Select(name => (Card: personIds[i], name))).Distinct().ToLookup(x => x.Card, x => x.name);
        episodes = Notices.Confirm(episodes, inputs.Facts, id => sirens[id], id => written[id]);
        await WriteAsync("episode", ["id", "person_id", "org_id", "kind", "title", "starts_raw", "starts_on", "starts_precision", "ends_raw", "ends_on", "ends_precision",
                "first_seen", "last_seen", "level", "years"],
            episodes.Select(e => new object?[] { e.Id, e.Person, e.Org, e.Kind, e.Title, e.Start?.Raw, e.Start?.On, e.Start?.Precision, e.End?.Raw, e.End?.On, e.End?.Precision,
                e.FirstSeen, e.LastSeen, Level(e.Established), Edges.Years(e) }));
        // La page exacte : celle du fait, sinon celle de la personne chez ce producteur, s'il n'en a qu'une.
        var pages = matching.Cards.SelectMany((card, i) => card.Select(m => mentions[m.Mention]).Select(p => (Card: personIds[i], p.Source, Page: p.Attributes.GetValueOrDefault("page"))))
            .Where(p => p.Page is not null).Distinct().GroupBy(p => (p.Card, p.Source)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Page);
        await WriteAsync("episode_evidence", ["episode_id", "claim_id", "source", "record_key", "document_id", "page", "locator", "excerpt", "proves", "level"],
            episodes.SelectMany(e => e.Proofs.Select(p => new object?[] { e.Id, p.Fact.Id, p.Fact.Source, p.Fact.Key, p.Fact.Document,
                p.Fact.Attributes.GetValueOrDefault("page") ?? pages.GetValueOrDefault((e.Person, p.Fact.Source)), p.Fact.Locator, p.Fact.Excerpt, p.Proves, Level(p.Established) })));

        Step("liens");
        // L'ancien nom d'un numéro SIREN ne vaut que pour une fiche qui porte un nom proche.
        var renamings = inputs.Facts.Where(f => f.Kind == SireneHistorique.Renaming).GroupBy(f => f.Attributes["siren"]).SelectMany(past => bySiren[past.Key]
            .Where(card => OrgNames.Shares(writings[card], past.SelectMany(f => new[] { f.Title!, f.Attributes[SireneHistorique.Next] }))).SelectMany(card => past.Select(f => (Fact: f, Card: card)))).ToArray();
        await WriteAsync("edge", ["id", "kind", "from_kind", "from_id", "to_kind", "to_id", "label", "starts_on", "ends_on", "last_seen", "episode_id",
                "claim_id", "source", "record_key", "document_id", "locator", "excerpt", "years"],
            Edges.Build(renamings, episodes, inputs.Facts.Where(f => (f.OrgId is not { } a || orgs.ContainsKey(a)) && (f.OtherOrgId is not { } b || orgs.ContainsKey(b))), id => orgs[id].Card, number => bySiren[number].Take(2).ToArray() is [var only] ? only : null).Select(e => new object?[] { e.Id, e.Kind, e.FromPerson ? "personne" : "organisme", e.From,
                e.ToPerson ? "personne" : "organisme", e.To, e.Label, e.Start, e.End, e.Fact?.LastSeen, e.Episode, e.Fact?.Id, e.Fact?.Source, e.Fact?.Key, e.Fact?.Document, e.Fact?.Locator, e.Fact?.Excerpt, e.Years }));

        Step("activités partagées");
        // Sans statistiques sur les rattachements, PostgreSQL met des minutes au lieu de secondes.
        await db.ExecuteAsync(new CommandDefinition($"ANALYZE {Next}.person_member, {Next}.org_member", transaction: transaction, commandTimeout: 0, cancellationToken: token));
        // La version la plus récente d'une activité est celle que montre la dernière édition. Entre deux fichiers encore en vigueur, l'emporte le dernier dans l'ordre des noms : l'année 2026 après 2024.
        await db.ExecuteAsync(new CommandDefinition($"""
                DROP TABLE IF EXISTS pg_temp.replaced;
                CREATE TEMP TABLE replaced AS SELECT id FROM (SELECT a.id, row_number() OVER (PARTITION BY a.source, a.record_key
                    ORDER BY CASE WHEN d.latest THEN 'infinity' ELSE a.last_seen END DESC, d.external_id DESC, a.since_build DESC, a.id) AS rank
                    FROM (SELECT source, record_key FROM core.activity GROUP BY 1, 2 HAVING count(*) > 1) twice JOIN core.activity a USING (source, record_key)
                    JOIN (SELECT id, external_id, published_on IS NOT DISTINCT FROM max(published_on) OVER (PARTITION BY source, external_id) AS latest FROM core.document) d
                    ON d.id = a.document_id WHERE a.since_build <= @id AND a.until_build IS NULL) v WHERE rank > 1;
                ANALYZE replaced;
                {Edges.Shared(Next, "replaced")}
                {Edges.Crowds(Next)}
                {Edges.Roles(Next)}
            """, new { id }, transaction, commandTimeout: 0, cancellationToken: token));

        Step("recherche");
        // Une fiche se trouve par chacune de ses écritures, une personne aussi par ses fonctions.
        // Fiche par fiche : garder toutes les écritures en mémoire demandait plusieurs gigaoctets.
        var offices = episodes.ToLookup(e => e.Person);
        var former = renamings.ToLookup(past => past.Card, past => past.Fact.Title);
        var entries = matching.Cards.Select((card, i) => card.Select(m => mentions[m.Mention]).SelectMany(p => Texts("personne", personIds[i], 1f,
                p.RawName, $"{p.GivenNames} {p.FamilyName}", p.UsageName is null ? null : $"{p.GivenNames} {p.UsageName}"))
                .Concat(offices[personIds[i]].SelectMany(e => Texts("personne", e.Person, 0.5f, e.Org is { } org ? $"{e.Title}, {shownOrgs[org]}" : e.Title))))
            .Concat(organizations.Select((card, i) => card.Members.SelectMany(m => Texts("organisme", orgIds[i], 1f,
                m.Mention.Label, m.Mention.Attributes.GetValueOrDefault("sigle"), m.Mention.Attributes.GetValueOrDefault("anciens_noms")))
                .Concat(former[orgIds[i]].SelectMany(title => Texts("organisme", orgIds[i], 0.9f, title)))));
        await WriteAsync("search_entry", ["kind", "entity_id", "text", "normalized", "weight"],
            entries.SelectMany(card => card.Where(e => e.Normalized != "").GroupBy(e => e.Normalized)
                .Select(g => g.OrderByDescending(e => e.Weight).ThenBy(e => e.Text, StringComparer.Ordinal).First()))
                .Select(e => new object?[] { e.Kind, e.Id, e.Text, e.Normalized, e.Weight }));

        await WriteAsync("person_redirect", ["old_id", "person_id"], redirects["person"].Select(r => new object?[] { r.Old, r.Card }));
        await WriteAsync("org_redirect", ["old_id", "org_id"], redirects["org"].Select(r => new object?[] { r.Old, r.Card }));
        // Sans ces statistiques, les premières requêtes du matin choisiraient un mauvais plan.
        await db.ExecuteAsync(new CommandDefinition("ANALYZE " + string.Join(", ", new[] { "person", "person_member", "org", "org_member", "episode", "episode_evidence", "edge", "search_entry" }
            .Select(table => $"{Next}.{table}")), transaction: transaction, commandTimeout: 0, cancellationToken: token));
        await transaction.CommitAsync(token);
        Step("précision");
        return (Precision.Measure(population, rarity), OrganizationCard.Count(organizations), episodes.Count(e => e.Proofs.Any(p => p.Fact.Kind == Notices.Kind)));

        IEnumerable<object?[]> Followers()
        {
            var cards = matching.Cards.SelectMany((card, i) => card.SelectMany(m => mentions[m.Mention].Identifiers.Select(id => (id, m.Mention, i)))).GroupBy(x => x.id)
                .ToDictionary(g => g.Key, g => personIds[g.MinBy(x => x.Mention).i]);
            foreach (var follower in inputs.Nameless)
                foreach (var card in follower.Identifiers.Where(cards.ContainsKey).Take(1))
                    yield return [follower.Id, follower.Source, follower.Key, cards[card], Level(true), null, Array.Empty<string>()];
        }

        static IEnumerable<(string Kind, Guid Id, string Text, string Normalized, float Weight)> Texts(string kind, Guid id, float weight, params string?[] texts) =>
            texts.OfType<string>().Select(text => (kind, id, text, Names.Label(text), weight));

        static string Level(bool established) => established ? "établi" : "probable";

        async Task<Guid[]> AddressAsync(string kind, Guid[][] cards)
        {
            (var ids, redirects[kind]) = Addresses.Assign(cards, await Yesterday.LoadAsync(db, kind, token));
            return ids;
        }

        Task WriteAsync(string table, string[] columns, IEnumerable<object?[]> rows) =>
            Database.CopyAsync(db, $"{Next}.{table}", columns, rows, token);
    }
}
