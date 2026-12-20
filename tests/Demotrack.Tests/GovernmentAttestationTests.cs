using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class GovernmentAttestationTests
{
    [PostgreSqlFact]
    public Task IndependentAttestationRemainsPublicWhenGovernmentDossierCompetes() => CheckAsync(withdraw: false);

    [PostgreSqlFact]
    public Task GovernmentDossierBecomesPublicWhenCompetingAttestationIsWithdrawn() => CheckAsync(withdraw: true);

    private static Task CheckAsync(bool withdraw) => WithDatabase(async (database, db) =>
    {
        const string east = "publication-est", west = "publication-ouest";
        const string directory = "annuaire", declaration = "declaration", attestation = JorfAttributions.Source;
        const string role = "Ministre auprès de la direction de l’Est", otherRole = "Ministre auprès de la direction de l’Ouest";
        const string combined = "Ministre auprès de la direction de l’Est et auprès de la direction de l’Ouest";
        const string text = "JORFTEXT999999999991", article = "JORFARTI999999999992";
        const string witnessArticle = "JORFARTI999999999994", witnessText = "JORFTEXT999999999993";
        const string reference = "https://www.legifrance.gouv.fr/jorf/id/" + text;
        const string name = "Alix Casfictif", ministry = "Ministère fictif";
        var start = new DateOnly(2026, 1, 5);
        var observed = start.AddDays(2);
        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);
        var decision = new ObservationEvidence("nomination", "article 1", "official_decision", start, [reference]);
        var assignment = new ObservationEvidence("assignment", "annuaire/1", "official_record", observed, [reference]);
        var filing = new ObservationEvidence("filing", "Déclaration/1", "declaration", null, [], SourceRecordId: "filing");

        await PublishAppointment(east, 'a', role);
        await PublishAppointment(west, 'b', otherRole);
        var appointed = await Holder(east);
        var counterpart = await Holder(west);
        Assert.Empty(await Links());
        const string filename = "Freemium_jorf_global_20260108-140000.tar.gz";
        var digest = new string('c', 64);
        var archiveKey = "jorf:" + digest + ":year:1990-2026";
        var archive = new SourceDocument(archiveKey + ":rules:1", "DILA", "JORF", filename,
            JorfConnector.ExportBaseUrl + filename, "Stock JORF synthétique", "2026-01-08T15:00:00Z",
            "2026-01-08", filename, "Licence ouverte", digest);
        var accepted = await JorfAttributions.AcceptAsync(database,
            new JorfSnapshot(archive, [], 1, 1, new("stock:1990-2026", new DateOnly(1990, 1, 1), observed.AddDays(1)), archiveKey)
            {
                AttributionProofs = [new(witnessText, witnessArticle, observed, observed, name, combined,
                    $"{name}, {combined}.", "article 2", $"{combined}, {name}", "signature", "annexe",
                    [new(text, start, "visa")], "Attributions", [role, otherRole])]
            }, default);
        Assert.Equal(("accepted", 1), (accepted.Outcome, accepted.Observations));
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, attestation, accepted.Revision), default);
        var holderPair = Assert.Single(await Links());
        Assert.Equal(new[] { appointed, counterpart }.Order(), new[] { holderPair.Canonical, holderPair.Alias }.Order());
        var holderPieces = await HolderPieces();
        Assert.Equal(new[] { "appointment", "appointment", "official_holder_attestation" }, holderPieces.Select(p => p.Kind));

        await Publish(directory, 'd', [Person(assignment), Office(assignment),
            new PositionObservation(assignment, "person", "office", role, "administrative_assignment", "observed_current",
                start, EffectiveFromPrecision: "day")]);
        await Publish(declaration, 'e', [Person(filing), Office(filing),
            new DeclarationObservation(filing, "person", "filing", "1", "DI", null, null),
            new PositionObservation(filing with { ExternalId = "mandate", Locator = "Déclaration/mandat" },
                "person", "office", role, "public_mandate", "unknown", start, EffectiveFromPrecision: "day")]);
        var anchor = await Holder(directory);
        var declarant = await Holder(declaration);
        var dossier = Assert.Single(await db.QueryAsync<(Guid Canonical, Guid Appointed, Guid Declarant, long Assignment, long Appointment, long Mandate, long Filing)>("""
            SELECT canonical_id, appointed_id, declarant_id, assignment_id, appointment_id, mandate_id, filing_id
            FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL AND state = 'confirmed'
            """));
        Assert.Equal((anchor, appointed, declarant), (dossier.Canonical, dossier.Appointed, dossier.Declarant));

        if (withdraw)
        {
            await store.WithdrawAsync(attestation, "document", witnessArticle, default);
            Assert.Empty(await HolderPieces());
            Assert.Equal(new[] { (anchor, appointed), (anchor, declarant) }.Order(), (await Links()).Order());
            foreach (var member in new[] { appointed, declarant })
            {
                Assert.Equal(new[] { dossier.Assignment, dossier.Appointment, dossier.Mandate, dossier.Filing },
                    await db.QueryAsync<long>("SELECT observation_id FROM read_model.government_pieces(@anchor, @member) ORDER BY ordinal", new { anchor, member }));
            }
            Assert.Equal(counterpart, await Resolve(counterpart));
            Assert.Equal(anchor, await Resolve(appointed));
            Assert.Equal(anchor, await Resolve(declarant));
        }
        else
        {
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_holder_current_proof_group"));
            var links = await Links();
            var pieces = await HolderPieces();
            var dossierLinks = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.government_dossier");
            Assert.True(links.SequenceEqual([holderPair]) && pieces.SequenceEqual(holderPieces) && dossierLinks == 0,
                $"Attestation indépendante attendue : liens publics = {links.Length}, pièces d’attestation = {pieces.Length}, liens du dossier = {dossierLinks}.");
            Assert.Equal(holderPair.Canonical, await Resolve(holderPair.Alias));
            Assert.Equal(holderPair.Canonical, await Resolve(holderPair.Canonical));
            Assert.Equal(anchor, await Resolve(anchor));
            Assert.Equal(declarant, await Resolve(declarant));
        }

        Task<Guid> Holder(string source) => db.QuerySingleAsync<Guid>(
            "SELECT id FROM knowledge.identity WHERE source = @source AND kind = 'person'", new { source });

        Task<Guid> Resolve(Guid member) => db.QuerySingleAsync<Guid>(
            "SELECT entity_id FROM read_model.resolve_public_graph_node(@member)", new { member });

        async Task<(Guid Canonical, Guid Alias)[]> Links() => (await db.QueryAsync<(Guid, Guid)>(
            "SELECT canonical_id, alias_id FROM read_model.current_person_link")).ToArray();

        Task<(string Kind, long Observation)[]> HolderPieces() => ReadPieces(holderPair.Canonical, holderPair.Alias);

        async Task<(string Kind, long Observation)[]> ReadPieces(Guid canonical, Guid alias) =>
            (await db.QueryAsync<(string, long)>("SELECT kind, observation_id FROM read_model.holder_pieces(@canonical, @alias) ORDER BY ordinal",
                new { canonical, alias })).ToArray();

        PersonObservation Person(ObservationEvidence evidence) => new(evidence with { ExternalId = "person" }, "person", "Alix", "Casfictif");
        OrganizationObservation Office(ObservationEvidence evidence) => new(evidence with { ExternalId = "office" }, "office",
            ministry, "public_body", "public", null, [], []);
        Task PublishAppointment(string source, char digest, string title) => Publish(source, digest, [
            Person(decision with { AssertionKind = "official_record" }),
            new NominalDecisionObservation(decision, "person", "nomination", text, article, "Décret fictif",
                $"{name} est nommée {title}.", start, start, start, GovernmentRole: title, IdentifierAuthority: "jorf")
        ], scoped: true);

        async Task Publish(string source, char digest, Observation[] rows, bool scoped = false)
        {
            var document = new ObservationDocument(source, "1", source, "Pièce fictive", "https://example.test/" + source,
                "Licence ouverte", DateTimeOffset.UtcNow, observed, new string(digest, 64));
            var snapshot = new ObservationSnapshot(source, document, rows, rows.Length, 0, new Dictionary<string, int>())
            { Overlapping = scoped };
            var accepted = await store.AcceptAsync(snapshot, default, scope: scoped ? source : "");
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        }
    });
}
