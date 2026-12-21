using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DatedMandateTests
{
    private static readonly DateOnly Start = new(2025, 1, 8);
    private static readonly DateOnly End = new(2025, 3, 5);
    private const string CareerEmployer = "Atelier des Rivages";
    private const string CareerTitle = "Chargée des relations institutionnelles";
    private const string CareerLinks = """
        SELECT anchor.source, linked.source, link.method, link.rule_version
        FROM read_model.career_identity AS link
        LEFT JOIN read_model.identity AS anchor ON anchor.entity_id = link.canonical_id
        LEFT JOIN read_model.identity AS linked ON linked.entity_id = link.alias_id
        ORDER BY linked.source
        """;

    [PostgreSqlFact]
    public Task LaNominationSigneeSansLectureIaDisparaitAuRetraitDeSonArticle() =>
        WithDatabase(async (dataSource, db) =>
        {
            var article = JorfCabinetAppointmentTests.Appointment();
            var input = JsonSerializer.Serialize(new
            {
                Contract = "document-v1",
                Authorization = "qualification",
                Destination = "qualification",
                article.TextId,
                article.ArticleId,
                article.PublishedOn,
                ArchiveSha256 = new string('b', 64),
                Passages = new[] { article.Title, "Article premier", article.Excerpt },
                Groups = Array.Empty<string>(),
                Aliases = new[] { $"document:{article.ArticleId}", $"document:{article.TextId}" }
            });
            await db.ExecuteAsync("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                    sha256, analysis_input)
                VALUES ('jorf', 'capture', '1', 'JORF', @Title, 'https://example.test/acte', 'Test', now(),
                    repeat('a', 64), CAST(@input AS jsonb))
                """, new { article.Title, input });
            var capture = await db.QuerySingleAsync<DocumentApproval>("""
                SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading WHERE source = 'jorf'
                """);
            var appointment = CabinetMandates.Appointment(article, capture, "decision-1");
            const string proofs = """
                SELECT locator FROM read_model.supported_position WHERE source = 'jorf' AND assertion_kind = 'official_decision'
                """;

            var store = new SnapshotStore(dataSource);
            var document = new ObservationDocument("stock", "1", "JORF", "Stock", "https://example.test/stock",
                "Test", DateTimeOffset.UtcNow, End, new string('b', 64));
            ObservationSnapshot Snapshot(Observation[] items, string version = "2") =>
                new("jorf", document with { Version = version }, items, items.Length, 0, new Dictionary<string, int>());
            var first = await store.AcceptAsync(Snapshot(appointment, "1"), default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(first.BatchId!.Value, "jorf", first.Revision), default);
            Assert.Contains(article.SignatureExcerpt, await db.QuerySingleAsync<string>(proofs));
            Assert.Equal(capture.DocumentId, await db.QuerySingleAsync<long>("""
                SELECT link.document_id FROM read_model.supported_position AS p
                JOIN ingestion.observation_document AS link USING (observation_id) WHERE p.source = 'jorf'
                """));

            var changed = article with { SubjectName = "Camille Robert", Excerpt = article.Excerpt.Replace("ROBIN", "ROBERT") };
            var wrongHolder = CabinetMandates.Appointment(changed, capture, "decision-1");
            var stale = CabinetMandates.Appointment(article, capture with { InputSha256 = new string('0', 64) }, "decision-1");
            Assert.Equal("rejected", (await store.AcceptAsync(Snapshot(wrongHolder), default)).Outcome);
            Assert.Equal("rejected", (await store.AcceptAsync(Snapshot(stale), default)).Outcome);
            Assert.Contains(article.Excerpt, await db.QuerySingleAsync<string>(proofs));

            await store.WithdrawAsync("jorf", "document", article.ArticleId, default);
            Assert.Empty(await db.QueryAsync<string>(proofs));

            Assert.Null((await store.AcceptAsync(Snapshot(appointment), default)).BatchId);
            Assert.Empty(await db.QueryAsync<string>(proofs));
        });

    [PostgreSqlFact]
    public Task LaCorrectionDuTitulairePuisLeRetraitDeLaSignatureRetirentLeSoutien() =>
        WithDatabase(async (dataSource, db) =>
        {
            var article = JorfCabinetAppointmentTests.Appointment();
            var act = CabinetMandates.Appointment(article);
            const string cabinet = "Cabinet de Madame Alix Blanc, alors ministre déléguée chargée de la formation";
            var exercise = CabinetMandates.Exercise("conseillère sociale", cabinet);
            await Publish(dataSource, "act", act);
            await Publish(dataSource, "opinion", Record(Assert.IsType<MandateEvidence>(exercise), cabinet, End));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT same_episode AND claimant_id <> subject_id
                  AND c.xmin = (SELECT events.consumer_receipts.xmin FROM events.consumer_receipts JOIN events.event_journal USING (event_id)
                                WHERE source = 'opinion')
                FROM read_model.mandate_identity JOIN knowledge.identity_candidate AS c
                USING (claim_observation_id, decision_observation_id, claimant_id, subject_id)
                """));

            var corrected = article with
            {
                SubjectName = "Camille Robert",
                Excerpt = article.Excerpt.Replace("ROBIN", "ROBERT", StringComparison.Ordinal)
            };
            await Publish(dataSource, "act", CabinetMandates.Appointment(corrected), 2);
            Assert.Empty(await db.QueryAsync("SELECT * FROM read_model.mandate_identity"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            await Publish(dataSource, "act", act, 3);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));
            var signer = Assert.Single(act.OfType<OrganizationObservation>());
            await new SnapshotStore(dataSource).WithdrawAsync("act", "observation", signer.Evidence.ExternalId, default);
            var repackaged = article with
            {
                Locator = article.Locator["20250102-000000/".Length..],
                AuthorityLocator = article.AuthorityLocator["20250102-000000/".Length..],
                SignatureLocator = article.SignatureLocator["20250102-000000/".Length..]
            };
            await Publish(dataSource, "act", CabinetMandates.Appointment(repackaged), 4);
            await new IdentityProjection(dataSource).RebuildAsync("act", default);
            Assert.Empty(await db.QueryAsync("SELECT * FROM read_model.mandate_identity"));
            Assert.Equal("opinion", await db.QuerySingleAsync<string>("SELECT source FROM read_model.position"));
        });

    internal static async Task PublishCareerPlanAsync(NpgsqlDataSource dataSource, NpgsqlConnection db)
    {
        const string cabinet = "Cabinet de Madame Alix Blanc, alors ministre déléguée chargée de la formation";
        const string employer = CareerEmployer;
        const string title = CareerTitle;
        const string siren = "123456782";
        var opinionDate = End.AddDays(1);

        await Publish(dataSource, "act", CabinetMandates.Appointment(JorfCabinetAppointmentTests.Appointment()));
        var exercise = Assert.IsType<MandateEvidence>(CabinetMandates.Exercise("conseillère sociale", cabinet));
        await Publish(dataSource, "opinion",
        [
            .. Record(exercise, cabinet, End),
            new OrganizationObservation(new("planned-employer", "page 2", "official_record", opinionDate, []),
                "employer", employer, "documented_organization", "private", null, [], []),
            new PositionObservation(new("planned-role", "page 2", "official_record", opinionDate, []),
                "p", "employer", title, "professional_affiliation", "planned", SourcePublishedOn: opinionDate)
        ]);
        Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));

        using var register = new JsonProvider($$"""
            {"publications":[{"typeIdentifiantNational":"SIREN","identifiantNational":"{{siren}}",
              "denomination":"{{employer}}","lienSiteWeb":"https://atelier.example.test/","collaborateurs":[{"prenom":"Camille","nom":"Robin","fonction":"{{title}}"}]},
              {"typeIdentifiantNational":"SIREN","identifiantNational":"987654324","denomination":"{{employer}}",
               "collaborateurs":[{"prenom":"Camille","nom":"Robin","fonction":"{{title}}"}]}]}
            """);
        var directory = await new LobbyingPeopleObservations(new LobbyingConnector(register, TimeProvider.System))
            .ReadAsync(default);
        await Publish(dataSource, directory with
        {
            MinimumCoverage = new Dictionary<string, int> { ["organization"] = 1, ["position"] = 1 }
        });

        using var companies = new JsonProvider($$"""
            {"total_results":1,"results":[{"siren":"{{siren}}","nom_raison_sociale":"{{employer}}",
              "statut_diffusion":"O","nature_juridique":"5710","etat_administratif":"A"}]}
            """);
        using var enrichment = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(companies, TimeProvider.System),
            TimeProvider.System);
        Assert.Equal("checked", await enrichment.ImportAsync(siren, default));
        await new IdentityProjection(dataSource).ProjectAsync(await db.QuerySingleAsync<ObservationBatchAccepted>("""
            SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source", revision AS "Revision",
                   contract_version AS "ContractVersion"
            FROM events.event_journal WHERE source = 'entreprises'
            """), default);
        Assert.Equal(siren, await db.QuerySingleAsync<string>("""
            SELECT siren FROM read_model.verified_legal_unit_registration WHERE source = 'entreprises'
            """));
    }

    [PostgreSqlFact]
    public Task LaChronologieRegroupeUnEpisodeAttesteEtConserveLaPreuveIndependante() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string cabinet = "Cabinet de Madame Alix Blanc, alors ministre déléguée chargée de la formation";
            await Publish(dataSource, "act", CabinetMandates.Appointment(JorfCabinetAppointmentTests.Appointment()));
            var exercise = Assert.IsType<MandateEvidence>(CabinetMandates.Exercise("conseillère sociale", cabinet));
            await Publish(dataSource, "opinion", Record(exercise, cabinet, End));
            var positions = (await db.QueryAsync<(long Id, Guid Person, Guid Office, string Source)>("""
                SELECT observation_id, person_id, organization_id, source FROM read_model.position ORDER BY observation_id
                """)).ToArray();
            Assert.Equal(2, positions.Length);
            var completed = positions.Single(p => p.Source == "opinion");
            var appointment = positions.Single(p => p.Source == "act");
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            foreach (var id in positions.SelectMany(p => new[] { p.Person, p.Office }))
            {
                var page = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}/chronology?limit=1");
                Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);
                var episode = Assert.Single(page.GetProperty("items").EnumerateArray());
                Assert.Equal(completed.Id, episode.GetProperty("evidenceId").GetInt64());
                Assert.Equal("2025-03-05", episode.GetProperty("effectiveTo").GetString());
                var support = Assert.Single(episode.GetProperty("factEvidence").EnumerateArray());
                Assert.Equal(appointment.Id, support.GetProperty("evidenceId").GetInt64());
                Assert.Equal(JsonValueKind.Null, support.GetProperty("effectiveTo").ValueKind);
                var proof = support.GetProperty("sourceReference").GetString();
                Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/canonical/sources/{proof}")).StatusCode);
            }
            var career = await http.GetFromJsonAsync<JsonElement>($"/api/persons/{completed.Person}/career?pageSize=1");
            Assert.False(career.GetProperty("hasMore").GetBoolean());
            var role = Assert.Single(career.GetProperty("items").EnumerateArray());
            Assert.Equal(2, role.GetProperty("sources").GetArrayLength());
            var search = await http.GetFromJsonAsync<JsonElement>("/api/canonical/search?career=institutional");
            Assert.Empty(search.GetProperty("items").EnumerateArray());
            await new SnapshotStore(dataSource).WithdrawAsync("act", "document", "act", default);
            var remaining = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{completed.Person}/chronology");
            var independent = Assert.Single(remaining.GetProperty("items").EnumerateArray());
            Assert.Equal(completed.Id, independent.GetProperty("evidenceId").GetInt64());
            Assert.False(independent.TryGetProperty("factEvidence", out _));
        });

    [PostgreSqlFact]
    public Task LaRepriseAttesteeRelieLaCarriereEtSonRetraitConserveLaMentionDuRegistre() =>
        WithDatabase(async (dataSource, db) =>
        {
            await PublishCareerPlanAsync(dataSource, db);
            Assert.Empty(await db.QueryAsync(CareerLinks));
            await PublishEmploymentAsync(dataSource);
            // The second registration has no directory answer yet. It still prevents a unique choice.
            Assert.Empty(await db.QueryAsync(CareerLinks));
            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("lobbying", "observation", "lobbying:org:SIREN:987654324", default);
            await AssertCareerConfirmedAsync(db);
            var firstProofs = await FirstCareerProofsAsync(db);
            Assert.Equal(2, firstProofs.Length);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string searchPath = "/api/canonical/search?career=cabinet-to-lobbying";
            var search = await http.GetFromJsonAsync<JsonElement>(searchPath);
            var hit = Assert.Single(search.GetProperty("items").EnumerateArray());
            Assert.Equal(await db.QuerySingleAsync<Guid>("SELECT DISTINCT canonical_id FROM read_model.career_identity"),
                hit.GetProperty("id").GetGuid());
            Assert.Equal("person", hit.GetProperty("kind").GetString());
            Assert.Equal("Camille Robin", hit.GetProperty("name").GetString());
            Assert.True(hit.GetProperty("corroborated").GetBoolean());
            Assert.Empty(hit.GetProperty("matchedFacts").EnumerateArray());
            var roles = hit.GetProperty("positions").EnumerateArray().ToArray();
            Assert.Equal(["opinion", "employment", "lobbying"], roles.Select(role => role.GetProperty("source").GetString()));
            Assert.Equal(["ministerial_cabinet", "professional_affiliation", "lobbying_representative"],
                roles.Select(role => role.GetProperty("positionKind").GetString()));
            Assert.Equal("2025-03-05", roles[0].GetProperty("effectiveTo").GetString());
            Assert.Equal("2025-04-06", roles[1].GetProperty("effectiveFrom").GetString());
            Assert.Equal(JsonValueKind.Null, roles[2].GetProperty("effectiveFrom").ValueKind);
            var unit = await db.QuerySingleAsync<Guid>("SELECT DISTINCT canonical_id FROM read_model.lobbying_legal_unit_identity_evidence");
            var filtered = await http.GetFromJsonAsync<JsonElement>($"{searchPath}&source=employment&organizationId={unit}");
            Assert.Equal(hit.GetProperty("id").GetGuid(),
                Assert.Single(filtered.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            foreach (var role in roles)
            {
                var proof = role.GetProperty("sourceReference").GetString();
                Assert.False(string.IsNullOrEmpty(proof));
                Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/canonical/sources/{proof}")).StatusCode);
            }

            await ApplyCareerExclusionAsync(dataSource, db, "opinion", "employment", restore: false);
            Assert.DoesNotContain(await db.QueryAsync<(string, string, string, int)>(CareerLinks),
                link => link.Item1 == "opinion" && link.Item2 == "employment");
            Assert.DoesNotContain("employment", await IndependentCareerAliasesAsync(db));
            var excluded = await http.GetFromJsonAsync<JsonElement>(searchPath);
            Assert.Empty(excluded.GetProperty("items").EnumerateArray());
            Assert.Equal(firstProofs, await FirstCareerProofsAsync(db));
            await ApplyCareerExclusionAsync(dataSource, db, "opinion", "employment", restore: true);
            await AssertCareerConfirmedAsync(db);
            var restored = await http.GetFromJsonAsync<JsonElement>(searchPath);
            Assert.Single(restored.GetProperty("items").EnumerateArray());

            Assert.Equal(firstProofs, await FirstCareerProofsAsync(db));
            Assert.Single(await db.QueryAsync("SELECT request_key FROM knowledge.professional_publication_stock"));
            const string publishedEmployment = """
                SELECT title FROM read_model.position
                WHERE source = 'employment' AND read_model.observation_is_published(observation_id)
                """;
            await store.WithdrawAsync("act", "document", "act", default);
            Assert.Empty(await db.QueryAsync(CareerLinks));
            Assert.Empty(await IndependentCareerAliasesAsync(db));
            search = await http.GetFromJsonAsync<JsonElement>(searchPath);
            Assert.Empty(search.GetProperty("items").EnumerateArray());
            Assert.Equal(CareerTitle, await db.QuerySingleAsync<string>(publishedEmployment));
            Assert.Equal(firstProofs, await FirstCareerProofsAsync(db));

            await store.WithdrawAsync("employment", "document", "employment", default);
            Assert.Empty(await db.QueryAsync<string>(publishedEmployment));
            Assert.Equal(firstProofs, await FirstCareerProofsAsync(db));
            Assert.Equal(CareerTitle, await db.QuerySingleAsync<string>("""
                SELECT title FROM read_model.position
                WHERE source = 'lobbying' AND position_kind = 'lobbying_representative'
                """));
        });

    private static async Task<(Guid Holder, Guid Alias, long Transition, DateTime Recorded)[]> FirstCareerProofsAsync(
        NpgsqlConnection db) =>
        (await db.QueryAsync<(Guid, Guid, long, DateTime)>("""
            SELECT proof.claimant_id, proof.subject_id, t.id, proof.recorded_at
            FROM knowledge.identity_first_proof proof
            JOIN knowledge.identity_resolution_transition t
              ON (t.id, t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id, t.origin) =
                 (proof.transition_id, proof.method, proof.rule_version, proof.claim_observation_id,
                  proof.decision_observation_id, proof.origin)
            WHERE proof.method = 'signed_mandate_employment' AND proof.rule_version = 1
              AND t.current_state = 'confirmed' AND t.origin = 'withdrawal'
            ORDER BY t.id
            """)).ToArray();

    [PostgreSqlFact]
    public Task LeRetablissementDuMandatReconstitueLaCarriereSurLesPreuvesExistantes() =>
        WithDatabase(async (dataSource, db) =>
        {
            await PublishCareerPlanAsync(dataSource, db);
            await ApplyCareerExclusionAsync(dataSource, db, "act", "opinion", restore: false);
            await PublishEmploymentAsync(dataSource);
            await new SnapshotStore(dataSource).WithdrawAsync("lobbying", "observation", "lobbying:org:SIREN:987654324", default);
            Assert.Empty(await db.QueryAsync(CareerLinks));
            Assert.Empty(await IndependentCareerAliasesAsync(db));

            await ApplyCareerExclusionAsync(dataSource, db, "act", "opinion", restore: true);
            await AssertCareerConfirmedAsync(db);
            Assert.False((await new IdentityOperations(dataSource).ReconcileAsync(default)).Changed);
            await AssertCareerConfirmedAsync(db);
        });

    private static Task PublishEmploymentAsync(NpgsqlDataSource dataSource)
    {
        var employmentStart = End.AddDays(1).AddMonths(1);
        var employmentPublication = employmentStart.AddDays(1);
        ObservationEvidence Declaration(string id) =>
            new(id, "page 1", "declaration", employmentPublication, [], SourceRecordId: "employment");
        return Publish(dataSource, "employment",
        [
            new PersonObservation(Declaration("holder"), "p", "Camille", "Robin"),
            new OrganizationObservation(Declaration("employer"), "employer", CareerEmployer,
                "declared_organization", "private", null, [], []),
            new PositionObservation(Declaration("role"), "p", "employer", CareerTitle, "professional_affiliation",
                "observed_current", employmentStart, EffectiveFromPrecision: "day", SourcePublishedOn: employmentPublication)
        ], publishedOn: employmentPublication);
    }

    private static async Task AssertCareerConfirmedAsync(NpgsqlConnection db)
    {
        Assert.Equal(
            [("opinion", "employment", "lobbying_documented_cabinet", 2),
             ("opinion", "lobbying", "lobbying_documented_cabinet", 2)],
            (await db.QueryAsync<(string, string, string, int)>(CareerLinks)).ToArray());
        Assert.Equal(["employment", "lobbying"], (await IndependentCareerAliasesAsync(db)).ToArray());
    }

    private static Task<IEnumerable<string>> IndependentCareerAliasesAsync(NpgsqlConnection db) =>
        db.QueryAsync<string>("""
            SELECT linked.source FROM read_model.independent_person_anchor link
            JOIN knowledge.identity anchor ON anchor.id = link.canonical_id
            JOIN knowledge.identity linked ON linked.id = link.alias_id
            WHERE anchor.source = 'opinion' AND linked.source IN ('employment', 'lobbying')
            ORDER BY linked.source
            """);

    private static async Task ApplyCareerExclusionAsync(NpgsqlDataSource dataSource, NpgsqlConnection db,
        string leftSource, string rightSource, bool restore)
    {
        Task<string> PersonKey(string source) => db.QuerySingleAsync<string>("""
            SELECT source_entity_id FROM knowledge.identity WHERE source = @source AND kind = 'person'
            """, new { source });
        var manifest = JsonSerializer.Serialize(new[]
        {
            new
            {
                left = new { source = leftSource, sourceEntityId = await PersonKey(leftSource) },
                right = new { source = rightSource, sourceEntityId = await PersonKey(rightSource) }
            }
        });
        Assert.Equal(1, await new IdentityExclusions(dataSource).ApplyAsync(restore, new StringReader(manifest), default));
    }

    [PostgreSqlFact]
    public Task UneFinContrediteLaisseLIdentiteMaisUnHomonymeSuspendLaDecision() =>
        WithDatabase(async (dataSource, db) =>
        {
            var seat = new MandateEvidence(MandateBasis.Register, "regional councillor", ["district-1"]);
            var mention = seat with { Basis = MandateBasis.Exercise };
            await Publish(dataSource, "register", Record(seat, "Conseil", null));
            await Publish(dataSource, "directory", Record(mention, "Assemblée", End));
            Assert.False(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));
            var person = await db.QuerySingleAsync<Guid>("SELECT person_id FROM read_model.position WHERE source = 'register'");
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var chronology = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}/chronology");
            Assert.Equal(2, chronology.GetProperty("items").GetArrayLength());
            Assert.All(chronology.GetProperty("items").EnumerateArray(), role => Assert.False(role.TryGetProperty("factEvidence", out _)));

            await Publish(dataSource, "directory", Record(mention, "Assemblée", null), 2);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));
            await Publish(dataSource, "another", Record(seat, "Conseil", null));
            Assert.Empty(await db.QueryAsync("SELECT * FROM read_model.mandate_identity"));
            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("another", "document", "another", default);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));

            await db.ExecuteAsync("""
                INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
                SELECT observation_id, 'observation', 'electoral-notice'
                FROM read_model.projected_identity WHERE source = 'directory' AND kind = 'person'
                """);
            await store.WithdrawAsync("directory", "observation", "electoral-notice", default);
            Assert.Empty(await db.QueryAsync("SELECT FROM read_model.mandate_identity"));
            Assert.Equal("register", await db.QuerySingleAsync<string>("SELECT source FROM read_model.position"));
            await db.ExecuteAsync("""
                WITH appendix AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES ('register', 'appendix', '1', 'Registre', 'Annexe', 'https://example.test/appendix',
                            'Test', now(), repeat('a', 64)) RETURNING id
                )
                INSERT INTO ingestion.observation_document (observation_id, document_id)
                SELECT observation_id, appendix.id FROM read_model.projected_position, appendix WHERE source = 'register'
                """);
            await store.WithdrawAsync("register", "document", "appendix", default);
            Assert.Empty(await db.QueryAsync("SELECT FROM read_model.position"));
            await new IdentityProjection(dataSource).RebuildAsync("register", default);
            Assert.Empty(await db.QueryAsync("SELECT FROM read_model.position"));
        });

    [Fact]
    public void LaCiviliteDuSignataireDoitConcorderAvecLeVisa()
    {
        const string office = "ministre du travail";
        var sample = JorfCabinetAppointmentTests.Appointment();
        var act = sample with
        {
            Title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet de la {office}",
            AuthorityExcerpt = $"La {office},",
            Excerpt = $"Mme Camille ROBIN est nommée conseillère sociale au cabinet de la {office}, à compter du 8 janvier 2025."
        };
        var mandate = Assert.Single(CabinetMandates.Appointment(act).OfType<PositionObservation>()).Mandate!;
        var contested = CabinetMandates.Exercise("conseillère sociale", $"Cabinet de Monsieur Alix Blanc, alors {office}");
        Assert.Empty(mandate.Authorities.Intersect(Assert.IsType<MandateEvidence>(contested).Authorities));
    }

    private static Observation[] Record(MandateEvidence evidence, string office, DateOnly? end)
    {
        ObservationEvidence Proof(string key) => new(key, "page 1", "official_record", End, []);
        var cabinet = office.StartsWith("Cabinet", StringComparison.Ordinal);
        return [
            new PersonObservation(Proof("holder"), "p", "Camille", "Robin"),
            new OrganizationObservation(Proof("office"), "o", office, "documented_organization", "public", null, [], []),
            new PositionObservation(Proof("role"), "p", "o", cabinet ? "conseillère sociale" : "Conseillère régionale",
                cabinet ? "ministerial_cabinet" : "elected", end is null ? "observed_current" : "ended", Start, end, evidence)
        ];
    }

    private static Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations, int edition = 1,
        DateOnly? publishedOn = null)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source + edition)));
        var document = new ObservationDocument(source, edition.ToString(), source, source, $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, publishedOn ?? End.AddDays(edition), hash);
        return Publish(dataSource, new ObservationSnapshot(source, document, observations, observations.Length, 0,
            new Dictionary<string, int>()));
    }

    private static async Task Publish(NpgsqlDataSource dataSource, ObservationSnapshot snapshot)
    {
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(snapshot, default);
        Assert.Equal("accepted", accepted.Outcome);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
    }

    private sealed class JsonProvider(string payload) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
    }
}
