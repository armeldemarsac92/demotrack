using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ArchivedSenateTests
{
    [Theory]
    [InlineData("vendredi 6 mars 2026")]
    [InlineData("mercredi 17 février 2026")]
    [InlineData("mardi 17 février 2026 - 18 février 2026")]
    public void ADateAfterDepositOrAContradictoryHeadingCannotDateTheHearing(string heading)
    {
        Assert.Null(HearingDate.Parse(heading, new DateOnly(2026, 3, 5)));
    }

    [Fact]
    public void SpeakerAndHearingComeFromTheSameAnchoredIntervention()
    {
        const string url = "https://www.senat.fr/compte-rendu-commissions/20250324/cult.html#par8";
        const string date = "Mercredi 26 mars 2025";
        const string label = "Mme Camille Exemple, directrice de l’Institut des Estuaires";
        var hearing = new HearingReference(new DateOnly(2025, 3, 26), "toc1", "toc2", "par8");
        var html = System.Text.Encoding.UTF8.GetBytes($"""
            <!doctype html><html><head><meta charset="utf-8"><title>Culture</title></head>
            <body><header><h1 class="page-title">COMPTES RENDUS DE LA COMMISSION</h1></header>
            <div class="page-content"><div class="container">
              <ul class="list-links"><li><a href="#toc1">{date}</a><ul>
                <li><a href="#toc2">Audition commune</a></li><li><a href="#toc3">Audition publique</a></li>
              </ul></li></ul>
              <a name="toc1"></a><h2>{date}</h2><h3 id="toc2">Audition commune</h3>
              <a name="par8"></a><p><strong>{label}</strong>. – Je remercie <strong>M. Autre Exemple</strong>.</p>
              <h3 id="toc3">Audition publique</h3>
            </div></div></body></html>
            """);
        var sha = Convert.ToHexStringLower(SHA256.HashData(html));
        Assert.True(SenateHearingMinutes.Matches(hearing, html, sha, url, [date, label], "Camille Exemple", hearing.On));
        Assert.False(SenateHearingMinutes.Matches(hearing, html, sha, url, [date, "M. Autre Exemple"], "Autre Exemple", hearing.On));
        Assert.False(SenateHearingMinutes.Matches(hearing with { Session = "toc3" }, html, sha, url, [date, label], "Camille Exemple", hearing.On));
        Assert.False(SenateHearingMinutes.Matches(hearing, html, sha, url, [date, label], "Autre Exemple", hearing.On));
        Assert.False(SenateHearingMinutes.Matches(hearing, html, sha, url, [date, label], "Camille Exemple", hearing.On.AddDays(-1)));
        Assert.False(SenateHearingMinutes.Matches(hearing, html[..^1], sha, url, [date, label], "Camille Exemple", hearing.On));
    }

    [PostgreSqlFact]
    public Task ContradictoryHearingWaitsForCorrectionAndWithdrawalRevokesTheArchive() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string kind = SenateHearingAnalysisEnrichment.Kind;
            const string requestKey = "r24-999:hearings";
            const string url = "https://www.senat.fr/rap/r24-999/r24-9991.html";
            const string cover = "https://www.senat.fr/rap/r24-999/r24-999.html";
            const string title = "Annexe de qualification";
            const string producer = "Sénat";
            const string license = "Conditions de reproduction du Sénat (https://www.senat.fr/mentions-legales.html)";
            const string depositedOn = "2026-03-05";
            const string contract = "senate-hearing-affiliations-v3";
            const string model = "qualification";
            const string person = "Camille Exemple";
            const string organization = "Institut des Estuaires";
            const string role = "directrice de recherche";
            var input = JsonSerializer.Serialize(new
            {
                source = new { Title = title, Producer = producer, Url = url, License = license, DepositedOn = depositedOn },
                paragraphs = new[]
                {
                    new { paragraph = 1, text = "Séance du mardi 17 février 2026" },
                    new { paragraph = 2, text = organization },
                    new { paragraph = 3, text = $"Dominique Exemple, {role}." },
                    new { paragraph = 4, text = $"{person}, {role} ({organization})." }
                }
            });
            var request = JsonSerializer.Serialize(new { model, input });
            string Response(string date, bool includeUndated = true)
            {
                var undated = new { person, organization, role, hearing_on = (string?)null, paragraphs = new int?[] { null, 4 } };
                var dated = undated with { person = "Dominique Exemple", hearing_on = date, paragraphs = [1, 3, 2] };
                var output = JsonSerializer.Serialize(new { affiliations = includeUndated ? new[] { dated, undated } : [dated] });
                return JsonSerializer.Serialize(new
                {
                    status = "completed",
                    output = new[] { new
                    {
                        type = "message", role = "assistant", status = "completed",
                        content = new[] { new { type = "output_text", text = output } }
                    } }
                });
            }

            var response = Response("2026-03-06", includeUndated: false);
            var approvedSha256 = Convert.ToHexStringLower(SHA256.HashData("Annexe fictive"u8));
            var attemptId = Guid.NewGuid();
            var documentVersion = $"{contract}:{depositedOn}";
            await db.ExecuteAsync("""
                INSERT INTO ingestion.source (key) VALUES (@kind) ON CONFLICT DO NOTHING;
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day) VALUES (current_date);
                INSERT INTO knowledge.document_analysis_attempt
                    (id, reuse_key, model, contract_version, prompt_version, schema_version, pricing_version,
                     request_sha256, request_json, origin_kind, origin_request_key, origin_lease_token,
                     budget_day, reserved_cost_usd, status, response_json)
                VALUES (@attemptId, repeat('b', 64), @model, @contract, '4', '2', 'test',
                        encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @request, @kind, @requestKey,
                        gen_random_uuid(), current_date, 0.01, 'response_received', @response);
                WITH document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                                                    collected_at, published_on, sha256)
                    VALUES (@kind, @requestKey, 'analysis-input:' || @documentVersion, @producer, @title, @url,
                            @license, now(), CAST(@depositedOn AS date), @approvedSha256)
                    RETURNING id
                ), binding AS (
                    INSERT INTO knowledge.document_analysis_binding
                        (attempt_id, kind, request_key, input_revision, documentary_generation,
                         document_sha256, document_version, input_document_id, document_aliases)
                    SELECT @attemptId, @kind, @requestKey, id, 1, @approvedSha256, @documentVersion, id, ARRAY[@url, @cover]
                    FROM document RETURNING attempt_id, input_revision, documentary_generation
                )
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, documentary_generation,
                                                           continuation, documentary_input, senate_analysis_capture)
                SELECT @kind, @requestKey, binding.input_revision, 1, binding.documentary_generation,
                       attempt.id::text, decode(attempt.reuse_key, 'hex'),
                       jsonb_build_object('Mode', 'catalogue', 'Selector', CAST(@cover AS text),
                                          'ArchiveSession', NULL, 'ExecutionOrigin', 'manual_import')
                FROM binding JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                """, new
            {
                kind,
                requestKey,
                url,
                cover,
                title,
                producer,
                license,
                depositedOn,
                contract,
                model,
                request,
                response,
                approvedSha256,
                attemptId,
                documentVersion
            });

            var token = CancellationToken.None;
            var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(kind, token));
            var reader = new SenateHearingAnalysisEnrichment(dataSource);
            var archived = Assert.IsType<ArchivedSenateAnalysis>(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Equal(attemptId, archived.AttemptId);
            Assert.Equal(1, archived.PendingDates);
            Assert.Equal("manual_import", archived.ExecutionOrigin);
            Assert.Empty(archived.Affiliations);

            await db.ExecuteAsync("UPDATE knowledge.document_analysis_attempt SET response_json = @correction",
                new { correction = Response("2026-02-18") });
            var unanchored = Assert.IsType<ArchivedSenateAnalysis>(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Equal(1, unanchored.PendingDates);
            var affiliation = Assert.Single(unanchored.Affiliations);
            Assert.Equal(person, affiliation.Person);
            Assert.Equal(organization, affiliation.Organization);
            Assert.Equal(role, affiliation.Role);
            Assert.Null(affiliation.HearingOn);
            Assert.Equal(4, affiliation.RoleParagraph);

            await db.ExecuteAsync("UPDATE knowledge.document_analysis_attempt SET response_json = @correction",
                new { correction = Response("2026-02-17") });
            var corrected = Assert.IsType<ArchivedSenateAnalysis>(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Equal(0, corrected.PendingDates);
            Assert.Contains(affiliation, corrected.Affiliations);
            var hearing = Assert.Single(corrected.Affiliations, a => a.HearingOn.HasValue);
            Assert.Equal(new DateOnly(2026, 2, 17), hearing.HearingOn);
            Assert.Equal((1, 3, 2), (hearing.DateParagraph, hearing.RoleParagraph, hearing.OrganizationParagraph));
            Assert.Null(await reader.ReadArchivedAsync(claim with { LeaseToken = Guid.NewGuid() }, approvedSha256, token));

            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET senate_analysis_capture = senate_analysis_capture ||
                    jsonb_build_object('Mode', 'manual', 'Selector', CAST(@path AS text));
                UPDATE knowledge.document_analysis_binding SET document_aliases = ARRAY[@url];
                """, new { path = new Uri(url).AbsolutePath, url });
            Assert.Null(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            await db.ExecuteAsync("UPDATE knowledge.document_analysis_binding SET document_aliases = ARRAY[@url, @cover]",
                new { url, cover });
            Assert.NotNull(await reader.ReadArchivedAsync(claim, approvedSha256, token));

            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET lease_expires_at = now() - interval '1 second'");
            Assert.Equal("review-pending", await reader.ReplayArchivedAsync(token));
            Assert.Equal(attemptId.ToString(), await db.ExecuteScalarAsync<string>("SELECT continuation FROM knowledge.enrichment_request"));

            await new SnapshotStore(dataSource).WithdrawAsync(kind, "document", cover, token);
            Assert.Null(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT attempt.request_json IS NULL AND attempt.response_json IS NULL
                    AND attempt.payload_redacted_at IS NOT NULL AND binding.withdrawn_at IS NOT NULL
                FROM knowledge.document_analysis_attempt AS attempt
                JOIN knowledge.document_analysis_binding AS binding ON binding.attempt_id = attempt.id
                WHERE attempt.id = @attemptId
                """, new { attemptId }));
            Assert.False(await db.QuerySingleAsync<bool>("""
                SELECT EXISTS (SELECT FROM events.event_journal) OR EXISTS (SELECT FROM events.outbox)
                """));
        });
}
