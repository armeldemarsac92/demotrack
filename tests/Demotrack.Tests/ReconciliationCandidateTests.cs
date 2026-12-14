using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ReconciliationCandidateTests
{
    [PostgreSqlFact]
    public Task LeRegistreResoutMilleAttestationsSansPaireEtUnConflitSuspendLeGroupe() =>
        WithDatabase(async (dataSource, db) =>
        {
            OrganizationObservation Unit(string id, SirenEvidence? proof) => new(
                Evidence(id), id, "Atelier", "legal_unit", "private", null, [], ["siren:123456782"], null, proof);

            await Publish(dataSource, "registry", [Unit("anchor", SirenEvidence.Register) with
            {
                DisplayName = "Nouvel atelier", FormerNames = ["Atelier"]
            }]);
            await Publish(dataSource, "statements",
            [
                .. Enumerable.Range(1, 1000).Select(n => Unit($"unit-{n}", SirenEvidence.Attestation)),
                Unit("mention", null) with { RegistryIdentifiers = [] },
                Unit("proposed", null)
            ]);
            Assert.Equal(1000, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM ingestion.observation AS observed
                CROSS JOIN LATERAL knowledge.select_candidates(observed.id, 'organization') AS choice
                JOIN ingestion.observation AS proof ON proof.id = choice.observation_id
                WHERE observed.external_id LIKE 'unit-%' AND choice.outcome = 'official' AND proof.external_id = 'anchor'
                """));
            var aliases = await Select(db, "mention", "organization");
            Assert.Equal(2, aliases.Length);
            Assert.All(aliases, match => Assert.Equal("candidate", match.Outcome));
            Assert.Contains(aliases, match => match.Member == "siren:123456782");

            await Publish(dataSource, "contradiction", [Unit("other", SirenEvidence.Register)]);
            foreach (var id in new[] { "unit-1", "mention" })
                Assert.Equal(new Match("conflict", null), Assert.Single(await Select(db, id, "organization")));

            await new SnapshotStore(dataSource).WithdrawAsync("contradiction", "observation", "other", default);
            Assert.Equal("official", Assert.Single(await Select(db, "unit-1", "organization")).Outcome);
            Assert.Equal(2, (await Select(db, "mention", "organization")).Length);

            await Publish(dataSource, "peers", Enumerable.Range(1, 19).Select(n => Unit($"peer-{n}", null) with
            {
                DisplayName = "ATELIER",
                OrganizationKind = "establishment",
                RegistryIdentifiers = [$"siret:123456782{n:D5}"]
            }).ToArray());
            Assert.Equal(new Match("overflow", null), Assert.Single(await Select(db, "mention", "organization")));
            await new SnapshotStore(dataSource).WithdrawAsync("peers", "observation", "peer-19", default);
            Assert.Equal(20, (await Select(db, "mention", "organization")).Length);
        });

    [PostgreSqlFact]
    public Task LemployeurAttesteOuvreUneCandidatureEntreTitulairesSansDeciderLeurIdentite() =>
        WithDatabase(async (dataSource, db) =>
        {
            OrganizationObservation Employer(string id, SirenEvidence? proof) => new(
                Evidence(id), "o", "Atelier", "legal_unit", "private", null, [], ["siren:123456782"], null, proof);

            foreach (var source in new[] { "first", "second" })
                await Publish(dataSource, source,
                [
                    Employer($"employer-{source}", SirenEvidence.Attestation),
                    new PersonObservation(Evidence($"holder-{source}"), "p", "Camille", "Exemple"),
                    new PositionObservation(Evidence($"role-{source}"), "p", "o", "Direction", "mandate", "ended", Day)
                ]);

            await Publish(dataSource, "third", [Employer("without-proof", null)]);
            Assert.Equal(new Match("waiting", null), Assert.Single(await Select(db, "without-proof", "organization")));
            Assert.Equal(new Match("waiting", null), Assert.Single(await Select(db, "role-first", "person")));

            await Publish(dataSource, "register", [Employer("register", SirenEvidence.Register)]);
            Assert.Equal("candidate", Assert.Single(await Select(db, "role-first", "person")).Outcome);
            await Publish(dataSource, "conflict", [Employer("conflict", SirenEvidence.Register)]);
            Assert.Equal(new Match("conflict", null), Assert.Single(await Select(db, "role-first", "person")));
            await new SnapshotStore(dataSource).WithdrawAsync("register", "document", "register", default);
            Assert.Equal("candidate", Assert.Single(await Select(db, "role-first", "person")).Outcome);
        });

    [PostgreSqlFact]
    public Task LeDepassementPorteSurLUnionEtLeRetraitRouvreVingtEpisodesDuMemeTitulaire() =>
        WithDatabase(async (dataSource, db) =>
        {
            PositionObservation Role(int n) => new(
                Evidence($"role-{n}") with { References = n <= 10 ? ["act"] : [] },
                "p", "o", $"Mission {n}", "mandate", "ended", n == 0 || n >= 10 ? Day : null);

            await Publish(dataSource, "acts",
            [
                new PersonObservation(Evidence("person"), "p", "Camille", "Exemple"),
                new OrganizationObservation(Evidence("office"), "o", "Service", "administrative_service", "public", null, [], []),
                .. Enumerable.Range(0, 22).Select(Role),
                Role(22) with { TemporalStatus = "planned" }
            ]);
            var questions = new[] { "episode", "concept" };
            foreach (var question in questions)
                Assert.Equal(new Match("overflow", null), Assert.Single(await Select(db, "role-0", question)));

            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("acts", "observation", "role-21", default);
            Assert.Equal("role-10", await db.QuerySingleAsync<string>("""
                SELECT proof.external_id FROM knowledge.select_candidates(
                    (SELECT id FROM ingestion.observation WHERE external_id = 'role-0'), 'episode'
                ) WITH ORDINALITY AS choice JOIN ingestion.observation AS proof ON proof.id = choice.observation_id
                WHERE choice.ordinality = 1
                """));
            foreach (var question in questions)
            {
                var bounded = await Select(db, "role-0", question);
                Assert.Equal(20, bounded.Select(hit => hit.Member).Distinct().Count());
                Assert.All(bounded, match => Assert.Equal("candidate", match.Outcome));
            }

            await store.WithdrawAsync("acts", "observation", "person", default);
            Assert.Empty(await Select(db, "role-0", "episode"));
            await new IdentityProjection(dataSource).RebuildAsync("acts", default);
            Assert.Empty(await Select(db, "role-0", "episode"));
        });

    [PostgreSqlFact]
    public Task LinitialeRetrouveLesDeuxNoticesPubliquesSansIndexerLeProjet() =>
        WithDatabase(async (dataSource, db) =>
        {
            OrganizationObservation Employer(string id, SirenEvidence proof, string? record = null) => new(
                Evidence(id) with { SourceRecordId = record }, "o", "Institut", "legal_unit", "public",
                null, [], ["siren:123456782"], null, proof);

            await Publish(dataSource, "register", [Employer("authority", SirenEvidence.Register)]);
            foreach (var (source, given, status) in new[]
            {
                ("hearing", "C.", "unknown"), ("proposal", "Camille", "planned"), ("assignment", "Claire", "unknown")
            })
                await Publish(dataSource, source,
                [
                    Employer($"organization-{source}", SirenEvidence.Attestation, $"holder-{source}"),
                    new PersonObservation(Evidence($"holder-{source}"), "p", given, "Exemple"),
                    new PositionObservation(Evidence($"role-{source}"), "p", "o", "Mission", "documented_position", status)
                ]);

            var matches = await Select(db, "role-hearing", "person");
            Assert.Equal(2, matches.Select(hit => hit.Member).Distinct().Count());
            Assert.All(matches, match => Assert.Equal("candidate", match.Outcome));
            Assert.Empty(await Select(db, "role-proposal", "person"));
            Assert.Single(await Select(db, "role-assignment", "person"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE source = 'proposal'"));

            await db.ExecuteAsync("""
                UPDATE ingestion.person_observation SET normalized_name_parts = NULL
                WHERE observation_id = (SELECT id FROM ingestion.observation WHERE external_id = 'holder-assignment')
                """);
            await new IdentityProjection(dataSource).RebuildAsync("assignment", default);
            Assert.Equal(2, (await Select(db, "role-hearing", "person")).Length);

            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("proposal", "observation", "role-proposal", default);
            Assert.Equal(2, (await Select(db, "role-hearing", "person")).Length);
            await store.WithdrawAsync("proposal", "observation", "organization-proposal", default);
            Assert.Single(await Select(db, "role-hearing", "person"));
            await new IdentityProjection(dataSource).RebuildAsync("proposal", default);
            Assert.Single(await Select(db, "role-hearing", "person"));
        });

    [PostgreSqlFact]
    public Task LeCodeInstitutionnelRapprocheDesTitulairesSansEtablirUnEpisode() =>
        WithDatabase(async (dataSource, db) =>
        {
            foreach (var (source, code) in new[] { ("register", "11"), ("directory", "11"), ("other", "24") })
                await Publish(dataSource, source,
                [
                    new OrganizationObservation(Evidence($"council-{source}"), "o", source, "regional_council",
                        "public", null, [], [$"insee:region:{code}"]),
                    new PersonObservation(Evidence($"holder-{source}"), "p", "Lou", "Exemple"),
                    new PositionObservation(Evidence($"role-{source}"), "p", "o", "Conseil", "elected_mandate", "unknown")
                ]);

            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM jsonb_array_elements(knowledge.document_candidates(
                    '[{"i":1,"holder":"l exemple","organization":"directory"}]', '{}')) AS item
                WHERE item ->> 'target' = 'person' AND item ->> 'outcome' = 'candidate'
                """));
            Assert.Equal("candidate", Assert.Single(await Select(db, "role-directory", "person")).Outcome);
            Assert.Equal(new Match("waiting", null), Assert.Single(await Select(db, "role-other", "person")));
            Assert.Empty(await Select(db, "role-directory", "episode"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_identity"));
        });

    [PostgreSqlFact]
    public Task LeSigleNeTransferePasLeMandatALaFiliale() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string parent = "siren:123456782";
            const string subsidiary = "siren:987654324";
            OrganizationObservation Unit(string key, string name, string siren, SirenEvidence proof) => new(
                Evidence(key), key, name, "legal_unit", "private", null, [], [siren], null, proof);

            await Publish(dataSource, "directory",
            [
                Unit("parent", "Ateliers réunis", parent, SirenEvidence.Register) with { FormerNames = ["Atelier Réuni", "AR"] },
                Unit("subsidiary", "AR Services", subsidiary, SirenEvidence.Register)
            ]);
            await Publish(dataSource, "announcement",
            [
                Unit("mandant", "Atelier Réuni", parent, SirenEvidence.Attestation),
                new PersonObservation(Evidence("director"), "p", "Alex", "Exemple"),
                new PositionObservation(Evidence("office"), "p", "mandant", "Dirigeant", "mandate", "unknown")
            ]);
            const string sentence = "AR Services, filiale du groupe AR";
            await Publish(dataSource, "employer",
            [
                new OrganizationObservation(Evidence("group") with { Locator = sentence },
                    "group", "AR", "legal_unit", "private", null, [], []),
                new OrganizationObservation(Evidence("company") with { Locator = sentence },
                    "company", "AR Services", "legal_unit", "private", null, [], [])
            ]);

            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM jsonb_array_elements(knowledge.document_candidates(
                    '[{"i":1,"label":"AR","organization":"ar","holder":"alex exemple"}]', '{}')) AS item
                WHERE item ->> 'target' = 'person' AND item ->> 'outcome' = 'candidate'
                """));
            var first = Assert.Single(await Select(db, "mandant", "organization"));
            var second = Assert.Single(await Select(db, "subsidiary", "organization"));
            Assert.Equal("official", first.Outcome);
            Assert.Equal("official", second.Outcome);
            Assert.NotEqual(first.Member, second.Member);
            Assert.Equal(new Match("candidate", subsidiary), Assert.Single(await Select(db, "company", "organization")));
            Assert.Equal(new Match("candidate", parent), Assert.Single(await Select(db, "group", "organization")));

            Task<string> Mandant() => db.QuerySingleAsync<string>("""
                SELECT organization.source_entity_id FROM read_model.position AS position
                JOIN read_model.identity AS organization ON organization.entity_id = position.organization_id
                """);
            Assert.Equal("mandant", await Mandant());
            await new SnapshotStore(dataSource).WithdrawAsync("employer", "document", "employer", default);
            Assert.Empty(await Select(db, "company", "organization"));
            Assert.Equal(first, Assert.Single(await Select(db, "mandant", "organization")));
            Assert.Equal(second, Assert.Single(await Select(db, "subsidiary", "organization")));
            Assert.Equal("mandant", await Mandant());
        });

    [PostgreSqlFact]
    public Task LaMentionPriveeGardeLesDeuxHomonymesJusquAuRetraitSansInventerDeDate() =>
        WithDatabase(async (dataSource, db) =>
        {
            foreach (var source in new[] { "first", "second" })
                await Publish(dataSource, source,
                [
                    new OrganizationObservation(Evidence($"group-{source}"), "o", "Atelier", "association",
                        "private", null, [], []),
                    new PersonObservation(Evidence($"holder-{source}"), "p", "Camille", "Exemple"),
                    new PositionObservation(Evidence($"role-{source}"), "p", "o", "Direction", "mandate", "ended", Day)
                ]);

            Task<string[]> Candidates() => db.QuerySingleAsync<string[]>("""
                SELECT array_agg(item ->> 'outcome' ORDER BY item ->> 'target')
                FROM jsonb_array_elements(knowledge.document_candidates(
                    '[{"i":1,"holder":"camille exemple","organization":"atelier"}]', '{}')) AS item
                """);
            Assert.Equal(["waiting", "candidate", "candidate", "candidate", "candidate"], await Candidates());
            await new SnapshotStore(dataSource).WithdrawAsync("first", "document", "first", default);
            Assert.Equal(["waiting", "candidate", "candidate"], await Candidates());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.enrichment_request"));
        });

    private static readonly DateOnly Day = new(2026, 1, 1);
    private static ObservationEvidence Evidence(string id) => new(id, "page 1", "official_record", Day, []);

    private static async Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations)
    {
        var document = new ObservationDocument(source, "1", "Test", "Registre", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, Day, new string('a', 64));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }

    private sealed record Match(string Outcome, string? Member);

    private static async Task<Match[]> Select(NpgsqlConnection db, string id, string target) =>
        (await db.QueryAsync<Match>("""
            SELECT choice.outcome AS "Outcome", choice.representative AS "Member"
            FROM ingestion.observation AS observed
            CROSS JOIN LATERAL knowledge.select_candidates(observed.id, @target) AS choice
            WHERE observed.external_id = @id
            """, new { id, target })).ToArray();
}
