using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Demotrack.Workers;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class FilingIdentityTests
{
    [Fact]
    public void TheNativeDirectoryKeepsConflictingAttributionsBeforeAnyIdentityDecision()
    {
        const string csv = """
            type_mandat;id_origine;url_dossier;open_data;type_document;statut_publication
            depute;42;/pages_nominatives/exemple;exemple.xml;di;Livrée
            depute;42;/pages_nominatives/autre;autre.xml;dia;Livrée
            depute;43;/pages_nominatives/exemple;;dia;En attente
            """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var (available, indexOnly) = HatvpParliamentReferences.ParseList(stream, default);
        Assert.Equal(2, available.Length);
        Assert.Equal(available[0].DossierUrl, Assert.Single(indexOnly).DossierUrl);
        Assert.NotEqual(available[0].ActorId, indexOnly[0].ActorId);
        Assert.Empty(HatvpParliamentProofWorker.Uncontested(available, indexOnly));
        Assert.Empty(HatvpParliamentProofWorker.Uncontested([available[0]], indexOnly));
        Assert.Single(HatvpParliamentProofWorker.Uncontested([available[0]], []));
    }

    [Fact]
    public void AContradictedPrimaryCannotBeDisambiguatedByNameOrByAnArchive()
    {
        var primary = new FilingIdentity.Witness(Guid.NewGuid(), Guid.NewGuid(), 1, 2, 3,
            "ref", 4, 5, true, true, null, "dossier", "Exemple", "Exemple", "register", "filings", true);
        var other = primary with { CanonicalId = Guid.NewGuid(), RegistrationId = 6, RegisteredName = "Autre" };
        var copy = primary with { CanonicalId = Guid.NewGuid(), RegistrationId = 7, IsPrimary = false };

        var decision = Assert.Single(FilingIdentity.Decide([copy, primary, other]));
        Assert.Equal(primary, decision.Proof);
        Assert.Equal("ambiguous", decision.State);
        Assert.Empty(FilingIdentity.Decide([copy, other]));
        Assert.Empty(FilingIdentity.Decide([primary with { FilingAuthority = "register" }]));
    }

    [PostgreSqlFact]
    public Task ARegisterCanBePublishedBeforeAnIndependentFiling() => CheckAsync(filingFirst: false);

    [PostgreSqlFact]
    public Task ANewFilingPublisherCanBeProjectedBeforeItsRegister() => CheckAsync(filingFirst: true);

    private sealed record FilingPublisher(string Authority, string Source, string ProofSource,
        string ExportUrl, string IndexUrl, string StatementUrl);

    private static Task CheckAsync(bool filingFirst) => WithDatabase(async (dataSource, db) =>
    {
        var registerSource = filingFirst ? "members-feed" : "roster-export";
        var filingSource = filingFirst ? "public-disclosures" : "interests-publication";
        var proofSource = filingFirst ? "public-records" : "directory-publication";
        const string registerAuthority = "membership-register", filingAuthority = "disclosure-registry";
        var registerUrl = filingFirst ? "https://members.example.test/records.csv" : "https://roster.example.test/members.json";
        var exportUrl = filingFirst ? "https://records.example.test/disclosures.csv" : "https://filings.example.test/interests.json";
        var indexUrl = filingFirst ? "https://records.example.test/index.csv" : "https://filings.example.test/index.json";
        var statementUrl = filingFirst ? "https://records.example.test/copies/17.csv" : "https://filings.example.test/records/17.json";
        var publisher = new FilingPublisher(filingAuthority, filingSource, proofSource, exportUrl, indexUrl, statementUrl);
        var peer = new FilingPublisher("other-disclosure-registry", filingSource + "-other", proofSource + "-other",
            "https://peer.example.test/filings", "https://peer.example.test/index", "https://peer.example.test/copy/17");
        var dossierUrl = filingFirst ? "https://records.example.test/public/17" : "https://filings.example.test/dossiers/17";
        const string otherDossier = "https://peer.example.test/members/17";
        var dossierLocator = filingFirst ? "row 1, column 5" : "$.dossierUrl";
        var registerLocator = filingFirst ? "row 1" : "$.membershipNumber";
        var aliasLocator = filingFirst ? "row 1, columns 1-3" : "$.authorFamilyName";
        var filingLocator = filingFirst ? "row 1, columns 4-5" : "$.filingNumber";
        var indexLocator = filingFirst ? "row 1" : "$.dossier";
        var identifierLocator = filingFirst ? "row 1, column 1" : "$.number";
        var versionLocator = filingFirst ? "row 1, column 2" : "$.edition";
        var registerKey = filingFirst ? "member-row-17" : "member-card-17";
        var aliasKey = filingFirst ? "author-row-42" : "author-card-42";
        const string chamberKey = "chamber-row-3";
        const string identifier = "R-17.A", filingId = "record-42.B", version = "revised-2";
        const string reference = "reference-17", competingReference = "reference-18", statementKey = "individual-copy";
        const string familyName = "Exemple-Fictif";
        var day = new DateOnly(2026, 1, 1);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);

        ObservationEvidence Evidence(string key, string locator, string assertionKind = "official_record") =>
            new(key, locator, assertionKind, day, [], SourceRecordId: "native-" + key);

        // The fixture publishers use their own record shapes. Map only the native
        // fields needed by the canonical registration, filing and proof contracts.
        string[] ReadFields(string csv, string json, params string[] jsonFields)
        {
            if (filingFirst)
                return csv.Split(',');
            using var document = JsonDocument.Parse(json);
            return jsonFields.Select(field => document.RootElement.GetProperty(field).GetString()!).ToArray();
        }

        Task PublishRegister(int edition, char digest, string publishedDossier)
        {
            var member = ReadFields($"member-row-17,Camille,Exemple-Fictif,R-17.A,{publishedDossier}",
                $$"""{"card":"member-card-17","firstName":"Camille","lastName":"Exemple-Fictif","membershipNumber":"R-17.A","dossierUrl":"{{publishedDossier}}"}""",
                "card", "firstName", "lastName", "membershipNumber", "dossierUrl");
            return Publish(registerSource, registerUrl, edition, digest,
                new PersonObservation(Evidence("member", registerLocator), member[0], member[1], member[2],
                    OfficialId: new PersonRegistration(registerAuthority, member[3], true,
                        new FilingReference(filingAuthority, member[4], dossierLocator))),
                new OrganizationObservation(Evidence("chamber", "institution 3"), chamberKey,
                    filingFirst ? "Chambre fictive" : "Assemblée fictive",
                    "parliamentary_chamber", "public", null, [], []),
                new PositionObservation(Evidence("mandate", "mandate 17"), member[0], chamberKey,
                    filingFirst ? "Membre de la chambre" : "Mandat parlementaire", "parliamentary_mandate", "observed_current", day,
                    EffectiveFromPrecision: "day"));
        }

        Task PublishFiling(FilingPublisher issuer, string name, int edition, char digest)
        {
            var filing = ReadFields($"author-row-42,Camille,{name},record-42.B,revised-2",
                $$"""{"authorCard":"author-card-42","authorGivenName":"Camille","authorFamilyName":"{{name}}","filingNumber":"record-42.B","revision":"revised-2"}""",
                "authorCard", "authorGivenName", "authorFamilyName", "filingNumber", "revision");
            return Publish(issuer.Source, issuer.ExportUrl, edition, digest,
                new PersonObservation(Evidence("author", aliasLocator, "declaration"), filing[0], filing[1], filing[2]),
                new DeclarationObservation(Evidence("filing", filingLocator, "declaration"), filing[0], filing[3], filing[4],
                    "interests", null, null, FilingAuthority: issuer.Authority));
        }

        async Task<(Guid Alias, long IndexId, long StatementId)> PublishPublisher(
            FilingPublisher issuer, char exportDigest, char indexDigest, char statementDigest)
        {
            if (filingFirst)
                await PublishFiling(issuer, familyName, 1, exportDigest);

            // The local keys are identical. Each issuer has its own dossier and pieces.
            await db.ExecuteAsync("INSERT INTO ingestion.source (key) VALUES (@ProofSource)", issuer);
            var index = await Archive(issuer.ProofSource, "directory", issuer.IndexUrl, indexDigest);
            var copy = await Archive(issuer.ProofSource, statementKey, issuer.StatementUrl, statementDigest);
            var url = issuer == publisher ? dossierUrl : otherDossier;
            var entry = ReadFields($"reference-17,R-17.A,{url}",
                $$"""{"directoryKey":"reference-17","memberNumber":"R-17.A","dossier":"{{url}}"}""",
                "directoryKey", "memberNumber", "dossier");
            var statement = ReadFields("record-42.B,revised-2",
                """{"number":"record-42.B","edition":"revised-2"}""", "number", "edition");
            await db.ExecuteAsync("""
                INSERT INTO ingestion.filing_catalogue VALUES (@proofSource, @indexId, now());
                INSERT INTO ingestion.filing_entry VALUES
                    (@indexId, @reference, @registerAuthority, @identifier, @filingAuthority, @dossierUrl, @indexLocator);
                INSERT INTO ingestion.filing_document VALUES
                    (@reference, @statementId, @filingId, @version, @identifierLocator, @versionLocator);
                INSERT INTO ingestion.filing_check VALUES
                    (@reference, @indexId, now(), @statementId, now(), now() + interval '30 days');
                """, new
            {
                proofSource = issuer.ProofSource,
                indexId = index,
                reference = entry[0],
                registerAuthority,
                identifier = entry[1],
                filingAuthority = issuer.Authority,
                dossierUrl = entry[2],
                indexLocator,
                statementId = copy,
                filingId = statement[0],
                version = statement[1],
                identifierLocator,
                versionLocator
            });

            if (!filingFirst)
                await PublishFiling(issuer, familyName, 1, exportDigest);
            return (await PersonId(issuer.Source, aliasKey), index, copy);
        }

        (Guid Alias, long IndexId, long StatementId) first, second;
        if (filingFirst)
        {
            second = await PublishPublisher(peer, '7', '8', '9');
            first = await PublishPublisher(publisher, 'b', 'c', 'd');
            await PublishRegister(1, 'a', dossierUrl);
        }
        else
        {
            await PublishRegister(1, 'a', dossierUrl);
            first = await PublishPublisher(publisher, 'b', 'c', 'd');
            second = await PublishPublisher(peer, '7', '8', '9');
        }

        var canonical = await PersonId(registerSource, registerKey);
        var (firstAlias, firstIndexId, _) = first;
        await AssertLinked(publisher, first);
        await AssertLinked(peer, second);
        if (filingFirst)
        {
            // A second catalogue attests the same declaration using the same
            // reference and statement. Both index editions belong to one decision.
            const string mirror = "second-directory";
            var mirrorId = await Archive(proofSource, mirror, indexUrl + "?mirror=1", '6');
            await db.ExecuteAsync("""
                INSERT INTO ingestion.filing_catalogue VALUES (@mirror, @mirrorId, now());
                INSERT INTO ingestion.filing_entry
                SELECT @mirrorId, reference_id, person_authority, person_identifier, filing_authority, dossier_url, locator
                FROM ingestion.filing_entry WHERE index_document_id = @firstIndexId;
                INSERT INTO ingestion.filing_check
                SELECT reference_id, @mirrorId, active_since, document_id, proved_at, valid_until
                FROM ingestion.filing_check WHERE index_document_id = @firstIndexId;
                """, new { mirror, mirrorId, firstIndexId });
            await new IdentityOperations(dataSource).ReviewNextAsync(new FilingIdentityReview(), default);
            Assert.Equal(new[] { firstIndexId, mirrorId }.Order(), (await Proofs(firstAlias)).Select(p => p.Item4).Order());
            await using (var tx = await db.BeginTransactionAsync())
            {
                var joined = await CanonicalIdentityReads.VerifiedProfileAsync(db, tx, canonical, default);
                Assert.Equal(3, joined!.Links.Count());
                await tx.RollbackAsync();
            }
            await store.WithdrawAsync(proofSource, "document", mirror, default);
            await AssertLinked(publisher, first);
        }
        await AssertProfileLinks(includesFirst: true);

        // A contradictory referral for A uses the URL of B. B must keep its four
        // pieces without borrowing the register's locator for A.
        await PublishRegister(2, '1', otherDossier);
        await AssertUnlinked(firstAlias);
        await AssertLinked(peer, second);
        await AssertProfileLinks(includesFirst: false);
        await PublishRegister(3, '2', dossierUrl);
        await AssertLinked(publisher, first);
        await AssertLinked(peer, second);

        await PublishFiling(publisher, "Autre-Fictif", 2, 'e');
        await AssertUnlinked(firstAlias);
        await AssertLinked(peer, second);
        await PublishFiling(publisher, familyName, 3, 'f');
        await AssertLinked(publisher, first);

        // Either ambiguity in the directory is enough, even without another statement.
        await AssertDirectoryVeto(competingReference, "other-registration", dossierUrl);
        await AssertDirectoryVeto("reference-19", identifier, dossierUrl + "-other");
        Assert.True(await projection.RebuildAsync(registerSource, default));
        Assert.True(await projection.RebuildAsync(filingSource, default));
        Assert.True(await projection.RebuildAsync(peer.Source, default));
        await AssertLinked(publisher, first);
        await AssertLinked(peer, second);

        await store.WithdrawAsync(proofSource, "document", statementKey, default);
        await AssertUnlinked(firstAlias);
        await AssertLinked(peer, second);
        await new IdentityOperations(dataSource).ReviewNextAsync(new FilingIdentityReview(), default);
        Assert.True(await projection.RebuildAsync(registerSource, default));
        Assert.True(await projection.RebuildAsync(filingSource, default));
        Assert.True(await projection.RebuildAsync(peer.Source, default));
        await AssertUnlinked(firstAlias);
        await AssertLinked(peer, second);
        await AssertProfileLinks(includesFirst: false);

        Task<Guid> PersonId(string source, string key) => db.QuerySingleAsync<Guid>("""
            SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @key AND kind = 'person'
            """, new { source, key });

        Task<IEnumerable<Guid>> Links(Guid alias) => db.QueryAsync<Guid>(
            "SELECT canonical_id FROM read_model.current_person_link WHERE alias_id = @alias", new { alias });

        Task<IEnumerable<(Guid, string, string)>> Candidates(Guid alias) => db.QueryAsync<(Guid, string, string)>("""
            SELECT claimant_id, reference_id, state FROM knowledge.identity_candidate
            WHERE subject_id = @alias AND state <> 'superseded'
            """, new { alias });

        Task<IEnumerable<(string, string, string, long, long, string, string)>> Proofs(Guid alias) =>
            db.QueryAsync<(string, string, string, long, long, string, string)>("""
                SELECT reference_id, declaration_id, declaration_version, index_document_id,
                       xml_document_id, xml_uuid_locator, xml_version_locator
                FROM read_model.filing_proofs_for_pair(@canonical, @alias)
                """, new { canonical, alias });

        async Task AssertLinked(FilingPublisher issuer, (Guid Alias, long IndexId, long StatementId) evidence)
        {
            var (alias, indexId, statementId) = evidence;
            Assert.Equal(canonical, Assert.Single(await Links(alias)));
            Assert.Equal((canonical, reference, "confirmed"), Assert.Single(await Candidates(alias)));
            Assert.Equal((reference, filingId, version, indexId, statementId, identifierLocator, versionLocator),
                Assert.Single(await Proofs(alias)));
            Assert.Equal((registerUrl, issuer.ExportUrl, issuer.IndexUrl, issuer.StatementUrl, registerLocator, aliasLocator, filingLocator),
                await db.QuerySingleAsync<(string, string, string, string, string, string, string)>("""
                    SELECT canonical_url, export_url, index_url, xml_url, canonical_locator, alias_locator, declaration_locator
                    FROM read_model.filing_proofs_for_pair(@canonical, @alias)
                    """, new { canonical, alias }));
            Assert.Equal((issuer == publisher ? dossierUrl : otherDossier, indexLocator), await db.QuerySingleAsync<(string, string)>("""
                SELECT dossier_url, index_locator FROM read_model.filing_proofs_for_pair(@canonical, @alias)
                """, new { canonical, alias }));
        }

        async Task AssertUnlinked(Guid alias)
        {
            Assert.Empty(await Links(alias));
            Assert.Empty(await Candidates(alias));
            Assert.Empty(await Proofs(alias));
        }

        async Task AssertDirectoryVeto(string conflictReference, string conflictIdentifier, string conflictDossier)
        {
            await db.ExecuteAsync("""
                INSERT INTO ingestion.filing_entry VALUES
                    (@indexId, @conflictReference, @registerAuthority, @conflictIdentifier, @filingAuthority, @conflictDossier, 'entry conflict');
                INSERT INTO ingestion.filing_withdrawal_key VALUES
                    (@indexId, @conflictReference, @proofSource, 'observation', @conflictReference);
                """, new
            {
                indexId = firstIndexId,
                conflictReference,
                registerAuthority,
                conflictIdentifier,
                filingAuthority,
                conflictDossier,
                proofSource
            });
            Assert.Empty(await Links(firstAlias));
            Assert.Empty(await Proofs(firstAlias));
            Assert.True(await db.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT FROM knowledge.filing_recheck WHERE reference_id = @conflictReference)", new { conflictReference }));
            await new IdentityOperations(dataSource).ReviewNextAsync(new FilingIdentityReview(), default);
            await AssertUnlinked(firstAlias);
            await AssertLinked(peer, second);
            Assert.Equal(firstAlias, await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.disputed_filing"));

            await store.WithdrawAsync(proofSource, "observation", conflictReference, default);
            await AssertLinked(publisher, first);
        }

        async Task AssertProfileLinks(bool includesFirst)
        {
            await using var tx = await db.BeginTransactionAsync();
            var profile = Assert.IsType<CanonicalIdentityReads.VerifiedProfile>(
                await CanonicalIdentityReads.VerifiedProfileAsync(db, tx, canonical, default));
            Assert.Equal(canonical, profile.CanonicalId);
            var sources = JsonSerializer.SerializeToElement(profile.Sources, JsonSerializerOptions.Web).EnumerateArray()
                .Select(source => source.GetProperty("url").GetString()).ToArray();
            Assert.Contains(peer.IndexUrl, sources);
            Assert.Contains(peer.StatementUrl, sources);
            Assert.Equal(includesFirst, sources.Contains(indexUrl));
            Assert.Equal(includesFirst, sources.Contains(statementUrl));
            var links = JsonSerializer.SerializeToElement(profile.Links, JsonSerializerOptions.Web).EnumerateArray().ToArray();
            Assert.Equal(includesFirst ? 2 : 1, links.Length);
            var peerLink = Assert.Single(links, link => link.GetProperty("aliasId").GetGuid() == second.Alias);
            var proof = peerLink.GetProperty("hatvpProof");
            Assert.Equal(registerUrl, proof.GetProperty("actor").GetProperty("url").GetString());
            Assert.Equal(peer.Authority, proof.GetProperty("filing").GetProperty("authority").GetString());
            Assert.Equal(peer.ExportUrl, proof.GetProperty("filing").GetProperty("url").GetString());
            Assert.Equal(peer.IndexUrl, proof.GetProperty("index").GetProperty("url").GetString());
            Assert.Equal(peer.StatementUrl, proof.GetProperty("xml").GetProperty("url").GetString());
            Assert.Equal(JsonValueKind.Null, proof.GetProperty("actor").GetProperty("dossierLocator").ValueKind);
            if (includesFirst)
            {
                var firstLink = Assert.Single(links, link => link.GetProperty("aliasId").GetGuid() == first.Alias);
                Assert.Equal(dossierLocator, firstLink.GetProperty("hatvpProof").GetProperty("actor").GetProperty("dossierLocator").GetString());
            }
            await tx.RollbackAsync();
        }

        Task<long> Archive(string source, string key, string url, char digest) => db.QuerySingleAsync<long>("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
            VALUES (@proofSource, @key, '1', @proofSource, @title, @url, 'Licence ouverte', now(), @sha256)
            RETURNING id
            """, new
        {
            proofSource = source,
            key,
            url,
            title = filingFirst ? "Relevé public" : "Copie du registre",
            sha256 = new string(digest, 64)
        });

        async Task Publish(string source, string url, int edition, char digest, params Observation[] observations)
        {
            var document = new ObservationDocument($"edition:{source}:{edition}", edition.ToString(), source,
                filingFirst ? "Publication des données" : "Édition du répertoire", url, "Licence ouverte",
                DateTimeOffset.UtcNow, day.AddDays(edition), new string(digest, 64));
            var accepted = await store.AcceptAsync(new(source, document, observations, observations.Length, 0,
                new Dictionary<string, int>()), default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        }
    });
}
