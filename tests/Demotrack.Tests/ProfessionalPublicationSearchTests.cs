using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ProfessionalPublicationSearchTests
{
    [PostgreSqlFact]
    public Task ChangedLeadAndWithdrawnEvidenceReopenOnlyTheRelevantWork() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateTime.UtcNow.Date;
        await LeadFixtureAsync(db, today.AddDays(-70));
        await using var services = Services(dataSource);
        const string employer = EmployerAffiliationConnector.Source;
        const string catalogue = GroupeSosNewsConnector.Source;
        Assert.Equal("lead-unavailable", await ProfessionalAffiliationSearch.RunAsync(services, employer, async (lead, eligible, token) =>
        {
            Assert.Equal("fixture", lead.RequestKey);
            Assert.True(await eligible(token));
            // Same search text and request key, but a different underlying attestation.
            await db.ExecuteAsync("UPDATE knowledge.qualification_publication_lead SET proofs = ARRAY[1,3]::bigint[]");
            Assert.False(await eligible(token));
            return "no-documentary-claim";
        }, default, requiresWebsite: true));
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, employer,
            (_, _) => Task.FromResult("no-documentary-claim"), default, requiresWebsite: true));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("SELECT documentary_generation FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));

        await db.ExecuteAsync("INSERT INTO knowledge.qualification_publication_evidence (request_key, source) VALUES ('fixture', @catalogue)", new { catalogue });
        Assert.Equal("waiting", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => throw new InvalidOperationException("Dossier déjà documenté"), default));
        Assert.Equal("documented", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        await db.ExecuteAsync("DELETE FROM knowledge.qualification_publication_evidence");
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => Task.FromResult("no-documentary-claim"), default));

        var blockedUntil = DateTimeOffset.UtcNow.AddHours(1);
        Assert.Equal("rate-limited", await ProfessionalAffiliationSearch.RunAsync(services, catalogue,
            (_, _) => throw new PublicationRateLimitedException(blockedUntil), default));
        Assert.Equal("rate-limited", (await ProfessionalPublicationWindows.ImportAsync(services, catalogue, "auto",
            (_, _, _) => throw new InvalidOperationException("Collection pendant la pause fournisseur"), default))?.Outcome);
        Assert.Equal("no-documentary-claim", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        await db.ExecuteAsync("DELETE FROM knowledge.qualification_publication_lead");
        Assert.Equal("waiting", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => throw new InvalidOperationException("Dossier disparu"), default));
        Assert.Equal("lead-unavailable", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        await InsertLeadAsync(db, today.AddDays(-70));
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => Task.FromResult("no-documentary-claim"), default));
    });

    [PostgreSqlFact]
    public Task ArchiveFillsCalendarGapsAroundAnIsolatedDeferredDay() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await LeadFixtureAsync(db, today.AddDays(-80).ToDateTime(TimeOnly.MinValue));
        await using var services = Services(dataSource);
        const string source = FranceInvestStudiesConnector.Source;
        await db.ExecuteAsync("""
            INSERT INTO ingestion.professional_publication_window(source, starts_on, ends_on, complete, attempts)
            VALUES (@source, @today::date - 40, @today::date - 35, true, 0),
                ('groupe-sos-news', @today::date - 34, @today::date - 31, true, 0),
                (@source, @today::date - 33, @today::date - 33, false, 2)
            """, new { source, today = today.ToDateTime(TimeOnly.MinValue) });
        await CollectAsync(-32, -31);
        await CollectAsync(-34, -34);
        await CollectAsync(-71, -41);
        await CollectAsync(-79, -72);
        Assert.Equal("partial", (await ProfessionalPublicationWindows.ImportAsync(services, source, "archive",
            (_, _, _) => throw new InvalidOperationException("Le jour isolé est encore en pause"), default))?.Outcome);
        await db.ExecuteAsync("UPDATE ingestion.professional_publication_window SET checked_at = statement_timestamp() - interval '20 minutes' WHERE NOT complete");
        await CollectAsync(-33, -33);
        Assert.Equal("archive-complete", (await ProfessionalPublicationWindows.ImportAsync(services, source, "archive",
            (_, _, _) => throw new InvalidOperationException("Calendrier complet"), default))?.Outcome);

        async Task CollectAsync(int first, int last)
        {
            var result = await ProfessionalPublicationWindows.ImportAsync(services, source, "archive", (from, through, _) =>
            {
                Assert.Equal((today.AddDays(first), today.AddDays(last)), (from, through));
                return Task.FromResult(true);
            }, default);
            Assert.Equal("catalogue-collected", result?.Outcome);
        }
    });

    [PostgreSqlFact]
    public Task AuthorizedCapturesAwaitingReadingDoNotBlockCollectionOrOtherCaptures() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateTime.UtcNow.Date;
        await LeadFixtureAsync(db, today.AddDays(-70));
        var config = new ConfigurationManager();
        await using var services = Services(dataSource, config);
        const string employer = EmployerAffiliationConnector.Source;
        const string catalogue = GroupeSosNewsConnector.Source;
        const string studies = FranceInvestStudiesConnector.Source;
        var grants = 0;

        foreach (var source in new[] { employer, catalogue })
        {
            await CaptureAsync(source);
            Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, source,
                (_, _) => Task.FromResult("no-documentary-claim"), default));
        }
        await CaptureAsync(catalogue);
        Assert.Equal("transfer-pending", (await ProfessionalPublicationWindows.ImportAsync(services, catalogue, "auto",
            (_, _, _) => Task.FromResult(true), default))?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.professional_publication_window WHERE source = @catalogue AND complete)", new { catalogue }));

        for (var i = 0; i < 21; i++)
            await CaptureAsync(studies);
        var job = EnrichmentCatalog.Publication(ProfessionalPublisher.BuiltIn.Single(p => p.Source == studies));
        Assert.Equal("transfer-pending", await job.Run(services, default));
        Assert.Equal(20, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.enrichment_request q JOIN ingestion.document d ON d.id = q.input_revision
            WHERE d.source = @studies AND q.kind = 'document-admission' AND q.outcome = 'transfer-pending'
                AND q.next_attempt_at > statement_timestamp()
            """, new { studies }));

        // Even when the next scheduled cycle is later than the retry delay, the oldest
        // unserved capture must precede the twenty captures already tried.
        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request q SET next_attempt_at = (
                SELECT min(other.next_attempt_at) + interval '1 millisecond'
                FROM knowledge.enrichment_request other JOIN ingestion.document capture ON capture.id = other.input_revision
                WHERE capture.source = @studies AND other.kind = 'document-admission' AND other.outcome IS NULL)
            FROM ingestion.document d WHERE d.id = q.input_revision AND d.source = @studies
                AND q.kind = 'document-admission' AND q.outcome = 'transfer-pending'
            """, new { studies });
        Assert.Equal("transfer-pending", await job.Run(services, default));
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.enrichment_request q JOIN ingestion.document d ON d.id = q.input_revision
            WHERE d.source = @studies AND q.kind = 'document-facts' AND q.outcome = 'transfer-pending'
            """, new { studies }));
        Assert.Equal("transfer-pending", (await ProfessionalPublicationWindows.ImportAsync(services, studies, "auto",
            (_, _, _) => Task.FromResult(true), default))?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.professional_publication_window WHERE source = @studies AND complete)", new { studies }));

        await db.ExecuteAsync("INSERT INTO knowledge.qualification_publication_evidence (request_key, source) VALUES ('fixture', @catalogue)", new { catalogue });
        await CaptureAsync(employer);
        await ProfessionalAffiliationSearch.RunAsync(services, employer,
            (_, _) => throw new InvalidOperationException("Dossier déjà documenté"), default, requiresWebsite: true);
        Assert.Equal("documented", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        async Task CaptureAsync(string source)
        {
            var externalId = $"fixture-{grants}";
            var url = $"https://example.test/{externalId}";
            var passage = $"Publication fictive {grants}";
            var digest = DocumentExtraction.Digest(passage);
            var grant = ProfessionalPublication.Authorizations + $":{grants++}:";
            config[grant + "Id"] = source + ":" + externalId;
            config[grant + "Sha256"] = digest;
            config[grant + "Reference"] = "fixture-rights";
            config[grant + "MayPublish"] = "true";
            config[grant + "Destination"] = DocumentExtraction.Digest("Global:qualification");
            var document = new SourceDocument("fixture-edition", "Éditeur", "Publication", externalId, url,
                "Publication fictive", "2026-03-20T00:00:00Z", "2026-03-18", "fixture", "Test", digest);
            Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source,
                new(document, [passage], ["paragraphe 1"], [url]), default));
        }
    });

    private static ServiceProvider Services(NpgsqlDataSource dataSource, IConfiguration? config = null) => new ServiceCollection().AddSingleton(dataSource)
        .AddSingleton<IConfiguration>(config ?? new ConfigurationManager()).AddSingleton(TimeProvider.System)
        .AddSingleton(new DocumentExtraction(dataSource, null)).BuildServiceProvider();

    // Exercise the scheduler against live SQL views without constructing an unrelated registry/career dataset.
    private static async Task LeadFixtureAsync(NpgsqlConnection db, DateTime after)
    {
        await db.ExecuteAsync("""
            CREATE TABLE knowledge.qualification_publication_lead AS SELECT * FROM knowledge.professional_publication_lead WITH NO DATA;
            CREATE OR REPLACE VIEW knowledge.professional_publication_lead AS SELECT * FROM knowledge.qualification_publication_lead;
            CREATE TABLE knowledge.qualification_publication_evidence AS SELECT * FROM knowledge.professional_publication_evidence WITH NO DATA;
            CREATE OR REPLACE VIEW knowledge.professional_publication_evidence AS SELECT * FROM knowledge.qualification_publication_evidence;
            CREATE OR REPLACE VIEW knowledge.professional_publication_stock AS
                SELECT DISTINCT request_key FROM knowledge.qualification_publication_evidence;
            """);
        await InsertLeadAsync(db, after);
    }

    private static Task InsertLeadAsync(NpgsqlConnection db, DateTime after) => db.ExecuteAsync("""
        INSERT INTO knowledge.qualification_publication_lead (request_key,siren,employer_name,website_origin,given_name,family_name,after_on,document_id,proofs)
        VALUES ('fixture','123456789','Société Exemple','https://example.test/','Alix','Exemple',@after::date,1,ARRAY[1,2]::bigint[])
        """, new { after });
}
