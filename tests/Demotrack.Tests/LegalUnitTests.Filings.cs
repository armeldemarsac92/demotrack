using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class LegalUnitTests
{
    [PostgreSqlFact]
    public Task DesDepotsHistoriquesAppuientUneUniteDejaInscrite() => AppuisHistoriques(registerFirst: true);

    [PostgreSqlFact]
    public Task DesDepotsHistoriquesAppuientUneUniteInscritePlusTard() => AppuisHistoriques(registerFirst: false);

    private static Task AppuisHistoriques(bool registerFirst) => WithDatabase(async (dataSource, db) =>
    {
        const string siren = "123456782";
        const string source = "annual-filings";
        const string registry = "civil-register";
        var projection = new IdentityProjection(dataSource);
        var store = new SnapshotStore(dataSource);
        var register = new OrganizationObservation(
            new("folio", "registre, folio 49", "official_record", null, []), "unit",
            "Atelier fictif", "legal_unit", "unknown", null, [], [$"siren:{siren}"], SirenEvidence: SirenEvidence.Register)
        { IdentifierOrigin = new("autorite:registre", "folio", true) };
        Task<Guid> Register() => PublishAsync(db, projection, registry,
            Document(registry, 1, "https://registre.example.test/unite"), register, siren);

        OrganizationFiling Filing(int year, int revision, int day, string name)
        {
            var key = $"accounts-{year}";
            var publishedOn = new DateOnly(year + 1, 4, day);
            var receipt = Document(source, day, $"https://accounts.example.test/{key}");
            var document = receipt with
            {
                ExternalId = key,
                Version = revision.ToString(),
                PublishedOn = publishedOn,
                PublicKey = source + ":" + receipt.Sha256
            };
            var observation = new OrganizationObservation(
                new("deposit:" + key, $"Exercice {year}, version {revision}", "official_record", publishedOn, [],
                    SourceRecordId: key, DocumentAliases: [key], CarryWithdrawal: key),
                "declarant:" + siren, name, "legal_unit", "unknown", null, [], [$"siren:{siren}"],
                SirenEvidence: SirenEvidence.Attestation)
            { IdentifierOrigin = new("declarant:siren:" + siren, key, true) };
            var closing = new DateOnly(year, 12, revision == 0 ? 31 : 30);
            return new(document, observation, revision)
            {
                Closure = new(closing, "day", FormattableString.Invariant($"{closing:yyyy-MM-dd}"), "$.dateCloture"),
                DepositType = "Comptes annuels"
            };
        }

        var first = Filing(2024, 0, 1, "Atelier déclaré");
        var second = Filing(2023, 0, 2, "Atelier ancien");
        var corrected = Filing(2024, 1, 3, "Atelier déclaré");
        long projected = 0;
        async Task<SnapshotResult> Accept(params OrganizationFiling[] readings)
        {
            var result = await HistoricalFilings.AcceptAsync(dataSource, source, readings, default);
            Assert.Equal("accepted", result.Outcome);
            return result;
        }
        async Task Project(SnapshotResult accepted)
        {
            var batches = (await db.QueryAsync<(Guid Id, long Revision)>("""
                SELECT id, revision FROM ingestion.batch WHERE source = @source AND revision > @projected ORDER BY revision
                """, new { source, projected })).ToArray();
            // Exercise delivery in both orders, independent of the order of native publication.
            foreach (var batch in registerFirst ? batches : batches.Reverse())
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch.Id, source, batch.Revision), default);
            projected = accepted.Revision;
        }

        var earlyUnit = registerFirst ? await Register() : (Guid?)null;
        await Project(await Accept(first, second));
        var alias = await db.QuerySingleAsync<Guid>("""
            SELECT id FROM knowledge.identity WHERE source = @source AND kind = 'organization'
            """, new { source });
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (!registerFirst)
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(alias))).StatusCode);
        var unit = earlyUnit ?? await Register();
        var direct = $"/api/canonical/legal-units/{siren}";

        async Task<string> AssertProof(OrganizationFiling filing)
        {
            var revision = await db.QuerySingleAsync<long>("""
                SELECT b.revision FROM ingestion.filing_edition f
                JOIN ingestion.batch b ON b.id = f.batch_id
                WHERE f.source = @source AND f.record_key = @key AND f.native_revision = @nativeRevision
                """, new { source, key = filing.Document.ExternalId, nativeRevision = filing.Revision });
            var reference = CanonicalReads.Reference("organization", source, revision, filing.Observation.Evidence.ExternalId)!;
            var proof = await http.GetFromJsonAsync<JsonElement>("/api/canonical/sources/" + reference);
            Assert.Equal(filing.Document.Sha256, proof.GetProperty("sha256").GetString());
            Assert.Equal(filing.Observation.Evidence.Locator, proof.GetProperty("locator").GetString());
            Assert.Equal(filing.Document.PublishedOn, DateOnly.Parse(proof.GetProperty("publishedAt").GetString()!));
            Assert.Equal(filing.Closure, proof.GetProperty("closure").Deserialize<FilingClosure>(JsonSerializerOptions.Web));
            Assert.Equal(filing.DepositType, proof.GetProperty("depositType").GetString());
            return reference;
        }

        async Task AssertSupports(params OrganizationFiling[] expected)
        {
            var proofs = (await db.QueryAsync<(string Key, string Sha256)>("""
                SELECT doc.external_id, doc.sha256 FROM knowledge.legal_unit_support support
                JOIN ingestion.document doc ON doc.id = support.document_id
                WHERE support.siren = @siren ORDER BY doc.external_id
                """, new { siren })).ToArray();
            Assert.Equal(expected.OrderBy(item => item.Document.ExternalId)
                .Select(item => (item.Document.ExternalId, item.Document.Sha256)).ToArray(), proofs);
            var identities = (await db.QueryAsync<Guid>("""
                SELECT DISTINCT entity_id FROM knowledge.direct_organization_siren WHERE source = @source
                """, new { source })).ToArray();
            Assert.Equal(expected.Length == 0 ? [] : new[] { alias }, identities);
            if (expected.Length == 0)
            {
                foreach (var route in new[] { Path(alias), direct, $"/api/canonical/entities/{unit}", $"/api/canonical/entities/{alias}" })
                    Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(route)).StatusCode);
                return;
            }
            var displayed = expected.MaxBy(item => item.Document.PublishedOn)!;
            foreach (var id in new[] { alias, unit })
            {
                var entity = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}");
                Assert.Equal(alias, entity.GetProperty("id").GetGuid());
                Assert.Equal(displayed.Observation.DisplayName, entity.GetProperty("name").GetString());
            }
            var record = await http.GetFromJsonAsync<JsonElement>(direct);
            Assert.Equal(unit, record.GetProperty("entityId").GetGuid());
            Assert.Equal("O", record.GetProperty("diffusionStatus").GetString());
            var match = await http.GetFromJsonAsync<JsonElement>(Path(alias));
            Assert.Equal(record.GetRawText(), match.GetProperty("legalUnit").GetRawText());
            var proof = match.GetProperty("identifierProof");
            Assert.Equal(alias, proof.GetProperty("organizationId").GetGuid());
            Assert.Equal("identity", proof.GetProperty("relation").GetString());
            var selected = Assert.Single(expected, item => item.Document.Sha256 == proof.GetProperty("documentSha256").GetString());
            Assert.Equal(selected.Document.Url, proof.GetProperty("documentUrl").GetString());
            await AssertPublishedProofAsync(http, proof.GetProperty("sourceReference").GetString(),
                selected.Document.Sha256, selected.Observation.Evidence.Locator);
            foreach (var item in expected)
                await AssertProof(item);
        }

        await AssertSupports(first, second);
        var registerProof = (await http.GetFromJsonAsync<JsonElement>(direct)).GetProperty("proof")
            .GetProperty("sourceReference").GetString();
        var secondaryUrl = "/api/sources/" + second.Document.PublicKey;
        var secondary = await http.GetFromJsonAsync<JsonElement>(secondaryUrl);
        Assert.Equal(second.Document.Sha256, secondary.GetProperty("sha256").GetString());
        var originalProof = await AssertProof(first);
        var secondProof = await AssertProof(second);

        // Historical receipts have no typed closure until a lawful, identical reading.
        await db.ExecuteAsync("""
            UPDATE ingestion.filing_edition
            SET closing_date = NULL, closing_precision = NULL, closing_raw = NULL, closing_locator = NULL, deposit_type = NULL
            WHERE source = @source AND record_key = @key
            """, new { source, key = first.Document.ExternalId });
        var historical = await http.GetFromJsonAsync<JsonElement>("/api/canonical/sources/" + originalProof);
        Assert.Equal(JsonValueKind.Null, historical.GetProperty("closure").ValueKind);
        Assert.Equal("unchanged", (await HistoricalFilings.AcceptAsync(dataSource, source, [first], default)).Outcome);
        Assert.Equal(originalProof, await AssertProof(first));

        var current = await Accept(corrected);
        // Admission removes the superseded exercise's current support immediately.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + originalProof)).StatusCode);
        await AssertSupports(second);
        await Project(current);
        await AssertSupports(corrected, second);
        var correctedProof = await AssertProof(corrected);
        var closingDates = (await db.QueryAsync<(long Revision, DateOnly Date)>("""
            SELECT native_revision, closing_date FROM ingestion.filing_edition
            WHERE source = @source AND record_key = @key ORDER BY native_revision
            """, new { source, key = first.Document.ExternalId })).ToArray();
        Assert.Equal([(0L, first.Closure!.Date), (1L, corrected.Closure!.Date)], closingDates);
        var replay = await HistoricalFilings.AcceptAsync(dataSource, source,
            [first with { Document = first.Document with { CollectedAt = DateTimeOffset.UtcNow } }], default);
        Assert.Equal("preserved-current-edition", replay.Outcome);
        Assert.Equal(current.Revision, replay.Revision);
        Assert.True(await projection.RebuildAsync(source, default));
        await AssertSupports(corrected, second);

        await store.WithdrawAsync(source, "document", first.Document.ExternalId, default);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + correctedProof)).StatusCode);
        await AssertSupports(second);
        var revoked = Filing(2023, 1, 4, "Atelier ancien") with { Revoked = true };
        var cancellation = await Accept(revoked);
        Assert.Null(await db.QuerySingleAsync<DateOnly?>("""
            SELECT closing_date FROM ingestion.filing_edition
            WHERE source = @source AND record_key = @key AND active
            """, new { source, key = revoked.Document.ExternalId }));
        await AssertSupports();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + registerProof)).StatusCode);
        await Project(cancellation);
        await AssertSupports();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + secondProof)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(secondaryUrl)).StatusCode);
    });
}
