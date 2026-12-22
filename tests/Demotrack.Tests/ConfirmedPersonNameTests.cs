using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ConfirmedPersonNameTests
{
    private const string PrimarySource = "registre-fictif-a";
    private const string CopySource = "publication-fictive-b";
    private const string PeerSource = "registre-fictif-c";
    private const string Birth = "1974-04-03";
    private const string DifferentBirth = "1974-04-04";
    private static readonly DateOnly ObservedOn = new(2026, 1, 1);

    [PostgreSqlFact]
    public Task AConfirmedCopyDisambiguatesTheRepresentative() => ConflictingBirth(reverseOrder: false);

    [PostgreSqlFact]
    public Task AConfirmedCopyDisambiguatesTheRepresentativeInReverseImportOrder() => ConflictingBirth(reverseOrder: true);

    private static Task ConflictingBirth(bool reverseOrder) =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Primary("Jeanne", "Dumontel");
            var copy = Copy("Jeanne", "Dumontel");
            var peer = Peer("Jeanne", "Dumontel", DifferentBirth);

            var editions = new[] { (PrimarySource, primary), (CopySource, copy), (PeerSource, peer) };
            foreach (var (source, person) in reverseOrder ? editions.Reverse() : editions)
                await Publish(dataSource, source, person);

            var primaryId = await Id(db, primary);
            var copyId = await Id(db, copy);
            var peerId = await Id(db, peer);
            Assert.Equal((primaryId, copyId), Assert.Single(await Links(db)));

            var audit = new IdentityCandidateAudit(dataSource);
            Assert.False((await audit.AuditAsync(default)).HasMore);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            var primaryMatches = await Matches(http, primaryId);
            var peerMatches = await Matches(http, peerId);
            Assert.Empty(primaryMatches.GetProperty("items").EnumerateArray());
            Assert.Empty(peerMatches.GetProperty("items").EnumerateArray());
            using var alias = await http.GetAsync($"/api/canonical/entities/{copyId}/name-matches");
            Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
            await AssertDirectory(http, (primaryId, primaryMatches), (peerId, peerMatches));
            Assert.Equal((primaryId, copyId), Assert.Single(await Links(db)));
            if (reverseOrder)
                return;

            // Both names point directly at the public representatives. A new
            // date on their confirmed copy must still invalidate the old lead.
            var corrected = copy with { BirthDate = PersonBirthDate.ParseIso("1974-04", "fiche/naissance") };
            await PublishEdition(dataSource, CopySource, 2, corrected);
            Assert.Equal(3, (await audit.AuditAsync(default, scheduled: true)).Reviewed);
            Assert.Equal(peerId, Assert.Single((await Matches(http, primaryId)).GetProperty("items").EnumerateArray())
                .GetProperty("id").GetGuid());
            Assert.Equal(primaryId, Assert.Single((await Matches(http, peerId)).GetProperty("items").EnumerateArray())
                .GetProperty("id").GetGuid());
            await PublishEdition(dataSource, CopySource, 3, copy);
            Assert.Empty((await Matches(http, primaryId)).GetProperty("items").EnumerateArray());
            Assert.Empty((await Matches(http, peerId)).GetProperty("items").EnumerateArray());
            Assert.Equal((primaryId, copyId), Assert.Single(await Links(db)));
        });

    [PostgreSqlFact]
    public Task AConfirmedSpellingProvidesTheActualSourceProofAndFollowsExclusions() =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Primary("Jeanne Anne", "Dumontel");
            var copy = Copy("Jeanne", "Dumontel");
            var peer = Peer("Jeanne", "Dumotnel", Birth);
            await Publish(dataSource, PrimarySource, WithPosition(primary, "Direction scientifique"));
            await Publish(dataSource, CopySource, copy);
            await Publish(dataSource, PeerSource, WithPosition(peer, "Conservation du patrimoine"));

            var primaryId = await Id(db, primary);
            var copyId = await Id(db, copy);
            var peerId = await Id(db, peer);
            var copyReference = CanonicalReads.Reference("person", CopySource, 1, copy.Evidence.ExternalId);
            var peerReference = CanonicalReads.Reference("person", PeerSource, 1, peer.Evidence.ExternalId);
            var audit = new IdentityCandidateAudit(dataSource);
            Assert.False((await audit.AuditAsync(default)).HasMore);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            async Task AssertGroupMatches()
            {
                Assert.Equal((primaryId, copyId), Assert.Single(await Links(db)));
                var fromPeer = await Matches(http, peerId);
                var fromPrimary = await Matches(http, primaryId);
                AssertMatch(fromPeer, primaryId, primary, PrimarySource, copyReference);
                AssertMatch(fromPrimary, peerId, peer, PeerSource, peerReference);
                foreach (var witness in new[] {
                    fromPeer.GetProperty("items")[0].GetProperty("targetWitness"),
                    fromPrimary.GetProperty("items")[0].GetProperty("ownerWitness") })
                {
                    Assert.Equal("Jeanne Dumontel", witness.GetProperty("name").GetString());
                    Assert.Equal(CopySource, witness.GetProperty("source").GetString());
                    Assert.Equal(copyReference, witness.GetProperty("sourceReference").GetString());
                }
                var proof = await ReadPublic(http, "/api/canonical/sources/" + copyReference);
                Assert.Equal(DocumentExtraction.Digest($"{CopySource}:1"), proof.GetProperty("sha256").GetString());
                Assert.Equal(copy.Evidence.Locator, proof.GetProperty("locator").GetString());
                await AssertDirectory(http, (primaryId, fromPrimary), (peerId, fromPeer));
            }

            await AssertGroupMatches();
            await AssertPosition(http, primaryId, "Direction scientifique");
            await AssertPosition(http, peerId, "Conservation du patrimoine");

            // Removing the link invalidates a lead that depended on the copy belonging to the representative.
            var manifest = JsonSerializer.Serialize(new[]
            {
                new
                {
                    left = new { source = PrimarySource, sourceEntityId = primary.SourceEntityId },
                    right = new { source = CopySource, sourceEntityId = copy.SourceEntityId },
                    reason = "Identité reproduite à vérifier"
                }
            });
            var exclusions = new IdentityExclusions(dataSource);
            Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(manifest), default));
            Assert.Empty(await Links(db));
            Assert.Empty((await Matches(http, primaryId)).GetProperty("items").EnumerateArray());
            Assert.DoesNotContain((await Matches(http, peerId)).GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == primaryId);

            Assert.False((await audit.AuditAsync(default, scheduled: true)).HasMore);
            AssertMatch(await Matches(http, peerId), copyId, copy, CopySource, copyReference);
            AssertMatch(await Matches(http, copyId), peerId, peer, PeerSource, peerReference);
            Assert.Empty((await Matches(http, primaryId)).GetProperty("items").EnumerateArray());

            Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(manifest), default));
            Assert.False((await audit.AuditAsync(default, scheduled: true)).HasMore);
            await AssertGroupMatches();

            Assert.True(await new IdentityProjection(dataSource).RebuildAsync(CopySource, default));
            Assert.False((await audit.AuditAsync(default)).HasMore);
            await AssertGroupMatches();
            await AssertPosition(http, primaryId, "Direction scientifique");
            await AssertPosition(http, peerId, "Conservation du patrimoine");

            await new SnapshotStore(dataSource).WithdrawAsync(CopySource, "observation", copy.Evidence.ExternalId, default);
            Assert.Empty((await Matches(http, primaryId)).GetProperty("items").EnumerateArray());
            Assert.Empty((await Matches(http, peerId)).GetProperty("items").EnumerateArray());
            using var withdrawn = await http.GetAsync("/api/canonical/sources/" + copyReference);
            Assert.Equal(HttpStatusCode.NotFound, withdrawn.StatusCode);
            Assert.True(await new IdentityProjection(dataSource).RebuildAsync(CopySource, default));
            await audit.AuditAsync(default);
            Assert.Empty((await Matches(http, primaryId)).GetProperty("items").EnumerateArray());
            Assert.Empty((await Matches(http, peerId)).GetProperty("items").EnumerateArray());
        });

    [PostgreSqlFact]
    public Task ASpellingWithoutAPublicReferenceDoesNotMaskAnotherSupportedComparison() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string other = "copie.d";
            var primary = Primary("Jeanne Anne", "Dumontel");
            var copy = Copy("Jeanne", "Dumontel");
            var peer = Peer("Jeanne", "Dumotnel", Birth);
            var unaddressable = Person(other, "Jeanne Anne", "Dumotnel", new(PeerSource, "82", false), null);
            await Publish(dataSource, PrimarySource, primary);
            await Publish(dataSource, CopySource, copy);
            await Publish(dataSource, PeerSource, peer);
            await Publish(dataSource, other, unaddressable);
            Assert.Equal(2, (await Links(db)).Count());
            Assert.Null(CanonicalReads.Reference("person", other, 1, unaddressable.Evidence.ExternalId));

            var primaryId = await Id(db, primary);
            var peerId = await Id(db, peer);
            await new IdentityCandidateAudit(dataSource).AuditAsync(default);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            AssertMatch(await Matches(http, primaryId), peerId, peer, PeerSource,
                CanonicalReads.Reference("person", PeerSource, 1, peer.Evidence.ExternalId));
            AssertMatch(await Matches(http, peerId), primaryId, primary, PrimarySource,
                CanonicalReads.Reference("person", CopySource, 1, copy.Evidence.ExternalId));

            var conflict = unaddressable with { BirthDate = PersonBirthDate.ParseIso(DifferentBirth, "fiche/naissance") };
            await PublishEdition(dataSource, other, 2, conflict);
            Assert.Empty((await Matches(http, primaryId)).GetProperty("items").EnumerateArray());
            Assert.Empty((await Matches(http, peerId)).GetProperty("items").EnumerateArray());
            Assert.Equal(2, (await Links(db)).Count());
        });

    [Fact]
    public void RebuildingAnIndexKeepsMultipleProofsDistinctFromCompetingRepresentatives()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var anchors = IdentityPublicationRepair.Anchors([
            new(a, b, "one"), new(a, b, "two"), new(b, a, "other"), new(b, c, "third")
        ]);
        Assert.Equal(2, anchors.Length);
        Assert.Contains(new PublicationAnchor(a, b, true), anchors);
        Assert.Contains(new PublicationAnchor(b, null, true), anchors);

        var repaired = IdentityPublicationRepair.Anchors([new(a, b, "two"), new(b, c, "third")]);
        Assert.Contains(new PublicationAnchor(a, b, false), repaired);
        Assert.Contains(new PublicationAnchor(b, c, false), repaired);
    }

    [PostgreSqlFact]
    public Task IndependentRegistersUniteRolesAndRespectCorrections() =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Person(PrimarySource, "Jeanne", "Dumontel", new(PrimarySource, "17", true), Birth);
            var copy = Copy("Jeanne", "Dumontel");
            var peer = Peer("Jeanne", "Dumontel", Birth);
            await Publish(dataSource, PrimarySource, WithPosition(primary, "Direction scientifique"));
            await Publish(dataSource, CopySource, copy);
            await Publish(dataSource, PeerSource, WithPosition(peer, "Conservation du patrimoine"));
            var root = await Id(db, primary);
            var alias = await Id(db, peer);
            var registered = (root, await Id(db, copy));
            Assert.Contains((root, alias), await Links(db));
            Assert.Contains(registered, await Links(db));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var identity = await ReadPublic(http, $"/api/canonical/entities/{alias}/identity");
            Assert.Equal(root, identity.GetProperty("canonicalId").GetGuid());
            Assert.Equal(3, identity.GetProperty("identities").GetArrayLength());
            var proof = Assert.Single(identity.GetProperty("links").EnumerateArray(),
                link => link.GetProperty("method").GetString() == "corroborated_person_records");
            Assert.Equal(PrimarySource, proof.GetProperty("canonicalSource").GetString());
            Assert.Equal(PeerSource, proof.GetProperty("aliasSource").GetString());
            var positions = await ReadPublic(http, $"/api/canonical/entities/{root}/positions");
            Assert.Equal(2, positions.GetProperty("items").GetArrayLength());
            await AssertDirectory(http, (root, await Matches(http, root)));
            const string page = "/api/canonical/entities?kind=person&name=jeanne&limit=1";
            var linked = await ReadPublic(http, page);
            var representative = Assert.Single(linked.GetProperty("items").EnumerateArray());
            Assert.Equal(root, representative.GetProperty("id").GetGuid());
            Assert.Equal("corroborated", representative.GetProperty("identityState").GetString());
            Assert.Equal(JsonValueKind.Null, linked.GetProperty("next").ValueKind);

            var correction = Peer("Jeanne", "Dumontel", DifferentBirth);
            await PublishEdition(dataSource, PeerSource, 2, WithPosition(correction, "Conservation du patrimoine"));
            Assert.Equal(registered, Assert.Single(await Links(db)));
            await AssertPosition(http, root, "Direction scientifique");
            await AssertPosition(http, alias, "Conservation du patrimoine");
            var first = await ReadPublic(http, page);
            var next = first.GetProperty("next").GetGuid();
            var last = await ReadPublic(http, $"{page}&after={next}");
            Assert.Equal(new[] { root, alias }.Order(), new[] { first, last }
                .Select(p => Assert.Single(p.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid()).Order());

            await PublishEdition(dataSource, PeerSource, 3, WithPosition(peer, "Conservation du patrimoine"));
            Assert.Contains((root, alias), await Links(db));
            var projection = new IdentityProjection(dataSource);
            var indexed = await db.ExecuteScalarAsync<bool>("SELECT to_regclass('knowledge.identity_publication_link') IS NOT NULL");
            if (indexed)
            {
                await CheckRestoredIndexAsync(db, alias, registered.Item2);
                Assert.Equal(1, await db.ExecuteAsync("DELETE FROM knowledge.identity_publication_link WHERE alias_id = @alias", new { alias }));
            }
            var transitions = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_resolution_transition");
            Assert.True(await projection.RebuildAsync(PrimarySource, default));
            Assert.Contains((root, alias), await Links(db));
            Assert.Equal(transitions, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_resolution_transition"));
            if (indexed)
                Assert.Equal(root, await db.QuerySingleAsync<Guid>(
                    "SELECT canonical_id FROM knowledge.identity_publication_link WHERE alias_id = @alias", new { alias }));
            await new SnapshotStore(dataSource).WithdrawAsync(PeerSource, "observation", peer.Evidence.ExternalId, default);
            Assert.Equal(registered, Assert.Single(await Links(db)));
            Assert.True(await projection.RebuildAsync(PeerSource, default));
            Assert.Equal(registered, Assert.Single(await Links(db)));
        });

    private static async Task CheckRestoredIndexAsync(NpgsqlConnection db, Guid alias, Guid neighbor)
    {
        await using var tx = await db.BeginTransactionAsync();
        var affected = await db.QuerySingleAsync<long>("""
            SELECT claim_observation_id FROM knowledge.identity_candidate
            WHERE method = @method AND subject_id = @alias AND state = 'confirmed'
            """, new { method = PersonRecordResolution.Method, alias }, tx);
        var repair = new IdentityPublicationRepair(db, tx);
        Assert.Equal(1, await db.ExecuteAsync("DELETE FROM knowledge.identity_publication_anchor WHERE alias_id = @neighbor",
            new { neighbor }, tx));
        await repair.RefreshAsync(PersonRecordResolution.Method, [affected], default);
        Assert.False(await db.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT FROM knowledge.identity_publication_anchor WHERE alias_id = @neighbor)", new { neighbor }, tx));

        // A missing relation must abort the repair before any evidence is discarded.
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE knowledge.identity_publication_proof_adapter SET members_view = 0::oid
            WHERE method = 'dated_mandate'
            """, transaction: tx));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repair.RefreshAsync(PersonRecordResolution.Method, [affected], default));
        await tx.RollbackAsync();
    }

    [PostgreSqlFact]
    public Task IndependentRegistersRecheckCompetingRecordsAndExclusions() =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Person(PrimarySource, "Jeanne", "Dumontel", new(PrimarySource, "17", true), Birth);
            var peer = Peer("Jeanne", "Dumontel", Birth);
            var copy = Copy("Jeanne", "Dumontel");
            await Publish(dataSource, PeerSource, peer);
            await Publish(dataSource, CopySource, copy);
            await Publish(dataSource, PrimarySource, primary);
            var root = await Id(db, primary);
            var copyId = await Id(db, copy);
            var alias = await Id(db, peer);
            Assert.Contains((root, alias), await Links(db));
            var exclusions = new IdentityExclusions(dataSource);
            var manifest = JsonSerializer.Serialize(new[]
            {
                new
                {
                    left = new { source = CopySource, sourceEntityId = copy.SourceEntityId },
                    right = new { source = PeerSource, sourceEntityId = peer.SourceEntityId },
                    reason = "Attestations distinctes à vérifier"
                }
            });
            Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(manifest), default));
            Assert.Equal((root, copyId), Assert.Single(await Links(db)));
            Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(manifest), default));
            Assert.Contains((root, alias), await Links(db));

            const string other = "autre-registre";
            var competitor = Person(other, "Jeanne", "Dumontel", new(PeerSource, "83", true), Birth);
            await Publish(dataSource, other, competitor with { BirthOrigin = null });
            Assert.Equal((root, copyId), Assert.Single(await Links(db)));
            await PublishEdition(dataSource, other, 2, competitor);
            Assert.Equal((root, copyId), Assert.Single(await Links(db)));
        });

    [PostgreSqlFact]
    public Task RepeatedCopiesCannotResolveAnAmbiguousRegistration() =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Person(PrimarySource, "Jeanne", "Dumontel", new(PrimarySource, "17", true), Birth);
            await Publish(dataSource, PrimarySource, primary);
            await Publish(dataSource, CopySource, Copy("Jeanne", "Dumontel"));
            await Publish(dataSource, PeerSource, Person(PeerSource, "Jeanne", "Dumontel", new(PrimarySource, "17", false), Birth));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'exact_provider_id' AND state = 'ambiguous'
                """));
            Assert.Empty(await Links(db));
        });

    [PostgreSqlFact]
    public Task WithdrawingTheProfileRemovesTheDecisionWhileSourceRecordsRemain() =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Person(PrimarySource, "Jeanne", "Dumontel", new(PrimarySource, "17", true), Birth);
            var peer = Peer("Jeanne", "Dumontel", Birth);
            await Publish(dataSource, PrimarySource, primary);
            await Publish(dataSource, PeerSource, peer);
            Assert.Single(await Links(db));

            await new SnapshotStore(dataSource).WithdrawAsync(PeerSource, "observation", "canonical:person:" + peer.SourceEntityId, default);
            Assert.Empty(await Links(db));
            await new IdentityProjection(dataSource).RebuildAsync(PeerSource, default);
            Assert.Empty(await Links(db));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.public_observation WHERE kind = 'person'"));
            Assert.Empty(await db.QueryAsync<Guid>("SELECT subject_id FROM knowledge.identity_candidate WHERE state = 'confirmed'"));
        });

    [PostgreSqlFact]
    public Task ReissuedRecordCannotReplaceTheOriginal() => CheckReissue(reverse: false);

    [PostgreSqlFact]
    public Task ReissuedRecordCannotReplaceTheOriginalInReverseOrder() => CheckReissue(reverse: true);

    private static Task CheckReissue(bool reverse) => WithDatabase(async (dataSource, db) =>
    {
        var original = Person(PrimarySource, "Jeanne", "Dumontel", new("registre", "17", true), Birth);
        var reissue = original with
        {
            Evidence = new("xml-1", "/personnes/fiche[1]", "official_record", ObservedOn, []),
            SourceEntityId = $"{CopySource}:person:1",
            OfficialId = null,
            BirthDate = PersonBirthDate.ParseIso(Birth, "/personnes/fiche[1]/date"),
            BirthOrigin = new("registre", "17", false)
        };
        var independent = Peer("Jeanne", "Dumontel", Birth) with
        {
            OfficialId = null,
            BirthOrigin = new("conseil", "ligne-3", true)
        };
        if (reverse)
            await Publish(dataSource, PeerSource, independent);
        else
            await Publish(dataSource, PrimarySource, original);
        await Publish(dataSource, CopySource, reissue);
        Assert.Empty(await Links(db));
        if (reverse)
            await Publish(dataSource, PrimarySource, original);
        else
            await Publish(dataSource, PeerSource, independent);

        var pair = (await Id(db, original), await Id(db, independent));
        Assert.Equal(pair, Assert.Single(await Links(db)));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.person_birth_date
            WHERE original_authority = 'registre' AND original_reference = '17' AND NOT is_original
            """));

        // The name and day do not change. Only the reported lineage is corrected.
        await PublishEdition(dataSource, PeerSource, 2, independent with { BirthOrigin = reissue.BirthOrigin });
        Assert.Empty(await Links(db));
        await PublishEdition(dataSource, PeerSource, 3, independent);
        Assert.Equal(pair, Assert.Single(await Links(db)));
        var projection = new IdentityProjection(dataSource);
        Assert.True(await projection.RebuildAsync(CopySource, default));
        Assert.Equal(pair, Assert.Single(await Links(db)));

        await new SnapshotStore(dataSource).WithdrawAsync(PrimarySource, "observation", original.Evidence.ExternalId, default);
        Assert.Empty(await Links(db));
        Assert.True(await projection.RebuildAsync(PeerSource, default));
        Assert.Empty(await Links(db));
    });

    [PostgreSqlFact]
    public Task UpgradeRetiresAnUnattributedConfirmationBeforeItCanBeServed() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(dataSource, PrimarySource, Person(PrimarySource, "Jeanne", "Dumontel", new("registre", "17", true), Birth));
            await Publish(dataSource, PeerSource, Peer("Jeanne", "Dumontel", Birth));
            Assert.Single(await Links(db));

            await using var tx = await db.BeginTransactionAsync();
            // The old rows had only a locator, a value and its precision.
            Assert.Equal(2, await db.ExecuteAsync("""
                UPDATE ingestion.person_birth_date SET original_authority = NULL, original_reference = NULL, is_original = NULL
                """, transaction: tx));
            await BirthAttestationMigration.RestoreAsync(db, tx, default);
            await tx.CommitAsync();

            Assert.Empty(await Links(db));
            Assert.Equal("superseded", await db.QuerySingleAsync<string>(
                "SELECT state FROM knowledge.identity_candidate WHERE method = @method", new { method = PersonRecordResolution.Method }));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.person_birth_date"));
            Assert.True(await new IdentityProjection(dataSource).RebuildAsync(PrimarySource, default));
            Assert.Empty(await Links(db));
        });

    [Fact]
    public void ChangingPublisherAloneCannotTurnTwoUnattributedExportsIntoWitnesses()
    {
        var a = new PersonRecord(Guid.NewGuid(), 1, "jeanne", "dumontel", new DateTime(1974, 4, 3), "day",
            null, null, false, "official_record", "Éditeur", "https://example.test/1",
            new string('a', 64), "registre-1", "entree-1");
        var b = a with
        {
            Id = Guid.NewGuid(),
            ObservationId = 2,
            Source = "registre-2",
            Url = "https://example.test/2",
            Sha256 = new string('b', 64)
        };

        Assert.Empty(PersonRecordResolution.Resolve([a, b], new IdentityDirections([]), []));
        Assert.Empty(PersonRecordResolution.Resolve([a, b with { Producer = "Autre éditeur" }], new IdentityDirections([]), []));
    }

    [Fact]
    public void SeparateAuthoritiesCanPublishThroughOnePublisherButCopiesCannotCorroborate()
    {
        var a = new PersonRecord(Guid.NewGuid(), 1, "jeanne", "dumontel", new DateTime(1974, 4, 3), "day",
            "commune", "27", true, "official_record", "Éditeur", "https://example.test/1",
            new string('a', 64), "registre-1", "entree-1")
        { BirthOrigin = new("commune", "27", true) };
        var b = a with
        {
            Id = Guid.NewGuid(),
            ObservationId = 2,
            Authority = "conseil",
            BirthOrigin = new("conseil", "27", true),
            Source = "registre-2",
            Url = "https://example.test/2",
            Sha256 = new string('b', 64)
        };
        IdentityDecision[] Compare(PersonRecord other) =>
            PersonRecordResolution.Resolve([a, other], new IdentityDirections([]), []).ToArray();

        Assert.Equal(Assert.Single(Compare(b)), Assert.Single(Compare(b with { Source = "annuaire", Producer = "Autre éditeur" })));
        Assert.Empty(Compare(b with { Sha256 = a.Sha256 }));
        Assert.Empty(Compare(b with { Url = a.Url }));
        Assert.Empty(Compare(b with { IsPrimary = false, BirthOrigin = null }));
        Assert.Empty(Compare(b with { BirthOrigin = null, Producer = "Autre éditeur" }));
        Assert.Empty(Compare(b with { BirthOrigin = new("commune", "28", true) }));
        Assert.Empty(Compare(b with { BirthOrigin = new("commune", "27", false), Producer = "Autre éditeur" }));
        Assert.Empty(Compare(b with { BirthOrigin = new("conseil", "27", false) }));
        Assert.Empty(Compare(b with { BirthPrecision = "month" }));
        Assert.Empty(Compare(b with { BirthValue = null }));
    }

    private static PersonObservation Primary(string given, string family) =>
        Person(PrimarySource, given, family, new(PrimarySource, "17", true), null);

    private static PersonObservation Copy(string given, string family) =>
        Person(CopySource, given, family, new(PrimarySource, "17", false), Birth);

    private static PersonObservation Peer(string given, string family, string birth) =>
        Person(PeerSource, given, family, new(PeerSource, "82", true), birth);

    private static PersonObservation Person(string source, string given, string family, PersonRegistration registration, string? birth) =>
        new(new ObservationEvidence("entree-1", $"fiche/{source}/1", "official_record", ObservedOn, [], SourceRecordId: "row-1"),
            $"{source}:person:1", given, family, OfficialId: registration, BirthDate: PersonBirthDate.ParseIso(birth, "fiche/naissance"))
        {
            BirthOrigin = birth is null ? null : new(registration.Authority, registration.Identifier, registration.IsPrimary)
        };

    private static Observation[] WithPosition(PersonObservation person, string title)
    {
        var office = person.SourceEntityId + ":office";
        return [person,
            new OrganizationObservation(person.Evidence with { ExternalId = "service", SourceRecordId = null },
                office, "Service fictif", "administrative_service", "public", null, [], []),
            new PositionObservation(person.Evidence with { ExternalId = "fonction", SourceRecordId = null },
                person.SourceEntityId, office, title, "administrative_assignment", "unknown")];
    }

    private static Task Publish(NpgsqlDataSource dataSource, string source, params Observation[] observations) =>
        PublishEdition(dataSource, source, 1, observations);

    private static async Task PublishEdition(NpgsqlDataSource dataSource, string source, int edition, params Observation[] observations)
    {
        var document = new ObservationDocument(source, "1", "Producteur " + source, "Registre fictif",
            $"https://example.test/{source}", "Test", DateTimeOffset.UtcNow, ObservedOn.AddDays(edition - 1),
            DocumentExtraction.Digest($"{source}:{edition}"));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        Assert.Equal("accepted", accepted.Outcome);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }

    private static Task<Guid> Id(NpgsqlConnection db, PersonObservation person) => db.QuerySingleAsync<Guid>(
        "SELECT id FROM knowledge.identity WHERE source_entity_id = @SourceEntityId", new { person.SourceEntityId });

    private static Task<IEnumerable<(Guid, Guid)>> Links(NpgsqlConnection db) =>
        db.QueryAsync<(Guid, Guid)>("SELECT canonical_id, alias_id FROM read_model.current_person_link");

    private static async Task<JsonElement> ReadPublic(HttpClient http, string path)
    {
        var response = await http.GetStringAsync(path);
        Assert.DoesNotContain(Birth, response);
        Assert.DoesNotContain(DifferentBirth, response);
        Assert.DoesNotContain("naissance", response);
        Assert.DoesNotContain("birth", response, StringComparison.OrdinalIgnoreCase);
        return JsonSerializer.Deserialize<JsonElement>(response);
    }

    private static async Task<JsonElement> Matches(HttpClient http, Guid id)
    {
        var result = await ReadPublic(http, $"/api/canonical/entities/{id}/name-matches");
        Assert.False(result.GetProperty("overflow").GetBoolean());
        return result;
    }

    private static void AssertMatch(JsonElement matches, Guid id, PersonObservation person, string source, string? reference)
    {
        var item = Assert.Single(matches.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal($"{person.GivenName} {person.FamilyName}", item.GetProperty("name").GetString());
        Assert.Equal(source, item.GetProperty("source").GetString());
        Assert.Equal("edit", item.GetProperty("matchKind").GetString());
        Assert.NotEmpty(reference!);
        Assert.Equal(reference, item.GetProperty("sourceReference").GetString());
    }

    private static async Task AssertDirectory(HttpClient http, params (Guid Id, JsonElement Matches)[] expected)
    {
        var directory = await ReadPublic(http, "/api/canonical/directory?kind=person");
        var listed = directory.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(expected.Length, listed.Length);
        foreach (var (id, matches) in expected)
        {
            var row = Assert.Single(listed, item => item.GetProperty("id").GetGuid() == id);
            Assert.True(JsonElement.DeepEquals(matches, row.GetProperty("nameMatches")));
        }
    }

    private static async Task AssertPosition(HttpClient http, Guid id, string title)
    {
        var positions = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}/positions");
        Assert.Equal(title, Assert.Single(positions.GetProperty("items").EnumerateArray()).GetProperty("title").GetString());
    }
}
