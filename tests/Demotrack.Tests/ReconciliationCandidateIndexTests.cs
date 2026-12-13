using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class ReconciliationCandidateIndexTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task LesAttributionsOfficiellesRapprochentDeuxNominationsJusquAuRetraitDuDernierTemoin()
    {
        const string text = "JORFTEXT000000000001";
        const string article = "JORFARTI000000000001";
        const string firstWitnessArticle = "JORFARTI000000000002";
        const string secondWitnessArticle = "JORFARTI000000000003";
        const string grade = "secrétaire d'État";
        const string firstOffice = "auprès du ministre de l'intérieur, chargée de la ville";
        const string secondOffice = "auprès du ministre de l'intérieur, chargée de la citoyenneté";
        const string authority = $"{grade} {firstOffice}, et {secondOffice}";
        var publicationDate = new DateOnly(2024, 2, 9);
        var witnessDate = new DateOnly(2024, 3, 8);
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_holder_test_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var maintenance = new CanonicalMaintenance(dataSource, projection, NullLogger<CanonicalMaintenance>.Instance);
            var firstWitness = Witness("JORFTEXT000000000002", firstWitnessArticle);
            var secondWitness = Witness("JORFTEXT000000000003", secondWitnessArticle);
            var wrongSignatureDate = Witness("JORFTEXT000000000004", "JORFARTI000000000004") with
            {
                SourceCitations = [new(text, publicationDate.AddDays(-2), "citation")]
            };

            await PublishAsync(WitnessEdition(new DateOnly(2026, 12, 2), 'a', firstWitness, wrongSignatureDate));
            var appointments = Stock(new DateOnly(2026, 12, 2), 'a') with
            {
                Version = "rules:35:stock:1990-2026"
            };
            var baseline = await PublishAsync(new ObservationSnapshot("jorf", appointments,
                [.. Nomination("ville", $"{grade} {firstOffice}"), .. Nomination("citoyennete", $"{grade} {secondOffice}"),
                 .. Nomination("concurrente", $"{grade} {secondOffice}", "JORFARTI000000000005")],
                3, 0, new Dictionary<string, int>(), new DateOnly(1990, 1, 1),
                appointments.PublishedOn, appointments.PublishedOn!.Value.ToDateTime(TimeOnly.MinValue)));
            Assert.Equal(0, await VisibleLinksAsync());

            await maintenance.WithdrawAsync("jorf", "observation", "concurrente", token);
            var canonical = await connection.QuerySingleAsync<Guid>("""
                SELECT canonical_id FROM read_model.identity_link WHERE method = 'official_holder_attestation'
                """);
            Assert.Equal(new[] { "citoyennete", "ville" }, await connection.QueryAsync<string>("""
                SELECT decision.external_id
                FROM read_model.identity_decision_ids_from(@canonical, 0) AS linked(id)
                JOIN read_model.nominal_decision AS decision ON decision.observation_id = linked.id
                ORDER BY decision.external_id
                """, new { canonical }));
            Assert.Equal(new[] { "appointment", "appointment", "official_holder_attestation" },
                await DocumentaryKindsAsync());
            Assert.Equal(new[] { "nominal_decision", "nominal_decision", "official_holder_attestation", "person", "person" },
                await connection.QueryAsync<string>("""
                    SELECT observation.kind FROM knowledge.identity_first_confirmation AS first
                    JOIN knowledge.identity_first_confirmation_observations AS evidence USING (transition_id)
                    JOIN ingestion.observation AS observation ON observation.id = evidence.observation_id
                    WHERE first.method = 'official_holder_attestation' ORDER BY observation.kind
                    """));
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                // A stale projected anchor without its older proof cannot veto the attestation.
                Assert.Equal(1, await connection.ExecuteAsync("""
                    INSERT INTO knowledge.identity_publication_link (alias_id, canonical_id, method)
                    SELECT @canonical, id, 'nominal_document'
                    FROM knowledge.identity WHERE (source, source_entity_id) = ('jorf', 'concurrente')
                    """, new { canonical }, transaction));
                Assert.Equal(1, await VisibleLinksAsync(transaction));

                await connection.ExecuteAsync("""
                    INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES ('jorf', 'observation', 'person-ville')
                    """, transaction: transaction);
                Assert.Equal(0, await VisibleLinksAsync(transaction));
                Assert.Equal(1, await connection.QuerySingleAsync<int>("""
                    SELECT count(*) FROM read_model.nominal_decision WHERE external_id = 'citoyennete'
                    """, transaction: transaction));
                await transaction.RollbackAsync(token);
            }

            var selection = SnapshotStore.JorfStockSelectionHash([article]);
            var patch = new ObservationSnapshot("jorf", appointments with
                { Version = $"rules:36:stock:1990-2026:articles:{baseline.BatchId:D}:{selection}" },
                [.. Nomination("ville", $"{grade} {firstOffice}"), .. Nomination("citoyennete", $"{grade} {secondOffice}")],
                2, 0, new Dictionary<string, int>(), EditionOrder: appointments.PublishedOn!.Value.ToDateTime(TimeOnly.MinValue),
                ReplacedArticles: [new(text, article, publicationDate)], JorfStockArticleBaseId: baseline.BatchId);
            var reinterpretation = await store.AcceptAsync(patch, token);
            Assert.Equal("accepted", reinterpretation.Outcome);
            Assert.Equal(0, await VisibleLinksAsync());
            await RecheckAsync();
            Assert.Equal(new[] { "confirmed" }, await TransitionStatesAsync());
            await ProjectAsync("jorf", reinterpretation);
            Assert.Equal(1, await VisibleLinksAsync());

            var nextEdition = WitnessEdition(new DateOnly(2026, 12, 3), 'b', secondWitness, firstWitness);
            var accepted = await store.AcceptAsync(nextEdition, token);
            Assert.Equal("accepted", accepted.Outcome);
            Assert.Equal(0, await VisibleLinksAsync());
            var beforePublication = (await TransitionStatesAsync()).ToArray();
            await RecheckAsync();
            Assert.Equal(beforePublication, await TransitionStatesAsync());
            await ProjectAsync(nextEdition.Source, accepted);
            Assert.Equal(1, await VisibleLinksAsync());
            Assert.Equal(2, (await DocumentaryKindsAsync()).Count(kind => kind == "official_holder_attestation"));
            Assert.Equal(3, await connection.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_resolution_transition
                WHERE method = 'official_holder_attestation' AND current_state = 'confirmed'
                """));

            // The matching witness edition is already public when the complete stock is accepted.
            var replacementDate = new DateOnly(2026, 12, 3);
            var nextStock = new ObservationSnapshot("jorf", Stock(replacementDate, 'b') with
                { Version = "rules:37:stock:1990-2026" },
                [.. Nomination("ville", $"{grade} {firstOffice}"), .. Nomination("citoyennete", $"{grade} {secondOffice}")],
                2, 0, new Dictionary<string, int>(), new DateOnly(1990, 1, 1), replacementDate,
                replacementDate.ToDateTime(TimeOnly.MinValue));
            var pendingStock = await store.AcceptAsync(nextStock, token);
            Assert.Equal("accepted", pendingStock.Outcome);
            Assert.Equal(0, await VisibleLinksAsync());
            Assert.Empty(await DocumentaryKindsAsync());
            var beforeStockProjection = (await TransitionStatesAsync()).ToArray();
            await RecheckAsync();
            Assert.Equal(beforeStockProjection, await TransitionStatesAsync());
            await ProjectAsync("jorf", pendingStock);
            Assert.Equal(1, await VisibleLinksAsync());

            await maintenance.WithdrawAsync("jorf", "document", firstWitnessArticle, token);
            Assert.Equal(1, await VisibleLinksAsync());
            Assert.Single(await DocumentaryKindsAsync(), kind => kind == "official_holder_attestation");

            // Visibility reacts to an accepted withdrawal even if the resolver has not yet run.
            await connection.ExecuteAsync("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES ('jorf', 'document', @secondWitnessArticle)
                """, new { secondWitnessArticle });
            Assert.Equal(0, await VisibleLinksAsync());
            Assert.Empty(await DocumentaryKindsAsync());
            Assert.Empty(await connection.QueryAsync<long>(
                "SELECT * FROM read_model.identity_decision_ids_from(@canonical, 0)", new { canonical }));
            Assert.Equal(2, await connection.QuerySingleAsync<int>("SELECT count(*) FROM read_model.nominal_decision"));
            await maintenance.RecheckIdentityProofsAsync(token);
            Assert.Equal(0, await connection.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'official_holder_attestation' AND state = 'confirmed'
                """));
            Assert.Equal(7, await connection.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.official_holder_decision_evidence"));

            Task<int> VisibleLinksAsync(NpgsqlTransaction? transaction = null) => connection.QuerySingleAsync<int>("""
                SELECT count(*) FROM read_model.identity_link WHERE method = 'official_holder_attestation'
                """, transaction: transaction);
            Task<IEnumerable<string>> DocumentaryKindsAsync() => connection.QueryAsync<string>("""
                SELECT kind FROM read_model.identity_link_documentary_observation
                WHERE (canonical_id, method) = (@canonical, 'official_holder_attestation') ORDER BY ordinal
                """, new { canonical });
            Task<IEnumerable<string>> TransitionStatesAsync() => connection.QueryAsync<string>("""
                SELECT current_state FROM knowledge.identity_resolution_transition
                WHERE method = 'official_holder_attestation' ORDER BY id
                """);
            async Task RecheckAsync()
            {
                await using var transaction = await connection.BeginTransactionAsync(token);
                await OfficialHolderIdentityProjection.RefreshAsync(connection, transaction, source: null, token);
                await transaction.CommitAsync(token);
            }
            async Task<SnapshotResult> PublishAsync(ObservationSnapshot snapshot)
            {
                var accepted = await store.AcceptAsync(snapshot, token);
                Assert.Equal("accepted", accepted.Outcome);
                await ProjectAsync(snapshot.Source, accepted);
                return accepted;
            }
            Task ProjectAsync(string source, SnapshotResult accepted) =>
                projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), token);

            Observation[] Nomination(string key, string role, string appointmentArticle = article)
            {
                var evidence = new ObservationEvidence(key, "article", "official_decision", publicationDate, []);
                return [
                    new PersonObservation(evidence with { ExternalId = "person-" + key }, key, "Camille", "Durand"),
                    new NominalDecisionObservation(evidence, key, "nomination", text, appointmentArticle,
                        "Décret relatif à la composition du Gouvernement", "Mme Camille DURAND", publicationDate,
                        publicationDate.AddDays(-1), null, ExtractedRoleTitle: role)
                ];
            }

            JorfAttributionProof Witness(string witnessText, string witnessArticle) =>
                new(witnessText, witnessArticle, witnessDate.AddDays(-2), witnessDate, "Camille Durand", authority,
                    $"Mme Camille DURAND, {authority}, exerce ses attributions.", "article",
                    $"La {authority},\nCamille Durand", "signature", "structure",
                    [new(text, publicationDate.AddDays(-1), "citation")]);

            ObservationSnapshot WitnessEdition(DateOnly date, char digest, params JorfAttributionProof[] witnesses)
            {
                var document = Stock(date, digest);
                return JorfAttributionObservations.BuildSnapshot(new JorfSnapshot(
                    new SourceDocument("edition", document.Producer, "JORF", document.ExternalId, document.Url,
                        document.Title, "2026-12-03T22:00:00Z", date.ToString("yyyy-MM-dd"),
                        document.ExternalId, document.License, document.Sha256),
                    [], 1, 1, new JorfStockWindow($"stock:1990-{date.Year}", new DateOnly(1990, 1, 1), date),
                    document.ExternalId, date.ToDateTime(TimeOnly.MinValue), null, AttributionProofs: witnesses));
            }

            static ObservationDocument Stock(DateOnly date, char digest)
            {
                var file = FormattableString.Invariant($"Freemium_jorf_global_{date:yyyyMMdd}-000000.tar.gz");
                return new ObservationDocument(file, $"rules:1:stock:1990-{date.Year}", "DILA", "Stock JORF",
                    JorfConnector.ExportBaseUrl + file, "Licence ouverte", DateTimeOffset.UtcNow, date, new string(digest, 64));
            }
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    [PostgreSqlFact]
    public async Task LaReinterpretationDesArticlesDuStockPreserveLesPreuvesVoisinesEtCedeAuQuotidien()
    {
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_jorf_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var maintenance = new CanonicalMaintenance(dataSource, projection, NullLogger<CanonicalMaintenance>.Instance);
            var publishedOn = new DateOnly(2026, 12, 1);
            var stockDate = publishedOn.AddDays(1);
            var edition = stockDate.ToDateTime(TimeOnly.MinValue);
            const string stock = "Freemium_jorf_global_20261202-000000.tar.gz";
            var document = new ObservationDocument(stock,
                "rules:33:stock:1990-2026", "DILA", "Stock JORF", JorfConnector.ExportBaseUrl + stock,
                "Licence ouverte", DateTimeOffset.UtcNow, stockDate, new string('a', 64));
            const string text = "JORFTEXT000000000001";
            var selected = new NominalArticleScope(text, "JORFARTI000000000001", publishedOn);
            var emptied = new NominalArticleScope(text, "JORFARTI000000000002", publishedOn);
            var sibling = new NominalArticleScope(text, "JORFARTI000000000003", publishedOn);
            var otherText = new NominalArticleScope("JORFTEXT000000000002", "JORFARTI000000000004", publishedOn);
            var moved = new NominalArticleScope("JORFTEXT000000000003", "JORFARTI000000000005", publishedOn);
            var movedDestination = moved with { TextId = "JORFTEXT000000000004" };
            var baseline = new ObservationSnapshot("jorf", document,
                [.. Appointment("ancien", selected), .. Appointment("avant", selected, "registre-avant"),
                 .. Appointment("apres", selected), .. Appointment("retire", emptied),
                 .. Appointment("voisin", sibling), .. Appointment("deplace", moved)],
                6, 0, new Dictionary<string, int>(), new DateOnly(1990, 1, 1), stockDate, edition);
            var baseBatch = await store.AcceptAsync(baseline, token);
            Assert.Equal("accepted", baseBatch.Outcome);
            await ProjectAsync(baseBatch);

            await maintenance.WithdrawAsync("jorf", "observation", "registre-avant", token);
            var renamed = Patch([selected],
                [.. Appointment("ancien", selected), .. Appointment("apres", selected), .. Appointment("renomme", selected)]);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                Assert.Null(await SnapshotStore.ValidateJorfStockArticlesAsync(renamed, connection, transaction, token));
            }
            var rejected = await store.AcceptAsync(renamed, token);
            Assert.Equal(("preserved-current-edition", baseBatch.Revision), (rejected.Outcome, rejected.Revision));

            var emptyGovernmentResponse = Patch([selected], [], mapping: 35) with
                { JorfStockArticlesRequiringHistoricalKeys = [selected.ArticleId] };
            Assert.Equal("preserved-current-edition", (await store.AcceptAsync(emptyGovernmentResponse, token)).Outcome);

            var patch = Patch([selected, emptied, moved],
                [.. Appointment("ancien", selected), .. Appointment("avant", selected, "registre-avant"),
                 .. Appointment("apres", selected), .. Appointment("ajoute", selected), .. Appointment("deplace", moved),
                 .. Appointment("deplace-correction", moved)]);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.AcceptAsync(patch with { Observations = Appointment("hors-scope", sibling) }, token));
            var patched = await store.AcceptAsync(patch, token);
            Assert.Equal("accepted", patched.Outcome);
            var reread = await store.AcceptAsync(patch, token);
            Assert.Equal(("unchanged", patched.BatchId, patched.Revision), (reread.Outcome, reread.BatchId, reread.Revision));
            Assert.Equal(["ancien", "apres", "deplace", "retire", "voisin"], await ReadAppointmentsAsync());
            await ProjectAsync(patched);
            Assert.Equal(["ajoute", "ancien", "apres", "deplace", "deplace-correction", "voisin"], await ReadAppointmentsAsync());
            Assert.Equal(["ajoute", "ancien", "apres", "deplace", "deplace-correction", "voisin"], await ReadIndexAsync());
            Assert.Equal(0L, await connection.QuerySingleAsync<long>("""
                SELECT (SELECT count(*) FROM knowledge.nominal_article_revision WHERE source = 'jorf')
                    + (SELECT count(*) FROM knowledge.nominal_text_revision WHERE source = 'jorf')
                """));
            Assert.Equal(1L, await connection.QuerySingleAsync<long>("""
                SELECT count(*) FROM read_model.government_nominal_decision_proof WHERE external_id = 'voisin'
                """));

            var renamedCorrection = Patch([selected],
                [.. Appointment("ancien", selected), .. Appointment("avant", selected, "registre-avant"),
                 .. Appointment("apres", selected), .. Appointment("ajoute-renomme", selected)], mapping: 35);
            Assert.Equal("preserved-current-edition", (await store.AcceptAsync(renamedCorrection, token)).Outcome);
            await maintenance.WithdrawAsync("jorf", "observation", "person-apres", token);
            await ProjectAsync(patched, rebuild: true);
            Assert.Equal(["ajoute", "ancien", "deplace", "deplace-correction", "voisin"], await ReadAppointmentsAsync());
            Assert.Equal(["ajoute", "ancien", "deplace", "deplace-correction", "voisin"], await ReadIndexAsync());

            var daily = await store.AcceptAsync(new ObservationSnapshot("jorf", document with
                {
                    ExternalId = "JORF_20261204-000000.tar.gz", Version = "rules:34:daily", Url = "https://example.test/daily",
                    Sha256 = new string('b', 64), PublishedOn = stockDate.AddDays(2)
                }, [], 0, 0, new Dictionary<string, int>(), EditionOrder: edition.AddDays(2),
                ReplacedArticles: [otherText, movedDestination], ReplacedNominalTexts: [new(text, publishedOn)]), token);
            Assert.Equal("accepted", daily.Outcome);
            Assert.Equal("superseded", (await store.AcceptAsync(patch, token)).Outcome);
            Assert.Equal("superseded", (await store.AcceptAsync(Patch([otherText], []), token)).Outcome);
            Assert.True(await maintenance.RebuildAsync("jorf", token));
            Assert.Equal(["ajoute", "ancien", "deplace", "deplace-correction", "voisin"], await ReadAppointmentsAsync());
            Assert.Equal(["ajoute", "ancien", "deplace", "deplace-correction", "voisin"], await ReadIndexAsync());
            await ProjectAsync(daily);
            Assert.Equal(["ancien", "retire", "voisin"], await ReadAppointmentsAsync());
            Assert.Equal(["ancien", "retire", "voisin"], await ReadIndexAsync());

            var lateDaily = await store.AcceptAsync(new ObservationSnapshot("jorf", document with
                {
                    ExternalId = "JORF_20261203-000000.tar.gz", Version = "rules:34:daily", Url = "https://example.test/late",
                    Sha256 = new string('c', 64), PublishedOn = stockDate.AddDays(1)
                }, Appointment("ancienne-association", moved), 1, 0, new Dictionary<string, int>(),
                EditionOrder: edition.AddDays(1), ReplacedArticles: [moved], ReplacedNominalTexts: []), token);
            Assert.Equal("accepted", lateDaily.Outcome);
            await ProjectAsync(lateDaily);
            Assert.Equal(["ancien", "retire", "voisin"], await ReadAppointmentsAsync());
            Assert.Equal(["ancien", "retire", "voisin"], await ReadIndexAsync());
            await ProjectAsync(lateDaily, rebuild: true);
            Assert.Equal(["ancien", "retire", "voisin"], await ReadAppointmentsAsync());
            Assert.Equal(["ancien", "retire", "voisin"], await ReadIndexAsync());

            var protectedArticle = new NominalArticleScope("JORFTEXT000000000011", "JORFARTI000000000012", publishedOn);
            var publishedPatch = await store.AcceptAsync(Patch([protectedArticle], Appointment("publie-stock", protectedArticle)), token);
            Assert.Equal("accepted", publishedPatch.Outcome);
            await ProjectAsync(publishedPatch);
            Assert.Contains("publie-stock", await ReadAppointmentsAsync());

            var otherArticle = new NominalArticleScope("JORFTEXT000000000005", "JORFARTI000000000006", publishedOn);
            var oldBasePatch = Patch([otherArticle], Appointment("ancien-stock", otherArticle));
            var pendingPatch = await store.AcceptAsync(oldBasePatch, token);
            Assert.Equal("accepted", pendingPatch.Outcome);
            var newBase = await store.AcceptAsync(baseline with
                { Document = document with { Version = "rules:34:stock:1990-2026" } }, token);
            Assert.Equal("accepted", newBase.Outcome);
            Assert.Equal("superseded", (await store.AcceptAsync(oldBasePatch, token)).Outcome);
            Assert.True(await maintenance.RebuildAsync("jorf", token));
            Assert.Contains("publie-stock", await ReadAppointmentsAsync());
            Assert.Contains("publie-stock", await ReadIndexAsync());
            Assert.DoesNotContain("ancien-stock", await ReadAppointmentsAsync());
            await ProjectAsync(pendingPatch);
            Assert.Equal(["ancien", "publie-stock", "retire", "voisin"], await ReadAppointmentsAsync());
            await ProjectAsync(newBase);
            Assert.Equal(["ancien", "retire", "voisin"], await ReadAppointmentsAsync());
            Assert.DoesNotContain("ancien-stock", await ReadIndexAsync());

            ObservationSnapshot Patch(NominalArticleScope[] articles, Observation[] observations, int mapping = 34)
            {
                var selectionHash = SnapshotStore.JorfStockSelectionHash(articles.Select(article => article.ArticleId));
                return new ObservationSnapshot("jorf", document with
                    { Version = $"rules:{mapping}:stock:1990-2026:articles:{baseBatch.BatchId:D}:{selectionHash}" },
                    observations, observations.Length / 2, 0, new Dictionary<string, int>(), EditionOrder: edition,
                    ReplacedArticles: articles, JorfStockArticleBaseId: baseBatch.BatchId);
            }

            async Task ProjectAsync(SnapshotResult batch, bool rebuild = false) => await projection.ProjectAsync(
                ObservationBatchAccepted.Create(batch.BatchId!.Value, "jorf", batch.Revision), token, rebuild);
            Task<IEnumerable<string>> ReadAppointmentsAsync() => connection.QueryAsync<string>("""
                SELECT external_id FROM read_model.nominal_decision WHERE source = 'jorf' ORDER BY external_id
                """);
            Task<IEnumerable<string>> ReadIndexAsync() => connection.QueryAsync<string>("""
                SELECT DISTINCT proof.external_id
                FROM knowledge.reconciliation_candidate_evidence AS entry
                JOIN ingestion.observation AS proof ON proof.id = entry.observation_id
                WHERE entry.visibility_scope = 'public' AND entry.target_kind = 'appointment'
                ORDER BY proof.external_id
                """);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private static Observation[] Appointment(string key, NominalArticleScope article, string? sourceRecord = null)
    {
        var evidence = new ObservationEvidence(key, "article", "official_decision", article.PublishedOn, [],
            SourceRecordId: sourceRecord ?? key);
        return [
            new PersonObservation(evidence with { ExternalId = "person-" + key }, key, "Camille", key),
            new NominalDecisionObservation(evidence, key, "nomination", article.TextId, article.ArticleId,
                "Décret de nomination", "Nomination", article.PublishedOn, article.PublishedOn.AddDays(-1), null)
        ];
    }

    [PostgreSqlFact]
    public async Task LeBudgetCompteLesRepresentantsDistinctsDansLePerimetreAutorise()
    {
        var token = CancellationToken.None;
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_candidates_" + Guid.NewGuid().ToString("N")[..24],
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var batchId = Guid.NewGuid();
            await connection.ExecuteAsync("""
                WITH source AS (
                    INSERT INTO ingestion.source (key, revision)
                    VALUES ('test-reconciliation-candidates', 1)
                    RETURNING key
                ), document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url,
                        license, collected_at, sha256)
                    SELECT key, '1', '1', 'Test', 'Reconciliation candidates', 'https://example.test',
                           'test', statement_timestamp(), repeat('a', 64)
                    FROM source
                    RETURNING id, source
                ), batch AS (
                    INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected)
                    SELECT @BatchId, source, 1, id, 1, 1021, 0
                    FROM document
                    RETURNING id
                ), observations AS (
                    INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind, locator,
                        assertion_kind, visibility, document_references)
                    SELECT batch.id, number::text, number::text, 'person', number::text,
                           'official_record', CASE WHEN number = 1021 THEN 'restricted' ELSE 'public' END,
                           ARRAY['https://example.test']
                    FROM batch CROSS JOIN generate_series(1, 1021) AS number
                    RETURNING id, visibility, external_id::int AS number
                )
                INSERT INTO knowledge.reconciliation_candidate_evidence (visibility_scope, target_kind,
                    block_kind, block_value, representative, observation_id)
                SELECT visibility, 'person', 'name', 'camille martin', lpad(number::text, 2, '0'), id
                FROM observations WHERE number BETWEEN 1 AND 11
                UNION ALL
                SELECT visibility, 'person', 'reference', 'source-id', lpad(number::text, 2, '0'), id
                FROM observations WHERE number BETWEEN 11 AND 21
                UNION ALL
                SELECT visibility, 'person', 'name', 'camille martin', '01', id
                FROM observations WHERE number BETWEEN 22 AND 1020
                UNION ALL
                SELECT visibility, 'person', 'reference', 'source-id', 'restricted-person', id
                FROM observations WHERE number = 1021
                """, new { BatchId = batchId });

            async Task<Candidate[]> ReadCandidates(string scope = "public", string? exclude = null) =>
                (await connection.QueryAsync<Candidate>("""
                    SELECT representative AS Representative, observation_id AS ObservationId,
                           matching_block_kinds AS MatchingBlockKinds
                    FROM knowledge.reconciliation_candidates(@scope, 'person', ARRAY[
                        ROW('name', 'camille martin')::knowledge.reconciliation_block_key,
                        ROW('reference', 'source-id')::knowledge.reconciliation_block_key
                    ], CAST(@exclude AS text))
                    """, new { scope, exclude })).ToArray();

            var crowded = await ReadCandidates();
            Assert.Equal(Enumerable.Range(1, 21).Select(number => $"{number:D2}"),
                crowded.Select(candidate => candidate.Representative));
            var shared = Assert.Single(crowded, candidate => candidate.Representative == "11");
            Assert.Equal(new[] { "name", "reference" }, shared.MatchingBlockKinds.Cast<string>());
            Assert.Equal("11", await connection.QuerySingleAsync<string>(
                "SELECT external_id FROM ingestion.observation WHERE id = @ObservationId", new { shared.ObservationId }));
            Assert.Equal("restricted-person", Assert.Single(await ReadCandidates("restricted")).Representative);

            var excludingSelf = await ReadCandidates(exclude: "01");
            Assert.Equal(20, excludingSelf.Length);
            Assert.DoesNotContain(excludingSelf, candidate => candidate.Representative == "01");
            Assert.Contains(excludingSelf, candidate => candidate.Representative == "21");

            Assert.Equal(1, await connection.ExecuteAsync(
                "DELETE FROM ingestion.observation WHERE batch_id = @BatchId AND external_id = '21'",
                new { BatchId = batchId }));
            Assert.Equal(Enumerable.Range(1, 20).Select(number => $"{number:D2}"),
                (await ReadCandidates()).Select(candidate => candidate.Representative));

            await AssertStopsEnumeratingAtBudget(connection, batchId);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private static async Task AssertStopsEnumeratingAtBudget(NpgsqlConnection connection, Guid batchId)
    {
        await connection.ExecuteAsync("""
            INSERT INTO knowledge.reconciliation_candidate_evidence (visibility_scope, target_kind,
                block_kind, block_value, representative, observation_id)
            SELECT 'public', 'person', block.kind, 'exhaustion-test',
                   block.kind || ':' || observation.external_id, observation.id
            FROM ingestion.observation AS observation
            CROSS JOIN unnest(ARRAY['name', 'reference', 'organization']) AS block(kind)
            WHERE observation.batch_id = @BatchId AND observation.external_id::int BETWEEN 22 AND 42
            """, new { BatchId = batchId });

        // Measure evidence reads instead of timing. A probe for a selected representative in a
        // disjoint block returns no index tuples, while enumerating that block returns 21.
        await connection.ExecuteAsync("SET enable_seqscan = off");
        await connection.ExecuteAsync("SET enable_bitmapscan = off");
        async Task<long> ReadIndexTuples()
        {
            await connection.ExecuteAsync("SELECT pg_stat_force_next_flush()");
            return await connection.QuerySingleAsync<long>("""
                SELECT idx_tup_read
                FROM pg_stat_user_indexes
                WHERE schemaname = 'knowledge' AND indexrelname = 'reconciliation_candidate_evidence_pkey'
                """);
        }

        Task<long> CountCandidates(string laterBlockValue) => connection.QuerySingleAsync<long>("""
            SELECT count(*)
            FROM knowledge.reconciliation_candidates('public', 'person', ARRAY(
                SELECT ROW(kind, CASE WHEN priority = 1 THEN 'exhaustion-test' ELSE @laterBlockValue END)
                    ::knowledge.reconciliation_block_key
                FROM unnest(ARRAY['name', 'reference', 'organization']) WITH ORDINALITY AS blocks(kind, priority)
                ORDER BY priority
            ))
            """, new { laterBlockValue });

        var before = await ReadIndexTuples();
        Assert.Equal(21, await CountCandidates("empty"));
        var afterEmptyBlocks = await ReadIndexTuples();
        Assert.True(afterEmptyBlocks > before);
        Assert.Equal(21, await CountCandidates("exhaustion-test"));
        var afterPopulatedBlocks = await ReadIndexTuples();
        Assert.Equal(afterEmptyBlocks - before, afterPopulatedBlocks - afterEmptyBlocks);
    }

    private sealed record Candidate(string Representative, long ObservationId, Array MatchingBlockKinds);

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Définir {DatabaseVariable} vers une instance PostgreSQL de test.";
        }
    }
}
