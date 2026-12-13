using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeHearingObservationsTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovingTheAffiliationKeepsItsWithdrawalKey(bool duplicateFirst)
    {
        var fixture = Report();
        var before = Assert.Single(AssembleeHearingObservations.BuildSnapshot(fixture).Observations.OfType<PositionObservation>());
        var moved = fixture.Affiliations[0] with { Locator = "Annexe 1, paragraphe 6" };
        var duplicate = moved with { Locator = "Annexe 1, paragraphe 9" };
        var result = fixture with
        {
            Affiliations = duplicateFirst ? [duplicate, moved] : [moved, duplicate]
        };
        var after = Assert.Single(AssembleeHearingObservations.BuildSnapshot(result).Observations.OfType<PositionObservation>());

        Assert.Equal(before.Evidence.ExternalId, Assert.Single(AssembleeHearingObservations.DuplicatePositionKeys(result)));
        Assert.Equal(before.Evidence.ExternalId, after.Evidence.ExternalId);
        Assert.Equal(result.Affiliations[0].Locator, after.Evidence.Locator);
        Assert.Equal(AffiliationIdentityRole.Mention, after.AffiliationIdentityRole);
        Assert.Equal("unknown", after.TemporalStatus);
        Assert.Null(after.EffectiveFrom);
        Assert.Null(after.EffectiveTo);
        Assert.Contains(new ObservationWithdrawalKey("document", fixture.Report.HtmlUrl.AbsoluteUri), after.Evidence.WithdrawalKeys!);
    }

    [Fact]
    public void ACorrectedCatalogueDateChangesTheEditionWithoutChangingTheHtmlDigest()
    {
        var fixture = Report();
        var before = AssembleeHearingObservations.BuildSnapshot(fixture);
        var after = AssembleeHearingObservations.BuildSnapshot(fixture with
        {
            Report = fixture.Report with { PublishedAt = new DateTimeOffset(2024, 10, 29, 23, 30, 0, TimeSpan.Zero) }
        });

        Assert.Equal(before.PublicationScope, after.PublicationScope);
        Assert.Equal(before.Document.Sha256, after.Document.Sha256);
        Assert.NotEqual(before.Document.Version, after.Document.Version);
        Assert.Equal(new DateOnly(2024, 10, 30), after.Document.PublishedOn);
        Assert.Equal(after.Document.PublishedOn, Assert.Single(after.Observations.OfType<PositionObservation>()).SourcePublishedOn);
    }

    [Theory]
    [InlineData("paragraphe")]
    [InlineData("liste")]
    public void ReviewedCorrectionPreservesOnlyTheSelectedPositionKey(string block)
    {
        var fixture = Report();
        var locator = $"{fixture.Report.Key}#auditions / annexe 1 / {block} 4";
        var previous = fixture.Affiliations[0] with { Locator = locator };
        var sibling = previous with { Role = "membre du conseil" };
        var corrected = previous with
        {
            Organization = "Agence fictive",
            Role = "directeur des affaires publiques",
            Locator = $"{locator} / organisme au paragraphe 3 / note début"
        };
        var result = fixture with { Affiliations = [corrected, sibling] };
        var previousKey = PositionKey(fixture, previous);
        var correctedKey = PositionKey(fixture, corrected);
        var keys = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            AssembleeHearingObservations.MatchCorrections(result, [new(previousKey, correctedKey, locator)]));

        var snapshot = AssembleeHearingObservations.BuildSnapshot(result, "analysis", keys);
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), row => row.Evidence.ExternalId == previousKey);
        Assert.Equal(corrected.Role, position.Title);
        Assert.Equal(corrected.Organization, position.AffiliationOrganizationLabel);
        Assert.Equal(corrected.Locator, position.Evidence.Locator);
        Assert.Contains(new ObservationWithdrawalKey("observation", correctedKey, CarryForward: true), position.Evidence.WithdrawalKeys!);
        Assert.Contains(snapshot.Observations.OfType<PositionObservation>(), row => row.Evidence.ExternalId == PositionKey(fixture, sibling));
        Assert.All(snapshot.Observations.Where(row => row != position), row =>
            Assert.DoesNotContain(row.Evidence.WithdrawalKeys!, key => key.Scope == "observation"));
    }

    [Fact]
    public void CorrectionRequiresTheSamePersonAndAnUnambiguousPrimaryLine()
    {
        var fixture = Report();
        var locator = $"{fixture.Report.Key}#auditions / annexe 1 / paragraphe 4";
        var previous = fixture.Affiliations[0] with { Locator = locator };
        var corrected = previous with { Role = "directeur des affaires publiques" };
        var correction = new AssembleeHearingCorrection(PositionKey(fixture, previous), PositionKey(fixture, corrected), locator);
        var result = fixture with { Affiliations = [corrected] };

        Assert.Null(AssembleeHearingObservations.MatchCorrections(result, [correction with { Locator = locator + "0" }]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result,
            [correction with { PreviousKey = PositionKey(fixture, previous with { RawName = "Lise Bazin" }) }]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result with { Affiliations = [previous, corrected] }, [correction]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result with
        {
            Affiliations = [corrected, corrected with { Locator = locator + "0" }]
        }, [correction]));
    }

    [Fact]
    public void CorrectionsCannotShareAKey()
    {
        var fixture = Report();
        var locator = $"{fixture.Report.Key}#auditions / annexe 1 / paragraphe 4";
        var previous = fixture.Affiliations[0];
        var corrected = previous with { Role = "directeur des affaires publiques", Locator = locator };
        var sibling = corrected with { Role = "membre du conseil" };
        var correction = new AssembleeHearingCorrection(PositionKey(fixture, previous), PositionKey(fixture, corrected), locator);
        var result = fixture with { Affiliations = [corrected, sibling] };

        Assert.Null(AssembleeHearingObservations.MatchCorrections(result, [correction, correction with { CorrectedKey = PositionKey(fixture, sibling) }]));
        Assert.Null(AssembleeHearingObservations.MatchCorrections(result, [correction, correction with
        {
            PreviousKey = PositionKey(fixture, previous with { Role = "administrateur" })
        }]));
    }

    [Fact]
    public void ReviewedRetirementRequiresAnOmittedPositionAndADistinctKey()
    {
        var fixture = Report();
        var previous = fixture.Affiliations[0];
        var retirement = new AssembleeHearingRetirement(PositionKey(fixture, previous), previous.Locator);
        var empty = fixture with { Affiliations = [] };
        var retained = previous with { Role = "membre du conseil" };
        var result = fixture with { Affiliations = [retained] };

        Assert.True(AssembleeHearingObservations.MatchRetirements(empty, [retirement], null));
        Assert.True(AssembleeHearingObservations.MatchRetirements(result, [retirement], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture, [retirement], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [retirement, retirement], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result,
            [retirement with { PreviousKey = "another-report" + retirement.PreviousKey }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result,
            [retirement with { Locator = retirement.Locator + " / note 1" }], null));

        var correction = new AssembleeHearingCorrection(retirement.PreviousKey, PositionKey(fixture, retained), retained.Locator);
        var mapping = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            AssembleeHearingObservations.MatchCorrections(result, [correction]));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [retirement], mapping));
    }

    [Fact]
    public void ReviewedSplitKeepsTwoNaturalKeysAndSharesOnlyTheFormerWithdrawalKey()
    {
        var fixture = Report();
        var previous = fixture.Affiliations[0];
        var first = previous with { Role = "juriste", Locator = previous.Locator + " / organisme au paragraphe 3" };
        var second = previous with { Role = "membre du conseil", Organization = "Agence fictive" };
        var result = fixture with { Affiliations = [first, second] };
        var successors = new[] { PositionKey(fixture, first), PositionKey(fixture, second) };
        var split = new AssembleeHearingRetirement(PositionKey(fixture, previous), previous.Locator, successors);

        Assert.True(AssembleeHearingObservations.MatchRetirements(result, [split], null));
        var snapshot = AssembleeHearingObservations.BuildSnapshot(result, "analysis", retirements: [split]);
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(successors, positions.Select(position => position.Evidence.ExternalId));
        Assert.All(positions, position => Assert.Equal(
            new ObservationWithdrawalKey("observation", split.PreviousKey, CarryForward: false),
            Assert.Single(position.Evidence.WithdrawalKeys!, key => key.Scope == "observation")));
        Assert.All(snapshot.Observations.Where(observation => observation is not PositionObservation), row =>
            Assert.DoesNotContain(row.Evidence.WithdrawalKeys!, key => key.Scope == "observation"));
    }

    [Fact]
    public void ReviewedSplitRejectsAmbiguousSuccessorsAndConflictingDecisions()
    {
        var fixture = Report();
        var previous = fixture.Affiliations[0];
        var first = previous with { Role = "juriste" };
        var second = previous with { Role = "membre du conseil" };
        var firstKey = PositionKey(fixture, first);
        var secondKey = PositionKey(fixture, second);
        var result = fixture with { Affiliations = [first, second] };
        var split = new AssembleeHearingRetirement(PositionKey(fixture, previous), previous.Locator, [firstKey, secondKey]);

        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split with { Locator = previous.Locator + "0" }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split with { Successors = [firstKey, firstKey] }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split with { Successors = [firstKey] }], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture with { Affiliations = [first, first, second] }, [split], null));
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture with { Affiliations = [first] }, [split], null));
        var anotherPerson = second with { RawName = "Lise Bazin" };
        Assert.False(AssembleeHearingObservations.MatchRetirements(fixture with { Affiliations = [first, anotherPerson] },
            [split with { Successors = [firstKey, PositionKey(fixture, anotherPerson)] }], null));

        var anotherPreviousKey = PositionKey(fixture, previous with { Role = "administrateur" });
        var correction = new AssembleeHearingCorrection(anotherPreviousKey, firstKey, previous.Locator);
        var corrections = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            AssembleeHearingObservations.MatchCorrections(result, [correction]));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split], corrections));
        Assert.False(AssembleeHearingObservations.MatchRetirements(result, [split, split with { PreviousKey = anotherPreviousKey }], null));
    }

    [PostgreSqlFact]
    public async Task ReviewedSplitResolvesOnePersonUntilTheParentIsWithdrawn()
    {
        var fixture = Report();
        var previous = Assert.Single(fixture.Affiliations);
        var first = previous with { Role = "juriste" };
        var second = previous with { Role = "membre du conseil", Organization = "Agence fictive", Locator = previous.Locator + " / note 1" };
        var extraRole = first with { Role = "membre du comité" };
        var otherPrevious = previous with { Organization = second.Organization };
        var otherFirst = first with { Role = "secrétaire" };
        var otherSecond = second with { Role = "trésorier" };
        var otherExtraRole = first with { Role = "membre du collège" };
        var unreviewed = first with { Organization = "Bureau fictif" };
        var successors = new[] { first, second, extraRole }.Select(role => PositionKey(fixture, role)).ToArray();
        AssembleeHearingRetirement[] splits =
        [
            new(PositionKey(fixture, previous), previous.Locator, successors),
            new(PositionKey(fixture, otherPrevious), otherPrevious.Locator,
                new[] { otherFirst, otherSecond, otherExtraRole }.Select(role => PositionKey(fixture, role)).ToArray())
        ];
        var parentKeys = splits.Select(split => split.PreviousKey).ToArray();
        var revised = AssembleeHearingObservations.BuildSnapshot(fixture with
        {
            Document = fixture.Document with { CollectedAt = "2024-11-02T10:01:00Z" },
            Affiliations = [otherFirst, first, otherSecond, second, otherExtraRole, extraRole, unreviewed]
        }, "reviewed-split-test", retirements: splits);

        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_assembly_split_" + Guid.NewGuid().ToString("N"),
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
            var snapshots = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var maintenance = new CanonicalMaintenance(dataSource, projection, NullLogger<CanonicalMaintenance>.Instance);
            var source = revised.Source;

            async Task<Guid> PublishAsync(ObservationSnapshot snapshot)
            {
                var accepted = await snapshots.AcceptAsync(snapshot, token);
                Assert.Equal("accepted", accepted.Outcome);
                var batch = accepted.BatchId!.Value;
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, source, accepted.Revision), token);
                return batch;
            }

            var batch = await PublishAsync(AssembleeHearingObservations.BuildSnapshot(fixture with { Affiliations = [previous, otherPrevious] }));
            // These are the archived markers written by reviewed split admission.
            foreach (var split in splits)
            {
                var retired = $"assembly-hearing-retirement:{revised.Document.Sha256}:{split.PreviousKey}";
                await connection.ExecuteAsync("""
                    INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id, carry_forward)
                    SELECT parent.id, 'observation', marker, false
                    FROM ingestion.observation AS parent CROSS JOIN unnest(@markers) AS marker
                    WHERE (parent.batch_id, parent.external_id) = (@batch, @PreviousKey);
                    INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@source, 'observation', @retired);
                    """, new
                    {
                        batch, split.PreviousKey, source, retired,
                        markers = split.Successors!.Select(key => $"assembly-hearing-split:{revised.Document.Sha256}:{key}")
                            .Append(retired).ToArray()
                    });
            }
            await PublishAsync(revised);

            var positions = (await connection.QueryAsync<(string Key, Guid Person, Guid Organization)>(
                "SELECT external_id, person_id, organization_id FROM read_model.position WHERE source = @source", new { source }))
                .ToDictionary(position => position.Key);
            Assert.Equal(7, positions.Count);
            Assert.Equal(positions[successors[0]].Person, positions[successors[2]].Person);
            Assert.NotEqual(positions[successors[0]].Organization, positions[successors[1]].Organization);
            var firstPerson = positions[successors[0]].Person;
            var secondPerson = positions[successors[1]].Person;
            Assert.NotEqual(firstPerson, secondPerson);
            // Both reviewed groups name the same people and prefer opposite anchors.
            var anchor = new[] { firstPerson, secondPerson }.Min();
            var alias = anchor == firstPerson ? secondPerson : firstPerson;
            var unrelated = positions[PositionKey(fixture, unreviewed)].Person;

            Task<Guid> AnchorAsync(Guid person, NpgsqlTransaction? transaction = null) => connection.QuerySingleAsync<Guid>(
                "SELECT read_model.identity_anchor(@person)", new { person }, transaction);
            const string proofCount = "SELECT count(*) FROM read_model.reviewed_assembly_hearing_identity_proof";
            Assert.Equal(1, await connection.ExecuteScalarAsync<long>(proofCount));
            Assert.Equal(anchor, await AnchorAsync(alias));
            Assert.Equal(unrelated, await AnchorAsync(unrelated));
            Assert.True(await maintenance.RebuildAsync(source, token));
            Assert.Equal(anchor, await AnchorAsync(alias));

            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await connection.ExecuteAsync("""
                    INSERT INTO knowledge.identity_publication_link (alias_id, canonical_id, method)
                    VALUES (@anchor, @unrelated, 'official_position_affiliation')
                    """, new { anchor, unrelated }, transaction);
                Assert.Equal(0, await connection.ExecuteScalarAsync<long>(proofCount, transaction: transaction));
                Assert.Equal(1, await connection.ExecuteScalarAsync<long>(
                    "SELECT count(*) FROM read_model.reviewed_assembly_hearing_decision_proof", transaction: transaction));
                await AssemblyHearingIdentityProjection.RefreshAsync(connection, transaction, source, fixture.Report.Key, token);
                Assert.Equal(0, await connection.ExecuteScalarAsync<long>("""
                    SELECT count(*) FROM knowledge.identity_candidate
                    WHERE method = 'reviewed_assembly_hearing_split' AND state = 'confirmed'
                    """, transaction: transaction));
                await transaction.RollbackAsync(token);
            }

            var roleKey = await connection.QuerySingleAsync<string>("""
                SELECT observed.external_id FROM read_model.reviewed_assembly_hearing_identity_proof AS proof
                JOIN ingestion.observation AS observed ON observed.id = CASE WHEN proof.canonical_id = @firstPerson
                    THEN proof.canonical_observation_id ELSE proof.alias_observation_id END
                """, new { firstPerson });
            await maintenance.WithdrawAsync(source, "observation", roleKey, token);
            Assert.Equal(1, await connection.ExecuteScalarAsync<long>(proofCount));
            Assert.Equal(anchor, await AnchorAsync(alias));

            // Make the withdrawal visible before the maintenance path reevaluates decisions.
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await connection.ExecuteAsync("""
                    INSERT INTO ingestion.withdrawal (source, scope, external_id)
                    SELECT @source, 'observation', parent_key FROM unnest(@parentKeys) AS parent_key
                    """, new { source, parentKeys }, transaction);
                Assert.Equal(alias, await AnchorAsync(alias, transaction));
                await transaction.RollbackAsync(token);
            }
            foreach (var parentKey in parentKeys)
                await maintenance.WithdrawAsync(source, "observation", parentKey, token);
            Assert.Equal(0, await connection.ExecuteScalarAsync<long>(proofCount));
            Assert.Equal(alias, await AnchorAsync(alias));
            Assert.Equal(PositionKey(fixture, unreviewed), await connection.QuerySingleAsync<string>(
                "SELECT external_id FROM read_model.position WHERE source = @source", new { source }));
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    [PostgreSqlFact]
    public async Task ImportWaitsForAuthorizationAndPublishesOnlyTheResponsesEdition()
    {
        const string key = "AVISANR5L17B0101";
        const string source = AssembleeHearingConnector.Source;
        const string selector = "2024-10-16/" + key;
        const string html = """
            <!DOCTYPE html><html lang="fr-FR"><head><meta charset="utf-8"></head><body>
            <div class="assnatSection1">
                <p>N°&nbsp;<span>101</span></p><p>ASSEMBLÉE NATIONALE</p><p>DIX-SEPTIÈME LÉGISLATURE</p>
                <p>Enregistré à la Présidence de l’Assemblée nationale<br>le 16 octobre 2024</p><p>AVIS</p>
            </div>
            <div class="assnatSection2">
                <p><a id="hearing"></a><strong>Annexe n° 2 :liste des personnes auditionnées par le rapporteur</strong></p>
                <p class="assnatANAnnexe">&nbsp;</p>
                <p class="assnatANTexte"><strong>Ministère fictif :</strong></p>
                <p class="assnatANTexte">– M. Paul Martin, chef de la mission des conventions ;</p>
            </div>
            </body></html>
            """;
        var fixture = Report();
        var report = fixture.Report with { Key = key };
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_assembly_import_" + Guid.NewGuid().ToString("N"),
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
            using var handler = new HearingImportFixture(report, html);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton(dataSource);
            services.AddSingleton<IdentityProjection>();
            CanonicalHost.RegisterEnrichment(services);
            CanonicalHost.RegisterImports(services);
            services.AddSingleton<IHttpClientFactory>(handler);
            await using var provider = services.BuildServiceProvider();
            var imports = provider.GetRequiredService<CanonicalImports>();
            var projection = provider.GetRequiredService<IdentityProjection>();
            var maintenance = new CanonicalMaintenance(dataSource, projection, NullLogger<CanonicalMaintenance>.Instance);
            var analysis = provider.GetRequiredService<AssembleeHearingAnalysisEnrichment>();
            var enrichment = provider.GetRequiredService<CanonicalEnrichment>();

            Task<IEnumerable<(long Id, string Locator)>> PublicProofsAsync() => connection.QueryAsync<(long, string)>(
                """
                SELECT observed.id, observed.locator FROM ingestion.public_observation AS observed
                JOIN ingestion.position_observation AS position ON position.observation_id = observed.id
                JOIN ingestion.batch AS batch ON batch.id = observed.batch_id
                JOIN knowledge.scope_projection AS published
                    ON (published.source, published.scope, published.revision) =
                       (batch.source, batch.publication_scope, batch.revision)
                WHERE batch.source = @source
                """, new { source });

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(html)));
            var locator = $"{key}#hearing / annexe 1 / paragraphe 3";
            var legacy = new AssembleeHearingReportRead(report, fixture.Document with
            {
                Url = report.HtmlUrl.AbsoluteUri,
                ExternalId = key,
                Sha256 = sha256
            }, [new("Ministère fictif", "Paul Martin", "chef de la mission des conventions", locator,
                "– M. Paul Martin, chef de la mission des conventions ;")]);
            var initial = await provider.GetRequiredService<SnapshotStore>()
                .AcceptAsync(AssembleeHearingObservations.BuildSnapshot(legacy), token);
            Assert.Equal("accepted", initial.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(initial.BatchId!.Value, source, initial.Revision), token);
            var proof = Assert.Single(await PublicProofsAsync());
            Assert.Equal(locator, proof.Locator);

            await connection.ExecuteAsync("""
                WITH observed AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    SELECT d.source, d.external_id, 'observed-edition:' || @Contract, d.producer, d.title, d.url,
                           d.license, d.collected_at, d.sha256
                    FROM ingestion.batch AS b JOIN ingestion.document AS d ON d.id = b.document_id
                    WHERE b.id = @BatchId
                    RETURNING id
                )
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, outcome, next_attempt_at)
                SELECT @source, @key, id, 0, 'transfer-pending', NULL FROM observed
                """, new { source, key, initial.BatchId, AssembleeHearingAnalysisEnrichment.Contract });

            var schedule = new CollectionSchedule(source, selector, source, TimeSpan.FromDays(1));
            var schedules = new CollectionScheduleStore(dataSource);
            await schedules.SeedAsync([schedule], token);
            var lease = Assert.IsType<CollectionLease>(
                await schedules.ClaimAsync([schedule], TimeSpan.FromMinutes(1), 10, token));
            var staged = await imports.ImportAsync(source, selector, token, lease);
            Assert.Equal("analysis-queued", staged.Outcome);
            Assert.True(await schedules.CompleteAsync(lease, new(staged.Outcome, null, null, null), token));
            Assert.NotNull(Assert.Single(await schedules.StatusAsync(token)).LastSucceededAt);
            Assert.Equal("transfer-pending", await RunAsync());
            Assert.Equal(0, handler.ResponsesRequests);
            Assert.Equal("preserved-current-edition", (await imports.ImportAsync(source, selector, token)).Outcome);
            Assert.Equal(1, handler.HtmlRequests);
            Assert.Equal(proof, Assert.Single(await PublicProofsAsync()));

            configuration["Canonical:MobilityReadingPilot:Region"] = "Global";
            configuration["Canonical:MobilityReadingPilot:ProjectId"] = "proj_assembly_fixture";
            configuration["OPENAI_API_KEY"] = "fixture";
            const string approvals = "Canonical:AssemblyReading:Authorizations:0:";
            configuration[approvals + "Report"] = key;
            configuration[approvals + "ApprovedSha256"] = sha256;
            configuration[approvals + "TransferAuthorization"] = "Extraits fictifs";
            configuration[approvals + "Anchor"] = "hearing";
            configuration[approvals + "Paragraphs:0"] = "2";
            configuration[approvals + "Paragraphs:1"] = "3";
            await connection.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = now() WHERE kind = @source",
                new { source });

            var queue = provider.GetRequiredService<EnrichmentQueue>();
            var claim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(source, source, token));
            Assert.Equal("superseded", (await analysis.ObserveAsync(claim, token)).Outcome);
            var delayed = AssembleeHearingObservations.ReadDocument(report, legacy.Document, "delayed");
            Assert.Equal("superseded", await provider.GetRequiredService<DocumentAnalysisStore>().QueueDocumentAsync(
                source, delayed, [delayed.Url], SHA256.HashData("delayed"u8), null, token, claim: claim));
            Assert.False(await queue.FinishAsync(claim, "superseded", token));
            Assert.Equal(0, handler.ResponsesRequests);
            Assert.Equal("documented", await RunAsync());
            Assert.Equal(1, handler.ResponsesRequests);
            var accepted = await connection.QuerySingleAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source, revision, contract_version AS "ContractVersion"
                FROM events.event_journal WHERE source = @source AND revision > @Revision
                """, new { source, initial.Revision });
            await projection.ProjectAsync(accepted, token);
            Assert.Equal(locator + " / organisme au paragraphe 2", Assert.Single(await PublicProofsAsync()).Locator);

            await maintenance.WithdrawAsync(source, "document", report.HtmlUrl.AbsoluteUri, token);
            Assert.Equal("withdrawn", (await imports.ImportAsync(source, selector, token)).Outcome);
            Assert.Equal(3, handler.HtmlRequests);
            Assert.Equal(1, handler.ResponsesRequests);
            Assert.Empty(await PublicProofsAsync());

            Task<string?> RunAsync() => enrichment.RunOneAsync(analysis, EnrichmentExecution.Worker, token);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private sealed class HearingImportFixture(AssembleeHearingReport report, string html)
        : HttpMessageHandler, IHttpClientFactory
    {
        private readonly byte[] catalogue = CreateCatalogue(report);

        public int HtmlRequests { get; private set; }
        public int ResponsesRequests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content;
            if (request.RequestUri == AssembleeHearingConnector.CatalogueUrl)
            {
                content = new ByteArrayContent(catalogue);
            }
            else if (request.RequestUri?.AbsoluteUri == "https://api.openai.com/v1/responses")
            {
                ResponsesRequests++;
                const string result = """
                    {"affiliations":[{"person":"Paul Martin","role":"chef de la mission des conventions",
                    "organization":"Ministère fictif","paragraph":3,"organization_paragraph":2}]}
                    """;
                var response = JsonSerializer.Serialize(new
                {
                    id = "resp_assembly_fixture",
                    status = "completed",
                    output = new[]
                    {
                        new { type = "message", role = "assistant", status = "completed",
                            content = new[] { new { type = "output_text", text = result } } }
                    },
                    usage = new { input_tokens = 100, output_tokens = 25, input_tokens_details = new { cached_tokens = 0 } }
                });
                content = new StringContent(response, Encoding.UTF8, "application/json");
            }
            else
            {
                Assert.Equal(report.HtmlUrl, request.RequestUri);
                HtmlRequests++;
                content = new StringContent(html, Encoding.UTF8, "text/html");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }

        private static byte[] CreateCatalogue(AssembleeHearingReport report)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = zip.CreateEntry($"json/document/{report.Key}.json").Open();
                JsonSerializer.Serialize(entry, new
                {
                    document = new
                    {
                        uid = report.Key,
                        classification = new { type = new { code = "AVIS" } },
                        titres = new { titrePrincipal = report.Title },
                        cycleDeVie = new
                        {
                            chrono = new
                            {
                                dateDepot = "2024-10-16T00:00:00.000+02:00",
                                datePublicationWeb = report.PublishedAt?.ToString("O")
                            }
                        }
                    }
                });
            }
            return memory.ToArray();
        }
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"{DatabaseVariable} absent.";
        }
    }

    private static string PositionKey(AssembleeHearingReportRead fixture, AssembleeHearingAffiliation affiliation) =>
        Assert.Single(AssembleeHearingObservations.BuildSnapshot(fixture with { Affiliations = [affiliation] })
            .Observations.OfType<PositionObservation>()).Evidence.ExternalId;

    private static AssembleeHearingReportRead Report()
    {
        const string key = "AVISANR5L17B0101-tI";
        var report = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16),
            new DateTimeOffset(2024, 10, 31, 21, 20, 0, TimeSpan.FromHours(1)));
        var document = new SourceDocument("fixture:hearing", "Assemblée nationale", "Avis parlementaires", key,
            report.HtmlUrl.AbsoluteUri, report.Title, "2024-11-02T10:00:00Z", null, $"{key}.html", "Licence ouverte", new string('a', 64));
        return new AssembleeHearingReportRead(report, document,
            [new("Atelier fictif", "Gaël d’Arcy", "responsable des affaires publiques", "Annexe 1, paragraphe 4", "M. Gaël d’Arcy, responsable des affaires publiques")]);
    }
}
