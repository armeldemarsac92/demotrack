using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Ingestion.DocumentExtraction;

namespace Demotrack.Canonical.Ingestion;

// Supplied by an independent reviewer, never by the extraction or by a candidate match.
internal sealed record DocumentPublication(Guid AttemptId, string FactsSha256, string SubjectReference,
    string GivenName, string FamilyName, string AssertionKind, PositionVerification[] Facts, bool MayPublish,
    byte[]? OriginalDocument = null, string? ReviewedSplit = null);

internal sealed class DocumentAdmission(NpgsqlDataSource dataSource)
{
    private static readonly JsonSerializerOptions Fields = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static Task ScheduleAsync(NpgsqlConnection db, NpgsqlTransaction tx, DocumentApproval capture,
        CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.enrichment_request(kind, request_key, input_revision, priority)
            VALUES ('document-admission', @DocumentId::text, @DocumentId, 1)
            ON CONFLICT DO NOTHING
            """, capture, tx, cancellationToken: token));

    // Only the source knows which fields of the stored capture identify the grant.
    // The analysis queue owns retries, active leases and unresolved submissions.
    internal static Task<IEnumerable<(long Id, string? Json, bool Deferred)>> DueAsync(NpgsqlConnection db, string source,
        string subject, string fingerprint, IConfigurationSection[] grants, CancellationToken token,
        bool independentQuestions = false, bool oldestFirst = false) =>
        db.QueryAsync<(long, string?, bool)>(new CommandDefinition("""
            SELECT d.id, d.analysis_input::text, stage.deferred
            FROM knowledge.enrichment_request work
            JOIN ingestion.document d ON d.id = work.input_revision
            LEFT JOIN unnest(@ids, @hashes, @approvals, @destinations, @publication)
                g(id, hash, approval, destination, publish)
              ON (g.id, g.hash, g.approval, g.destination) =
                 (d.analysis_input ->> @subject, d.analysis_input ->> @fingerprint,
                  d.analysis_input ->> 'Authorization', d.analysis_input ->> 'Destination')
            CROSS JOIN LATERAL (
                SELECT bool_or(q.priority = 0) IS TRUE AS deferred,
                       bool_or(q.outcome = 'normalized') IS TRUE AS normalized,
                       bool_or(q.lease_expires_at > statement_timestamp()
                            OR q.next_attempt_at > statement_timestamp() AND q.analysis_budget_wait_usd IS NULL
                            OR a.status IN ('submission_started', 'outcome_unknown')) IS TRUE
                         AND NOT bool_or((a.status = 'response_received'
                             OR q.continuation IS NULL AND q.next_attempt_at <= statement_timestamp())
                             AND coalesce(q.lease_expires_at, '-infinity') <= statement_timestamp()) IS TRUE AS busy
                FROM knowledge.enrichment_request q
                LEFT JOIN knowledge.document_analysis_attempt a
                  ON a.id = CASE WHEN pg_input_is_valid(q.continuation, 'uuid') THEN q.continuation::uuid END
                WHERE q.kind = 'document-facts' AND q.input_revision = d.id
            ) stage
            WHERE work.kind = 'document-admission' AND d.source = @source
              AND (work.next_attempt_at IS NOT NULL OR work.outcome = 'publication-pending')
              AND (d.analysis_input IS NULL OR g.id IS NOT NULL
                AND (stage.busy IS NOT TRUE OR @independentQuestions AND stage.normalized)
                AND (work.next_attempt_at <= statement_timestamp()
                     OR work.outcome = 'publication-pending' AND g.publish))
            ORDER BY CASE WHEN @oldestFirst THEN work.priority END DESC,
                     CASE WHEN @oldestFirst THEN work.next_attempt_at END, d.id
            """, new
        {
            source,
            subject,
            fingerprint,
            independentQuestions,
            oldestFirst,
            ids = grants.Select(g => g["Id"]).ToArray(),
            hashes = grants.Select(g => g["Sha256"]).ToArray(),
            approvals = grants.Select(g => g["Reference"]).ToArray(),
            destinations = grants.Select(g => g["Destination"]).ToArray(),
            publication = grants.Select(g => bool.TryParse(g["MayPublish"], out var publish) && publish).ToArray()
        }, cancellationToken: token));

    // A bounded pass must give another due capture its turn even if a reading
    // needs a grant or cache entry that could become available immediately.
    internal static Task RotateDueAsync(NpgsqlConnection db, long[] ids, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request AS work
            SET next_attempt_at = statement_timestamp()
            FROM unnest(@ids) AS selected(id)
            WHERE (work.kind, work.request_key, work.input_revision) = ('document-admission', selected.id::text, selected.id)
              AND work.next_attempt_at <= statement_timestamp()
            """, new { ids }, cancellationToken: token));

    internal static Task FinishAsync(NpgsqlConnection db, NpgsqlTransaction? tx, long[] ids, string outcome,
        CancellationToken token, Guid? eventId = null, long[]? pending = null) =>
        db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request work
            SET outcome = CASE WHEN work.admission_event_id IS NULL OR @outcome = 'publication-pending'
                               THEN @outcome ELSE 'admitted' END,
                admission_event_id = coalesce(work.admission_event_id, @eventId), next_attempt_at = CASE
                WHEN work.input_revision = ANY(@pending) THEN coalesce(work.next_attempt_at, statement_timestamp())
                WHEN @outcome = 'projection-pending' THEN statement_timestamp() + interval '15 seconds'
                WHEN @outcome = 'evidence-pending' THEN statement_timestamp() + interval '1 hour' END
            WHERE kind = 'document-admission' AND request_key = ANY(@keys)
              AND (work.admission_event_id IS NULL OR work.next_attempt_at IS NOT NULL OR work.outcome = 'publication-pending'
                 OR work.input_revision = ANY(@pending))
              AND (@outcome <> 'openai-rejected' OR NOT EXISTS (
                  SELECT FROM knowledge.enrichment_request q WHERE q.kind = 'document-facts'
                    AND q.input_revision = work.input_revision AND q.next_attempt_at IS NOT NULL))
            """, new { keys = ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray(), outcome, eventId, pending = pending ?? [] },
            tx, cancellationToken: token));

    internal Task<SnapshotResult?> AcceptAsync(DocumentApproval document, DocumentPublication publication,
        CancellationToken token, Func<string, bool>? releaseDeclaration = null) =>
        AcceptCoreAsync(document, publication, token, releaseDeclaration, null);

    internal Task<SnapshotResult?> AcceptHearingAsync(DocumentApproval document, DocumentPublication publication,
        HearingRelease release, CancellationToken token) => AcceptCoreAsync(document, publication, token, null, release);

    private async Task<SnapshotResult?> AcceptCoreAsync(DocumentApproval document, DocumentPublication publication,
        CancellationToken token, Func<string, bool>? releaseDeclaration, HearingRelease? releaseHearing)
    {
        if (publication.ReviewedSplit is not null && (releaseHearing?.ReviewedSplit is null ||
                publication.ReviewedSplit != publication.SubjectReference) ||
            !publication.MayPublish || publication.Facts is not { Length: > 0 } ||
            string.IsNullOrWhiteSpace(publication.SubjectReference) || string.IsNullOrWhiteSpace(publication.GivenName) ||
            string.IsNullOrWhiteSpace(publication.FamilyName))
            return null;

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var (source, structured) = await db.QuerySingleOrDefaultAsync<(string?, bool)>(Command("""
            SELECT d.source, coalesce(d.analysis_input ? 'Declaration', false)
            FROM ingestion.document d JOIN ingestion.source s ON s.key = d.source
            WHERE d.id = @DocumentId AND (@release OR starts_with(current_database(), 'demotrack_qualification_'))
            FOR NO KEY UPDATE OF s
            """, new { document.DocumentId, release = releaseDeclaration is not null || releaseHearing is not null }));
        var hearingProof = source is null ? null : SourceCatalog.Find(source)?.HearingProof ?? releaseHearing?.Proof;
        if (source is null || releaseDeclaration is not null &&
            (!structured || publication.AssertionKind != "declaration" || !releaseDeclaration(source)) ||
            releaseHearing is not null && (structured || releaseHearing.Source != source || hearingProof != releaseHearing.Proof ||
                releaseHearing.ReviewedSplit is not null && !hearingProof.AcceptsReviewedSplit ||
                publication.AssertionKind is not ("hearing_list" or "hearing") || !releaseHearing.Permitted()))
            return null;

        var capture = await db.QuerySingleOrDefaultAsync<Capture>(Command("""
            SELECT n.facts::text AS "Facts", raw.anchored_facts::text AS "Raw",
                   (d.analysis_input->'Passages')::text AS "Passages", d.producer AS "Producer",
                   d.external_id AS "ExternalId", d.version AS "Version", d.license AS "License",
                   d.url AS "Url", (d.analysis_input->'Hearing')::text AS "Hearing",
                   (d.analysis_input->'ReportPage')::text AS "Page", (d.analysis_input->'HearingAnnex')::text AS "Annex",
                   least(d.published_on, (d.collected_at AT TIME ZONE 'Europe/Paris')::date)::text AS "KnownBy",
                   d.analysis_input->>'HearingGrantId' AS "GrantId", d.analysis_input->>'HearingGrantSha256' AS "GrantHash",
                   d.analysis_input->>'Authorization' AS "Authorization", d.analysis_input->>'Destination' AS "Destination",
                   d.published_on::timestamp AS "PublishedOn", d.provider_updated_at AS "ProviderUpdatedAt", d.title AS "Title",
                   (d.analysis_input->'Locators')::text AS "Locators"
            FROM knowledge.document_normalized_facts n
            JOIN ingestion.document d ON d.id = n.document_id
            JOIN knowledge.document_analysis_binding b ON (b.input_document_id, b.request_key, b.attempt_id) =
                (n.document_id, n.request_key, n.attempt_id)
            JOIN knowledge.document_analysis_attempt a ON a.id = n.attempt_id
            JOIN knowledge.document_analysis_attempt raw ON raw.id = n.raw_attempt_id
            WHERE (n.document_id, n.sha256, n.input_sha256, n.attempt_id) =
                (@DocumentId, @Sha256, @InputSha256, @AttemptId)
              AND encode(sha256(convert_to(n.facts::text,'UTF8')), 'hex') = @FactsSha256
              AND (NOT d.analysis_input ? 'Hearing' OR (d.analysis_input->'Aliases') ?& ARRAY[
                  'document:' || d.url, 'document:' || split_part(d.url, '#', 1),
                  'document:' || split_part(d.url, '#', 1) || '#' || (d.analysis_input->'Hearing'->>'Session')])
              AND (NOT d.analysis_input ? 'ReportPage' OR (
                  d.version = @reportPrefix::text || (d.analysis_input->'ReportPage'->>'HtmlSha256')
                  AND (d.analysis_input->'Aliases') ?& ARRAY[
                      'document:' || d.external_id, 'document:' || d.url, 'document:' || split_part(d.url, '#', 1),
                      'document:' || (d.analysis_input->'ReportPage'->>'HtmlUrl'),
                      'document:' || split_part(d.analysis_input->'ReportPage'->>'HtmlUrl', '#', 1)]))
              AND (NOT d.analysis_input ? 'HearingAnnex' OR (
                  d.analysis_input ? 'HearingCatalogueDocumentId' AND (d.analysis_input->'Aliases') ?& ARRAY[
                      'document:' || d.url, 'document:' || (d.analysis_input->'HearingAnnex'->>'Cover'),
                      'document:' || (d.analysis_input->'HearingAnnex'->>'Scope')]))
              AND b.reconciliation IS NOT NULL AND b.withdrawn_at IS NULL
            FOR SHARE OF d, b, a, raw
            """, new
        {
            document.DocumentId,
            document.Sha256,
            document.InputSha256,
            publication.AttemptId,
            publication.FactsSha256,
            reportPrefix = hearingProof?.Report?.VersionPrefix
        }));
        if (capture is null)
            return null;

        // A structured declaration identifies its author outside the free-text field.
        // Match the exact public row of this export, never a name in another edition.
        var declarant = publication.AssertionKind != "declaration" ? null :
            await db.QuerySingleOrDefaultAsync<Declaration>(Command("""
                SELECT coalesce(item.position_kind, field.analysis_input->'Declaration'->>'Kind') AS "Kind",
                       coalesce(field.analysis_input->>'Locator', claim.locator) AS "Locator",
                       holder.locator AS "HolderLocator", claim.source_record_id AS "Record",
                       holder.source_record_id AS "HolderRecord", claim.id AS "Origin", original.id AS "Document"
                FROM ingestion.document field
                JOIN knowledge.source_projection current ON current.source = field.source
                JOIN ingestion.batch b ON (b.source, b.revision) = (current.source, current.revision)
                JOIN ingestion.document original ON original.id = b.document_id AND original.sha256 = field.sha256
                JOIN ingestion.person_observation name ON (name.batch_id, name.source_entity_id) = (b.id, @SubjectReference)
                JOIN ingestion.public_observation holder ON holder.id = name.observation_id
                CROSS JOIN LATERAL (
                    SELECT DISTINCT substr(alias, length('observation:') + 1) AS external_id
                    FROM jsonb_array_elements_text(field.analysis_input->'Aliases') alias
                    WHERE starts_with(alias, 'observation:')
                ) cited
                JOIN ingestion.public_observation claim ON (claim.batch_id, claim.external_id) = (b.id, cited.external_id)
                LEFT JOIN ingestion.position_observation item ON item.observation_id = claim.id
                WHERE field.id = @DocumentId AND claim.assertion_kind = 'declaration'
                  AND (name.given_name, name.family_name) = (@GivenName, @FamilyName)
                  AND (field.analysis_input -> 'Aliases') ? ('observation:' || holder.external_id)
                  AND CASE WHEN field.analysis_input ? 'Declaration' THEN
                      claim.source_record_id = holder.source_record_id
                      AND claim.external_id = field.analysis_input->'Declaration'->>'Origin'
                      AND (item.person_key = @SubjectReference OR claim.kind = 'declaration')
                      AND starts_with(field.external_id, (field.analysis_input->>'Locator') || '/')
                      AND starts_with(field.external_id, split_part(holder.locator, '/general/', 1) || '/')
                  ELSE item.person_key = @SubjectReference AND item.organization_key IS NULL
                      AND starts_with(field.external_id, claim.locator || '/') END
                AND NOT EXISTS (SELECT FROM knowledge.superseded_edition AS newer
                    WHERE (newer.source, newer.revision) = (b.source, b.revision))
                """, new { document.DocumentId, publication.SubjectReference, publication.GivenName, publication.FamilyName }));

        if (structured && declarant is null)
            return null;

        // Recheck the independent review under the same withdrawal lock as the normalized answer.
        var reviews = publication.Facts.Select(f => f.Review).OfType<Guid>().Distinct().ToArray();
        if (reviews.Length > 0 && (await db.QueryAsync<Guid>(Command("""
            SELECT a.id FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            WHERE b.input_document_id = @DocumentId AND b.withdrawn_at IS NULL AND a.id = ANY(@reviews)
              AND a.contract_version = 'verified-positions-v1' AND a.anchored_facts IS NOT NULL
              AND a.payload_redacted_at IS NULL FOR SHARE OF b, a
            """, new { document.DocumentId, reviews }))).Distinct().Count() != reviews.Length)
            return null;

        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(capture.Facts, Fields)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(capture.Raw)!;
        var passages = JsonSerializer.Deserialize<string[]>(capture.Passages)!;
        var holder = $"{publication.GivenName} {publication.FamilyName}";
        var hearing = capture.Hearing is null ? null : JsonSerializer.Deserialize<HearingReference>(capture.Hearing);
        var annex = capture.Annex is null ? null : JsonSerializer.Deserialize<HearingAnnexProof>(capture.Annex);
        var page = capture.Page is null ? null : JsonSerializer.Deserialize<ReportPage>(capture.Page);
        HearingPassage[] fullEdition = [];
        if (releaseHearing is not null)
        {
            if (releaseHearing.Edition is not { } edition || capture.Locators is null ||
                JsonSerializer.Deserialize<string[]>(capture.Locators) is not { } locators ||
                (hearing is not null && hearingProof?.Minutes is null) || (page is not null && hearingProof?.Report is null) ||
                !releaseHearing.Matches(annex, hearing, page, capture.Version, capture.Url, document.Sha256, passages, locators,
                    capture.GrantId, capture.GrantHash,
                    capture.Authorization, capture.Destination, capture.PublishedOn, capture.ProviderUpdatedAt,
                    capture.Title, capture.Producer, capture.License) || publication.Facts is not [{ Review: { } hearingReview }])
                return null;
            fullEdition = edition.Passages;
            var proof = annex ?? new HearingAnnexProof(edition.Scope, edition.Document.Url, edition.Cover, locators, edition.DepositedOn);
            var witnesses = await db.ExecuteScalarAsync<string>(Command("""
                SELECT a.anchored_facts::text FROM knowledge.document_analysis_binding b
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                JOIN knowledge.enrichment_request q ON (q.kind, q.request_key, q.input_revision) =
                    ('document-facts', substr(b.request_key, 9), b.input_document_id)
                WHERE b.input_document_id = @DocumentId AND a.id = @hearingReview AND b.withdrawn_at IS NULL
                  AND a.contract_version = 'verified-positions-v1' AND a.prompt_version = @prompt
                  AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
                  AND q.outcome = 'verified' AND q.documentary_generation = a.conversion_generation
                FOR SHARE OF b, a, q
                """, new { document.DocumentId, hearingReview, prompt = releaseHearing.ReviewedSplit is null ? "5" : "6" }));
            if (witnesses is null || !HearingAdmission.Publications(publication.AttemptId, publication.FactsSha256, hearingReview,
                    facts, raw, JsonSerializer.Deserialize<PositionReview[]>(witnesses, Fields)!, proof, passages,
                    DateOnly.ParseExact(capture.KnownBy, "yyyy-MM-dd", CultureInfo.InvariantCulture), releaseHearing.Fields, releaseHearing.ReviewedSplit,
                    edition, hearing, page, hearingProof)
                .Any(expected => HearingAdmission.Matches(publication, expected)))
                return null;
        }
        else if (annex is not null)
        {
            if (hearingProof is null || hearing is not null || page is not null || publication.AssertionKind != "hearing_list" ||
                publication.OriginalDocument is not { } original || !annex.Matches(hearingProof, capture.Url, document.Sha256, original, passages, out fullEdition))
                return null;
        }
        else if (hearing is not null)
        {
            if (hearingProof?.Minutes is null || page is not null || publication.AssertionKind != "hearing" ||
                publication.OriginalDocument is not { } html ||
                !hearingProof.Minutes(hearing, html, document.Sha256, capture.Url, passages, holder,
                    DateOnly.ParseExact(capture.KnownBy, "yyyy-MM-dd", CultureInfo.InvariantCulture)) ||
                publication.SubjectReference != hearing.Reference(capture.Url))
                return null;
        }
        else if (page is not null)
        {
            if (hearingProof?.Report is null || publication.AssertionKind != "hearing_list" ||
                publication.OriginalDocument is not { } pdf || !hearingProof.Report.Matches(page, pdf, document.Sha256, capture.Url, passages))
                return null;
        }
        else if (hearingProof is not null || publication.AssertionKind is "hearing" or "hearing_list")
            return null;
        var label = hearing is null ? null : passages[1];
        if (publication.ReviewedSplit is not null && publication.Facts is [var successor] &&
            successor.Organization is { } splitOrganization)
            label = HearingSplitApproval.Successor(holder, successor.Title, splitOrganization);
        var scope = Scope(source, publication, releaseDeclaration is not null || releaseHearing is not null, label);
        var person = scope + ":person";
        var changed = false;
        var verified = false;

        foreach (var check in publication.Facts)
        {
            if (check is null || !check.Matches(holder, publication.AssertionKind, facts, raw, passages, declarant is not null))
                continue;

            if (page is not null && (!page.Identifies(publication.SubjectReference, raw[facts[check.Index - 1].N - 1], holder, check.Title) ||
                    check.HearingOn is not null || check.HearingDatePassage is not null))
                continue;
            if (annex is not null && (!annex.Identifies(publication.SubjectReference, raw[facts[check.Index - 1].N - 1], holder, check.Title) ||
                    hearingProof?.RequiredAnnexPositionKind is { } requiredKind && check.PositionKind != requiredKind ||
                    !annex.MatchesDate(check, publication.SubjectReference, passages,
                        DateOnly.ParseExact(capture.KnownBy, "yyyy-MM-dd", CultureInfo.InvariantCulture), fullEdition)))
                continue;

            if (releaseDeclaration is not null && check.Review is null)
                continue;
            var organization = check.Organization is null ? null : scope + ":organization:" + Digest(check.Organization);
            var fact = PositionKey(scope, check.Title, check.Organization, check.StartsOn, check.EndsOn);
            var version = releaseDeclaration is null ? capture.Version : "reviewed";
            string SupportKey(string factKey) => "support:" + Digest(annex is null
                ? JsonSerializer.Serialize(new { capture.ExternalId, Version = version, document.Sha256, fact = factKey })
                : JsonSerializer.Serialize(new { capture.ExternalId, Version = version, document.Sha256, fact = factKey, check.HearingOn }));
            // Preserve an already admitted support (including a withdrawn one) and its historic keys.
            // New dated sessions have a separate fact key from an undated reading or another session.
            if (annex is not null && check.HearingOn is { } hearingOn && !await db.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (SELECT FROM knowledge.document_support prior
                    WHERE prior.external_id = @oldKey OR ((prior.source, prior.scope, prior.fact_key) = (@source, @scope, @fact)
                        AND (prior.approved->>'HearingOn')::date = @hearingOn AND prior.withdrawn_at IS NULL))
                """, new { oldKey = SupportKey(fact), source, scope, fact, hearingOn = hearingOn.ToDateTime(TimeOnly.MinValue) })))
                fact = PositionKey(scope, check.Title, check.Organization, check.StartsOn, check.EndsOn, hearingOn);
            var key = SupportKey(fact);
            var normalized = facts[check.Index - 1];
            var support = new Support(key, fact, organization, check.Title, check.Organization,
                declarant?.Locator ?? hearing?.Locator ?? page?.Locator(check.Passages) ?? annex?.Locator(check.Passages) ?? "passages " + string.Join(", ", check.Passages.Order()),
                check.StartsOn, check.EndsOn,
                page is not null || annex is not null ? check.PositionKind : hearing is null ? declarant?.Kind : "professional_affiliation",
                declarant is null ? page?.HtmlUrl ?? annex?.Url : capture.ExternalId, declarant?.Record,
                RawDate(check.StartsOn, check.FieldStart, normalized.Debut),
                RawDate(check.EndsOn, check.FieldEnd, normalized.Fin), check.AdditionalField, check.Retained,
                check.FieldStart is not null, check.FieldEnd is not null, check.Conflict, check.Review, check.HearingOn);
            var decision = await db.QuerySingleOrDefaultAsync<string>(Command("""
                WITH review AS (
                    SELECT EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source AND scope = 'observation'
                        AND (external_id IN (@key, @fact, @person, @organization) OR external_id = ANY(@aliases))) AS revoked
                )
                INSERT INTO knowledge.document_support AS prior
                    (external_id, source, scope, fact_key, person_key, organization_key, document_id,
                     attempt_id, facts_sha256, ordinal, aliases, approved, withdrawn_at, original_observation_id, reviewed_field_id, hearing_review_id, reviewed_split_reference)
                SELECT @key, @source, @scope, @fact, @person, @organization, @DocumentId,
                       @AttemptId, @FactsSha256, @Index, @aliases, CASE WHEN NOT revoked THEN @payload::jsonb END,
                       CASE WHEN revoked THEN transaction_timestamp() END, @origin, @field, @hearingReviewId, @ReviewedSplit
                FROM review
                WHERE @Replaces::text IS NULL OR (@Replaces <> @key AND EXISTS (
                    SELECT FROM knowledge.document_support WHERE (source, scope, external_id) = (@source, @scope, @Replaces)
                      AND (withdrawn_at IS NULL OR EXISTS (
                          SELECT FROM knowledge.document_support WHERE external_id = @key AND withdrawn_at IS NULL))))
                ON CONFLICT (external_id) DO UPDATE SET
                    aliases = ARRAY(SELECT DISTINCT unnest(prior.aliases || EXCLUDED.aliases)),
                    withdrawn_at = EXCLUDED.withdrawn_at,
                    approved = CASE WHEN EXCLUDED.withdrawn_at IS NULL THEN prior.approved END
                WHERE prior.withdrawn_at IS NULL
                RETURNING CASE WHEN withdrawn_at IS NOT NULL THEN 'withdrawn'
                               WHEN EXISTS (SELECT FROM knowledge.document_support WHERE external_id = @key) THEN 'unchanged'
                               ELSE 'added' END
                """, new
            {
                key,
                source,
                scope,
                fact,
                person,
                organization,
                DocumentId = releaseDeclaration is null ? document.DocumentId : declarant!.Document,
                field = releaseDeclaration is null ? (long?)null : document.DocumentId,
                publication.AttemptId,
                publication.FactsSha256,
                check.Index,
                check.Replaces,
                origin = declarant?.Origin,
                hearingReviewId = releaseHearing is null ? null : check.Review,
                publication.ReviewedSplit,
                aliases = page is null && annex is null && hearing is null ? check.Aliases ?? [] :
                    (check.Aliases ?? []).Concat([capture.ExternalId, publication.SubjectReference]).Distinct(StringComparer.Ordinal).ToArray(),
                payload = JsonSerializer.Serialize(support)
            }));
            if (decision is null or "withdrawn")
                continue;
            verified = true;
            changed |= decision == "added";
            if (check.Replaces is not null)
            {
                changed |= await db.ExecuteAsync(Command("""
                    UPDATE knowledge.document_support SET withdrawn_at = transaction_timestamp(), approved = NULL
                    WHERE (source, scope, external_id) = (@source, @scope, @Replaces) AND withdrawn_at IS NULL
                    """, new { source, scope, check.Replaces })) != 0;
            }
        }

        if (!verified)
        {
            // A newly discovered alias can point at an earlier revocation, even without another admission.
            await tx.CommitAsync(token);
            return null;
        }
        var result = await PublishAsync(db, tx, source, scope, publication, capture.Producer, capture.License,
            declarant?.HolderLocator, declarant?.HolderRecord, changed, token);
        if (result is null || releaseDeclaration?.Invoke(source) is false || releaseHearing?.Permitted() is false)
            return null;
        await tx.CommitAsync(token);
        return result;
    }

    internal static string Scope(string source, DocumentPublication publication, bool released, string? label = null) =>
        "reading:" + Digest((released ? "released:" : "") + JsonSerializer.Serialize(new
        {
            source,
            // A name alone does not identify a speaker across different labels.
            SubjectReference = label is null ? publication.SubjectReference : publication.SubjectReference + ":" + label,
            publication.GivenName,
            publication.FamilyName,
            publication.AssertionKind
        }));

    internal static string PositionKey(string scope, string title, string? organization, string? startsOn, string? endsOn,
        DateOnly? hearingOn = null) =>
        scope + ":position:" + Digest(hearingOn is null
            ? JsonSerializer.Serialize(new { Title = title, Organization = organization, StartsOn = startsOn, EndsOn = endsOn })
            : JsonSerializer.Serialize(new { Title = title, Organization = organization, StartsOn = startsOn, EndsOn = endsOn, HearingOn = hearingOn }));

    internal static async Task<SnapshotResult?> PublishAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source,
        string scope, DocumentPublication publication, string producer, string license, string? holderLocator,
        string? holderRecord, bool changed, CancellationToken token)
    {
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var person = scope + ":person";
        var personKey = holderLocator is null ? person : publication.SubjectReference;
        var previous = await db.QuerySingleOrDefaultAsync<long?>(Command("""
            SELECT revision FROM ingestion.source_scope WHERE (source, scope) = (@source, @scope)
            """, new { source, scope }));
        if (!changed)
            return new SnapshotResult(null, previous!.Value, "unchanged", 0);

        // A short answer is never a replacement snapshot. Rebuild from every still-supported fact.
        var retained = (await db.QueryAsync<string>(Command("""
            SELECT approved::text FROM knowledge.document_support
            WHERE (source, scope) = (@source, @scope) AND withdrawn_at IS NULL ORDER BY external_id
            """, new { source, scope }))).Select(json => JsonSerializer.Deserialize<Support>(json)!).ToArray();
        ObservationEvidence Evidence(string key, string locator, string? record) =>
            new(key, locator, publication.AssertionKind is "hearing" or "hearing_list" ? "official_record" : publication.AssertionKind, null, [], SourceRecordId: record);
        var observations = new List<Observation>
        {
            new PersonObservation(Evidence(person, holderLocator ?? $"{publication.GivenName} {publication.FamilyName}", holderRecord), personKey,
                publication.GivenName, publication.FamilyName)
        };
        foreach (var item in retained.DistinctBy(s => s.OrganizationKey))
            if (item is { OrganizationKey: { } key, Organization: { } organization })
                observations.Add(new OrganizationObservation(Evidence(key, organization, item.Record), key, organization,
                    "documented_organization", "unknown", null, [], []));
        foreach (var item in retained)
        {
            var evidence = Evidence(item.Key, item.Locator, item.Record ?? item.Fact);
            if (item.Field is not null)
            {
                var links = new List<string> { item.Field };
                if (item.AdditionalField is not null)
                    links.Add(item.AdditionalField);
                if (item.HasStart)
                    links.Add(item.Locator + "/dateDebut");
                if (item.HasEnd)
                    links.Add(item.Locator + "/dateFin");
                if (item.Retained is not null)
                    links.Add(item.Locator + "/conservee");
                evidence = evidence with { References = links };
            }
            observations.Add(new PositionObservation(evidence, personKey, item.OrganizationKey, item.Title,
                item.Kind ?? "documented_position", item.EndsOn is null ? "unknown" : "ended",
                Day(item.StartsOn), Day(item.EndsOn), EffectiveFromPrecision: Precision(item.StartsOn),
                EffectiveToPrecision: Precision(item.EndsOn), EffectiveFromRaw: item.StartText, EffectiveToRaw: item.EndText,
                DeclaredRetained: item.Retained, TemporalConflict: item.Conflict));
        }

        var digest = Digest(JsonSerializer.Serialize(retained));
        var manifest = new ObservationDocument(scope, digest, producer, "Pièces vérifiées", "urn:demotrack:" + scope,
            license, DateTimeOffset.UtcNow, null, digest);
        var snapshot = new ObservationSnapshot(source, manifest, observations, observations.Count, 0, new Dictionary<string, int>());
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, scope, previous, token);
        if (result.Outcome != "accepted" || result.BatchId is null || result.Observations != observations.Count)
            return null;

        await db.ExecuteAsync(Command("SELECT knowledge.link_document_proofs(@BatchId)", new { result.BatchId }));
        return result;
    }

    private static string? RawDate(string? value, CitedDate? field, CitedDate? text) =>
        value is null ? null : value == field?.Valeur ? field.Texte : text?.Texte;

    private static DateOnly? Day(string? date) => date is null ? null :
        DateOnly.ParseExact(date.Length == 19 ? date[..10] : date, ["yyyy", "yyyy-MM", "yyyy-MM-dd"], CultureInfo.InvariantCulture);

    private static string? Precision(string? date) => date?.Length switch { 4 => "year", 7 => "month", 10 => "day", 19 => "second", _ => null };

    private sealed record Declaration(string Kind, string Locator, string HolderLocator, string Record, string HolderRecord, long Origin, long Document);

    private sealed record Capture(string Facts, string Raw, string Passages, string Producer, string ExternalId, string Version,
        string License, string Url, string? Hearing, string? Page, string? Annex, string KnownBy,
        string? GrantId, string? GrantHash, string? Authorization, string? Destination,
        DateTime? PublishedOn, DateTime? ProviderUpdatedAt, string Title, string? Locators);
    internal sealed record Support(string Key, string Fact, string? OrganizationKey, string Title, string? Organization,
        string Locator, string? StartsOn, string? EndsOn, string? Kind = null, string? Field = null, string? Record = null,
        string? StartText = null, string? EndText = null, string? AdditionalField = null, bool? Retained = null,
        bool HasStart = false, bool HasEnd = false, bool Conflict = false, Guid? Review = null, DateOnly? HearingOn = null);
}
