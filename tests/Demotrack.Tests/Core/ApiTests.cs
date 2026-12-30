using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Demotrack.Core.Api;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ApiTests
{
    private const string Content = "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;Service A;2019";

    [Fact]
    public async Task ACardAnOrganizationAndAProofAreReadWithTheBuildNumber()
    {
        await using var site = await Site.OpenAsync(Content);
        var found = (await site.GetAsync("recherche?q=fictive")).GetProperty("data")[0];
        var answer = await site.GetAsync($"personnes/{found.GetProperty("id").GetString()}");
        Assert.Equal(1, answer.GetProperty("build").GetInt64());
        var episode = Assert.Single(answer.GetProperty("data").GetProperty("episodes").EnumerateArray());
        Assert.Equal(("Directrice", "Service A", "2020"), (episode.GetProperty("title").GetString(), episode.GetProperty("organization").GetProperty("name").GetString(),
            episode.GetProperty("start").GetProperty("raw").GetString()));

        var organization = (await site.GetAsync($"organismes/{episode.GetProperty("organization").GetProperty("id").GetString()}")).GetProperty("data");
        // En fonction d'abord, à intitulé aussi rare le plus court devant : « Chef », puis « Directrice ».
        Assert.Equal(["Jean Exemple", "Alix Fictive"], organization.GetProperty("episodes").EnumerateArray().Select(e => e.GetProperty("person").GetProperty("name").GetString()));
        var proof = (await site.GetAsync($"preuves/{episode.GetProperty("proofs")[0].GetProperty("id").GetString()}")).GetProperty("data");
        Assert.Matches("^[0-9a-f]{64}$", proof.GetProperty("sha256").GetString());
        Assert.Equal(("ligne 1", "Alix Fictive"), (proof.GetProperty("proof").GetProperty("locator").GetString(), proof.GetProperty("episode").GetProperty("person").GetProperty("name").GetString()));
    }

    [Fact]
    public async Task EveryLinkBetweenOrganizationsOpensItsProof()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;Service B;2019");
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, last_seen, claim_id, source, record_key, document_id, locator, excerpt)
                SELECT gen_random_uuid(), 'rattachement', 'organisme', a.id, 'organisme', b.id, now()::date, gen_random_uuid(), 'essai', 'lien', (SELECT min(id::text)::uuid FROM core.document), 'ligne 9', 'Service A, rattaché à Service B'
                FROM live.org a, live.org b WHERE a.name = 'Service A' AND b.name = 'Service B'
                """);
        foreach (var (name, side, other) in new[] { ("Service A", "parents", "Service B"), ("Service B", "children", "Service A") })
        {
            var id = (await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString(name)}")).GetProperty("data")[0].GetProperty("id").GetString();
            var link = Assert.Single((await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty(side).EnumerateArray());
            Assert.Equal(other, link.GetProperty("name").GetString());
            var proof = (await site.GetAsync($"preuves/{Assert.Single(link.GetProperty("proofs").EnumerateArray()).GetString()}")).GetProperty("data");
            Assert.Equal(("ligne 9", "Service A", "Service B"), (proof.GetProperty("proof").GetProperty("locator").GetString(),
                proof.GetProperty("statement").GetProperty("from").GetProperty("name").GetString(), proof.GetProperty("statement").GetProperty("to").GetProperty("name").GetString()));
            Assert.Matches("^[0-9a-f]{64}$", proof.GetProperty("sha256").GetString());
        }
    }

    // Un texte d'organisation ne donne que des noms : les deux services le disent, avec la raison et la pièce.
    [Theory]
    [InlineData("probable")]
    [InlineData("établi")]
    public async Task AServiceReplacedByAnotherSaysHowBothWereFound(string level)
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;Service B;2019");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        var (proof, newer, older) = await db.QuerySingleAsync<(Guid, Guid, Guid)>("""
            WITH move AS (INSERT INTO core.claim (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, kind, org_id, other_org_id, title,
                    starts_raw, starts_on, starts_precision, attributes)
                SELECT gen_random_uuid(), 'essai', 'texte', 'texte', a.document_id, 'ligne 9', 'Le service A remplace le service B.', a.first_seen, a.last_seen, 'remplacement', a.id, b.id, 'Service A',
                    '2021-03-01', '2021-03-01', 'day', '{"publié_le":"2021-02-20","acte":"Décret du 19 février 2021","texte":"T1","effet":"oui"}'
                FROM core.org_mention a, core.org_mention b WHERE a.label = 'Service A' AND b.label = 'Service B' RETURNING id)
            SELECT move.id, (SELECT id FROM live.org WHERE name = 'Service A'), (SELECT id FROM live.org WHERE name = 'Service B') FROM move
            """);
        await site.Fixture.BuildAsync();
        await db.ExecuteAsync("UPDATE live.org_member SET level = @level, reasons = ARRAY['même nom']", new { level });
        foreach (var (card, other, isNewer) in new[] { (newer, older, true), (older, newer, false) })
        {
            var move = Assert.Single((await site.GetAsync($"organismes/{card}")).GetProperty("data").GetProperty("moves").EnumerateArray());
            Assert.Equal(("remplacement", isNewer, other, "2021-03-01", true, proof), (move.GetProperty("kind").GetString(), move.GetProperty("newer").GetBoolean(),
                move.GetProperty("other").GetProperty("id").GetGuid(), move.GetProperty("on").GetString(), move.GetProperty("effective").GetBoolean(), Assert.Single(move.GetProperty("proofs").EnumerateArray()).GetGuid()));
            Assert.Equal(level == "probable" ? ["Service A : même nom", "Service B : même nom"] : [],
                move.GetProperty("doubts").EnumerateArray().Select(d => $"{d.GetProperty("name")} : {d.GetProperty("reasons")[0]}"));
        }
        Assert.Equal(level, (await site.GetAsync($"preuves/{proof}")).GetProperty("data").GetProperty("proof").GetProperty("level").GetString());
    }

    // Le décret change le service dans un article, et dit dans un autre quand il prend effet.
    [Theory]
    [InlineData("2021-04-01", null, "2021-04-01", true)]
    [InlineData(null, "Le présent décret prend effet à la nomination du directeur", "2020-12-10", false)]
    public async Task AReorganizationTakesTheDateThatAnotherArticleGives(string? day, string? phrase, string on, bool effective)
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        var (proof, other) = await db.QuerySingleAsync<(Guid, Guid)>("""
            WITH move AS (INSERT INTO core.claim (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, kind, org_id, title, starts_raw, starts_on, starts_precision, attributes)
                SELECT gen_random_uuid(), 'essai', 'texte', 'texte', document_id, 'ligne 9', 'Il est créé un service A.', first_seen, last_seen, 'création', id, 'Service A',
                    '2020-12-10', '2020-12-10', 'day', '{"publié_le":"2020-12-10","acte":"Décret fictif","texte":"T1","effet":"non"}' FROM core.org_mention WHERE label = 'Service A' RETURNING id),
            effect AS (INSERT INTO core.activity (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, kind, title, starts_raw, starts_on, starts_precision, details, since_build)
                SELECT gen_random_uuid(), 'essai', 'T1:vigueur', 'T1', document_id, 'ligne 10', 'phrase', first_seen, last_seen, 'entrée en vigueur', 'Décret fictif', @day::text, @day::date, CASE WHEN @day::text IS NOT NULL THEN 'day' END,
                    jsonb_build_object('texte', 'T1', 'phrase', coalesce(@phrase, 'le 1er avril 2021')), 1 FROM core.org_mention WHERE label = 'Service A' RETURNING id)
            SELECT move.id, effect.id FROM move, effect
            """, new { day, phrase });
        await site.Fixture.BuildAsync();
        var move = Assert.Single((await site.GetAsync($"organismes/{await db.ExecuteScalarAsync<Guid>("SELECT id FROM live.org WHERE name = 'Service A'")}")).GetProperty("data").GetProperty("moves").EnumerateArray());
        Assert.Equal((on, effective, phrase), (move.GetProperty("on").GetString(), move.GetProperty("effective").GetBoolean(), move.GetProperty("phrase").GetString()));
        Assert.Equal([proof, other], move.GetProperty("proofs").EnumerateArray().Select(p => p.GetGuid()));
    }

    // Un décret ne donne que des noms : la fiche, les liens, le chemin et la pièce le disent tous, avec la raison.
    [Theory]
    [InlineData("probable")]
    [InlineData("établi")]
    public async Task ALinkBetweenOrganizationsKnownByTheirNameSaysSoEverywhere(string level)
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;SERVICE A;2019\n3;Zoé;Test;P3;Cheffe;Ministère B;2019");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        if (level == "établi")
            await db.ExecuteAsync("""UPDATE core.org_mention SET identifiers = jsonb_build_array(jsonb_build_object('authority', 'dila', 'value', lower(label)))""");
        var (proof, a, b) = await db.QuerySingleAsync<(Guid, Guid, Guid)>("""
            WITH link AS (INSERT INTO core.claim (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, kind, org_id, other_org_id, attributes)
                SELECT gen_random_uuid(), 'essai', 'lien', 'lien', m.document_id, 'ligne 9', 'Le ministre B a autorité sur le service A.', m.first_seen, m.last_seen, 'autorité', m.id, o.id, '{"publié_le":"2024-01-01","acte":"Décret du 1er janvier 2024","texte":"T1"}'
                FROM live.org_member k JOIN core.org_mention m ON m.id = k.mention_id AND lower(m.label) = 'service a', core.org_mention o WHERE o.label = 'Ministère B' ORDER BY m.id LIMIT 1 RETURNING id)
            SELECT link.id, (SELECT id FROM live.org WHERE lower(name) = 'service a'), (SELECT id FROM live.org WHERE name = 'Ministère B') FROM link
            """);
        await site.Fixture.BuildAsync();

        string[] expected = level == "probable" ? ["même libellé"] : [];
        var over = Assert.Single((await OrganizationReads.ReadAsync(db, b, 1, default))!.Over);
        var under = Assert.Single((await OrganizationReads.ReadAsync(db, a, 1, default))!.Under);
        var link = Assert.Single(Assert.Single((await Links.ReadAsync(db, b, new(null, null, null), 1, default))!.Groups, g => g.Kind == "autorité").Items).Link;
        var tie = Assert.Single((await Links.CommonAsync(db, a, b, new(null, null, null), 1, default))!.Direct.Ties);
        var piece = (await EvidenceReads.ReadAsync(db, proof, default))!;
        Assert.Equal((level, level), (link.Level, piece.Proof.Level));
        Assert.All(new[] { over.Doubts, under.Doubts, link.Doubts, tie.Doubts, piece.Statement!.Doubts }, doubts =>
        {
            Assert.Equal(expected, doubts.SelectMany(d => d.Reasons));
            Assert.All(doubts, d => Assert.Equal(a, d.Id));
        });
    }

    [Fact]
    public async Task APathTakesTheFewestLinksAndNeverACardLinkedToEverybody()
    {
        // Alix et Paul n'ont en commun que Jean. Le Grand service relie aussi Alix à Zoé, mais il relie tout le monde.
        var crowd = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"{100 + i};{Letters(i)};Foule{Letters(i)};F{i};Agent;Grand service;2020"));
        await using var site = await Site.OpenAsync($"""
            1;Alix;Fictive;P1;Directrice;Service A;2020
            2;Jean;Exemple;P2;Chef;Service A;2019
            3;Jean;Exemple;P2;Conseiller;Bureau B;2021
            4;Paul;Témoin;P3;Membre;Bureau B;2022
            5;Alix;Fictive;P1;Agent;Grand service;2020
            6;Zoé;Ailleurs;P4;Agent;Grand service;2020
            {crowd}
            """);
        Assert.Equal(["Alix Fictive", "Service A", "Jean Exemple", "Bureau B", "Paul Témoin"], await PathAsync("Fictive", "Témoin"));
        Assert.Equal(["Paul Témoin", "Bureau B", "Jean Exemple", "Service A", "Alix Fictive"], await PathAsync("Témoin", "Fictive"));
        Assert.Equal(["Alix Fictive", "Grand service"], await PathAsync("Fictive", "Grand service"));
        Assert.Empty(await PathAsync("Fictive", "Ailleurs"));
        Assert.Empty(await PathAsync("Fictive", "Fictive"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync($"chemin?de={Guid.NewGuid()}&a={Guid.NewGuid()}", "\"\""));

        static string Letters(int i) => $"{(char)('a' + i / 26)}{(char)('a' + i % 26)}";
        async Task<string?> FindAsync(string name) => (await site.GetAsync($"recherche?q={Uri.EscapeDataString(name)}")).GetProperty("data").EnumerateArray().First(f => f.GetProperty("name").GetString()!.EndsWith(name)).GetProperty("id").GetString();
        async Task<string[]> PathAsync(string from, string to)
        {
            var steps = (await site.GetAsync($"chemin?de={await FindAsync(from)}&a={await FindAsync(to)}")).GetProperty("data").GetProperty("steps").EnumerateArray().ToArray();
            Assert.All(steps, step => Assert.NotEmpty(step.GetProperty("episodes")[0].GetProperty("proofs").EnumerateArray()));
            return steps.Length == 0 ? [] : [steps[0].GetProperty("from").GetProperty("name").GetString()!, .. steps.Select(step => step.GetProperty("to").GetProperty("name").GetString()!)];
        }
    }

    // Le registre ne donne qu'un nom : la fiche du ministre dit que ce déport lui est attribué sur ce seul nom.
    [Theory]
    [InlineData("probable")]
    [InlineData("établi")]
    public async Task ARecusalSaysHowItsMinisterWasFoundAndOpensItsRepeal(string level)
    {
        const string suite = "pris en application de l’article 2-1 du décret n° 59-178 du 22 janvier 1959 relatif aux attributions des ministres";
        const string url = "https://exemple.test/deports";
        await using var site = await Site.OpenAsync("1;Anne;Fictive;P1;Ministre des solidarités et de la santé;Ministère des solidarités et de la santé;2017");
        var fixture = site.Fixture;
        fixture.Web.Pages[url] = $"""
            <Gouvernement><Ministre><Fonction>ministre des solidarités et de la santé</Fonction><Signataire>Anne FICTIVE</Signataire>
            <Decret_conflit_2_1><Titre_decret>Décret n° 2017-1088 du 29 mai 2017 {suite}</Titre_decret><Url_decret>https://exemple.test/decret</Url_decret><Contenu_Decret>La ministre ne connaît pas des actes relatifs à un institut.</Contenu_Decret></Decret_conflit_2_1>
            <Decret_conflit_2_1><Titre_decret>Décret n° 2018-876 du 10 octobre 2018 abrogeant le décret n° 2017-1088 du 29 mai 2017 {suite}</Titre_decret><Url_decret>https://exemple.test/abrogation</Url_decret><Contenu_Decret>Le décret n° 2017-1088 du 29 mai 2017 est abrogé.</Contenu_Decret></Decret_conflit_2_1>
            </Ministre></Gouvernement>
            """;
        var source = new Copy(new Deports(), new("registre", url, new(2026, 12, 1)));
        Assert.Null(Assert.Single(await fixture.FetchAsync(true, source)).Error);
        Assert.Null(Assert.Single(await fixture.ReadAsync(source)).Error);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        await fixture.BuildAsync();
        await db.ExecuteAsync("UPDATE live.person_member SET level = @level, reasons = ARRAY['même nom'] WHERE source = 'deports'", new { level });

        var id = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.person"));
        var recusal = Assert.Single((await PersonReads.ReadAsync(db, id, default))!.Recusals);
        Assert.Equal(level == "probable" ? ["même nom"] : [], recusal.Doubts.SelectMany(d => d.Reasons));
        Assert.Equal(new DateOnly(2018, 10, 10), recusal.End!.On);
        Assert.Equal([recusal.Repeal], await fixture.ReadAsync<Guid?>("SELECT id FROM core.activity WHERE record_key = '2018-876'"));
    }

    [Fact]
    public async Task AnOrganizationJoinedByItsNameSaysSoAndAManualDecisionToo()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;SERVICE A;2019");
        async Task<JsonElement> ReadAsync(string kind, string name) => (await site.GetAsync(
            $"{(kind == "personne" ? "personnes" : "organismes")}/{(await site.GetAsync($"recherche?type={kind}&q={Uri.EscapeDataString(name)}")).GetProperty("data")[0].GetProperty("id").GetString()}")).GetProperty("data");

        // Deux pièces citent ce service : seul son nom les réunit.
        Assert.Equal("même libellé", Assert.Single((await ReadAsync("personne", "Alix Fictive")).GetProperty("episodes")[0].GetProperty("organizationReasons").EnumerateArray()).GetString());
        Assert.False((await ReadAsync("organisme", "Service A")).GetProperty("overridden").GetBoolean());

        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
        {
            var mentions = (await db.QueryAsync<Guid>("SELECT id FROM core.org_mention ORDER BY id")).ToArray();
            await Overrides.SaveAsync(site.Fixture.Database.Source, "réunir", mentions[0], mentions[1], "essai", "Même service.", site.Fixture.Clock.Now, default);
        }
        await site.Fixture.BuildAsync();
        Assert.True((await ReadAsync("organisme", "Service A")).GetProperty("overridden").GetBoolean());
        // La décision est certaine : le doute disparaît.
        Assert.Equal(JsonValueKind.Null, (await ReadAsync("personne", "Alix Fictive")).GetProperty("episodes")[0].GetProperty("organizationReasons").ValueKind);
    }

    // « Service B » joue la réponse du répertoire : le code officiel qu'elle porte ne dit rien de celui que la pièce citait.
    [Fact]
    public async Task ASirenIsOnlyEstablishedWhenTheCitedMentionCarriesAnOfficialCode()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;P2;Chef;Service B;2019");
        var id = (await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString("Service A")}")).GetProperty("data")[0].GetProperty("id").GetString();
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync($$"""
            UPDATE live.org SET siren = '217500016' WHERE id = '{{id}}';
            UPDATE core.org_mention SET identifiers = '[{"authority": "insee:COMM", "value": "75056"}, {"authority": "siren", "value": "217500016"}]',
                attributes = attributes || '{"{{Organizations.Asked}}": "service a"}' WHERE label = 'Service B';
            UPDATE live.org_member SET org_id = '{{id}}', reasons = '{même identifiant officiel (insee:COMM 75056)}' WHERE mention_id = (SELECT id FROM core.org_mention WHERE label = 'Service B');
            """);
        Assert.Equal("probable", (await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty("sirenLevel").GetString());
        await db.ExecuteAsync("""UPDATE core.org_mention SET identifiers = '[{"authority": "insee:COMM", "value": "75056"}]' WHERE label = 'Service A'""");
        Assert.Equal("établi", (await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty("sirenLevel").GetString());
    }

    [Fact]
    public async Task AFormerNameOpensItsProofUntilItIsWithdrawn()
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                UPDATE core.org_mention SET identifiers = '[{"authority": "siren", "value": "123456789"}]' WHERE label = 'Service A';
                INSERT INTO core.claim (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, kind, title, ends_raw, ends_on, ends_precision, attributes)
                SELECT gen_random_uuid(), 'essai', 'nom:1', 'x', (SELECT min(id::text)::uuid FROM core.document), 'ligne 7', 'Bureau A, puis Service A', now(), now(), 'changement de nom', 'Bureau A',
                    '2019-12-31', '2019-12-31', 'day', '{"siren": "123456789", "nom_suivant": "Service A"}'
                """);
        // Rien n'est en ligne avant le calcul suivant.
        Assert.Empty((await site.GetAsync("recherche?type=organisme&q=bureau")).GetProperty("data").EnumerateArray());
        await site.Fixture.BuildAsync();
        Assert.Single((await site.GetAsync("recherche?type=organisme&q=bureau")).GetProperty("data").EnumerateArray());
        var id = (await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString("Service A")}")).GetProperty("data")[0].GetProperty("id").GetString();
        var former = Assert.Single((await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty("formerNames").EnumerateArray());
        var proof = (await site.GetAsync($"preuves/{former.GetProperty("id").GetString()}")).GetProperty("data");
        Assert.Equal(("ligne 7", "Bureau A", "Service A", "2019-12-31"), (proof.GetProperty("proof").GetProperty("locator").GetString(), proof.GetProperty("renaming").GetProperty("name").GetString(),
            proof.GetProperty("renaming").GetProperty("next").GetString(), proof.GetProperty("renaming").GetProperty("until").GetString()));

        await Withdrawals.WithdrawAsync(site.Fixture.Database.Source, "essai", "nom", "Demande reçue.", site.Fixture.Clock.Now, default);
        Assert.Equal(HttpStatusCode.NotFound, (await site.Client.GetAsync($"preuves/{former.GetProperty("id").GetString()}")).StatusCode);
        Assert.Empty((await site.GetAsync("recherche?type=organisme&q=bureau")).GetProperty("data").EnumerateArray());
        Assert.NotEmpty((await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString("Service A")}")).GetProperty("data").EnumerateArray());
    }

    // L'annuaire garde le numéro d'un ministère renommé : ses noms se suivent, même quand ils sont sur deux fiches.
    [Fact]
    public async Task ARenamedServiceKeepsItsDirectoryNumber()
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                UPDATE core.org_mention SET source = 'dila', identifiers = '[{"authority": "dila", "value": "7"}]', first_seen = '2017-06-10', last_seen = '2020-07-01' WHERE label = 'Service A';
                INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers)
                    SELECT '00000000-0000-0000-0000-0000000000c3', source, '7', 'plus tard', document_id, locator, excerpt, '2023-01-01', '2024-01-01', label, identifiers FROM core.org_mention WHERE label = 'Service A' LIMIT 1;
                INSERT INTO live.org_member (mention_id, source, record_key, org_id, label, level, reasons)
                    SELECT '00000000-0000-0000-0000-0000000000c3', 'dila', '7', org_id, label, 'établi', '{}' FROM live.org_member WHERE label = 'Service A' LIMIT 1;
                INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers)
                    SELECT '00000000-0000-0000-0000-0000000000c4', source, '7', 'encore après', document_id, locator, excerpt, '2024-02-01', '2025-01-01', label, identifiers FROM core.org_mention WHERE label = 'Service A' LIMIT 1;
                INSERT INTO live.org_member (mention_id, source, record_key, org_id, label, level, reasons)
                    SELECT '00000000-0000-0000-0000-0000000000c4', 'dila', '7', org_id, label, 'établi', '{}' FROM live.org_member WHERE label = 'Service A' LIMIT 1;
                UPDATE live.org_member SET source = 'dila' WHERE label = 'Service A';
                INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers)
                    SELECT '00000000-0000-0000-0000-0000000000c2', source, 'x-7', content_hash, document_id, locator, excerpt, '2020-08-05', '2022-05-04', 'Service B',
                        '[{"authority": "dila", "value": "x-7"}, {"authority": "dila", "value": "7"}]' FROM core.org_mention WHERE label = 'Service A' LIMIT 1;
                INSERT INTO live.org (id, name, identified) VALUES ('00000000-0000-0000-0000-0000000000b2', 'Service B', true);
                INSERT INTO live.org_member (mention_id, source, record_key, org_id, label, level, reasons)
                    VALUES ('00000000-0000-0000-0000-0000000000c2', 'dila', 'x-7', '00000000-0000-0000-0000-0000000000b2', 'Service B', 'établi', '{}');
                """);
        var id = (await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString("Service A")}")).GetProperty("data")[0].GetProperty("id").GetString();
        var names = (await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty("listedNames").EnumerateArray().ToArray();
        Assert.Equal(["Service A 2017-06-10 2020-07-01 ici", "Service B 2020-08-05 2022-05-04 Service B", "Service A 2023-01-01 2025-01-01 ici"], names.Select(n => string.Join(' ', n.GetProperty("name"), n.GetProperty("from"), n.GetProperty("to"),
            n.GetProperty("organization") is { ValueKind: System.Text.Json.JsonValueKind.Object } other ? other.GetProperty("name") : "ici")));
        // Une période que donnent plusieurs éditions garde la pièce de son début et celle de sa fin.
        Assert.Equal(["00000000-0000-0000-0000-0000000000c3", "00000000-0000-0000-0000-0000000000c4"], names[2].GetProperty("proofs").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("Service B", (await site.GetAsync($"preuves/{names[1].GetProperty("proofs")[0].GetString()}")).GetProperty("data").GetProperty("listing").GetProperty("label").GetString());
    }

    // Le numéro SIREN et la présence dans l'annuaire ouvrent chacun leur pièce. Une simple citation n'en est pas une.
    [Fact]
    public async Task TheSirenAndTheDirectoryDatesOpenTheirProof()
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label)
                    SELECT '00000000-0000-0000-0000-0000000000c1', source, 'citation', content_hash, document_id, 'ligne 9', excerpt, first_seen, last_seen, label FROM core.org_mention WHERE label = 'Service A' LIMIT 1;
                UPDATE core.org_mention SET identifiers = '[{"authority": "siren", "value": "123456789"}, {"authority": "dila", "value": "d1"}]', attributes = '{"nature_juridique": "7344"}', first_seen = '2020-01-01', last_seen = '2021-01-01' WHERE label = 'Service A' AND record_key <> 'citation';
                """);
        await site.Fixture.BuildAsync();
        var id = (await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString("Service A")}")).GetProperty("data")[0].GetProperty("id").GetString();
        var organization = (await site.GetAsync($"organismes/{id}")).GetProperty("data");
        Assert.Equal(("public", "d’après sa forme juridique"), (organization.GetProperty("sector").GetString(), organization.GetProperty("sectorReason").GetString()));
        var listed = organization.GetProperty("listed");
        Assert.Equal(("2020-01-01", "2021-01-01"), (listed.GetProperty("from").GetString(), listed.GetProperty("to").GetString()));
        foreach (var proof in listed.GetProperty("proofs").EnumerateArray().Append(organization.GetProperty("sirenProof")).Append(organization.GetProperty("sectorProof")))
        {
            var evidence = (await site.GetAsync($"preuves/{proof.GetString()}")).GetProperty("data");
            Assert.Equal(("123456789", id), (evidence.GetProperty("listing").GetProperty("siren").GetString(), evidence.GetProperty("listing").GetProperty("organization").GetProperty("id").GetString()));
            Assert.All(new[] { "locator", "excerpt", "url" }, field => Assert.NotEqual("", evidence.GetProperty("proof").GetProperty(field).GetString()));
            Assert.Equal(64, evidence.GetProperty("sha256").GetString()!.Length);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await site.Client.GetAsync("preuves/00000000-0000-0000-0000-0000000000c1")).StatusCode);
    }

    // Une dissolution ajoute une seconde version de la même inscription.
    [Fact]
    public async Task ADissolvedAssociationKeepsItsNumberAndOpensItsProof()
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                INSERT INTO core.org_mention (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, label, identifiers, attributes)
                SELECT gen_random_uuid(), 'associations', 'service a:W1', v.closed, (SELECT min(id::text)::uuid FROM core.document), 'ligne ' || v.line, 'Service A, RNA W1', v.seen, v.seen, 'Service A',
                    '[{"authority": "rna", "value": "W1"}]', jsonb_strip_nulls(jsonb_build_object('nom_demande', @key::text, 'nature_juridique', '9220', 'créée_le', '1990-01-02', 'fermé_le', nullif(v.closed, '')))
                FROM (VALUES ('', 8, date '2026-11-01'), ('2026-11-20', 9, date '2026-12-01')) v (closed, line, seen)
                """, new { key = OrgNames.Read("Service A").Key });
        await site.Fixture.BuildAsync();
        var id = (await site.GetAsync($"recherche?type=organisme&q={Uri.EscapeDataString("Service A")}")).GetProperty("data")[0].GetProperty("id").GetString();
        var association = (await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty("association");
        Assert.Equal(("W1", "2026-11-20"), (association.GetProperty("number").GetString(), association.GetProperty("closed").GetString()));
        var proof = (await site.GetAsync($"preuves/{association.GetProperty("id").GetString()}")).GetProperty("data");
        Assert.Equal(("ligne 9", id), (proof.GetProperty("proof").GetProperty("locator").GetString(), proof.GetProperty("registration").GetProperty("organization").GetProperty("id").GetString()));
    }

    [Fact]
    public async Task ABallotNamesTheVotersWhoHaveACardUntilTheyAreWithdrawn()
    {
        await using var site = await Site.OpenAsync(Content);
        const string url = "https://exemple.test/scrutins";
        site.Fixture.Web.Files[url] = ((MemoryStream)Extrait.ZipFolder("scrutins")).ToArray();
        var source = new Copy(new ScrutinsAssemblee(), new("17", url, new(2026, 12, 1)));
        Assert.Null(Assert.Single(await site.Fixture.FetchAsync(true, source)).Error);
        Assert.Null(Assert.Single(await site.Fixture.ReadAsync(source)).Error);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""UPDATE core.person_mention SET identifiers = '[{"authority": "assemblee", "value": "PA840159"}]' WHERE raw_name = 'Alix Fictive'""");
        // Un scrutin lu la nuit ne paraît qu'avec le calcul publié, et repart avec lui.
        Assert.Equal(HttpStatusCode.NotFound, (await site.Client.GetAsync("scrutins/VTANR5L17V10349")).StatusCode);
        await site.Fixture.BuildAsync();
        var builder = new Builder(site.Fixture.Database.Source, site.Fixture.Files, site.Fixture.Clock);
        await builder.RestoreAsync(default);
        Assert.Equal(HttpStatusCode.NotFound, (await site.Client.GetAsync("scrutins/VTANR5L17V10349")).StatusCode);
        await builder.RestoreAsync(default);

        var ballot = (await site.GetAsync("scrutins/VTANR5L17V10349")).GetProperty("data");
        Assert.All(ballot.GetProperty("tallies").EnumerateArray(), t => Assert.Equal(t.GetProperty("published").GetInt32(), t.GetProperty("named").GetInt32()));
        Assert.Equal(["Alix Fictive"], Voters(ballot));
        // Un votant sans fiche reste compté, et n'en crée pas une.
        Assert.Equal(14, ballot.GetProperty("votes").GetArrayLength());
        Assert.Equal(new[] { 2 }, await site.Fixture.ReadAsync<int>("SELECT count(*)::int FROM live.person"));
        Assert.Equal(HttpStatusCode.NotFound, (await site.Client.GetAsync("scrutins/inconnu")).StatusCode);

        // Les mêmes votes, vus depuis la fiche, filtrés par mots et par années.
        var person = (await site.GetAsync("recherche?type=personne&q=fictive")).GetProperty("data")[0].GetProperty("id").GetString();
        Assert.True((await site.GetAsync($"personnes/{person}")).GetProperty("data").GetProperty("votes").GetBoolean());
        var all = await CastAsync("");
        Assert.NotEmpty(all);
        Assert.StartsWith("https://www.assemblee-nationale.fr/dyn/", all[0].GetProperty("url").GetString());
        var (title, year) = (all[0].GetProperty("title").GetString()!, DateOnly.Parse(all[0].GetProperty("date").GetProperty("on").GetString()!).Year);
        Assert.Contains(title, (await CastAsync($"q={Uri.EscapeDataString(title.ToUpperInvariant()[..20])}&de={year}&a={year}")).Select(v => v.GetProperty("title").GetString()));
        Assert.Empty(await CastAsync($"de={year + 30}"));
        Assert.Empty(await CastAsync("q=introuvable"));

        // Le groupe est celui du jour du scrutin, et seulement si une date l'établit.
        var day = DateOnly.Parse(ballot.GetProperty("date").GetProperty("on").GetString()!);
        Assert.Null(await GroupAsync(null, null));
        Assert.Null(await GroupAsync(day.AddDays(1), null));
        Assert.Null(await GroupAsync(day.AddYears(-1), day.AddDays(-1)));
        Assert.Null(await GroupAsync(day.AddYears(-1), null, "commission"));
        Assert.NotNull(await GroupAsync(day.AddYears(-1), day));
        Assert.NotNull(await GroupAsync(day, null));
        var proof = (await site.GetAsync("scrutins/VTANR5L17V10349")).GetProperty("data").GetProperty("votes").EnumerateArray().Single(v => v.GetProperty("group").ValueKind == JsonValueKind.Object).GetProperty("group").GetProperty("proof").GetGuid();
        Assert.Equal(JsonValueKind.Object, (await site.GetAsync($"preuves/{proof}")).GetProperty("data").ValueKind);

        // Un votant sans nom ne fait pas vivre une fiche à lui seul.
        await Withdrawals.WithdrawAsync(site.Fixture.Database.Source, "essai", "1", "Demande reçue.", site.Fixture.Clock.Now, default);
        Assert.Empty(Voters((await site.GetAsync("scrutins/VTANR5L17V10349")).GetProperty("data")));
        Assert.Equal(["Jean Exemple"], await site.Fixture.ReadAsync<string>("SELECT name FROM live.person"));

        async Task<string?> GroupAsync(DateOnly? start, DateOnly? end, string type = Assemblee.Group)
        {
            await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
                await db.ExecuteAsync($"UPDATE core.org_mention SET attributes = jsonb_build_object('type', '{type}'); UPDATE live.episode SET kind = 'fonction parlementaire', starts_on = {Sql(start)}, ends_on = {Sql(end)}");
            var vote = (await site.GetAsync("scrutins/VTANR5L17V10349")).GetProperty("data").GetProperty("votes").EnumerateArray().Single(v => v.GetProperty("person").ValueKind == JsonValueKind.Object);
            var cast = (await CastAsync("")).Single(v => v.GetProperty("key").GetString() == "VTANR5L17V10349");
            Assert.Equal(vote.GetProperty("group").ToString(), cast.GetProperty("group").ToString());
            return vote.GetProperty("group") is { ValueKind: JsonValueKind.Object } group ? group.GetProperty("name").GetString() : null;
        }
        static string Sql(DateOnly? on) => on is { } known ? $"'{known:yyyy-MM-dd}'" : "NULL";
        async Task<JsonElement[]> CastAsync(string query) => [.. (await site.GetAsync($"personnes/{person}/votes?{query}")).GetProperty("data").GetProperty("items").EnumerateArray()];
        static string[] Voters(JsonElement ballot) => [.. ballot.GetProperty("votes").EnumerateArray().Select(v => v.GetProperty("person")).Where(p => p.ValueKind == JsonValueKind.Object).Select(p => p.GetProperty("name").GetString()!)];
    }

    // Une correction de l'amendement le remplace, sans le compter deux fois. Le calcul précédent garde l'ancienne version.
    [Fact]
    public async Task ADeputyListsTheAmendmentsSignedAndACorrectionReplacesTheOldOne()
    {
        await using var site = await Site.OpenAsync(Content);
        const string url = "https://exemple.test/amendements";
        await DeliverAsync(new(2026, 12, 1), "Adopté");
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""UPDATE core.person_mention SET identifiers = '[{"authority": "assemblee", "value": "PA2940"}]' WHERE raw_name = 'Alix Fictive'""");
        await site.Fixture.BuildAsync();
        var id = (await site.GetAsync("recherche?type=personne&q=fictive")).GetProperty("data")[0].GetProperty("id").GetString();
        Assert.Equal(("Amendement n° CE198", "Adopté", 1, 0), await ShowAsync());

        foreach (var (outcome, count) in new[] { ("Adopté", 1), ("Rejeté", 0) })
            Assert.Equal(count, (await site.GetAsync($"personnes/{id}/amendements?sort={Uri.EscapeDataString(outcome)}")).GetProperty("data").GetProperty("authored").GetInt32());

        // L'article visé se cherche aussi : « APRÈS ART. 22 ».
        foreach (var (words, count) in new[] { ("art 22", 1), ("article 7", 0) })
            Assert.Equal(count, (await site.GetAsync($"personnes/{id}/amendements?q={Uri.EscapeDataString(words)}")).GetProperty("data").GetProperty("authored").GetInt32());

        await DeliverAsync(new(2026, 12, 8), "Rejeté");
        Assert.Equal("Adopté", (await ShowAsync()).Status);
        await site.Fixture.BuildAsync();
        Assert.Equal(("Amendement n° CE198", "Rejeté", 1, 0), await ShowAsync());
        Assert.Equal(new[] { 2 }, await VersionsAsync());
        await site.Fixture.BuildAsync();
        Assert.Equal(new[] { 1 }, await VersionsAsync());
        Assert.Equal(("Amendement n° CE198", "Rejeté", 1, 0), await ShowAsync());

        // La source ne nomme plus cette personne : la signature part dès le calcul suivant, et revient avec la version précédente.
        await DeliverAsync(new(2026, 12, 15), "Rejeté", "PA999");
        Assert.Equal(1, await AuthoredAsync());
        await site.Fixture.BuildAsync();
        Assert.Equal(0, await AuthoredAsync());
        await new Builder(site.Fixture.Database.Source, site.Fixture.Files, site.Fixture.Clock).RestoreAsync(default);
        Assert.Equal(1, await AuthoredAsync());
        // La source la nomme de nouveau.
        await DeliverAsync(new(2026, 12, 22), "Tombé");
        await site.Fixture.BuildAsync();
        Assert.Equal(1, await AuthoredAsync());

        // Deux corrections lues avant le même calcul : seule la dernière paraît.
        await DeliverAsync(new(2026, 12, 23), "Non soutenu");
        await DeliverAsync(new(2026, 12, 24), "Retiré");
        await site.Fixture.BuildAsync();
        Assert.Equal(("Amendement n° CE198", "Retiré", 1, 0), await ShowAsync());

        async Task<int> AuthoredAsync() => (await site.GetAsync($"personnes/{id}/amendements")).GetProperty("data").GetProperty("authored").GetInt32();
        Task<int[]> VersionsAsync() => site.Fixture.ReadAsync<int>("SELECT count(*)::int FROM core.activity WHERE title = 'Amendement n° CE198'");
        async Task<(string, string Status, int, int)> ShowAsync()
        {
            var shown = (await site.GetAsync($"personnes/{id}/amendements")).GetProperty("data");
            var item = Assert.Single(shown.GetProperty("items").EnumerateArray());
            Assert.NotEqual("", item.GetProperty("bill").GetString());
            var piece = (await site.GetAsync($"preuves/{item.GetProperty("id").GetString()}")).GetProperty("data");
            Assert.Equal((url, 64, "Amendement n° CE198"), (piece.GetProperty("file").GetString(), piece.GetProperty("sha256").GetString()!.Length, piece.GetProperty("activity").GetProperty("title").GetString()));
            Assert.NotEqual("", piece.GetProperty("proof").GetProperty("locator").GetString());
            return (item.GetProperty("title").GetString()!, item.GetProperty("status").GetString()!, shown.GetProperty("authored").GetInt32(), shown.GetProperty("cosigned").GetInt32());
        }
        async Task DeliverAsync(DateOnly date, string status, string author = "PA2940")
        {
            site.Fixture.Web.Files[url] = ((MemoryStream)Extrait.ZipFolder("amendements", text => text.Replace("\"sort\": \"Adopt\\u00e9\"", $"\"sort\": \"{status}\"", StringComparison.Ordinal).Replace("PA2940", author, StringComparison.Ordinal))).ToArray();
            var source = new Copy(new AmendementsAssemblee(), new("17", url, date));
            Assert.Null(Assert.Single(await site.Fixture.FetchAsync(true, source)).Error);
            Assert.Null(Assert.Single(await site.Fixture.ReadAsync(source)).Error);
        }
    }

    // Le même marché est dans les fichiers de deux années, avec une modification de plus dans le second.
    [Fact]
    public async Task AContractInTwoEditionsCountsOnceInItsLatestVersion()
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""UPDATE core.org_mention SET identifiers = '[{"authority": "siren", "value": "210600300"}]' WHERE label = 'Service A'""");
        foreach (var year in new[] { "2026", "2024" })
        {
            var url = $"https://exemple.test/decp-{year}.json";
            site.Fixture.Web.Files[url] = Extrait.Bytes($"marches-{year}.json");
            var source = new Copy(new Marches(), new(year, url, new(2026, 12, 14)));
            Assert.Null(Assert.Single(await site.Fixture.FetchAsync(true, source)).Error);
            Assert.Null(Assert.Single(await site.Fixture.ReadAsync(source)).Error);
        }
        await site.Fixture.BuildAsync();
        var id = (await site.GetAsync("recherche?type=organisme&q=service a")).GetProperty("data")[0].GetProperty("id").GetString();
        var shown = (await site.GetAsync($"organismes/{id}/marches")).GetProperty("data");
        Assert.Equal((2, 0), (shown.GetProperty("awarded").GetInt32(), shown.GetProperty("won").GetInt32()));
        Assert.Equal([2, 2], shown.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("changes").GetArrayLength()));
        Assert.Equal("SIRET 32851809700030", shown.GetProperty("items")[0].GetProperty("holders")[0].GetProperty("number").GetString());
        // Chaque marché ouvre son propre fichier, et non le dernier de la source.
        foreach (var item in shown.GetProperty("items").EnumerateArray())
        {
            var piece = (await site.GetAsync($"preuves/{item.GetProperty("id").GetString()}")).GetProperty("data");
            var expected = Assert.Single(await site.Fixture.ReadAsync<string>($"SELECT d.url || ' ' || d.sha256 || ' ' || a.locator || ' ' || a.excerpt FROM core.activity a JOIN core.document d ON d.id = a.document_id WHERE a.id = '{item.GetProperty("id").GetString()}'"));
            Assert.Equal(expected, $"{piece.GetProperty("file").GetString()} {piece.GetProperty("sha256").GetString()} {piece.GetProperty("proof").GetProperty("locator").GetString()} {piece.GetProperty("proof").GetProperty("excerpt").GetString()}");
            Assert.Equal(item.GetProperty("subject").GetString(), piece.GetProperty("activity").GetProperty("title").GetString());
        }
        Assert.Equal(2, (await site.Fixture.ReadAsync<int>("SELECT count(DISTINCT document_id)::int FROM core.activity WHERE source = 'marches'"))[0]);
        // Chaque marché compte dans une année. Une date impossible, comme l'an 204, a sa propre ligne, en dernier.
        var amounts = shown.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("amount").GetDecimal()).Order().ToArray();
        Assert.Equal(2, shown.GetProperty("years").EnumerateArray().Sum(y => y.GetProperty("count").GetInt32()));
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
        {
            await db.ExecuteAsync("UPDATE core.activity SET starts_on = '2024-03-01' WHERE source = 'marches'");
            Assert.Equal([(2024, 2, amounts[0])], await YearsAsync());
            await db.ExecuteAsync("UPDATE core.activity SET starts_on = '0204-03-01' WHERE source = 'marches' AND amount = @amount", new { amount = amounts[1] });
            Assert.Equal([(2024, 1, amounts[0]), (null, 1, amounts[1])], await YearsAsync());
        }
        // Un numéro seul n'ajoute aucun nom à la fiche.
        Assert.Equal(["Service A"], (await site.GetAsync($"organismes/{id}")).GetProperty("data").GetProperty("names").EnumerateArray().Select(n => n.GetString()));

        async Task<(int?, int, decimal)[]> YearsAsync() => [.. (await site.GetAsync($"organismes/{id}/marches")).GetProperty("data").GetProperty("years").EnumerateArray().Select(y =>
            (y.GetProperty("year").ValueKind == JsonValueKind.Null ? (int?)null : y.GetProperty("year").GetInt32(), y.GetProperty("count").GetInt32(), y.GetProperty("median").GetDecimal()))];
    }

    [Theory]
    // Alix : de mars 2019 à mars 2021. Les dates de Jean, puis la période où les deux sont sûrement en fonction.
    [InlineData("2020-01-01", "year", "2022-01-01", "year", "2020-12-31", "2021-03-01")]
    [InlineData("2018-01-01", "day", null, null, "2019-03-31", "2021-03-01")]
    [InlineData("2021-03-01", "month", "2022-01-01", "day", null, null)]
    [InlineData("2021-03-01", "day", "2022-01-01", "day", null, null)]
    [InlineData("2015-01-01", "day", "2019-03-01", "month", null, null)]
    [InlineData("2020-01-01", "year", "2020-01-01", "year", null, null)]
    public async Task ColleaguesAreShownOnlyWhenTheDatesProveIt(string start, string startPrecision, string? end, string? endPrecision, string? from, string? to)
    {
        await using var site = await Site.OpenAsync(Content + "\n3;Paul;Ailleurs;P3;Chef;Service A;2020");
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
        {
            async Task DateAsync(string title, string name, string on, string precision, string? until, string? untilPrecision) => await db.ExecuteAsync("""
                UPDATE live.episode e SET starts_on = @on::date, starts_precision = @precision, ends_on = @until::date, ends_precision = @untilPrecision FROM live.person p WHERE p.id = e.person_id AND p.name = @name AND e.title = @title
                """, new { title, name, on, precision, until, untilPrecision });
            await DateAsync("Directrice", "Alix Fictive", "2019-03-01", "month", "2021-03-01", "month");
            await DateAsync("Chef", "Jean Exemple", start, startPrecision, end, endPrecision);
            // Paul n'a exercé que bien avant.
            await DateAsync("Chef", "Paul Ailleurs", "2001-01-01", "day", "2002-01-01", "day");
        }
        var id = (await site.GetAsync("recherche?type=personne&q=fictive")).GetProperty("data")[0].GetProperty("id").GetString();
        // Un simple libellé peut désigner plusieurs employeurs.
        Assert.Empty(await WorkplacesAsync());
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("UPDATE live.org SET identified = true");

        var places = await WorkplacesAsync();
        Assert.Equal(from is not null, (await site.GetAsync($"personnes/{id}")).GetProperty("data").GetProperty("colleagues").GetBoolean());
        Assert.Equal(from is null ? 0 : 1, places.Length);
        if (from is null)
            return;
        var colleague = Assert.Single(places[0].GetProperty("colleagues").EnumerateArray());
        Assert.Equal(("Jean Exemple", from, to), (colleague.GetProperty("theirs").GetProperty("person").GetProperty("name").GetString(), colleague.GetProperty("from").GetString(), colleague.GetProperty("to").GetString()));
        Assert.All(places[0].GetProperty("mine").EnumerateArray().Append(colleague.GetProperty("theirs")), e => Assert.NotEmpty(e.GetProperty("proofs").EnumerateArray()));

        async Task<JsonElement[]> WorkplacesAsync() => [.. (await site.GetAsync($"personnes/{id}/collegues")).GetProperty("data").GetProperty("workplaces").EnumerateArray()];
    }

    // La nomination reste « annoncée » tant qu'aucun décret n'y est réuni (#447).
    [Fact]
    public async Task WithoutADecreeTheAppointmentStaysAnnounced()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020");
        var id = (await site.Fixture.ReadAsync<Guid>("SELECT id FROM live.person")).Single();
        Assert.Empty(await SituationsAsync());
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""UPDATE core.claim SET attributes = attributes || '{"annonce": "oui"}'""");
        Assert.Equal(["annoncée"], await SituationsAsync());

        async Task<string[]> SituationsAsync() => [.. (await site.GetAsync($"personnes/{id}")).GetProperty("data").GetProperty("episodes").EnumerateArray()
            .SelectMany(e => e.GetProperty("situations").EnumerateArray()).Select(s => s.GetString()!)];
    }

    // L'arrêté de mise en disponibilité paraît après sa date d'effet : la personne était déjà partie (#448).
    [Fact]
    public async Task ALeaveFollowedByAPrivateJobIsAPassage()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Position de disponibilité;Service A;2020\n2;Alix;Fictive;P1;Consultante;Société B;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = CASE name WHEN 'Service A' THEN 'public' ELSE 'privé' END, sector_level = 'établi';
            UPDATE live.org_member SET level = 'établi';
            UPDATE live.episode SET level = 'établi', starts_on = '2020-03-01', starts_precision = 'day', kind = 'fonction', first_seen = '2020-09-01', last_seen = '2020-09-01' WHERE title ~* 'disponibilité';
            UPDATE live.episode SET level = 'établi', starts_on = '2020-07-01', starts_precision = 'day', kind = 'activité professionnelle' WHERE title = 'Consultante';
            UPDATE core.claim SET attributes = attributes || '{"situation": "disponibilité"}' WHERE title ~* 'disponibilité'
            """);
        var passage = Assert.Single((await site.PassagesAsync("passages")).GetProperty("data").GetProperty("items").EnumerateArray());
        Assert.Equal(("établi", 4), (passage.GetProperty("level").GetString(), passage.GetProperty("months").GetInt32()));
        Assert.Equal(["disponibilité"], passage.GetProperty("before").GetProperty("situations").EnumerateArray().Select(s => s.GetString()));
        Assert.Empty(passage.GetProperty("after").GetProperty("situations").EnumerateArray());
    }

    // Des homonymes répondent aussi bien l'un que l'autre à la recherche : celui dont on connaît la carrière passe devant (#825).
    [Theory]
    [InlineData("P1")]
    [InlineData("P2")]
    [InlineData("P3")]
    public async Task TheBestDocumentedNamesakeComesFirst(string known)
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Alix;Fictive;P2;Consultante;Société B;2020\n3;Alix;Fictive;P3;Médecin;Service C;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        var kept = await db.ExecuteScalarAsync<Guid>("""
            SELECT m.person_id FROM live.person_member m JOIN core.person_mention p ON p.id = m.mention_id WHERE p.identifiers::text LIKE '%"' || @known || '"%'
            """, new { known });
        await db.ExecuteAsync("UPDATE live.episode SET person_id = @kept", new { kept });
        Assert.Equal([$"{kept}"], (await site.GetAsync("recherche?q=alix%20fictive&limite=1")).GetProperty("data").EnumerateArray().Select(f => f.GetProperty("id").GetString()));
    }

    // La société était un établissement public jusqu'en mars 2010 : y entrer avant n'est pas partir dans le privé (#788).
    [Theory]
    [InlineData("2005-01-01", 0)]
    [InlineData("2012-01-01", 1)]
    public async Task TheSectorIsTheOneOfThatDay(string hired, int passages)
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Alix;Fictive;P1;Consultante;Société B;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = CASE name WHEN 'Service A' THEN 'public' ELSE 'privé' END, sector_level = 'établi';
            UPDATE live.org_member SET level = 'établi';
            UPDATE live.episode SET kind = 'activité professionnelle', starts_on = '2000-01-01', ends_on = '2004-01-01', first_seen = '2000-01-01', last_seen = '2000-01-01' WHERE title = 'Directrice';
            UPDATE live.episode SET kind = 'activité professionnelle', starts_on = @hired::date, ends_on = NULL, first_seen = '2024-01-01', last_seen = '2024-01-01' WHERE title = 'Consultante';
            INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, label, ends_on, claim_id, source, record_key, document_id, locator, excerpt)
                SELECT id, 'secteur passé', 'organisme', id, 'organisme', id, 'public', '2010-02-25', id, 'sirene-historique', 'secteur', (SELECT id FROM core.document LIMIT 1), '', '' FROM live.org WHERE name = 'Société B'
            """, new { hired });
        Assert.Equal(passages, (await site.PassagesAsync("passages")).GetProperty("data").GetProperty("total").GetInt64());

        // Sa pièce dit un changement de secteur, jamais un changement de nom.
        var proof = (await site.GetAsync($"preuves/{await db.ExecuteScalarAsync<Guid>("SELECT claim_id FROM live.edge WHERE kind = 'secteur passé'")}")).GetProperty("data");
        Assert.False(proof.TryGetProperty("renaming", out var renaming) && renaming.ValueKind != JsonValueKind.Null);
        var former = proof.GetProperty("formerSector");
        Assert.Equal(("Société B", "public", "2010-02-25"), (former.GetProperty("organization").GetProperty("name").GetString(), former.GetProperty("sector").GetString(), former.GetProperty("until").GetString()));
    }

    [Theory]
    // La fonction publique, l'emploi privé, puis ce que la liste en dit : le délai et le niveau.
    [InlineData("2015-01-01", "2020-01-01", "2020-07-01", 6, "établi")]
    // Sans fin écrite, les deux ont pu se chevaucher.
    [InlineData("2015-01-01", null, "2020-07-01", 66, "probable")]
    // Un cumul, puis un ordre inverse.
    [InlineData("2015-01-01", "2021-01-01", "2020-07-01", null, null)]
    [InlineData("2022-01-01", "2023-01-01", "2020-07-01", null, null)]
    // L'emploi privé n'est pas daté.
    [InlineData("2015-01-01", "2020-01-01", null, null, null)]
    public async Task APassageNeedsDatesThatGiveTheOrder(string start, string? end, string? hired, int? months, string? level)
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Alix;Fictive;P1;Consultante;Société B;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = CASE name WHEN 'Service A' THEN 'public' ELSE 'privé' END, sector_level = 'établi';
            UPDATE live.org_member SET level = 'établi';
            UPDATE live.episode SET kind = 'activité professionnelle', level = 'établi', starts_on = @start::date, ends_on = @end::date, first_seen = @start::date, last_seen = @start::date WHERE title = 'Directrice';
            UPDATE live.episode SET kind = 'activité professionnelle', level = 'établi', starts_on = @hired::date, ends_on = NULL, first_seen = '2024-01-01', last_seen = '2024-01-01' WHERE title = 'Consultante';
            """, new { start, end, hired });

        var found = await ListAsync("passages");
        Assert.Equal(level is null ? 0 : 1, found.GetProperty("total").GetInt64());
        Assert.Equal(0, (await ListAsync("passages?sens=cabinet-lobbying")).GetProperty("total").GetInt64());
        if (level is not null)
        {
            var passage = Assert.Single(found.GetProperty("items").EnumerateArray());
            Assert.Equal((months, level), (passage.GetProperty("months").GetInt32(), passage.GetProperty("level").GetString()));
            Assert.Equal(level == "établi" ? [] : ["fin non écrite"], Doubts(passage));
            Assert.Equal(("Directrice", "Consultante"), (passage.GetProperty("before").GetProperty("title").GetString(), passage.GetProperty("after").GetProperty("title").GetString()));
            Assert.All(new[] { "before", "after" }, side => Assert.NotEmpty(passage.GetProperty(side).GetProperty("proofs").EnumerateArray()));
            Assert.Equal(0, (await ListAsync($"passages?niveau={(level == "établi" ? "probable" : "établi")}")).GetProperty("total").GetInt64());
            Assert.Equal(1, (await ListAsync("passages?q=societe&type=administration&de=2020&a=2020")).GetProperty("total").GetInt64());
            foreach (var other in new[] { "sens=prive-public", "q=ailleurs", "type=mandat", "de=2021" })
                Assert.Equal(0, (await ListAsync($"passages?{other}")).GetProperty("total").GetInt64());
        }

        // Finie « en juillet 2020 », l'autre commencée le 1er juillet : les deux ont pu se chevaucher.
        if (level == "établi")
        {
            await db.ExecuteAsync("UPDATE live.episode SET ends_on = '2020-07-01', ends_precision = 'month' WHERE title = 'Directrice'");
            Assert.Equal(["même période"], Doubts(Assert.Single((await ListAsync("passages")).GetProperty("items").EnumerateArray())));
        }

        // Une retraite, une période sans emploi ou une suppléance n'est pas une fonction exercée (#395).
        foreach (var (kind, title) in new[] { ("activité professionnelle", "RETRAITE"), ("activité professionnelle", "Demandeuse d'emploi"), ("activité professionnelle", "Contrat de sécurisation professionnelle"), ("suppléance", "Consultante") })
        {
            await db.ExecuteAsync("UPDATE live.episode SET kind = @kind, title = @title WHERE title = 'Consultante'", new { kind, title });
            Assert.Equal(0, (await ListAsync("passages")).GetProperty("total").GetInt64());
            await db.ExecuteAsync("UPDATE live.episode SET kind = 'activité professionnelle', title = 'Consultante' WHERE title = @title", new { title });
        }

        // L'État nomme son représentant auprès d'une société, ou un membre de son conseil : ni l'un ni l'autre n'est parti dans le privé (#787).
        foreach (var title in new[] { "commissaire du Gouvernement", "Représentante de l’État au conseil d’administration", "contrôle économique et financier de l'Etat", "membre suppléant du conseil d'administration", "représentant du ministre au conseil de surveillance", "censeur", "administratrice titulaire" })
        {
            await db.ExecuteAsync("UPDATE live.episode SET kind = 'fonction', title = @title WHERE title = 'Consultante'", new { title });
            Assert.Equal(0, (await ListAsync("passages")).GetProperty("total").GetInt64());
            await db.ExecuteAsync("UPDATE live.episode SET kind = 'activité professionnelle', title = 'Consultante' WHERE title = @title", new { title });
        }

        // Diriger la société, ou y être détaché dans un corps de l'État, reste un emploi.
        foreach (var title in new[] { "président du conseil d'administration", "administratrice des postes et télécommunications" })
        {
            await db.ExecuteAsync("UPDATE live.episode SET title = @title WHERE title = 'Consultante'", new { title });
            Assert.Equal(level is null ? 0 : 1, (await ListAsync("passages")).GetProperty("total").GetInt64());
            await db.ExecuteAsync("UPDATE live.episode SET title = 'Consultante' WHERE title = @title", new { title });
        }

        // Le répertoire ne date pas les personnes : l'ordre reste inconnu.
        await db.ExecuteAsync("UPDATE live.episode SET title = 'Directrice de cabinet' WHERE title = 'Directrice'; UPDATE live.episode SET kind = 'représentation d''intérêts', starts_on = NULL WHERE title = 'Consultante'");
        var both = Assert.Single((await ListAsync("passages?sens=cabinet-lobbying")).GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, both.GetProperty("months").ValueKind);
        Assert.Equal(0, (await ListAsync("passages")).GetProperty("total").GetInt64());

        // Le collaborateur d'un député n'est connu que par la liste du jour : aucune date, donc aucun ordre (#453).
        await db.ExecuteAsync("UPDATE live.episode SET title = 'Collaboratrice', kind = 'collaboration parlementaire', starts_on = NULL, ends_on = NULL WHERE title = 'Directrice de cabinet'");
        Assert.Equal(1, (await ListAsync("passages?sens=cabinet-lobbying&type=parlement")).GetProperty("total").GetInt64());
        Assert.Equal(0, (await ListAsync("passages?sens=cabinet-lobbying&type=cabinet")).GetProperty("total").GetInt64());

        // Chaque doute est dit.
        await db.ExecuteAsync("UPDATE live.org_member SET level = 'probable'; UPDATE live.org SET sector_level = 'probable'; UPDATE live.episode SET level = 'probable'");
        both = Assert.Single((await ListAsync("passages?sens=cabinet-lobbying")).GetProperty("items").EnumerateArray());
        Assert.Equal(["personne", "secteur", "organisme"], Doubts(both));
        // Une pièce qui ne nomme aucun organisme ne lève pas le doute.
        await db.ExecuteAsync("UPDATE core.claim SET org_id = NULL");
        both = Assert.Single((await ListAsync("passages?sens=cabinet-lobbying")).GetProperty("items").EnumerateArray());
        Assert.Equal(["personne", "secteur", "organisme"], Doubts(both));

        static string[] Doubts(JsonElement passage) => [.. passage.GetProperty("doubts").EnumerateArray().Select(d => d.GetString()!)];
        async Task<JsonElement> ListAsync(string path) => (await site.PassagesAsync(path)).GetProperty("data");
    }

    // Une base d'une version antérieure n'a pas cette table : elle est remplie au démarrage. Une pièce retirée emporte le passage qu'elle attestait.
    [Fact]
    public async Task PassagesAreFilledOnUpgradeAndLeaveWithTheirProof()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Alix;Fictive;P1;Consultante;Société B;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = CASE name WHEN 'Service A' THEN 'public' ELSE 'privé' END, sector_level = 'établi';
            UPDATE live.episode SET kind = 'activité professionnelle', starts_on = '2015-01-01', ends_on = '2016-01-01', first_seen = '2015-01-01', last_seen = '2016-01-01' WHERE title = 'Directrice';
            UPDATE live.episode SET kind = 'activité professionnelle', starts_on = '2020-01-01', ends_on = NULL WHERE title = 'Consultante';
            DROP TABLE live.passage;
            """);
        await Demotrack.Core.Database.PrepareAsync(site.Fixture.Database.Source, default);
        Assert.Equal(1, (await site.GetAsync("passages")).GetProperty("data").GetProperty("total").GetInt64());
        // Le secteur de la société ne tient qu'à une pièce. Sans elle, ses fonctions restent, et rien ne dit plus qu'elle est privée.
        await db.ExecuteAsync("""
            INSERT INTO core.org_mention SELECT (jsonb_populate_record(m, '{"id": "00000000-0000-0000-0000-000000000009", "source": "secteurs", "record_key": "s1"}')).* FROM core.org_mention m WHERE label = 'Société B' LIMIT 1;
            UPDATE live.org SET sector_proof = '00000000-0000-0000-0000-000000000009' WHERE name = 'Société B';
            """);
        await Withdrawals.WithdrawAsync(site.Fixture.Database.Source, "secteurs", "s1", "Demande reçue.", site.Fixture.Clock.Now, default);
        Assert.Equal(2, await db.ExecuteScalarAsync<long>("SELECT count(*) FROM live.episode"));
        Assert.Equal(0, (await site.GetAsync("passages")).GetProperty("data").GetProperty("total").GetInt64());
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("SELECT count(*) FROM live.passage"));
    }

    // Alix quitte un mandat, puis un cabinet, avant sa société : un seul passage, compté dans chacun de ses deux types de fonction.
    [Theory]
    [InlineData("public-prive", "administration cabinet mandat", 4)]
    // Dans l'autre sens, seule sa première fonction publique est un passage.
    [InlineData("prive-public", "administration mandat", 3)]
    public async Task EachFlowIsTheFilteredList(string way, string offices, int links)
    {
        await using var site = await Site.OpenAsync("""
            1;Alix;Fictive;P1;Sénatrice;Service A;2020
            2;Alix;Fictive;P1;Conseillère au cabinet;Service A;2020
            3;Alix;Fictive;P1;Avocate;Société B;2020
            4;Paul;Fictif;P2;Directeur;Service A;2020
            5;Paul;Fictif;P2;Consultant;Société B;2020
            6;Zoé;Fictive;P3;Directrice;Service A;2020
            7;Zoé;Fictive;P3;Gérante;Société C;2020
            """);
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = CASE name WHEN 'Service A' THEN 'public' ELSE 'privé' END, sector_level = 'établi';
            UPDATE live.org_member SET level = 'établi';
            UPDATE live.episode e SET kind = 'activité professionnelle', level = 'établi', starts_on = d.s, ends_on = d.s + 300, first_seen = d.s, last_seen = d.s + 300
            FROM (SELECT x.id, CASE WHEN (o.sector = 'public') = @first THEN DATE '2010-01-01' ELSE DATE '2015-01-01' END + CASE WHEN x.title LIKE 'Cons%cabinet' THEN 400 ELSE 0 END AS s FROM live.episode x JOIN live.org o ON o.id = x.org_id) d WHERE d.id = e.id;
            UPDATE live.episode SET kind = 'mandat' WHERE title = 'Sénatrice';
            """, new { first = way == "public-prive" });

        var all = await ListAsync("");
        var flows = all.GetProperty("flows");
        Assert.Equal(3, all.GetProperty("total").GetInt64());
        Assert.Equal(offices.Split(' '), flows.GetProperty("offices").EnumerateArray().Select(o => o.GetProperty("key").GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal(["Société B", "Société C"], flows.GetProperty("organizations").EnumerateArray().Select(o => o.GetProperty("name").GetString()!));
        Assert.Equal(links, flows.GetProperty("links").GetArrayLength());
        foreach (var office in flows.GetProperty("offices").EnumerateArray())
            await SameAsync(office, $"&type={office.GetProperty("key")}");
        foreach (var organization in flows.GetProperty("organizations").EnumerateArray())
            await SameAsync(organization, $"&organisme={organization.GetProperty("key")}");
        foreach (var link in flows.GetProperty("links").EnumerateArray())
            await SameAsync(link, $"&type={link.GetProperty("office")}&organisme={link.GetProperty("organization")}");
        Assert.Empty((await ListAsync("&niveau=probable")).GetProperty("flows").GetProperty("links").EnumerateArray());

        async Task SameAsync(JsonElement flow, string filter) => Assert.Equal(flow.GetProperty("total").GetInt64(), (await ListAsync(filter)).GetProperty("total").GetInt64());
        async Task<JsonElement> ListAsync(string filter) => (await site.PassagesAsync($"passages?sens={way}{filter}")).GetProperty("data");
    }

    // Une sénatrice réélue, puis avocate : un mandat est fini, le suivant court encore. C'est un cumul (#395).
    [Fact]
    public async Task ARenewedMandateIsNoPassage()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Sénatrice;Service A;2020\n2;Alix;Fictive;P1;Présidente;Service A;2020\n3;Alix;Fictive;P1;Avocate;Société B;2020");
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = CASE name WHEN 'Service A' THEN 'public' ELSE 'privé' END, sector_level = 'établi';
            UPDATE live.episode SET kind = 'mandat', starts_on = '2007-02-26', ends_on = '2011-09-30', first_seen = '2007-02-26', last_seen = '2011-09-30' WHERE title = 'Sénatrice';
            UPDATE live.episode SET kind = 'mandat', starts_on = '2011-10-01', ends_on = '2017-10-01', first_seen = '2011-10-01', last_seen = '2017-10-01' WHERE title = 'Présidente';
            UPDATE live.episode SET kind = 'activité professionnelle', starts_on = '2017-03-01', ends_on = NULL, first_seen = '2017-03-01', last_seen = '2017-03-01' WHERE title = 'Avocate';
            """);
        Assert.Equal(0, (await site.PassagesAsync("passages")).GetProperty("data").GetProperty("total").GetInt64());
        await db.ExecuteAsync("UPDATE live.episode SET ends_on = '2016-10-01', last_seen = '2016-10-01' WHERE title = 'Présidente'");
        Assert.Equal(1, (await site.PassagesAsync("passages")).GetProperty("data").GetProperty("total").GetInt64());
    }

    // Le vrai lecteur, sur un fichier d'essai.
    [Fact]
    public async Task ADepositLeavesTheCardWhenItsCancellationArrivesLater()
    {
        await using var site = await Site.OpenAsync("1;Alix;Fictive;P1;Directrice;Service A;2020");
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""UPDATE core.org_mention SET identifiers = '[{"authority": "siren", "value": "410770457"}]'""");
        // Les avis réels, d'abord sans celui de 2025 qui annule le dépôt de l'exercice 2022.
        var complete = JsonNode.Parse(Extrait.Bytes("comptes-societes.json"))!;
        var before = complete.DeepClone();
        var notices = before["results"]!.AsArray();
        notices.Remove(notices.Single(n => n!["typeavis"]!.GetValue<string>() == "annulation"));

        Assert.Contains("2022-12-31", await ClosedAsync(before, new(2024, 9, 1)));
        var closed = await ClosedAsync(complete, new(2025, 5, 1));
        Assert.DoesNotContain("2022-12-31", closed);
        Assert.Equal(17, closed.Length);

        async Task<string?[]> ClosedAsync(JsonNode answer, DateOnly date)
        {
            var url = $"https://exemple.test/comptes/{date:yyyy-MM-dd}";
            site.Fixture.Web.Pages[url] = answer.ToJsonString();
            var source = new Copy(new ComptesSocietes(), new("410770457", url, date));
            Assert.Null(Assert.Single(await site.Fixture.FetchAsync(true, source)).Error);
            Assert.Null(Assert.Single(await site.Fixture.ReadAsync(source)).Error);
            await site.Fixture.BuildAsync();
            var id = (await site.GetAsync("recherche?type=organisme&q=service")).GetProperty("data")[0].GetProperty("id").GetString();
            var accounts = (await site.GetAsync($"organismes/{id}/comptes")).GetProperty("data");
            // Le fichier lu et son empreinte accompagnent la liste.
            Assert.Equal((url, 64), (Assert.Single(accounts.GetProperty("files").EnumerateArray()).GetProperty("file").GetString(), accounts.GetProperty("files")[0].GetProperty("sha256").GetString()!.Length));
            return [.. accounts.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("closed").GetProperty("on").GetString())];
        }
    }

    [Fact]
    public async Task AnOldAddressLeadsToTheCurrentCard()
    {
        await using var site = await Site.OpenAsync(Content);
        var old = Guid.NewGuid();
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("INSERT INTO live.person_redirect SELECT @old, id FROM live.person WHERE name = 'Alix Fictive'", new { old });
        Assert.Equal("Alix Fictive", (await site.GetAsync($"personnes/{old}")).GetProperty("data").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await site.Client.GetAsync($"personnes/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task AWithdrawnRecordLeavesTheApiAndTheBrowserCacheAtOnce()
    {
        await using var site = await Site.OpenAsync(Content);
        var id = (await site.GetAsync("recherche?q=fictive")).GetProperty("data")[0].GetProperty("id").GetString();
        var card = await site.GetAsync($"personnes/{id}");
        var proof = card.GetProperty("data").GetProperty("episodes")[0].GetProperty("proofs")[0].GetProperty("id").GetString();
        var tag = (await site.Client.GetAsync($"personnes/{id}")).Headers.ETag!;
        Assert.Equal(HttpStatusCode.NotModified, await site.StatusAsync($"personnes/{id}", tag.Tag));

        await Withdrawals.WithdrawAsync(site.Fixture.Database.Source, "essai", "1", "Demande reçue.", site.Fixture.Clock.Now, default);
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync($"personnes/{id}", tag.Tag));
        Assert.Contains("retirée", await (await site.Client.GetAsync($"preuves/{proof}")).Content.ReadAsStringAsync());
        Assert.Empty((await site.GetAsync("recherche?q=fictive")).GetProperty("data").EnumerateArray());
    }

    [Fact]
    public async Task AProbableProofSaysWhyAndAHomonymComesWithItsLatestJob()
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                UPDATE live.person_member SET level = 'probable', reasons = ARRAY['même ministère +1,5'] WHERE record_key = '1';
                UPDATE live.episode_evidence SET level = 'probable' WHERE record_key = '1';
                INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, score)
                    SELECT gen_random_uuid(), 'homonyme possible', 'personne', a.id, 'personne', b.id, 1 FROM live.person a, live.person b WHERE a.name = 'Alix Fictive' AND b.name = 'Jean Exemple'
                """);
        var id = (await site.GetAsync("recherche?q=fictive")).GetProperty("data")[0].GetProperty("id").GetString();
        var card = (await site.GetAsync($"personnes/{id}")).GetProperty("data");
        Assert.Equal("même ministère +1,5", card.GetProperty("episodes")[0].GetProperty("proofs")[0].GetProperty("reasons")[0].GetString());
        Assert.Equal("Chef", card.GetProperty("homonyms")[0].GetProperty("latest").GetProperty("title").GetString());
    }

    // Un organisme compte s'il est associatif, et cité comme employeur. Un SIREN lui donne un numéro.
    [Fact]
    public async Task TheShareOfNumberedAssociationsIsMeasured()
    {
        await using var site = await Site.OpenAsync(Content);
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        Assert.Equal((0, 0), await Associations.CountAsync(db, "live", default));
        await db.ExecuteAsync("""
            UPDATE live.org SET sector = 'associatif', siren = NULL;
            UPDATE live.episode SET kind = 'fonction';
            UPDATE live.episode SET kind = 'direction' WHERE org_id = (SELECT org_id FROM live.episode WHERE org_id IS NOT NULL ORDER BY 1 LIMIT 1)
            """);
        Assert.Equal((1, 0), await Associations.CountAsync(db, "live", default));
        await db.ExecuteAsync("UPDATE live.org SET siren = '123456782' WHERE id = (SELECT org_id FROM live.episode WHERE kind = 'direction' LIMIT 1)");
        Assert.Equal((1, 1), await Associations.CountAsync(db, "live", default));
    }

    // L'acte ne nomme pas le ministre : sa signature le fait, et elle ne donne qu'un nom.
    [Theory]
    [InlineData("probable")]
    [InlineData("établi")]
    public async Task AMinisterKnownByASignatureSaysSoEverywhere(string level)
    {
        await using var site = await Site.OpenAsync(Content);
        await using (var db = await site.Fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                WITH minister AS (SELECT m.mention_id, p.id FROM live.person p JOIN live.person_member m ON m.person_id = p.id WHERE p.name = 'Jean Exemple' ORDER BY 1 LIMIT 1),
                    act AS (SELECT v.claim_id, v.episode_id, e.person_id FROM live.episode_evidence v JOIN live.episode e ON e.id = v.episode_id JOIN live.person p ON p.id = e.person_id WHERE p.name = 'Alix Fictive' ORDER BY 1 LIMIT 1),
                    signed AS (UPDATE core.person_mention SET locator = 'JORFTEXT1, signataires', excerpt = 'Arrêté de cabinet. Fait le 1er décembre 2026. Jean Exemple' WHERE id = (SELECT mention_id FROM minister)),
                    known AS (UPDATE live.person_member SET level = @level, reasons = ARRAY['même nom'] WHERE mention_id = (SELECT mention_id FROM minister)),
                    cited AS (UPDATE core.claim SET other_person_id = (SELECT mention_id FROM minister) WHERE id = (SELECT claim_id FROM act))
                INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, episode_id, years)
                    SELECT gen_random_uuid(), 'travaille pour', 'personne', act.person_id, 'personne', minister.id, act.episode_id, ARRAY[2026] FROM act, minister
                """, new { level });
        var (from, to) = (await FindAsync("Alix Fictive"), await FindAsync("Jean Exemple"));
        string[] expected = level == "probable" ? ["même nom"] : [];

        var job = (await ReadAsync($"personnes/{from}")).GetProperty("episodes").EnumerateArray().Single(e => e.GetProperty("employer").ValueKind != JsonValueKind.Null);
        var piece = await ReadAsync($"preuves/{job.GetProperty("proofs")[0].GetProperty("id").GetString()}");
        var step = (await ReadAsync($"chemin?de={from}&a={to}")).GetProperty("steps")[0].GetProperty("episodes")[0];
        Assert.All(new[] { job, piece.GetProperty("episode"), step }, shown => Assert.Equal(expected, Texts(shown.GetProperty("employerReasons"))));
        Assert.EndsWith("Jean Exemple", piece.GetProperty("proof").GetProperty("signature").GetString());
        foreach (var card in new[] { from, to })
        {
            var link = (await ReadAsync($"liens/{card}")).GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "travaille pour").GetProperty("items")[0].GetProperty("link");
            Assert.Equal((level, expected.Length), (link.GetProperty("level").GetString(), link.GetProperty("doubts").GetArrayLength()));
        }

        async Task<string?> FindAsync(string name) => (await ReadAsync($"recherche?q={Uri.EscapeDataString(name)}")).EnumerateArray().First(f => f.GetProperty("name").GetString() == name).GetProperty("id").GetString();
        async Task<JsonElement> ReadAsync(string path) => (await site.GetAsync(path)).GetProperty("data");
        static string[] Texts(JsonElement list) => list.ValueKind == JsonValueKind.Null ? [] : [.. list.EnumerateArray().Select(t => t.GetString()!)];
    }

    [Theory]
    [InlineData("2020-01-01", null, "2026-12-01", "en cours")]
    [InlineData("2020-01-01", null, "2026-06-01", "fin inconnue")]
    [InlineData("2020-01-01", "2024-01-01", "2026-12-01", "terminée")]
    [InlineData("2020-01-01", "2027-01-01", "2026-06-01", "en cours")]
    [InlineData("2020-01-01", "2026-12-01", "2026-06-01", "en cours", "month")]
    [InlineData("2020-01-01", "2026-11-01", "2026-06-01", "terminée", "month")]
    [InlineData("2020-01-01", "2026-01-01", "2026-06-01", "en cours", "year")]
    [InlineData("2027-01-01", null, "2026-12-01", "à venir")]
    public async Task TheStateSaysWhatThePiecesAllow(string starts, string? ends, string seen, string state, string precision = "day")
    {
        await using var site = await Site.OpenAsync(Content);
        await using var db = await site.Fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE live.episode SET starts_on = @starts::date, starts_precision = 'day', ends_on = @ends::date, ends_precision = @precision, last_seen = @seen::date
            """, new { starts, ends, seen, precision });
        Assert.All((await PersonReads.ReadAsync(db, await db.ExecuteScalarAsync<Guid>("SELECT id FROM live.person LIMIT 1"), default))!.Episodes, e => Assert.Equal(state, e.State));
    }

    private sealed class Site(Fixture fixture, WebApplication server, HttpClient client) : IAsyncDisposable
    {
        internal Fixture Fixture => fixture;
        internal HttpClient Client => client;

        internal static async Task<Site> OpenAsync(string content)
        {
            var fixture = await Fixture.CreateAsync();
            await fixture.DeliverAsync("essai", new(2026, 12, 1), content);
            await fixture.BuildAsync();
            var server = Server.Create(["--urls=http://127.0.0.1:0", $"--Demotrack:Files={fixture.Folder}"], fixture.Database.Source, [], fixture.Clock);
            await server.StartAsync();
            var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new(fixture, server, new() { BaseAddress = new($"{address}/api/") });
        }

        // Le calcul écrit les passages. Un test qui change les fiches en ligne les fait réécrire avant de lire.
        internal async Task<JsonElement> PassagesAsync(string path)
        {
            await using var db = await Fixture.Database.Source.OpenConnectionAsync();
            await db.ExecuteAsync($"DELETE FROM live.passage; {Moves.Write("live")}");
            return await GetAsync(path);
        }

        internal async Task<JsonElement> GetAsync(string path) => JsonDocument.Parse(await client.GetStringAsync(path)).RootElement;

        internal async Task<HttpStatusCode> StatusAsync(string path, string tag)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("If-None-Match", tag);
            return (await client.SendAsync(request)).StatusCode;
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await server.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }
}
