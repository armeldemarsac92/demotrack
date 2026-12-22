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

public sealed class GovernmentIdentityTests
{
    [PostgreSqlFact]
    public Task PublishedDossiersKeepTheirDatesAndAllFourPieces() => CheckPublishedDossiersAsync(repeated: false);

    [PostgreSqlFact]
    public Task RepeatedGovernmentDossiersSurviveWithdrawalOfFirstFiling() => CheckPublishedDossiersAsync(repeated: true);

    [PostgreSqlFact]
    public Task RepeatedGovernmentDossiersSurviveWithdrawalOfFirstActInReverseOrder() =>
        CheckPublishedDossiersAsync(repeated: true, reverse: true);

    private static Task CheckPublishedDossiersAsync(bool repeated, bool reverse = false) => WithDatabase(async (dataSource, db) =>
    {
        const string role = "Ministre des archives";
        const string ministry = "Ministère des archives";
        var first = new DateOnly(2025, 1, 2);
        var second = first.AddYears(1);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        var register = new ObservationEvidence("register", "annuaire", "official_record", second.AddDays(1), []);
        var act = new ObservationEvidence("act", "article", "official_decision", second, []);
        var filing = new ObservationEvidence("filing", "declaration", "declaration", null, []);
        string Text(int episode) => $"JORFTEXT99999999999{episode}";
        string Article(int episode) => $"JORFARTI99999999999{episode}";
        string Reference(int episode) => "https://www.legifrance.gouv.fr/jorf/id/" + Text(episode);
        string DossierReference(int episode) => $"{Text(episode)}#{Article(episode)}";
        PersonObservation Person(ObservationEvidence evidence, string key = "person") =>
            new(evidence with { ExternalId = key }, key, "Alix", "Exemple");
        OrganizationObservation Office(ObservationEvidence evidence) => new(evidence with { ExternalId = "office" },
            "office", ministry, "public_body", "public", null, [], []);
        PositionObservation Assignment(int episode, DateOnly day) => new(register with
        { ExternalId = $"assignment-{episode}", ObservedOn = day.AddDays(1), References = [Reference(episode)] },
            "person", "office", role, "administrative_assignment", "observed_current", day, EffectiveFromPrecision: "day");
        NominalDecisionObservation Appointment(int episode, DateOnly day) => new(act with
        {
            ExternalId = $"act-{episode}",
            ObservedOn = day,
            References = [Reference(episode)]
        }, "person", "nomination", Text(episode), Article(episode),
            "Décret fictif", $"Alix Exemple est nommée {role}.", day, day, day, GovernmentRole: role, IdentifierAuthority: "jorf");
        Observation[] Declaration(int number, string person, DateOnly day)
        {
            var record = $"filing-{number}";
            var evidence = filing with { ExternalId = record, Locator = record, SourceRecordId = record };
            return [new DeclarationObservation(evidence, person, record, "1", "DI", null, null),
                new PositionObservation(evidence with { ExternalId = $"mandate-{number}", Locator = record + "/mandate" },
                    person, "office", role, "public_mandate", "unknown", day, EffectiveFromPrecision: "day")];
        }

        var episodes = new[] { (Number: 1, Day: first), (Number: 2, Day: second) };
        if (reverse)
            Array.Reverse(episodes);
        await Publish("register", 'a', [Person(register), Office(register), .. episodes.Select(e => Assignment(e.Number, e.Day))]);
        await Publish("official", 'b', [Person(act), .. episodes.Select(e => Appointment(e.Number, e.Day))], scoped: true);
        await using var app = await StartApiAsync(dataSource);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        if (repeated)
        {
            var initial = episodes[0];
            await Publish("declarations", 'd', [Person(filing), Office(filing), .. Declaration(initial.Number, "person", initial.Day)]);
            var firstDossier = Assert.Single(await Dossiers());
            Assert.Equal((initial.Day, DossierReference(initial.Number)), (firstDossier.Day, firstDossier.Reference));
            await AssertPublished([firstDossier]);
            await Publish("declarations", 'c', [Person(filing), Office(filing),
                .. episodes.SelectMany(e => Declaration(e.Number, "person", e.Day))], publishedOn: second.AddDays(2));
            var both = await Dossiers();
            Assert.Equal(2, both.Length);
            Assert.Equal([first, second], both.Select(d => d.Day));
            Assert.Equal([DossierReference(1), DossierReference(2)], both.Select(d => d.Reference));
            Assert.All(both, d => Assert.Equal((firstDossier.Canonical, firstDossier.Appointed, firstDossier.Declarant),
                (d.Canonical, d.Appointed, d.Declarant)));
            Assert.Equal(3, new[] { firstDossier.Canonical, firstDossier.Appointed, firstDossier.Declarant }.Distinct().Count());
            await AssertPublished(both);
            if (!reverse)
                await AssertArchivedAssignments(both[0].Appointment, both[1].Appointment);

            if (reverse)
                await store.WithdrawAsync("official", "document", Article(1), default);
            else
                await store.WithdrawAsync("declarations", "observation", "filing-1", default);
            Assert.Equal([both[1]], await Dossiers());
            await AssertPublished([both[1]]);

            if (reverse)
                await store.WithdrawAsync("declarations", "observation", "filing-2", default);
            else
                await store.WithdrawAsync("official", "document", Article(2), default);
            await AssertAbsent(firstDossier.Canonical, firstDossier.Appointed, firstDossier.Declarant);
            Assert.True(await projection.RebuildAsync("declarations", default));
            Assert.True(await projection.RebuildAsync("official", default));
            await AssertAbsent(firstDossier.Canonical, firstDossier.Appointed, firstDossier.Declarant);
        }
        else
        {
            await Publish("declarations", 'c', [Person(filing, "first"), Person(filing, "other"), Person(filing, "second"), Office(filing),
                .. Declaration(1, "first", first), .. Declaration(2, "other", first), .. Declaration(3, "second", second)]);
            var dossiers = await Dossiers();
            Assert.Equal(3, dossiers.Length);
            Assert.Equal([first, first, second], dossiers.Select(d => d.Day));
            var canonical = Assert.Single(dossiers.Select(d => d.Canonical).Distinct());
            var appointed = Assert.Single(dossiers.Select(d => d.Appointed).Distinct());
            Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
            Assert.Equal(12, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.government_pieces(@canonical, @appointed)",
                new { canonical, appointed }));
            await AssertProfiles(dossiers);

            // The dossier attests the assignment. It does not merge the two ministries.
            var office = await db.QuerySingleAsync<Guid>("""
                SELECT DISTINCT organization_id FROM read_model.position WHERE source = 'declarations'
                """);
            var timeline = await client.GetFromJsonAsync<JsonElement>(
                $"/api/canonical/entities/{office}/chronology?limit=1");
            var item = Assert.Single(timeline.GetProperty("items").EnumerateArray());
            Assert.Equal(office, item.GetProperty("organizationId").GetGuid());
            Assert.Equal(dossiers[2].Mandate, item.GetProperty("evidenceId").GetInt64());
            Assert.Equal(dossiers[2].Assignment, item.GetProperty("factId").GetInt64());
            var cursor = Uri.EscapeDataString(timeline.GetProperty("next").GetString()!);
            var prior = await client.GetFromJsonAsync<JsonElement>(
                $"/api/canonical/entities/{office}/chronology?limit=1&after={cursor}");
            var earlier = Assert.Single(prior.GetProperty("items").EnumerateArray());
            Assert.Equal(office, earlier.GetProperty("organizationId").GetGuid());
            Assert.Equal(dossiers[0].Assignment, earlier.GetProperty("factId").GetInt64());
            Assert.Equal(JsonValueKind.Null, prior.GetProperty("next").ValueKind);

            var graph = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/{office}/neighbors");
            var edge = Assert.Single(graph.GetProperty("items").EnumerateArray(),
                row => row.GetProperty("factId").GetInt64() == dossiers[2].Assignment);
            var proof = await client.GetFromJsonAsync<JsonElement>(
                $"/api/canonical/graph/edges/{edge.GetProperty("edgeId").GetInt64()}/evidence?rootId={office}");
            Assert.DoesNotContain(proof.GetProperty("corroboratingProofs").EnumerateArray(),
                row => row.GetProperty("proof").GetProperty("evidenceId").GetInt64() == dossiers[2].Assignment);
            await store.WithdrawAsync("declarations", "observation", "filing-2", default);
            await AssertProfiles([dossiers[0], dossiers[2]]);
            await store.WithdrawAsync("official", "document", Article(2), default);
            await AssertProfiles([dossiers[0]]);
            await store.WithdrawAsync("register", "observation", "canonical:person:person", default);
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM read_model.current_person_link)"));
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL)"));
            Assert.True(await projection.RebuildAsync("register", default));
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM read_model.current_person_link)"));
        }

        async Task<(Guid Canonical, Guid Appointed, Guid Declarant, long Assignment, long Appointment,
            long Mandate, long Filing, DateOnly Day, string Reference)[]> Dossiers() => (await db.QueryAsync<(Guid, Guid, Guid, long,
            long, long, long, DateOnly, string)>("""
            SELECT canonical_id, appointed_id, declarant_id, assignment_id, appointment_id, mandate_id, filing_id, starts_on, reference_id
            FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL AND state = 'confirmed'
            ORDER BY starts_on, filing_id
            """)).ToArray();

        async Task AssertPublished((Guid Canonical, Guid Appointed, Guid Declarant, long Assignment, long Appointment,
            long Mandate, long Filing, DateOnly Day, string Reference)[] expected)
        {
            var (canonical, appointed, declarant, _, _, _, _, _, _) = expected[0];
            Assert.Equal(new[] { (canonical, appointed), (canonical, declarant) }.Order(),
                (await db.QueryAsync<(Guid, Guid)>("SELECT canonical_id, alias_id FROM read_model.current_person_link")).Order());
            var observations = expected.SelectMany(d => new[] { d.Assignment, d.Appointment, d.Mandate, d.Filing }).Order().ToArray();
            Assert.Equal(expected.Length * 4, observations.Distinct().Count());
            foreach (var member in new[] { appointed, declarant })
                Assert.Equal(observations, await db.QueryAsync<long>("""
                    SELECT observation_id FROM read_model.government_pieces(@canonical, @member) ORDER BY observation_id
                    """, new { canonical, member }));
            var members = new[] { canonical, appointed, declarant };
            foreach (var member in members)
            {
                Assert.Equal(canonical, await Resolve(member));
                var incidence = await db.QueryAsync<Guid>("""
                    SELECT unnest(incidence.members) FROM read_model.resolve_public_graph_node(@member) root
                    CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, root.kind, 0) incidence
                    """, new { member });
                Assert.Equal(members.Order(), incidence.Order());
            }
            await AssertProfiles(expected);
        }

        // Exercise both contracts of the retained adapter without copying a
        // historical database. The live decisions are left in the publication index.
        async Task AssertArchivedAssignments(long firstAct, long secondAct)
        {
            await using var tx = await db.BeginTransactionAsync();
            await db.ExecuteAsync("""
                CREATE TABLE archived_episode AS
                SELECT * FROM read_model.government_dossier WHERE appointment_id = @firstAct;
                UPDATE archived_episode SET rule_version = 1;
                CREATE OR REPLACE VIEW read_model.archived_government_support AS SELECT * FROM archived_episode;
                """, new { firstAct }, tx);
            Task<long[]> CurrentActs() => db.QuerySingleAsync<long[]>("""
                SELECT coalesce(array_agg(appointment_id), '{}'::bigint[])
                FROM read_model.government_dossier WHERE rule_version = 2
                """, transaction: tx);
            Assert.Equal([secondAct, secondAct], await CurrentActs());

            // The archive pairs the first assignment with the second act.
            // Neither pairing is then unique across both generations.
            await db.ExecuteAsync("UPDATE archived_episode SET appointment_id = @secondAct", new { secondAct }, tx);
            Assert.Empty(await CurrentActs());
            await tx.RollbackAsync();
        }

        async Task AssertAbsent(Guid canonical, Guid appointed, Guid declarant)
        {
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM read_model.current_person_link)"));
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL AND state = 'confirmed')"));
            foreach (var member in new[] { canonical, appointed, declarant })
            {
                Assert.Equal(member, await Resolve(member));
                Assert.Empty(await db.QueryAsync<long>("SELECT observation_id FROM read_model.government_pieces(@canonical, @member)",
                    new { canonical, member }));
                var profile = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{member}/identity");
                Assert.Equal(member, profile.GetProperty("canonicalId").GetGuid());
                Assert.Empty(profile.GetProperty("links").EnumerateArray());
                using var legacy = await client.GetAsync($"/api/persons/{member}/verified-identity");
                Assert.Equal(System.Net.HttpStatusCode.NotFound, legacy.StatusCode);
            }
        }

        Task<Guid> Resolve(Guid member) => db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@member)", new { member });

        async Task AssertProfiles((Guid Canonical, Guid Appointed, Guid Declarant, long Assignment, long Appointment,
            long Mandate, long Filing, DateOnly Day, string Reference)[] expected)
        {
            var canonical = Assert.Single(expected.Select(d => d.Canonical).Distinct());
            var appointed = Assert.Single(expected.Select(d => d.Appointed).Distinct());
            var members = expected.Select(d => d.Declarant).Append(canonical).Append(appointed).Distinct().ToArray();
            foreach (var member in repeated ? members : [appointed])
                foreach (var route in new[] { $"/api/canonical/entities/{member}/identity", $"/api/persons/{member}/verified-identity" })
                {
                    var profile = await client.GetFromJsonAsync<JsonElement>(route);
                    Assert.Equal(members.Length, profile.GetProperty("identities").GetArrayLength());
                    var links = profile.GetProperty("links").EnumerateArray().ToArray();
                    Assert.Equal(expected.Length * 2, links.Length);
                    Assert.Equal(links.Select(l => l.GetProperty("comparisonDate").Deserialize<DateOnly>()).Order(),
                        links.Select(l => l.GetProperty("comparisonDate").Deserialize<DateOnly>()));
                    foreach (var dossier in expected)
                    {
                        var matches = links.Where(l => l.GetProperty("governmentDossier").GetProperty("filingId").GetInt64() == dossier.Filing).ToArray();
                        Assert.Equal(new[] { dossier.Appointed, dossier.Declarant }.Order(),
                            matches.Select(l => l.GetProperty("aliasId").GetGuid()).Order());
                        foreach (var link in matches)
                        {
                            Assert.Equal(dossier.Reference, link.GetProperty("referenceId").GetString());
                            Assert.Equal(dossier.Day, link.GetProperty("comparisonDate").Deserialize<DateOnly>());
                            var proofs = link.GetProperty("documentaryProofs").EnumerateArray().ToArray();
                            Assert.Equal(["assignment", "appointment", "declared_mandate", "declaration"],
                                proofs.Select(p => p.GetProperty("kind").GetString()));
                            Assert.Equal([dossier.Assignment, dossier.Appointment, dossier.Mandate, dossier.Filing],
                                proofs.Select(p => p.GetProperty("observationId").GetInt64()));
                            Assert.Equal(4, link.GetProperty("sources").GetArrayLength());
                        }
                    }
                }

            var chronology = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{canonical}/chronology");
            var roles = chronology.GetProperty("items").EnumerateArray().ToArray();
            foreach (var episode in expected.GroupBy(d => d.Assignment))
            {
                var role = Assert.Single(roles, r => r.GetProperty("evidenceId").GetInt64() == episode.Key);
                Assert.DoesNotContain(roles, r => episode.Any(d => d.Mandate == r.GetProperty("evidenceId").GetInt64()));
                var proofs = role.GetProperty("factEvidence").EnumerateArray().ToArray();
                Assert.Equal(episode.Select(d => d.Mandate).Distinct().Order(),
                    proofs.Where(p => p.GetProperty("kind").GetString() == "corroborating_position")
                        .Select(p => p.GetProperty("evidenceId").GetInt64()).Order());
                var decision = Assert.Single(proofs, p => p.GetProperty("kind").GetString() == "appointment");
                Assert.Equal(episode.First().Appointment, decision.GetProperty("evidenceId").GetInt64());
                Assert.Equal(episode.First().Day, decision.GetProperty("effectiveOn").Deserialize<DateOnly>());
                Assert.Equal(episode.First().Day, decision.GetProperty("signedOn").Deserialize<DateOnly>());
            }
        }

        async Task Publish(string source, char digest, Observation[] rows, bool scoped = false, DateOnly? publishedOn = null)
        {
            var document = new ObservationDocument(source, "1", source, "Pièce fictive", "https://example.test/" + source,
                "Test", DateTimeOffset.UtcNow, publishedOn ?? second.AddDays(1), new string(digest, 64));
            var snapshot = new ObservationSnapshot(source, document, rows, rows.Length, 0, new Dictionary<string, int>())
            { Overlapping = scoped };
            var accepted = await store.AcceptAsync(snapshot, default, scope: scoped ? source : "");
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        }
    });

    [PostgreSqlFact]
    public Task ThreeIndependentExactProofsCorroborateUntilCompetitionOrWithdrawal() => WithDatabase(async (dataSource, db) =>
    {
        const string role = "Première ministre";
        const string holder = "Alix Exemple";
        const string text = "JORFTEXT999999999991", article = "JORFARTI999999999992";
        const string reference = "https://www.legifrance.gouv.fr/jorf/id/" + text;
        var start = new DateOnly(2025, 1, 2);
        var observed = start.AddDays(5);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        var decision = new ObservationEvidence("nomination", "article 1", "official_decision", start, [reference]);
        var assignment = new ObservationEvidence("affectation", "annuaire/1", "official_record", observed, [reference]);
        var filing = new ObservationEvidence("filing", "filing/1", "declaration", null, [], SourceRecordId: "filing");
        await Publish("registre", 'a', [
            new PersonObservation(assignment with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            Office(assignment),
            new PositionObservation(assignment, "person", "office", role, "administrative_assignment", "observed_current"),
            .. ElectoralRows(assignment, MandateBasis.Exercise)
        ]);
        await Publish("other-appointment", '1', [
            new PersonObservation(decision with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            new NominalDecisionObservation(decision, "person", "nomination", text, article, "Autre acte",
                $"{holder} est nommée {role}.", start, start, start, ExtractedRoleTitle: role, IdentifierAuthority: "jorf")
        ], scoped: true);
        await Publish("dossier", 'c', Declaration(filing));
        Assert.Empty(await Links());
        await store.WithdrawAsync("other-appointment", "document", "other-appointment", default);
        await Publish("jorf", 'b', [
            new PersonObservation(decision with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            new NominalDecisionObservation(decision, "person", "nomination", text, article, "Décret fictif",
                $"{holder} est nommée {role}.", start, start, start,
                GovernmentRole: role, IdentifierAuthority: "jorf", Capacity: GovernmentCapacity.Head),
            new NominalDecisionObservation(decision with { ExternalId = "sans-date" }, "person", "nomination", text,
                "JORFARTI999999999993", "Acte à contrôler", $"{holder} est nommée {role}.", start, start,
                GovernmentRole: role, IdentifierAuthority: "jorf")
        ], scoped: true);
        // Different source names are insufficient when the material or its producer is shared.
        await Publish("same-producer", 'e', Declaration(filing), producer: "registre");
        await Publish("same-document", 'a', Declaration(filing));
        var links = (await Links()).ToArray();
        Assert.Equal(1, await ResolutionCount("confirmed"));
        Assert.Equal(2, links.Length);
        Assert.Single(links.Select(l => l.Canonical).Distinct());
        foreach (var member in links.Select(link => link.Alias).Prepend(links[0].Canonical))
        {
            var incidence = await db.QueryAsync<Guid>("""
                SELECT unnest(incidence.members) FROM read_model.resolve_public_graph_node(@member) root
                CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, root.kind, 0) incidence
                """, new { member });
            Assert.Equal(links.Select(link => link.Alias).Prepend(links[0].Canonical).Order(), incidence.Order());
        }
        Assert.True(await projection.RebuildAsync("dossier", default));
        Assert.Equal(1, await ResolutionCount("confirmed"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.government_dossier_resolution"));
        await Publish("unrelated-register", '9', [
            new PersonObservation(decision with { ExternalId = "other" }, "other", "Noa", "Autre"),
            new NominalDecisionObservation(decision with { ExternalId = "other-act" }, "other", "nomination",
                "JORFTEXT999999999994", "JORFARTI999999999995", "Acte indépendant", "Noa Autre est nommé.",
                start, start, start, GovernmentRole: role, IdentifierAuthority: "jorf")
        ], scoped: true);
        await using (var transaction = await db.BeginTransactionAsync())
        {
            Assert.False((await GovernmentIdentityProjection.RefreshAsync(db, transaction,
                ProjectionChange.Rebuild("dossier"), "rebuild_repair", default)).Changed);
            var actual = await db.QueryAsync<long>("""
                SELECT (classid::bigint << 32) | objid::bigint FROM pg_locks
                WHERE pid = pg_backend_pid() AND locktype = 'advisory' AND granted
                """, transaction: transaction);
            var expected = await db.ExecuteScalarAsync<long>("""
                SELECT hashtextextended(holder_name, 517) FROM knowledge.government_dossier_resolution
                WHERE retired_at IS NULL
                """, transaction: transaction);
            Assert.Equal(expected, Assert.Single(actual));
            await transaction.CommitAsync();
        }
        await using var app = await StartApiAsync(dataSource);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var identity in links.Select(l => l.Alias).Prepend(links[0].Canonical))
        {
            var profile = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{identity}/identity");
            Assert.Equal(links[0].Canonical, profile.GetProperty("canonicalId").GetGuid());
            Assert.Equal(3, profile.GetProperty("identities").GetArrayLength());
            Assert.All(profile.GetProperty("links").EnumerateArray(), link =>
            {
                Assert.Equal("government_appointment", link.GetProperty("method").GetString());
                Assert.False(link.GetProperty("usesSignature").GetBoolean());
                Assert.Equal(start, link.GetProperty("comparisonDate").Deserialize<DateOnly>());
                Assert.True(link.GetProperty("claimEvidenceId").GetInt64() > 0);
                Assert.True(link.GetProperty("decisionEvidenceId").GetInt64() > 0);
                Assert.Equal(["assignment", "appointment", "declared_mandate", "declaration"],
                    link.GetProperty("documentaryProofs").EnumerateArray().Select(p => p.GetProperty("kind").GetString()));
                Assert.All(link.GetProperty("documentaryProofs").EnumerateArray(), proof =>
                {
                    Assert.True(proof.GetProperty("observationId").GetInt64() > 0);
                    Assert.False(string.IsNullOrWhiteSpace(proof.GetProperty("locator").GetString()));
                    Assert.Equal(64, proof.GetProperty("sha256").GetString()!.Length);
                    Assert.False(string.IsNullOrWhiteSpace(proof.GetProperty("url").GetString()));
                });
            });
        }
        // A public job and its holder's office can belong to distinct members.
        // The grouped read must supply the same dossier as the identity page.
        async Task<ILookup<(Guid, Guid), CanonicalIdentityReads.MemberProof>> MemberProofs()
        {
            await using var tx = await db.BeginTransactionAsync();
            return await CanonicalIdentityReads.MemberProofsAsync(db, tx, links, default);
        }

        var corroborations = await MemberProofs();
        Assert.All(links, link => Assert.Equal(4, corroborations[link].Count()));
        var legacy = await client.GetFromJsonAsync<JsonElement>($"/api/persons/{links[0].Alias}/verified-identity");
        Assert.Equal(3, legacy.GetProperty("identities").GetArrayLength());
        Assert.Equal(2, legacy.GetProperty("links").GetArrayLength());

        // The restored publication adapter must invalidate the entire dossier
        // even when an exclusion concerns the two documentary companions.
        if (await db.ExecuteScalarAsync<bool>("SELECT to_regclass('knowledge.identity_exclusion') IS NOT NULL"))
        {
            var exclusion = await db.ExecuteScalarAsync<long>("""
                INSERT INTO knowledge.identity_exclusion(left_source, left_id, right_source, right_id)
                SELECT left_member.source, left_member.source_entity_id, right_member.source, right_member.source_entity_id
                FROM knowledge.identity left_member, knowledge.identity right_member
                WHERE left_member.id = ANY(@aliases) AND right_member.id = ANY(@aliases)
                  AND (left_member.source, left_member.source_entity_id) < (right_member.source, right_member.source_entity_id)
                RETURNING id
                """, new { aliases = links.Select(link => link.Alias).ToArray() });
            await AssertDossierAbsent(links);
            await db.ExecuteAsync("UPDATE knowledge.identity_exclusion SET restored_at = clock_timestamp() WHERE id = @exclusion", new { exclusion });
            Assert.Equal(2, (await Links()).Count());
        }
        // An independent mandate link may make the assignment holder an alias
        // of a different canonical identity. It must not extend the dossier.
        await Publish("elected-register", '2', [
            new PersonObservation(assignment with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            .. ElectoralRows(assignment, MandateBasis.Register)
        ]);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'dated_mandate' AND state = 'confirmed'"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.government_dossier"));
        Assert.Single(await Links());
        await store.WithdrawAsync("elected-register", "document", "elected-register", default);
        Assert.Equal(2, (await Links()).Count());
        await Publish("concurrent", 'd', Declaration(filing));
        await AssertDossierAbsent(links);
        Assert.Equal(2, await ResolutionCount("ambiguous"));
        Assert.True(await projection.RebuildAsync("concurrent", default));
        Assert.Empty(await Links());
        await store.WithdrawAsync("concurrent", "document", "concurrent", default);
        Assert.Equal(2, (await Links()).Count());
        Assert.Equal(1, await ResolutionCount("confirmed"));
        Assert.Equal(0, await ResolutionCount("ambiguous"));
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.government_dossier_resolution"));

        await Publish("dossier", '7', Declaration(filing).Where(row => row is not PositionObservation).ToArray(), publishedOn: observed.AddDays(1));
        Assert.Empty(await Links());
        Assert.Equal(0, await ResolutionCount("confirmed"));
        await Publish("dossier", '8', Declaration(filing), publishedOn: observed.AddDays(2));
        Assert.Equal(2, (await Links()).Count());

        await store.WithdrawAsync("dossier", "observation", "filing", default);
        Assert.Empty(await Links());
        Assert.Empty(await MemberProofs());
        Assert.Equal(0, await ResolutionCount("confirmed"));
        await Publish("new-dossier", 'f', Declaration(filing, professional: true));
        Assert.Equal(2, (await Links()).Count());
        await store.WithdrawAsync("new-dossier", "observation", "office", default);
        Assert.Empty(await Links());
        Assert.Equal(0, await ResolutionCount("confirmed"));
        await Publish("replacement-dossier", '6', Declaration(filing));
        Assert.Equal(2, (await Links()).Count());

        // The same spelling in an unrelated day block must not wait on a
        // government holder lock, even when that holder has a live dossier.
        var unrelated = assignment with { References = ["https://example.test/other"] };
        await Publish("unrelated-position", '5', OtherPositions(unrelated, start.AddDays(-1), 1));
        await using (var blocker = await db.BeginTransactionAsync())
        {
            Assert.Single((await new GovernmentIdentityDependencies(db, blocker, default)
                .LockAsync(ProjectionChange.Rebuild("replacement-dossier"))).Names);
            await using var independent = await dataSource.OpenConnectionAsync();
            await using var transaction = await independent.BeginTransactionAsync();
            await independent.ExecuteAsync("SET LOCAL lock_timeout = '500ms'", transaction: transaction);
            Assert.False((await GovernmentIdentityProjection.RefreshAsync(independent, transaction,
                ProjectionChange.Rebuild("unrelated-position"), "rebuild_repair", default)).Changed);
            await transaction.CommitAsync();
            await blocker.CommitAsync();
        }

        // Lock an episode before its first matching appointment even exists.
        // Admission can proceed, but adjudication must serialize on the block.
        ObservationBatchAccepted firstAppointment;
        await using (var blocker = await db.BeginTransactionAsync())
        {
            Assert.Empty((await new GovernmentIdentityDependencies(db, blocker, default)
                .LockAsync(ProjectionChange.Rebuild("unrelated-position"))).Names);
            var earlier = start.AddDays(-1);
            firstAppointment = await Accept("first-appointment", '3', [
                new PersonObservation(decision with { ExternalId = "person" }, "person", "Alix", "Exemple"),
                new NominalDecisionObservation(decision, "person", "nomination",
                    "JORFTEXT999999999996", "JORFARTI999999999997", "Acte nouveau", $"{holder} est nommée {role}.",
                    earlier, earlier, earlier, GovernmentRole: role, IdentifierAuthority: "jorf")
            ], scoped: true);
            await using var independent = await dataSource.OpenConnectionAsync();
            await using var transaction = await independent.BeginTransactionAsync();
            await independent.ExecuteAsync("SET LOCAL lock_timeout = '500ms'", transaction: transaction);
            var conflict = await Assert.ThrowsAsync<PostgresException>(() => new GovernmentIdentityDependencies(independent, transaction, default)
                .LockAsync(ProjectionChange.Publication(firstAppointment.ImportId)));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, conflict.SqlState);
            await transaction.RollbackAsync();
            await blocker.CommitAsync();
        }
        await projection.ProjectAsync(firstAppointment, default);
        Assert.Equal(2, (await Links()).Count());

        // These positions cannot corroborate a government appointment, but
        // they do count towards the existing limit on its exact day block.
        await Publish("counted-positions", '4', OtherPositions(unrelated, start, 20));
        Assert.Empty(await Links());
        Assert.Equal(0, await ResolutionCount("confirmed"));
        await store.WithdrawAsync("counted-positions", "document", "counted-positions", default);
        var finalLinks = (await Links()).ToArray();
        Assert.Equal(2, finalLinks.Length);
        Assert.Equal(1, await ResolutionCount("confirmed"));

        // The declaration date cannot disambiguate two nominations in a cited text.
        await Publish("another-order", '0', [
            new PersonObservation(decision with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            new NominalDecisionObservation(decision, "person", "nomination", text, "JORFARTI999999999994",
                "Décret fictif", $"{holder} est nommée {role}.", start, start, start.AddDays(1),
                GovernmentRole: role, IdentifierAuthority: "jorf")
        ], scoped: true);
        await AssertDossierAbsent(finalLinks);
        await store.WithdrawAsync("another-order", "document", "another-order", default);
        Assert.Equal(2, (await Links()).Count());
        await store.WithdrawAsync("jorf", "document", article, default);
        await AssertDossierAbsent(finalLinks);
        Assert.Equal(0, await ResolutionCount("confirmed"));

        async Task AssertDossierAbsent((Guid Canonical, Guid Alias)[] absent)
        {
            Assert.Empty(await Links());
            foreach (var member in absent.Select(link => link.Alias).Prepend(absent[0].Canonical))
            {
                var incidence = await db.QueryAsync<Guid>("""
                    SELECT unnest(incidence.members) FROM read_model.resolve_public_graph_node(@member) root
                    CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, root.kind, 0) incidence
                    """, new { member });
                Assert.DoesNotContain(incidence, id => id != member);
                Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                    SELECT count(*) FROM read_model.government_pieces(@canonical, @member)
                    """, new { canonical = absent[0].Canonical, member }));
            }
        }

        Observation[] ElectoralRows(ObservationEvidence evidence, MandateBasis basis) => [
            new OrganizationObservation(evidence with { ExternalId = "council", References = [] }, "council", "Conseil",
                "documented_organization", "public", null, [], []),
            new PositionObservation(evidence with { ExternalId = "electoral", References = [] }, "person", "council", "Conseillère régionale",
                "elected_mandate", "observed_current", start.AddYears(-1),
                Mandate: new MandateEvidence(basis, "regional councillor", ["district-1"]), EffectiveFromPrecision: "day")
        ];

        Observation[] Declaration(ObservationEvidence evidence, bool professional = false) => [
            new PersonObservation(evidence with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            Office(evidence),
            new DeclarationObservation(evidence, "person", "filing", "1", "DI", null, null),
            new PositionObservation(evidence with { ExternalId = "mandate", Locator = evidence.Locator +
                (professional ? "/activProfCinqDerniereDto/items[1]" : "/general/organe/labelOrgane") },
                "person", "office", role, professional ? "professional" : "public_mandate", "unknown", start, EffectiveFromPrecision: "day")
        ];

        Observation[] OtherPositions(ObservationEvidence evidence, DateOnly day, int count) => [
            new PersonObservation(evidence with { ExternalId = "person" }, "person", "Alix", "Exemple"),
            Office(evidence),
            .. Enumerable.Range(0, count).Select(i => new PositionObservation(evidence with { ExternalId = $"other-{i}" },
                "person", "office", "Activité indépendante", "management", "ended", day))
        ];

        OrganizationObservation Office(ObservationEvidence evidence) => new(evidence with { ExternalId = "office" }, "office", role,
            "public_body", "public", null, [], []);

        async Task Publish(string source, char digest, Observation[] rows, bool scoped = false, string? producer = null, DateOnly? publishedOn = null) =>
            await projection.ProjectAsync(await Accept(source, digest, rows, scoped, producer, publishedOn), default);

        async Task<ObservationBatchAccepted> Accept(string source, char digest, Observation[] rows, bool scoped = false, string? producer = null, DateOnly? publishedOn = null)
        {
            var document = new ObservationDocument(source, "1", producer ?? source, "Pièce fictive", "https://example.test/" + source,
                "Test", DateTimeOffset.UtcNow, publishedOn ?? observed, new string(digest, 64));
            var snapshot = new ObservationSnapshot(source, document, rows, rows.Length, 0, new Dictionary<string, int>())
            { Overlapping = scoped };
            var result = await store.AcceptAsync(snapshot, default, scope: scoped ? source : "");
            Assert.Equal("accepted", result.Outcome);
            return ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision);
        }

        Task<int> ResolutionCount(string state) => db.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL AND state = @state", new { state });

        Task<IEnumerable<(Guid Canonical, Guid Alias)>> Links() => db.QueryAsync<(Guid, Guid)>(
            "SELECT canonical_id, alias_id FROM read_model.current_person_link");
    });
}
