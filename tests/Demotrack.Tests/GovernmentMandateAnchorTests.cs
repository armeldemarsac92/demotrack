using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class GovernmentMandateAnchorTests
{
    [PostgreSqlFact]
    public Task GovernmentDossierReorientsExistingMandateSummary() => CheckAnchorAsync(summaryFirst: true);

    [PostgreSqlFact]
    public Task MandateSummaryUsesExistingGovernmentAnchor() => CheckAnchorAsync(summaryFirst: false);

    private static Task CheckAnchorAsync(bool summaryFirst) => WithDatabase(async (database, db) =>
    {
        const string declaration = "dossier", notice = "notice", directory = "annuaire", official = "publication";
        const string role = "Ministre des archives", ministry = "Ministère des archives", chamber = "Chambre fictive";
        const string text = "JORFTEXT999999999991", article = "JORFARTI999999999992";
        const string reference = "https://www.legifrance.gouv.fr/jorf/id/" + text;
        var start = new DateOnly(2025, 1, 2);
        var observed = start.AddDays(1);
        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);
        ObservationEvidence Proof(string key) => new(key, "Repère " + key, "official_record", observed, []);
        PersonObservation Person(ObservationEvidence evidence) => new(evidence with { ExternalId = "person" }, "person", "Alix", "Exemple");
        OrganizationObservation Office(ObservationEvidence evidence) => new(evidence with { ExternalId = "office" },
            "office", ministry, "public_body", "public", null, [], []);
        OrganizationObservation Chamber(string key, bool summary) => new(Proof(key), key, chamber,
            summary ? "documented_organization" : "parliamentary_chamber", "public", null, [], [], RegistryAuthority: !summary);
        PositionObservation Term(string key, string organization, bool summary) => new(Proof(key), "person", organization,
            "Mandat parlementaire", summary ? "parliamentary_mandate_summary" : "parliamentary_mandate", "ended",
            new DateOnly(2012, 1, 1), new DateOnly(2017, 1, 1), EffectiveFromPrecision: "day", EffectiveToPrecision: "day");
        var filing = new ObservationEvidence("filing", "Déclaration", "declaration", null, [], SourceRecordId: "filing");
        var assignment = Proof("assignment") with { References = [reference] };
        var appointment = Proof("appointment") with { AssertionKind = "official_decision", ObservedOn = start, References = [reference] };

        await Publish(declaration, 'a', [Person(Proof("person")), Office(filing),
            new DeclarationObservation(filing, "person", "filing", "1", "DI", null, null),
            new PositionObservation(filing with { ExternalId = "declared-mandate", Locator = "Déclaration/mandat" },
                "person", "office", role, "public_mandate", "unknown", start, EffectiveFromPrecision: "day"),
            Chamber("register-chamber", false), Term("term", "register-chamber", false)]);
        var declarant = await Holder(declaration);
        if (summaryFirst)
        {
            await PublishNotice();
            await CheckSummary(declarant, await Holder(notice));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.independent_person_anchor"));
        }

        await Publish(directory, 'b', [Person(assignment), Office(assignment),
            new PositionObservation(assignment, "person", "office", role, "administrative_assignment", "observed_current", start,
                EffectiveFromPrecision: "day")]);
        await Publish(official, 'c', [Person(appointment),
            new NominalDecisionObservation(appointment, "person", "nomination", text, article, "Décret fictif",
                $"Alix Exemple est nommée {role}.", start, start, start, GovernmentRole: role, IdentifierAuthority: "jorf")], scoped: true);
        var anchor = await Holder(directory);
        var appointed = await Holder(official);
        if (!summaryFirst)
            await PublishNotice();
        var alias = await Holder(notice);

        var dossier = Assert.Single(await db.QueryAsync<(Guid Canonical, Guid Appointed, Guid Declarant, long Assignment, long Appointment, long Mandate, long Filing)>("""
            SELECT canonical_id, appointed_id, declarant_id, assignment_id, appointment_id, mandate_id, filing_id
            FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL AND state = 'confirmed'
            """));
        Assert.Equal((anchor, appointed, declarant), (dossier.Canonical, dossier.Appointed, dossier.Declarant));
        await CheckSummary(anchor, alias);
        foreach (var member in new[] { appointed, declarant })
        {
            Assert.Equal(new[] { dossier.Assignment, dossier.Appointment, dossier.Mandate, dossier.Filing },
                await db.QueryAsync<long>("SELECT observation_id FROM read_model.government_pieces(@anchor, @member) ORDER BY ordinal", new { anchor, member }));
        }
        await CheckLinks((anchor, appointed), (anchor, declarant), (anchor, alias));

        if (summaryFirst)
            await store.WithdrawAsync(directory, "observation", "assignment", default);
        else
            await store.WithdrawAsync(official, "document", article, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.government_dossier"));
        await CheckSummary(declarant, alias);
        await CheckLinks((declarant, alias));

        Task<Guid> Holder(string source) => db.QuerySingleAsync<Guid>("SELECT id FROM knowledge.identity WHERE source = @source AND kind = 'person'", new { source });

        async Task PublishNotice() => await Publish(notice, 'd', [Person(Proof("person")), Chamber("summary-chamber", true),
            Term("summary", "summary-chamber", true)], linked: true);

        async Task Publish(string source, char digest, Observation[] rows, bool scoped = false, bool linked = false)
        {
            var document = new ObservationDocument(source, "1", source, "Pièce fictive", "https://example.test/" + source,
                "Licence ouverte", DateTimeOffset.UtcNow, observed, new string(digest, 64));
            var accepted = await store.AcceptAsync(new ObservationSnapshot(source, document, rows, rows.Length, 0, new Dictionary<string, int>())
            { Overlapping = scoped }, default, scope: scoped ? source : "");
            Assert.Equal("accepted", accepted.Outcome);
            if (linked)
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.observation_document (observation_id, document_id)
                    SELECT o.id, b.document_id FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
                    WHERE b.id = @BatchId
                    """, new { accepted.BatchId });
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        }

        async Task CheckSummary(Guid canonical, Guid member)
        {
            var decision = Assert.Single(await db.QueryAsync<(Guid Canonical, Guid Alias)>("""
                SELECT claimant_id, subject_id FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = 'confirmed'
                """));
            Assert.Equal((canonical, member), decision);
            Assert.Equal((canonical, member), Assert.Single(await db.QueryAsync<(Guid, Guid)>("SELECT canonical_id, alias_id FROM read_model.mandate_summary_identity_support")));
            Assert.Equal(new[] { "register-chamber", "summary", "summary-chamber", "term" },
                await db.QueryAsync<string>("""
                    SELECT o.external_id FROM read_model.mandate_summary_pieces(@canonical, @member) piece
                    JOIN ingestion.observation o ON o.id = piece.observation_id ORDER BY o.external_id
                    """, new { canonical, member }));
        }

        async Task CheckLinks(params (Guid Canonical, Guid Alias)[] expected)
        {
            Assert.Equal(expected.Order(), (await db.QueryAsync<(Guid, Guid)>("SELECT canonical_id, alias_id FROM read_model.current_person_link")).Order());
            foreach (var pair in expected)
                Assert.Equal(pair.Canonical, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Alias }));
        }
    });
}
