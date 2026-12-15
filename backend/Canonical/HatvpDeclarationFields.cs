using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Ingestion.MappedDeclaration;

namespace Demotrack.Canonical;

// Only the XML fields named in the transfer approval enter the common document reader.
internal static class HatvpDeclarationFields
{
    internal const string Authorizations = "Canonical:HatvpDeclarationReading:Authorizations";

    internal static async Task<SnapshotResult> ImportAsync(IServiceProvider services, CancellationToken token)
    {
        var xml = await services.GetRequiredService<HatvpConnector>().ReadAsync(token);
        var snapshot = HatvpObservations.BuildSnapshot(xml, token);
        var configuration = services.GetRequiredService<IConfiguration>();
        var approval = Find(configuration, snapshot.Document.Sha256);
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        // V5 wrote verified roles into the native snapshot itself. A bare export cannot replace it.
        await SnapshotStore.LockSourceAsync(db, tx, HatvpConnector.Source, token);
        var previous = await db.QuerySingleOrDefaultAsync<SnapshotResult>(new CommandDefinition("""
            SELECT id AS "BatchId", revision AS "Revision", 'preserved-current-edition' AS "Outcome", 0 AS "Observations"
            FROM (SELECT id, revision, document_id FROM ingestion.batch
                  WHERE source = 'hatvp' AND publication_scope = '' ORDER BY revision DESC LIMIT 1) latest
            WHERE EXISTS (SELECT FROM ingestion.document d WHERE d.id = latest.document_id
                          AND starts_with(d.version, 'declarations.xml:v5:'))
              AND document_id NOT IN (SELECT id FROM ingestion.withdrawn_document)
            """, transaction: tx, cancellationToken: token));
        var result = previous ?? await SnapshotStore.AcceptAsync(db, tx, snapshot, "", null, token);
        if (result.Outcome is not ("accepted" or "unchanged" or "preserved-current-edition"))
            return result;

        if (approval is not null)
        {
            var fields = Select(xml, approval);
            if (fields is not null && Matches(configuration, approval))
            {
                foreach (var field in fields)
                {
                    var input = JsonSerializer.Serialize(field);
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                            collected_at, provider_updated_at, sha256, analysis_input)
                        SELECT d.source, @Field, @version, d.producer, d.title, d.url, d.license,
                               d.collected_at, d.provider_updated_at, d.sha256, @input::jsonb
                        FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                        WHERE b.id = @BatchId AND b.publication_scope = '' AND d.sha256 = @Sha256
                        ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                        """, new
                    {
                        field.Declaration.Field,
                        version = "field:" + DocumentExtraction.Digest(input),
                        input,
                        result.BatchId,
                        approval.Sha256
                    }, tx, cancellationToken: token));
                }
                // Refuse to retain an input that was already withdrawn before the first capture.
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE ingestion.document d SET analysis_input = NULL
                    WHERE d.source = 'hatvp' AND d.sha256 = @Sha256 AND d.analysis_input ? 'Declaration'
                      AND NOT EXISTS (SELECT FROM ingestion.available_document_reading WHERE id = d.id)
                    """, new { approval.Sha256 }, tx, cancellationToken: token));
            }
        }
        await tx.CommitAsync(token);
        return result;
    }

    private static Transfer? Find(IConfiguration configuration, string sha)
    {
        var matches = configuration.GetSection(Authorizations).GetChildren()
            .Where(item => item["Sha256"] == sha).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0]["Reference"]))
            return null;

        var settings = configuration.GetSection("Canonical:DocumentAnalysis");
        var destination = matches[0]["Destination"];
        if (settings["Region"] is "Europe" or "Global" && !string.IsNullOrWhiteSpace(settings["ProjectId"]))
        {
            var current = DocumentExtraction.Digest(settings["Region"] + ":" + settings["ProjectId"]);
            if (destination is not null && destination != current)
                return null;
            destination = current;
        }
        if (destination is not { Length: 64 } || !destination.All(char.IsAsciiHexDigitLower))
            return null;

        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var item in matches[0].GetSection("Rows").GetChildren())
        {
            var locator = item["Locator"];
            if (string.IsNullOrWhiteSpace(locator) ||
                !bool.TryParse(item["IncludeOrganization"] ?? "false", out var organization) ||
                !bool.TryParse(item["AllowEmpty"] ?? "false", out var empty) ||
                !rows.TryAdd(locator, new Row(organization, empty, item["FactsSha256"],
                    item.GetSection("Verified").Get<int[]>() ?? [], item.GetValue<int?>("EmployerFor"))))
                return null;
        }
        return rows.Count == 0 ? null : new Transfer(sha, matches[0]["Reference"]!, destination, rows);
    }

    private static bool Matches(IConfiguration configuration, Transfer transfer) =>
        JsonSerializer.Serialize(Find(configuration, transfer.Sha256)) == JsonSerializer.Serialize(transfer);

    internal static List<Input>? Select(HatvpSnapshot xml, Transfer transfer)
    {
        if (xml.Document.Sha256 != transfer.Sha256)
            return null;

        var fields = new Dictionary<string, Input>(StringComparer.Ordinal);
        foreach (var declaration in xml.Declarations)
        {
            var selected = declaration.Activities.Where(a => transfer.Rows.ContainsKey(a.Locator)).ToArray();
            if (selected.Length == 0)
                continue;

            // The structured export can collapse two identical rows to one public position.
            // Keep both locators but make the shared former key retire both readings.
            var filing = Map(declaration, keepDuplicates: true);
            foreach (var activity in selected)
            {
                if (activity.Title is not { } title)
                    return null;
                var row = transfer.Rows[activity.Locator];
                var organization = row.IncludeOrganization ? activity.Organization : null;
                var original = filing.Positions.SingleOrDefault(p => p.Locator == activity.Locator);
                var shared = original is not null && filing.Positions.Count(p => p.Id == original.Id) > 1;
                var origin = original?.Id ?? filing.Id;
                var identity = shared ? Key(origin, activity.Locator) : original?.Id ?? activity.Locator;
                var aliases = new[]
                {
                    "document:" + xml.Document.ExternalId, "document:" + filing.ExternalId,
                    $"document:hatvp:parliament-tuple:{filing.ExternalId}:{filing.Version}",
                    "observation:" + filing.Id, "observation:" + filing.PersonId, "observation:" + origin,
                    original?.PreviousId is { } prior ? "observation:" + prior : null,
                    original?.LegacyId is { } legacy ? "observation:" + legacy : null,
                    organization is not null && original?.OrganizationId is { } employer ? "observation:" + employer : null
                }.OfType<string>().Distinct().ToArray();
                var field = new Declaration(filing.PersonId, activity.Kind, origin, identity, title.Locator, organization?.Locator);
                var input = new Input("document-v1", transfer.Reference, transfer.Destination, activity.Locator,
                    row.IncludeOrganization, field, organization is null ? [title.Value] : [title.Value, organization.Value],
                    aliases, original?.MandateGroupId is { } group ? [new Member(group, origin)] : []);
                if (!fields.TryAdd(activity.Locator, input))
                    return null;
            }
        }
        return fields.Count == transfer.Rows.Count ? fields.Values.ToList() : null;
    }

    internal static async Task<string> EnrichAsync(IServiceProvider services, CancellationToken token)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var db = dataSource.CreateConnection();
        var sha = await db.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT d.sha256 FROM knowledge.source_projection p
            JOIN ingestion.batch b USING (source, revision)
            JOIN ingestion.document d ON d.id = b.document_id
            WHERE p.source = 'hatvp' AND NOT EXISTS (
                SELECT FROM knowledge.superseded_edition n WHERE n.source = p.source)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
            """, cancellationToken: token));
        if (sha is null)
            return "waiting";
        if (Find(configuration, sha) is not { } transfer)
            return "transfer-pending";

        var captures = await db.QueryAsync<Pending>(new CommandDefinition("""
            SELECT d.id AS DocumentId, d.input_sha256 AS InputSha256, d.analysis_input::text AS Input,
                   person.given_name AS GivenName, person.family_name AS FamilyName
            FROM ingestion.available_document_reading d
            JOIN knowledge.source_projection p ON p.source = d.source
            JOIN ingestion.batch b ON (b.source, b.revision) = (p.source, p.revision)
            JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) =
                (b.id, d.analysis_input->'Declaration'->>'Subject')
            WHERE d.source = 'hatvp' AND d.sha256 = @sha AND d.analysis_input ? 'Declaration'
              AND d.analysis_input->>'Authorization' = @Reference AND d.analysis_input->>'Destination' = @Destination
            ORDER BY d.id
            """, new { sha, transfer.Reference, transfer.Destination }, cancellationToken: token));

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var extraction = new DocumentExtraction(dataSource, LunaResponses.Create(http, configuration));
        var admission = new DocumentAdmission(dataSource);
        var outcomes = new List<string>();
        foreach (var pending in captures)
        {
            var input = JsonSerializer.Deserialize<Input>(pending.Input)!;
            if (!transfer.Rows.TryGetValue(input.Locator, out var row) || row.IncludeOrganization != input.IncludeOrganization)
                continue;

            var approval = new DocumentApproval(pending.DocumentId, sha, pending.InputSha256);
            bool Permitted() => Matches(configuration, transfer);
            var (outcome, request) = await extraction.ReadAsync(approval, Permitted, token);
            if (outcome != "normalized")
            {
                outcomes.Add(outcome == "no-anchored-fact" && row.AllowEmpty ? "verified-empty" : outcome);
                continue;
            }

            // An independent verification names the exact normalized result and its approved ordinals.
            var reviewed = await db.QuerySingleOrDefaultAsync<(Guid Attempt, string Facts, string Raw)>(new CommandDefinition("""
                SELECT n.attempt_id, n.facts::text, raw.anchored_facts::text
                FROM knowledge.document_normalized_facts n
                JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) = (n.document_id, n.raw_attempt_id)
                WHERE (n.document_id, n.request_key) = (@DocumentId, @request)
                  AND encode(sha256(convert_to(n.facts::text, 'UTF8')), 'hex') = @FactsSha256
                """, new { approval.DocumentId, request, row.FactsSha256 }, cancellationToken: token));
            if (reviewed.Facts is null || row.Verified.Length == 0)
            {
                outcomes.Add("awaiting-verification");
                continue;
            }

            var facts = JsonSerializer.Deserialize<NormalizedFact[]>(reviewed.Facts, JsonSerializerOptions.Web)!;
            var raw = JsonSerializer.Deserialize<RawFact[]>(reviewed.Raw)!;
            // The XML employer is not automatically the employer of every role in a compound title.
            var employer = input is { Declaration.Employer: { } path, Passages.Length: 2 }
                ? ProfessionalLabel(new HatvpField(input.Passages[1], path)) : null;
            var checks = row.Verified.Distinct().Where(i => i > 0 && i <= facts.Length && facts[i - 1].Fonction is not null)
                .Select(i => input.Declaration.Verify(i, facts[i - 1], raw, input.Aliases,
                    row.EmployerFor == i ? employer : null)).ToArray();
            var publication = new DocumentPublication(reviewed.Attempt, row.FactsSha256!, input.Declaration.Subject,
                pending.GivenName, pending.FamilyName, "declaration", checks, true);
            var result = await admission.AcceptAsync(approval, publication, token, Permitted);
            outcomes.Add(result?.Outcome ?? "unverified");
        }

        return outcomes.FirstOrDefault(x => x is not ("accepted" or "unchanged" or "verified-empty"))
            ?? (outcomes.Count == 0 ? "not-available" : outcomes.Contains("accepted") ? "accepted" : "unchanged");
    }

    private sealed record Pending(long DocumentId, string InputSha256, string Input, string GivenName, string FamilyName);
    internal sealed record Row(bool IncludeOrganization, bool AllowEmpty, string? FactsSha256, int[] Verified, int? EmployerFor = null);
    internal sealed record Transfer(string Sha256, string Reference, string Destination, Dictionary<string, Row> Rows);
    internal sealed record Member(string GroupKey, string MemberKey);
    internal sealed record Input(string Contract, string Authorization, string Destination, string Locator,
        bool IncludeOrganization, Declaration Declaration, string[] Passages, string[] Aliases, Member[] Groups);

    internal sealed record Declaration(string Subject, string Kind, string Origin, string Identity, string Field, string? Employer)
    {
        internal PositionVerification Verify(int index, NormalizedFact fact, RawFact[] raw, string[] aliases,
            string? verifiedEmployer)
        {
            var passages = fact.Citations(raw).Select(c => c.Passage).Distinct().ToArray();
            var declaration = Subject["hatvp:person:".Length..];
            var company = fact.Organisme ?? verifiedEmployer;
            var organization = company is null ? null : Key(declaration, company);
            var role = PositionId(declaration, Kind, fact.Fonction!, organization, fact.Debut?.Valeur, fact.Fin?.Valeur);
            var legacy = "hatvp:position:" + Key(role, Identity);
            return new PositionVerification(index, passages, fact.Nature ?? "", fact.Fonction!, company,
                fact.Debut?.Valeur, fact.Fin?.Valeur, Aliases: [legacy, Origin, Subject, "document:" + Field, .. aliases])
            {
                AdditionalField = passages.Contains(2) || fact.Organisme is null && verifiedEmployer is not null ? Employer : null
            };
        }
    }
}
