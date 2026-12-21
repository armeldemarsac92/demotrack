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
        if (previous?.BatchId is { } batch)
        {
            if (await PreserveAsync(db, tx, batch, snapshot, token) is not { } retained)
                return previous;
            snapshot = snapshot with { RetainedCoverage = retained };
        }
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, "", null, token);
        if (result.Outcome is not ("accepted" or "unchanged"))
            return result;

        // Identical bytes confirm the acquisition without changing acceptance or emitting another batch.
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.batch SET last_confirmed_at = @CollectedAt
            WHERE id = @BatchId AND greatest(accepted_at, last_confirmed_at) < @CollectedAt
            """, new { result.BatchId, snapshot.Document.CollectedAt }, tx, cancellationToken: token));

        if (approval is not null)
        {
            var fields = Select(xml, approval);
            if (fields is { Count: > 0 } && Matches(configuration, approval))
            {
                foreach (var chunk in fields.Chunk(1000))
                {
                    var inputs = chunk.Select(field => JsonSerializer.Serialize(field)).ToArray();
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                            collected_at, provider_updated_at, sha256, analysis_input)
                        SELECT d.source, field.locator, field.version, d.producer, d.title, d.url, d.license,
                               d.collected_at, d.provider_updated_at, d.sha256, field.input::jsonb
                        FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                        CROSS JOIN unnest(@locators, @versions, @inputs) AS field(locator, version, input)
                        WHERE b.id = @BatchId AND b.publication_scope = '' AND d.sha256 = @Sha256
                        ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                        """, new
                    {
                        locators = chunk.Select(field => field.Declaration.Field).ToArray(),
                        versions = inputs.Select(input => "field:" + DocumentExtraction.Digest(input)).ToArray(),
                        inputs,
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

    // Only the previous mapping embedded reviewed fields in the snapshot. Transfer those
    // proofs once, under the source lock, before letting a native import supersede them.
    private static async Task<Dictionary<string, int>?> PreserveAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid batch, ObservationSnapshot snapshot, CancellationToken token)
    {
        var roles = await db.QueryAsync<Historical>(new CommandDefinition("""
            SELECT o.id AS Origin, o.external_id AS Key, o.source_record_id AS Record, o.locator,
                   o.document_references[1] AS Field, o.document_references[2] AS Employer,
                   name.given_name AS GivenName, name.family_name AS FamilyName, holder.locator AS HolderLocator,
                   role.person_key AS Subject, role.position_kind AS Kind, role.title, org.display_name AS Organization, role.organization_key AS OrganizationKey,
                   left(role.effective_from::text, CASE role.effective_from_precision WHEN 'year' THEN 4 WHEN 'month' THEN 7 ELSE 10 END) AS StartsOn,
                   left(role.effective_to::text, CASE role.effective_to_precision WHEN 'year' THEN 4 WHEN 'month' THEN 7 ELSE 10 END) AS EndsOn,
                   role.effective_from_raw AS StartText, role.effective_to_raw AS EndText, role.declared_retained AS Retained,
                   doc.id AS Document, doc.producer, doc.license, split_part(doc.version, ':', 3) AS Fingerprint,
                   binding.attempt_id AS Attempt, binding.input_document_id AS Input,
                   to_jsonb(array_remove(ARRAY[o.external_id, role.organization_key, role.person_key, o.source_record_id,
                       'document:' || doc.sha256, 'document:' || doc.url], NULL) ||
                       ARRAY(SELECT scope || ':' || external_id FROM ingestion.observation_withdrawal_key WHERE observation_id = o.id) ||
                       ARRAY(SELECT 'document:' || ref FROM unnest(o.document_references) ref))::text AS Aliases
            FROM ingestion.batch b
            JOIN ingestion.document doc ON doc.id = b.document_id
            JOIN ingestion.public_observation o ON o.batch_id = b.id
            JOIN ingestion.position_observation role ON role.observation_id = o.id
            JOIN ingestion.person_observation name ON (name.batch_id, name.source_entity_id) = (b.id, role.person_key)
            JOIN ingestion.public_observation holder ON holder.id = name.observation_id
            LEFT JOIN ingestion.organization_observation org ON (org.batch_id, org.source_entity_id) = (b.id, role.organization_key)
            LEFT JOIN knowledge.document_analysis_binding binding ON binding.admitted_batch_id = b.id
                AND binding.document_version = 'hatvp-declaration-roles-v1'
            WHERE b.id = @batch AND cardinality(o.document_references) > 0
            ORDER BY o.id
            """, new { batch }, tx, cancellationToken: token));

        var keys = snapshot.Observations.Select(o => o.Evidence.ExternalId).ToHashSet(StringComparer.Ordinal);
        var retained = new Dictionary<string, int> { ["position"] = 0, ["organization"] = 0 };
        foreach (var group in roles.GroupBy(r => r.Subject))
        {
            var first = group.First();
            if (first.Attempt is null || first.Input is null)
                return null;
            var publication = new DocumentPublication(first.Attempt.Value, first.Fingerprint, first.Subject,
                first.GivenName, first.FamilyName, "declaration", [], true);
            var scope = DocumentAdmission.Scope(HatvpConnector.Source, publication, true);
            var ordinal = 0;
            foreach (var role in group)
            {
                if (keys.Contains(role.Subject))
                {
                    if (keys.Add(role.Key))
                        retained["position"]++;
                    if (role.OrganizationKey is { } former && keys.Add(former))
                        retained["organization"]++;
                }
                var fact = DocumentAdmission.PositionKey(scope, role.Title, role.Organization, role.StartsOn, role.EndsOn);
                var key = "support:" + DocumentExtraction.Digest(role.Fingerprint + role.Key);
                var organization = role.Organization is null ? null : scope + ":organization:" + DocumentExtraction.Digest(role.Organization);
                var support = new DocumentAdmission.Support(key, fact, organization, role.Title, role.Organization, role.Locator,
                    role.StartsOn, role.EndsOn, role.Kind, role.Field, role.Record, role.StartText, role.EndText, role.Employer, role.Retained);
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO knowledge.document_support (external_id, source, scope, fact_key, person_key, organization_key,
                        document_id, attempt_id, facts_sha256, ordinal, aliases, approved, original_observation_id, reviewed_field_id)
                    VALUES (@key, 'hatvp', @scope, @fact, @scope || ':person', @organization, @Document, @Attempt, @Fingerprint,
                        @number, ARRAY(SELECT jsonb_array_elements_text(@Aliases::jsonb)), @payload::jsonb, @Origin, @Input)
                    """, new
                {
                    key,
                    scope,
                    fact,
                    organization,
                    role.Document,
                    role.Attempt,
                    role.Fingerprint,
                    number = ++ordinal,
                    role.Aliases,
                    payload = JsonSerializer.Serialize(support),
                    role.Origin,
                    role.Input
                }, tx, cancellationToken: token));
            }
            if (await DocumentAdmission.PublishAsync(db, tx, HatvpConnector.Source, scope, publication,
                    first.Producer, first.License, first.HolderLocator, first.Record, true, token) is null)
                return null;
        }
        return retained;
    }

    private sealed record Historical(long Origin, string Key, string Record, string Locator, string Field, string? Employer,
        string GivenName, string FamilyName, string HolderLocator, string Subject, string Kind, string Title,
        string? Organization, string? OrganizationKey, string? StartsOn, string? EndsOn, string? StartText, string? EndText, bool? Retained,
        long Document, string Producer, string License, string Fingerprint, Guid? Attempt, long? Input, string Aliases);

    internal static Transfer? Find(IConfiguration configuration, string sha)
    {
        var matches = configuration.GetSection(Authorizations).GetChildren()
            .Where(item => item["Sha256"] == sha || item["Sha256"] is null &&
                bool.TryParse(item["AllEditions"], out var coversAll) && coversAll)
            .Take(2).ToArray();
        if (matches.Length != 1)
            return null;
        var approval = matches[0];
        if (approval["Reference"] is not { } reference || string.IsNullOrWhiteSpace(reference) ||
            !HasOnly(approval, "Sha256", "AllEditions", "Reference", "Destination", "Rows", "Sections", "MayPublish", "MayUpload") ||
            !bool.TryParse(approval["MayUpload"] ?? "false", out var mayUpload) ||
            !bool.TryParse(approval["MayPublish"] ?? "false", out var mayPublish) ||
            !bool.TryParse(approval["AllEditions"] ?? "false", out var allEditions) ||
            (allEditions && approval["Sha256"] is not null))
            return null;

        var settings = configuration.GetSection("Canonical:DocumentAnalysis");
        var destination = approval["Destination"];
        if (destination is not { Length: 64 } || !destination.All(char.IsAsciiHexDigitLower) ||
            settings["Region"] is "Europe" or "Global" && !string.IsNullOrWhiteSpace(settings["ProjectId"]) &&
            destination != DocumentExtraction.Digest(settings["Region"] + ":" + settings["ProjectId"]))
            return null;

        var exactRows = approval.GetSection("Rows").GetChildren().ToArray();
        var allowedSections = approval.GetSection("Sections").GetChildren().ToArray();
        if ((exactRows.Length == 0) == (allowedSections.Length == 0) || (allEditions && exactRows.Length != 0))
            return null;

        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var item in exactRows)
        {
            var locator = item["Locator"];
            if (string.IsNullOrWhiteSpace(locator) || !HasOnly(item, "Locator", "IncludeOrganization", "AllowEmpty") ||
                ReadRights(item) is not { } rights || !rows.TryAdd(locator, rights))
                return null;
        }
        var sections = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var item in allowedSections)
        {
            var section = item["Section"];
            if (section is not ("activProfCinqDerniereDto" or "mandatElectifDto" or "activConsultantDto" or "participationDirigeantDto") ||
                !HasOnly(item, "Section", "IncludeOrganization", "AllowEmpty") ||
                ReadRights(item) is not { } rights || !sections.TryAdd(section, rights))
                return null;
        }
        return new Transfer(sha, reference, destination, rows, sections, mayPublish, mayUpload);

        static bool HasOnly(IConfiguration item, params string[] keys) =>
            item.GetChildren().All(child => keys.Contains(child.Key, StringComparer.OrdinalIgnoreCase));

        static Row? ReadRights(IConfiguration item) =>
            bool.TryParse(item["IncludeOrganization"] ?? "false", out var organization) &&
            bool.TryParse(item["AllowEmpty"] ?? "false", out var empty) ? new Row(organization, empty) : null;
    }

    private static bool Matches(IConfiguration configuration, Transfer transfer)
    {
        return Find(configuration, transfer.Sha256) is { } current &&
            current.Reference == transfer.Reference && current.Destination == transfer.Destination &&
            current.MayPublish == transfer.MayPublish && current.MayUpload == transfer.MayUpload &&
            SameRights(current.Rows, transfer.Rows) && SameRights(current.Sections, transfer.Sections);

        static bool SameRights(Dictionary<string, Row> current, Dictionary<string, Row> captured) =>
            current.Count == captured.Count &&
            current.All(pair => captured.TryGetValue(pair.Key, out var rights) && pair.Value == rights);
    }

    internal static List<Input>? Select(HatvpSnapshot xml, Transfer transfer)
    {
        if (xml.Document.Sha256 != transfer.Sha256)
            return null;

        var fields = new Dictionary<string, Input>(StringComparer.Ordinal);
        foreach (var declaration in xml.Declarations)
        {
            var selected = declaration.Activities
                .Select(activity => (Activity: activity, Rights: transfer.Match(activity.Locator)))
                .Where(selection => selection.Rights is not null).ToArray();
            if (selected.Length == 0)
                continue;
            if (selected.Select(selection => selection.Activity.Locator).Distinct(StringComparer.Ordinal).Count() != selected.Length)
                return null;

            // The structured export can collapse two identical rows to one public position.
            // Keep both locators but make the shared former key retire both readings.
            var filing = Map(declaration, keepDuplicates: true);
            foreach (var (activity, rights) in selected)
            {
                if (activity.Title is not { } title)
                    continue;
                var row = rights!;
                var organization = row.IncludeOrganization ? activity.Organization : null;
                var original = filing.Positions.SingleOrDefault(p => p.Locator == activity.Locator);
                var shared = original is not null && filing.Positions.Count(p => p.Id == original.Id) > 1;
                var origin = original?.Id ?? filing.Id;
                var identity = shared ? Key(origin, activity.Locator) : original?.Id ?? activity.Locator;
                var start = Date(activity.StartsAt);
                var end = Date(activity.EndsAt);
                bool? retained = (declaration.Type.Value, activity.Retained?.Value) switch
                {
                    ("DIA", "true") => true,
                    ("DIA", "false") => false,
                    _ => null
                };
                var aliases = new[]
                {
                    "document:" + xml.Document.ExternalId, "document:" + filing.ExternalId,
                    "document:" + xml.Document.Sha256, "document:" + xml.Document.Url,
                    organization is null ? null : "document:" + organization.Locator,
                    start is null ? null : "document:" + activity.Locator + "/dateDebut",
                    end is null ? null : "document:" + activity.Locator + "/dateFin",
                    retained is null ? null : "document:" + activity.Retained!.Locator,
                    $"document:hatvp:parliament-tuple:{filing.ExternalId}:{filing.Version}",
                    "observation:" + filing.Id, "observation:" + filing.PersonId, "observation:" + origin,
                    original?.PreviousId is { } prior ? "observation:" + prior : null,
                    original?.LegacyId is { } legacy ? "observation:" + legacy : null,
                    organization is not null && original?.OrganizationId is { } employer ? "observation:" + employer : null
                }.OfType<string>().Distinct().ToArray();
                var field = new Declaration(filing.PersonId, activity.Kind, origin, identity, title.Locator, organization?.Locator,
                    start, end, retained);
                var input = new Input("document-v1", transfer.Reference, transfer.Destination, activity.Locator,
                    row.IncludeOrganization, field, organization is null ? [title.Value] : [title.Value, organization.Value],
                    aliases, original?.MandateGroupId is { } group ? [new Member(group, origin)] : []);
                if (!fields.TryAdd(activity.Locator, input))
                    return null;
            }
        }
        return transfer.Rows.Count == 0 || fields.Count == transfer.Rows.Count ? fields.Values.ToList() : null;

        static CitedDate? Date(HatvpDate? date) => date is null ? null : new CitedDate(date.SourceText, date.Value);
    }

    internal static DocumentBatchSource BatchSource(IConfiguration configuration) =>
        new(HatvpConnector.Source, configuration, (db, ids, token) =>
            BatchDocument.AllowedAsync(db, HatvpConnector.Source, ids, document =>
            {
                var transfer = Find(configuration, document.Sha256);
                return transfer is { MayUpload: true } && JsonSerializer.Deserialize<Input>(document.Input) is { } input &&
                    transfer.Reference == input.Authorization && transfer.Destination == input.Destination &&
                    transfer.Match(input.Locator) is { } row && row.IncludeOrganization == input.IncludeOrganization;
            }, token, currentEdition: true));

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
              AND d.analysis_input->'Aliases' ? ('document:' || d.sha256)
              AND (d.analysis_input->'Declaration') ? 'Retained'
              AND d.analysis_input->>'Authorization' = @Reference AND d.analysis_input->>'Destination' = @Destination
            ORDER BY d.id
            """, new { sha, transfer.Reference, transfer.Destination }, cancellationToken: token));

        var extraction = services.GetRequiredService<DocumentExtraction>().ForTransfer(transfer.MayUpload);
        var admission = new DocumentAdmission(dataSource);
        var outcomes = new List<string>();
        foreach (var pending in captures)
        {
            var input = JsonSerializer.Deserialize<Input>(pending.Input)!;
            if (transfer.Match(input.Locator) is not { } row || row.IncludeOrganization != input.IncludeOrganization)
                continue;

            var approval = new DocumentApproval(pending.DocumentId, sha, pending.InputSha256);
            bool Permitted() => Matches(configuration, transfer);
            var (outcome, request) = await extraction.ReadAsync(approval, Permitted, token);
            if (outcome != "normalized")
            {
                if (outcome is "BudgetDeferred" or "openai-daily-budget" or "rate-limited")
                    return outcome;
                outcomes.Add(outcome == "no-anchored-fact" && row.AllowEmpty ? "empty-permitted" : outcome);
                continue;
            }

            if (!transfer.MayPublish)
            {
                outcomes.Add("read-only");
                continue;
            }

            var normalized = await db.QuerySingleOrDefaultAsync<(Guid Attempt, string Facts, string Raw)>(new CommandDefinition("""
                SELECT n.attempt_id, n.facts::text, raw.anchored_facts::text
                FROM knowledge.document_normalized_facts n
                JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) = (n.document_id, n.raw_attempt_id)
                WHERE (n.document_id, n.request_key) = (@DocumentId, @request)
                """, new { approval.DocumentId, request }, cancellationToken: token));
            if (normalized.Facts is null)
                return "superseded";

            var facts = JsonSerializer.Deserialize<NormalizedFact[]>(normalized.Facts, JsonSerializerOptions.Web)!;
            var raw = JsonSerializer.Deserialize<RawFact[]>(normalized.Raw)!;
            var roles = facts.Select((fact, i) => (Fact: fact, Index: i + 1)).Where(x =>
                x.Fact is { Modalite: "affirme", Fonction: not null } &&
                (x.Fact.Nature is "exercice" or "declaration" || x.Fact.Nature == "autre" && x.Fact.Fonction == input.Passages[0]) &&
                (x.Fact.Titulaire is null || x.Fact.Titulaire == $"{pending.GivenName} {pending.FamilyName}") &&
                x.Fact.Citations(raw).Any(c => c.Passage == 1)).ToArray();
            if (roles.Length == 0)
            {
                outcomes.Add(row.AllowEmpty ? "empty-permitted" : "abstained");
                continue;
            }

            var repeated = roles.DistinctBy(x => x.Fact.Fonction).Count() != roles.Length;
            var question = PositionReview.Question(roles, raw, repeated);
            var (state, review, witnesses) = await extraction.VerifyAsync(approval, question,
                repeated ? PositionReviewKind.Repeated : PositionReviewKind.Single, Permitted, token);
            if (review is null)
            {
                if (state is "BudgetDeferred" or "openai-daily-budget" or "rate-limited")
                    return state;
                outcomes.Add(state == "no-anchored-fact" ? "abstained" : state);
                continue;
            }
            var checks = roles.SelectMany(x => witnesses.Where(w => w.Fonction == x.Fact.Fonction &&
                (!repeated || w.N == x.Index))
                .Select(w => input.Declaration.Verify(x.Index, x.Fact, raw, input, w, review.Value,
                    roles.Length == 1 && witnesses.Length == 1))).OfType<PositionVerification>()
                .Where(c => c.Matches($"{pending.GivenName} {pending.FamilyName}", "declaration", facts, raw, input.Passages, true))
                .ToArray();
            if (checks.Length == 0)
            {
                outcomes.Add("abstained");
                continue;
            }

            var fingerprint = DocumentExtraction.Digest(normalized.Facts);
            if (await DocumentExtraction.ReconcileAsync(db, approval, request!, token, checks, fingerprint) != "normalized")
                return "superseded";
            var publication = new DocumentPublication(normalized.Attempt, fingerprint, input.Declaration.Subject,
                pending.GivenName, pending.FamilyName, "declaration", checks, transfer.MayPublish);
            var result = await admission.AcceptAsync(approval, publication, token, source => source == HatvpConnector.Source && Permitted());
            outcomes.Add(result?.Outcome ?? "unverified");
        }

        return outcomes.FirstOrDefault(x => x is not ("accepted" or "unchanged" or "abstained" or "empty-permitted"))
            ?? (outcomes.Count == 0 ? "not-available" : outcomes.Contains("accepted") ? "accepted" : "unchanged");
    }

    private sealed record Pending(long DocumentId, string InputSha256, string Input, string GivenName, string FamilyName);
    internal sealed record Row(bool IncludeOrganization, bool AllowEmpty);
    internal sealed record Transfer(string Sha256, string Reference, string Destination,
        Dictionary<string, Row> Rows, Dictionary<string, Row> Sections, bool MayPublish = false, bool MayUpload = false)
    {
        internal Row? Match(string locator)
        {
            if (Rows.Count != 0)
                return Rows.GetValueOrDefault(locator);
            return locator.Split('/', 7) is ["", "declarations", var declaration, var section, var group, var row] &&
                Indexed(declaration, "declaration[") && Indexed(group, "items[") && Indexed(row, "items[")
                ? Sections.GetValueOrDefault(section) : null;

            static bool Indexed(string step, string prefix) =>
                step.Length > prefix.Length + 1 && step.StartsWith(prefix, StringComparison.Ordinal) && step.EndsWith(']') &&
                step.AsSpan(prefix.Length, step.Length - prefix.Length - 1).IndexOfAnyExceptInRange('0', '9') < 0;
        }
    }
    internal sealed record Member(string GroupKey, string MemberKey);
    internal sealed record Input(string Contract, string Authorization, string Destination, string Locator,
        bool IncludeOrganization, Declaration Declaration, string[] Passages, string[] Aliases, Member[] Groups);

    internal sealed record Declaration(string Subject, string Kind, string Origin, string Identity, string Field,
        string? Employer, CitedDate? Start = null, CitedDate? End = null, bool? Retained = null)
    {
        internal PositionVerification? Verify(int index, NormalizedFact fact, RawFact[] raw, Input input,
            PositionReview review, Guid attempt, bool single)
        {
            if (review.Fonction != fact.Fonction || !review.Anchored(input.Passages) ||
                fact.Organisme is not null && !review.Confirms(fact.Organisme, fact.Citations(raw)))
                return null;

            // Cardinality of a partial extraction never establishes that a line is about a single role.
            single &= review.Seule && review.Preuves.Any(c => c.Passage == 1 && c.Quote == input.Passages[0]);
            var passages = fact.Citations(raw).Select(c => c.Passage).Distinct().ToArray();
            var employer = Employer is not null && input.Passages.Length == 2 &&
                ProfessionalLabel(new HatvpField(input.Passages[1], Employer)) == input.Passages[1] ? input.Passages[1] : null;
            var company = fact.Organisme ?? (single && (review.Organisme is null || review.Organisme == employer) ? employer : null);
            var citesEmployer = passages.Contains(2) || review.Preuves.Any(c => c.Passage == 2);
            if (citesEmployer && (company is null || company != employer || !single &&
                !review.Preuves.Any(c => c.Passage == 1 && c.Quote.Contains(company, StringComparison.Ordinal))))
                return null;
            var usesEmployer = citesEmployer || single && company is not null && employer == company;

            var conflict = false;
            var start = Date(fact.Debut, review.Debut, single ? Start : null);
            var end = Date(fact.Fin, review.Fin, single ? End : null);
            if (start?.Valeur is { } from && end?.Valeur is { } to && PositionVerification.After(from, to))
            {
                conflict = true;
                start = end = null;
            }
            var declaration = Subject["hatvp:person:".Length..];
            var organization = company is null ? null : Key(declaration, company);
            var role = PositionId(declaration, Kind, fact.Fonction!, organization, start?.Valeur, end?.Valeur);
            var legacy = "hatvp:position:" + Key(role, Identity);
            var keys = input.Aliases.Where(a => usesEmployer || a != "document:" + Employer &&
                !a.StartsWith("observation:hatvp:org:", StringComparison.Ordinal)).Where(a => single ||
                    a != "document:" + input.Locator + "/dateDebut" && a != "document:" + input.Locator + "/dateFin" &&
                    a != "document:" + input.Locator + "/conservee").ToList();
            if (organization is not null)
                keys.Add("hatvp:org:" + organization);
            return new PositionVerification(index, passages, fact.Nature ?? "", fact.Fonction!, company,
                start?.Valeur, end?.Valeur, Aliases: [legacy, Origin, Subject, "document:" + Field, .. keys])
            {
                AdditionalField = usesEmployer ? Employer : null,
                FieldStart = single ? Start : null,
                FieldEnd = single ? End : null,
                Retained = single ? Retained : null,
                Conflict = conflict,
                Review = attempt
            };

            CitedDate? Date(CitedDate? text, CitedDate? verified, CitedDate? native)
            {
                if (text?.Valeur is { } cited && (Incompatible(cited, verified) || Incompatible(cited, native)) ||
                    verified?.Valeur is { } checkedDate && Incompatible(checkedDate, native))
                {
                    conflict = true;
                    return null;
                }
                var supported = text?.Valeur == verified?.Valeur ? text : null;
                return (native?.Valeur?.Length ?? 0) > (supported?.Valeur?.Length ?? 0) ? native : supported;
            }

            static bool Incompatible(string a, CitedDate? b) => b?.Valeur is { } value &&
                !a.StartsWith(value, StringComparison.Ordinal) && !value.StartsWith(a, StringComparison.Ordinal);
        }
    }
}
