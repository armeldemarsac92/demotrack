using Dapper;
using Demotrack.Core.Api;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SharedActivitiesTests
{
    private const string Concerts = "c1;2019-06-21;chanteuse;Alix Fictive\nc1;2019-06-21;salle;Salle A\nc2;2021-06-21;cheffe;Alix Fictive\nc2;2021-06-21;salle;Salle A\nc2;2021-06-21;public;Jean Exemple";
    private const string Read = """
        SELECT concat_ws(' | ', e.kind, coalesce(p.name, o.name), array_to_string(CASE WHEN p.id = e.from_id OR o.id = e.from_id THEN from_roles ELSE to_roles END, '+'), shared, extract(year FROM starts_on), extract(year FROM ends_on), e.record_key, e.level)
        FROM live.edge e LEFT JOIN live.person p ON p.id IN (from_id, to_id) AND p.name = 'Alix Fictive' LEFT JOIN live.org o ON p.id IS NULL AND o.id IN (from_id, to_id) WHERE activity_id IS NOT NULL ORDER BY 1
        """;

    // Un type d'activité que le calcul n'a jamais vu.
    private sealed class Music(string url, DateOnly on) : Source
    {
        internal override string Name => "musique";
        internal override string License => "Licence ouverte 2.0";
        internal override int ReaderVersion => 1;
        internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>([new("musique", url, on)]);

        internal override IEnumerable<Row> Read(Stream content, Edition edition)
        {
            foreach (var concert in new StreamReader(content).ReadToEnd().Split('\n').Select(l => l.Split(';')).GroupBy(l => (Key: l[0], On: l[1])))
            {
                var activity = new Activity(concert.Key.Key, concert.Key.Key, "Un concert", concert.Key.Key[0] == 'r' ? "répétition" : "concert", "Un concert") { Starts = SourceDate.Parse(concert.Key.On), Details = Attributes(("affiche", string.Join(',', concert.Select(l => l[3])))) };
                yield return activity;
                foreach (var part in concert)
                {
                    var (role, name) = (part[2], part[3]);
                    PersonMention? person = role == "salle" ? null : (name[0] == '?' ? new PersonMention(name, name, name, "", "", "") : new(name, name, name, name, name.Split(' ')[0], name.Split(' ')[^1])) with { Identifiers = [new("musique", name)] };
                    OrgMention? hall = role == "salle" ? new(name, name, name, name) { Identifiers = [new("dila", name)] } : null;
                    yield return person is null ? hall! : person;
                    yield return new Participation($"{concert.Key.Key}:{name}", name, role, activity, role) { Person = person, Org = hall, Value = role == "invité" ? "non-votant, invité" : null };
                }
            }
        }
    }

    private static async Task DeliverAsync(Fixture fixture, string content, int day = 1)
    {
        var source = new Music($"https://exemple.test/musique/{day}", new(2026, 12, day));
        fixture.Web.Pages[$"https://exemple.test/musique/{day}"] = content;
        Assert.Null(Assert.Single(await fixture.FetchAsync(true, source)).Error);
        Assert.Null(Assert.Single(await fixture.ReadAsync(source)).Error);
        await fixture.BuildAsync();
    }

    [Fact]
    public async Task AnActivityOfAnUnknownKindLinksThoseWhoTookPart()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        string[] expected = ["concert | Alix Fictive | cheffe | 1 | 2021 | 2021 | c2 | établi", "concert | Alix Fictive | chanteuse+cheffe | 2 | 2019 | 2021 | c2 | établi", "concert | Salle A | salle | 1 | 2021 | 2021 | c2 | établi"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await fixture.ReadAsync<string>(Read)).Order(StringComparer.Ordinal));
        var first = await fixture.DumpAsync("live");
        await fixture.BuildAsync();
        Assert.Equal(first, await fixture.DumpAsync("live"));

        // Une édition corrigée : l'ancienne version de l'activité ne compte plus.
        await DeliverAsync(fixture, Concerts.Replace("c2;2021-06-21;public;Jean Exemple", "c3;2022-06-21;public;Jean Exemple", StringComparison.Ordinal), 8);
        Assert.Equal(["concert | Alix Fictive | chanteuse+cheffe | 2 | 2019 | 2021 | c2 | établi"], await fixture.ReadAsync<string>(Read));
    }

    [Theory]
    [InlineData(20, 190)]
    [InlineData(21, 0)]
    public async Task ACrowdBringsNobodyTogether(int people, int links)
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, string.Join('\n', Enumerable.Range(0, people).Select(i => $"c1;2021-06-21;public;Fictif Nom{(char)('a' + i)}")));
        Assert.Equal([links], await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.edge WHERE activity_id IS NOT NULL"));
    }

    [Fact]
    public async Task AWithdrawnActivityTakesItsLinkAwayUntilTheNextBuild()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await Withdrawals.WithdrawAsync(fixture.Database.Source, "musique", "c2", "Demande reçue.", fixture.Clock.Now, default);
        Assert.Empty(await fixture.ReadAsync<string>(Read));
        // Le concert de 2019 les relie toujours.
        await fixture.BuildAsync();
        Assert.Equal(["concert | Alix Fictive | chanteuse | 1 | 2019 | 2019 | c1 | établi"], await fixture.ReadAsync<string>(Read));
        await Withdrawals.WithdrawAsync(fixture.Database.Source, "musique", "c1:Salle A", "Demande reçue.", fixture.Clock.Now, default);
        Assert.Empty(await fixture.ReadAsync<string>(Read));
        await fixture.BuildAsync();
        Assert.Empty(await fixture.ReadAsync<string>(Read));
    }

    [Fact]
    public async Task ACardTooLinkedByOneKindStillServesByAnother()
    {
        await using var fixture = await Fixture.CreateAsync();
        // La salle a reçu tout le monde en concert. Alix et Jean y ont aussi répété, chacun de son côté.
        var crowd = string.Join('\n', Enumerable.Range(0, 201).Select(i => $"c{i};2020-01-01;public;Fictif Nom{(char)('a' + i / 26)}{(char)('a' + i % 26)}\nc{i};2020-01-01;salle;Salle A"));
        await DeliverAsync(fixture, crowd + "\nr1;2021-06-21;cheffe;Alix Fictive\nr1;2021-06-21;salle;Salle A\nr2;2022-06-21;soliste;Jean Exemple\nr2;2022-06-21;salle;Salle A");
        Assert.Equal(["Alix Fictive", "Salle A", "Jean Exemple"], Names(await PathAsync("Alix Fictive", "Jean Exemple")));
        Assert.Empty(Names(await PathAsync("Alix Fictive", "Fictif Nomaa")));
        Assert.Equal(["Fictif Nomaa", "Salle A"], Names(await PathAsync("Fictif Nomaa", "Salle A")));

        // Une activité est aussi un départ ou une arrivée. Ses participants sont à un lien.
        var rehearsal = (await fixture.ReadAsync<Guid>("SELECT id FROM core.activity WHERE record_key = 'r1'"))[0];
        var path = await ReadAsync(rehearsal, await FindAsync("Jean Exemple"));
        Assert.Equal(["Un concert", "Salle A", "Jean Exemple"], Names(path));
        Assert.Equal([1, 1], path.Steps.Select(s => Assert.Single(s.Shared).Total));
        var last = Assert.Single(path.Steps[1].Shared[0].Activities);
        Assert.Equal(("salle", "soliste", new DateOnly(2022, 6, 21)), (last.FromRoles[0], last.ToRoles[0], last.Date!.On));
        Assert.Equal(["Jean Exemple", "Salle A", "Un concert"], Names(await ReadAsync(await FindAsync("Jean Exemple"), rehearsal)));
        Assert.Equal(["Un concert", "Alix Fictive"], Names(await ReadAsync(rehearsal, await FindAsync("Alix Fictive"))));
        // Son type décoché, l'activité choisie ne mène plus nulle part.
        Assert.Empty(Names(await ReadAsync(rehearsal, await FindAsync("Alix Fictive"), new(Kinds: ["concert"]))));

        async Task<Guid> FindAsync(string name) => (await fixture.ReadAsync<Guid>($"SELECT id FROM live.person WHERE name = '{name}' UNION SELECT id FROM live.org WHERE name = '{name}'"))[0];
        async Task<PathShown> PathAsync(string from, string to) => await ReadAsync(await FindAsync(from), await FindAsync(to));
        async Task<PathShown> ReadAsync(Guid from, Guid to, Limits? limits = null)
        {
            await using var db = await fixture.Database.Source.OpenConnectionAsync();
            return (await Paths.ReadAsync(db, from, to, limits ?? new(), default))!;
        }
        static string[] Names(PathShown path) => path.Steps.Length == 0 ? [] : [path.From.Name, .. path.Steps.Select(s => s.To.Name)];
    }

    [Fact]
    public async Task ALinkOutsideThePeriodOrWithoutADateNeverServes()
    {
        await using var fixture = await Fixture.CreateAsync();
        // Alix et la salle : 2019, 2021 et une répétition sans date.
        await DeliverAsync(fixture, Concerts + "\nr1;;cheffe;Alix Fictive\nr1;;salle;Salle A");
        Assert.Equal(["concert 2 2019-2021", "répétition 1 -"], await LinksAsync(new()));
        Assert.Equal(["concert 1 2019-2019"], await LinksAsync(new(From: 2018, To: 2020)));
        Assert.Equal(["concert 1 2021-2021"], await LinksAsync(new(From: 2020)));
        Assert.Empty(await LinksAsync(new(From: 2020, To: 2020)));
        Assert.Empty(await LinksAsync(new(From: 2021, To: 2019)));
        Assert.Equal(["répétition 1 -"], await LinksAsync(new(Kinds: ["répétition"])));
        Assert.Empty(await LinksAsync(new(To: 2030, Kinds: ["répétition"])));
        // Tout décocher ne rétablit pas les types habituels.
        Assert.Empty(await LinksAsync(new(Kinds: [""])));

        async Task<string[]> LinksAsync(Limits limits)
        {
            await using var db = await fixture.Database.Source.OpenConnectionAsync();
            var ids = await fixture.ReadAsync<Guid>("SELECT id FROM live.person WHERE name = 'Alix Fictive' UNION ALL SELECT id FROM live.org");
            var path = (await Paths.ReadAsync(db, ids[0], ids[1], limits, default))!;
            Assert.Equal(["concert", "répétition"], path.Kinds.Select(k => k.Kind));
            Assert.All(path.Steps.SelectMany(s => s.Shared), s => Assert.Equal(s.Total, s.Activities.Length));
            return [.. path.Steps.SelectMany(s => s.Shared).Select(s => $"{s.Kind} {s.Total} {s.First}-{s.Last}")];
        }
    }

    // Un signataire que la source ne nomme pas n'a pas de fiche, mais il était là. Trois autres participants en ont une.
    [Theory]
    [InlineData(17, 3)]
    [InlineData(18, 0)]
    public async Task ParticipantsWithoutACardCountInTheLimit(int unnamed, int linked)
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, string.Join('\n', Concerts.Split('\n')[2..].Concat(Enumerable.Range(1, unnamed).Select(n => $"c2;2021-06-21;public;?{n}"))));
        Assert.Equal(2, Assert.Single(await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.person")));
        Assert.Equal(linked, Assert.Single(await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.edge WHERE activity_id IS NOT NULL")));
    }

    [Fact]
    public async Task ALinkShowsTheLatestProofWhateverItsSource()
    {
        await using var fixture = await Fixture.CreateAsync();
        // L'ordre des sources, qui range les pièces d'une fiche, ne dit pas laquelle est la plus récente.
        await fixture.DeliverAsync("a", new(2026, 11, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020");
        await fixture.DeliverAsync("b", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020");
        await fixture.BuildAsync();
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var id = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.person"));
        Assert.Equal(2, Assert.Single(await fixture.ReadAsync<int>("SELECT count(*)::int FROM live.episode_evidence GROUP BY episode_id")));

        var link = Assert.Single(Assert.Single((await Links.ReadAsync(db, id, new(), 1, default))!.Groups).Items).Link;
        Assert.Equal(["b"], await fixture.ReadAsync<string>($"SELECT source FROM core.claim WHERE id = '{link.Proof}'"));
    }

    // Une déclaration plus récente atteste aussi la fonction, mais celle de la période demandée passe avant.
    [Fact]
    public async Task AProofOfTheChosenPeriodComesFirst()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("a", new(2025, 11, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020");
        await fixture.DeliverAsync("b", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020");
        await fixture.BuildAsync();
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var id = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.person"));
        foreach (var (to, source) in new[] { ((int?)null, "b"), (2025, "a"), (2023, "b") })
        {
            var link = Assert.Single(Assert.Single((await Links.ReadAsync(db, id, new(To: to), 1, default))!.Groups).Items).Link;
            var held = Assert.Single((await Crossings.ReadAsync(db, "fonction", "fonction", null, to, 1, default))!.Items).First;
            Assert.All(new[] { link.Proof, held.Proof }, proof => Assert.Equal([source], db.Query<string>("SELECT source FROM core.claim WHERE id = @proof", new { proof })));
        }
    }

    [Fact]
    public async Task EveryLinkOfACardIsListedWithItsProofAndSoAreTheCardsTwoShare()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var ids = (await fixture.ReadAsync<(string, Guid)>("SELECT name, id FROM live.person UNION ALL SELECT name, id FROM live.org")).ToDictionary(c => c.Item1, c => c.Item2);

        Assert.Equal(["Salle A 2 2019-2021 c2", "Jean Exemple 1 2021-2021 c2"], await LinksAsync(new()));
        // La pièce montrée est de la période demandée.
        Assert.Equal(["Salle A 1 2019-2019 c1"], await LinksAsync(new(To: 2020)));
        Assert.Empty(await LinksAsync(new(Kinds: ["concert"]), page: 2));

        var common = (await Links.CommonAsync(db, ids["Alix Fictive"], ids["Jean Exemple"], new(), 1, default))!;
        Assert.Equal(1, Assert.Single(common.Direct.Shared).Total);
        var hall = Assert.Single(common.Items);
        Assert.Equal(("Salle A", 2, 1), (hall.Card.Name, Assert.Single(hall.From).Total, Assert.Single(hall.To).Total));
        Assert.Equal(0, (await Links.CommonAsync(db, ids["Alix Fictive"], ids["Jean Exemple"], new(To: 2020), 1, default))!.Total);
        Assert.Null(await Links.ReadAsync(db, Guid.NewGuid(), new(), 1, default));

        async Task<string[]> LinksAsync(Limits limits, int page = 1)
        {
            var keys = (await fixture.ReadAsync<(Guid, string)>("SELECT id, record_key FROM core.activity")).ToDictionary(a => a.Item1, a => a.Item2);
            return [.. (await Links.ReadAsync(db, ids["Alix Fictive"], limits, page, default))!.Groups.SelectMany(g => g.Items).Select(i => $"{i.Card.Name} {i.Link.Total} {i.Link.First}-{i.Link.Last} {keys[i.Link.Proof]}")];
        }
    }

    [Fact]
    public async Task CardsThatHoldTwoRolesAreListedWithBothProofs()
    {
        await using var fixture = await Fixture.CreateAsync();
        // Une fonction se croise aussi avec une participation. Sam n'a qu'un rôle.
        await fixture.DeliverAsync("essai", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020");
        await DeliverAsync(fixture, Concerts + "\nc3;2022-06-21;cheffe;Alix Fictive\nc3;2022-06-21;cheffe;Sam Test\nc3;2022-06-21;invité;Jean Exemple");
        await using var db = await fixture.Database.Source.OpenConnectionAsync();

        Assert.Equal(["Alix Fictive 2 2021-2022 c3 / 1 2019-2019 c1"], await HeldAsync("concert:cheffe", "concert:chanteuse"));
        Assert.Equal(["Alix Fictive 1 2021-2021 c2 / 1 2019-2019 c1"], await HeldAsync("concert:cheffe", "concert:chanteuse", to: 2021));
        Assert.Empty(await HeldAsync("concert:cheffe", "concert:chanteuse", from: 2020));
        Assert.Empty(await HeldAsync("concert:cheffe", "inconnu"));
        // Tirée des données, sans liste écrite dans le code.
        Assert.Equal(["concert:chanteuse 1", "concert:cheffe 2", "concert:non-votant 1", "concert:public 1", "concert:salle 1", "fonction 1", "scrutin:votant 1"],
            (await Crossings.ReadAsync(db, null, null, null, null, 1, default))!.Roles.Select(r => $"{r.Key} {r.Cards}"));

        await Withdrawals.WithdrawAsync(fixture.Database.Source, "musique", "c1", "Demande reçue.", fixture.Clock.Now, default);
        Assert.Empty(await HeldAsync("concert:cheffe", "concert:chanteuse"));

        async Task<string[]> HeldAsync(string first, string second, int? from = null, int? to = null)
        {
            var keys = (await fixture.ReadAsync<(Guid, string)>("SELECT id, record_key FROM core.activity")).ToDictionary(a => a.Item1, a => a.Item2);
            return [.. (await Crossings.ReadAsync(db, first, second, from, to, 1, default))!.Items.Select(i => $"{i.Card.Name} {Shown(i.First)} / {Shown(i.Second)}")];
            string Shown(HeldShown held) => $"{held.Total} {held.First}-{held.Last} {keys[held.Proof]}";
        }
    }

    // Un organisme connu par son seul nom : chaque page le dit, avec la raison.
    [Fact]
    public async Task AProbableOrganizationIsShownWithItsReasonEverywhere()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await fixture.ReadAsync<int>("UPDATE core.activity SET kind = 'action de lobbying' RETURNING 1");
        await fixture.ReadAsync<int>("UPDATE core.participation SET role = 'client' WHERE role = 'salle' RETURNING 1");
        await fixture.ReadAsync<int>("""
            INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers, attributes)
            SELECT gen_random_uuid(), 'annuaire', 'officiel', 'officiel', document_id, 'l', 'e', first_seen, last_seen, label, identifiers, attributes FROM core.org_mention RETURNING 1
            """);
        await fixture.ReadAsync<int>("UPDATE core.org_mention SET identifiers = '[]' WHERE source = 'musique' RETURNING 1");
        await fixture.BuildAsync();
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var hall = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.org"));
        var singer = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.person WHERE name = 'Alix Fictive'"));

        var action = (await Lobby.ReadAsync(db, hall, true, 1, 10, default))!.Items[0];
        Says(action.Doubts);
        // La même action, vue du déclarant : la liste de ses clients donne aussi la raison.
        await fixture.ReadAsync<int>("UPDATE core.participation SET role = 'déclarant' WHERE role = 'client' AND activity_id = (SELECT id FROM core.activity WHERE record_key = 'c1') RETURNING 1");
        await fixture.ReadAsync<int>("""
            INSERT INTO core.participation (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, activity_id, org_id, role)
            SELECT gen_random_uuid(), source, record_key || ':client', content_hash, document_id, locator, excerpt, first_seen, last_seen, activity_id, org_id, 'client' FROM core.participation WHERE role = 'déclarant' RETURNING 1
            """);
        Assert.Equal(["même libellé"], Assert.Single((await Lobby.ReadAsync(db, hall, false, 1, 10, default))!.Clients).Doubt!);
        var link = Assert.Single(Assert.Single((await Links.ReadAsync(db, singer, new(null, null, null), 1, default))!.Groups).Items, i => i.Card.Id == hall).Link;
        Assert.Equal("probable", link.Level);
        Says(link.Doubts);
        var shared = Assert.Single((await Links.CommonAsync(db, singer, hall, new(null, null, null), 1, default))!.Direct.Shared);
        Assert.Equal("probable", shared.Level);
        Says(shared.Doubts);
        // Une personne reconnue par son identifiant ne fait douter de rien.
        Assert.Empty((await Doubts.ReadAsync(db, [link.Proof], [singer], default))[link.Proof]);

        void Says(Doubt[] doubts)
        {
            var doubt = Assert.Single(doubts);
            Assert.Equal((hall, "Salle A"), (doubt.Id, doubt.Name));
            Assert.Equal(["même libellé"], doubt.Reasons);
        }
    }

    // La clé d'une participation ne contient pas toujours celle de l'organisme cité : un marché et son titulaire, par exemple.
    [Fact]
    public async Task AWithdrawnMentionTakesItsLinksAndRolesAway()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        // Une autre pièce cite la même salle : sa fiche reste.
        await fixture.ReadAsync<int>("""
            INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers, attributes)
            SELECT gen_random_uuid(), source, 'autre', 'autre', document_id, 'l', 'e', first_seen, last_seen, label, identifiers, attributes FROM core.org_mention RETURNING 1
            """);
        await fixture.BuildAsync();
        Assert.Equal(2, (await fixture.ReadAsync<int>("SELECT unnest(counts) FROM live.role_held WHERE role = 'salle'")).Sum());
        await Withdrawals.WithdrawAsync(fixture.Database.Source, "musique", "Salle A", "Demande reçue.", fixture.Clock.Now, default);
        Assert.Single(await fixture.ReadAsync<string>("SELECT name FROM live.org"));
        Assert.Empty(await fixture.ReadAsync<string>("SELECT role FROM live.role_held WHERE role = 'salle'"));
        Assert.Empty(await fixture.ReadAsync<string>("SELECT kind FROM live.edge WHERE 'salle' = ANY (from_roles || to_roles)"));
    }

    // Un organe parlementaire est public parce que sa source le décrit : cette pièce s'ouvre, comme celle d'un ministère.
    [Fact]
    public async Task TheProofOfAParliamentaryBodysSectorOpens()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await fixture.ReadAsync<int>("""UPDATE core.org_mention SET kind = 'organe parlementaire', identifiers = '[{"authority": "assemblee:organe", "value": "PO1"}]' RETURNING 1""");
        await fixture.BuildAsync();
        var proof = Assert.Single(await fixture.ReadAsync<Guid>("SELECT sector_proof FROM live.org WHERE sector = 'public' AND sector_level = 'établi'"));
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        Assert.Equal("Salle A", (await EvidenceReads.ReadAsync(db, proof, default))!.Listing!.Label);
    }

    [Fact]
    public async Task ACancelledDepositGivesNoRole()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await fixture.ReadAsync<int>($"UPDATE core.activity SET status = '{Demotrack.Core.Reading.Activity.Cancelled}' WHERE record_key = 'c2' RETURNING 1");
        await fixture.BuildAsync();
        Assert.Equal(1, Assert.Single(await fixture.ReadAsync<int>("SELECT unnest(counts) FROM live.role_held WHERE role = 'salle'")));
    }

    [Fact]
    public async Task AnOlderActivityWithdrawnIsNoLongerCounted()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await Withdrawals.WithdrawAsync(fixture.Database.Source, "musique", "c1", "Demande reçue.", fixture.Clock.Now, default);
        Assert.DoesNotContain(await fixture.ReadAsync<string>(Read), link => link.Contains("2019") || link.Contains("chanteuse"));
        await fixture.BuildAsync();
        Assert.Contains("concert | Alix Fictive | cheffe | 1 | 2021 | 2021 | c2 | établi", await fixture.ReadAsync<string>(Read));
    }

    [Fact]
    public async Task ABaseFromAnOlderVersionStillAcceptsAWithdrawal()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await using (var db = await fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("ALTER TABLE live.org DROP COLUMN sector_level, DROP COLUMN sector_reason, DROP COLUMN sector_proof; DROP TABLE live.role_held; ALTER TABLE live.episode DROP COLUMN years; ALTER TABLE live.edge DROP COLUMN activity_id, DROP COLUMN years, DROP COLUMN counts, DROP COLUMN recent, DROP COLUMN from_crowded, DROP COLUMN to_crowded, DROP COLUMN shared, DROP COLUMN from_roles, DROP COLUMN to_roles, DROP COLUMN level");
        await Demotrack.Core.Database.PrepareAsync(fixture.Database.Source, default);
        await Withdrawals.WithdrawAsync(fixture.Database.Source, "musique", "c1", "Demande reçue.", fixture.Clock.Now, default);
        await fixture.BuildAsync();
        Assert.Equal(3, (await fixture.ReadAsync<string>(Read)).Length);
    }

    [Fact]
    public async Task ALinkFromAnOlderVersionStillShowsItsActivity()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("DROP TABLE live.role_held; ALTER TABLE live.episode DROP COLUMN years; ALTER TABLE live.edge DROP COLUMN years, DROP COLUMN counts, DROP COLUMN recent, DROP COLUMN from_crowded, DROP COLUMN to_crowded");
        await Demotrack.Core.Database.PrepareAsync(fixture.Database.Source, default);
        var ids = await fixture.ReadAsync<Guid>("SELECT id FROM live.person WHERE name = 'Alix Fictive' UNION ALL SELECT id FROM live.org");
        Assert.Single(Assert.Single(Assert.Single((await Paths.ReadAsync(db, ids[0], ids[1], new(), default))!.Steps).Shared).Activities);
    }

    // Une fiche se lit avant le prochain calcul : ses noms viennent alors des mentions de la version en ligne.
    [Fact]
    public async Task AnOrganizationFromAnOlderVersionStillShowsItsNames()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var expected = await fixture.ReadAsync<string>("SELECT org_id || label FROM live.org_member ORDER BY 1");
        Assert.NotEmpty(expected);
        await db.ExecuteAsync("ALTER TABLE live.org_member DROP COLUMN label");
        await Demotrack.Core.Database.PrepareAsync(fixture.Database.Source, default);
        Assert.Equal(expected, await fixture.ReadAsync<string>("SELECT org_id || label FROM live.org_member ORDER BY 1"));
        Assert.Equal("NO", Assert.Single(await fixture.ReadAsync<string>("SELECT is_nullable FROM information_schema.columns WHERE table_schema = 'live' AND table_name = 'org_member' AND column_name = 'label'")));
    }

    [Fact]
    public async Task ALinkIsOnlyAsSureAsBothCards()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync(fixture, Concerts);
        await using (var db = await fixture.Database.Source.OpenConnectionAsync())
        await using (var transaction = await db.BeginTransactionAsync())
        {
            await db.ExecuteAsync($"DELETE FROM live.edge; UPDATE live.org_member SET level = 'probable'; CREATE TEMP TABLE none (id uuid); {Edges.Shared("live", "none")}", transaction: transaction);
            await transaction.CommitAsync();
        }
        Assert.Equal(["probable"], await fixture.ReadAsync<string>("SELECT DISTINCT level FROM live.edge WHERE 'organisme' IN (from_kind, to_kind)"));
        Assert.Equal(["établi"], await fixture.ReadAsync<string>("SELECT level FROM live.edge WHERE from_kind = to_kind"));
    }
}
