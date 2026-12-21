using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static partial class BodaccAdministration
{
    internal const string Authorizations = "Canonical:BodaccAdministrationReading:Authorizations";
    private const string Producer = "Direction de l’information légale et administrative (DILA), BODACC";
    private const string License = "Licence ouverte Etalab 2.0";

    internal static string Fingerprint(BodaccNotice notice) => DocumentExtraction.Digest(JsonSerializer.Serialize(notice));

    internal static DocumentBatchSource BatchSource(NpgsqlDataSource database, IConfiguration configuration) =>
        new DocumentBatchSource(BodaccMandates.Source, configuration, (db, ids, token) =>
            BatchDocument.AllowedAsync(db, BodaccMandates.Source, ids, doc =>
                doc.Permits(DocumentTransfer.Find(configuration, Authorizations, doc.ExternalId, doc.Sha256)), token))
        {
            Resume = (reader, token) => ResumeAsync(database, configuration, reader, token)
        };

    private static async Task<SnapshotResult?> ResumeAsync(NpgsqlDataSource database, IConfiguration configuration,
        DocumentExtraction reader, CancellationToken token)
    {
        if (!SourceCatalog.Get(BodaccMandates.Source).IsEnabled(configuration) ||
            !configuration.GetSection(Authorizations).Exists())
            return null;

        await using var db = database.CreateConnection();
        var pending = await db.QueryAsync<(long Id, string ExternalId, string Sha256, string InputSha256, string Excerpt,
            string Authorization, string Destination)>(new CommandDefinition("""
            SELECT DISTINCT d.id, doc.external_id, d.sha256, d.input_sha256, d.analysis_input->'Passages'->>0,
                   d.analysis_input->>'Authorization', d.analysis_input->>'Destination'
            FROM knowledge.enrichment_request q
            JOIN ingestion.available_document_reading d ON d.id = q.input_revision
            JOIN ingestion.document doc USING (id)
            LEFT JOIN knowledge.document_analysis_attempt a ON a.id::text = q.continuation
            WHERE q.kind = @Kind AND d.source = @Source AND doc.version LIKE 'administration:%'
              AND (a.status = 'response_received' OR q.continuation IS NULL AND q.next_attempt_at <= statement_timestamp())
              AND NOT ingestion.bodacc_notice_withdrawn(doc.external_id)
            """, new { DocumentExtraction.Kind, BodaccMandates.Source }, cancellationToken: token));
        foreach (var item in pending)
        {
            DocumentTransfer? Grant() => DocumentTransfer.Find(configuration, Authorizations, item.ExternalId, item.Sha256);
            var grant = Grant();
            if (grant is null || grant.Reference != item.Authorization || grant.Destination != item.Destination)
                continue;
            await ReadApprovedAsync(db, reader.ForTransfer(grant.Online), new(item.Id, item.Sha256, item.InputSha256),
                item.ExternalId, item.Excerpt, () => Grant() == grant, token);
        }
        return null;
    }

    // One acquisition can consult several notices before issuing a verdict.
    internal sealed class Readings(IServiceProvider services)
    {
        internal bool Pending { get; private set; }

        internal Task<BodaccAdministrationFact[]> ReadAsync(BodaccNotice notice, BodaccCompany company, CancellationToken token) =>
            BodaccAdministration.ReadAsync(services, notice, company, token, () => Pending = true);
    }

    internal static async Task<BodaccAdministrationFact[]> ReadAsync(IServiceProvider services, BodaccNotice notice,
        BodaccCompany company, CancellationToken token, Action? defer = null)
    {
        if (notice is not { Id: { Length: >= 10 and <= 32 } id, PublishedAt: { } date, Type: "annonce", Registry.Length: > 0 } ||
            id[0] is not ('A' or 'B' or 'C') || !id.Skip(1).All(char.IsAsciiDigit) ||
            notice.Family is not ("creation" or "modification") ||
            company is not { Type: "pm", Registration.Identifier: { } registration, Administration: { } excerpt } ||
            string.IsNullOrWhiteSpace(excerpt) || PrivateDetails().IsMatch(excerpt))
            return [];

        var configuration = services.GetRequiredService<IConfiguration>();
        var sha256 = Fingerprint(notice);
        var siren = registration.Replace(" ", "");
        if (DocumentTransfer.Find(configuration, Authorizations, id, sha256) is not { } authorization ||
            !EntrepriseConnector.IsSiren(siren) || notice.Registry.Any(value => value?.Replace(" ", "") != siren) ||
            BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company is not
            { Type: "pm", Registration.Identifier: { } noticeRegistration, Administration: { } noticeExcerpt } ||
            noticeRegistration.Replace(" ", "") != siren || noticeExcerpt != excerpt ||
            services.GetService<DocumentExtraction>() is not { } extraction)
            return [];

        bool Permitted() => DocumentTransfer.Find(configuration, Authorizations, id, sha256) == authorization;
        var sourceUrl = BodaccNotices.EvidenceUrl(id, includesModification: false);
        var input = JsonSerializer.Serialize(new
        {
            Contract = "document-v1",
            RequiresPermission = true,
            Authorization = authorization.Reference,
            authorization.Destination,
            Passages = new[] { excerpt },
            Notice = new DocumentNotice(Producer, License + ", https://www.etalab.gouv.fr/licence-ouverte-open-licence/"),
            Groups = Array.Empty<object>(),
            Aliases = new[] { $"document:{id}", $"document:bodacc:{id}", $"document:bodacc:{id}:{sha256}" }
        });
        var version = "administration:" + DocumentExtraction.Digest(input);
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        DocumentApproval? approval;
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await SnapshotStore.LockSourceAsync(db, tx, "bodacc", token);
            if (!Permitted())
                return [];
            var args = new { id, date = date.ToDateTime(TimeOnly.MinValue), sha256, version, input, sourceUrl, Producer, License };
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                    collected_at, published_on, sha256, analysis_input)
                SELECT 'bodacc', @id, @version, @Producer, 'Administration d’un avis BODACC', @sourceUrl, @License,
                    statement_timestamp(), @date, @sha256, @input::jsonb
                WHERE NOT ingestion.bodacc_notice_withdrawn(@id)
                ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                """, args, tx, cancellationToken: token));
            approval = await db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
                SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading d JOIN ingestion.document doc USING (id)
                WHERE (d.source, doc.external_id, doc.version, d.sha256) = ('bodacc', @id, @version, @sha256)
                  AND NOT ingestion.bodacc_notice_withdrawn(@id)
                """, args, tx, cancellationToken: token));
            if (approval is null)
                return [];
            await tx.CommitAsync(token);
        }
        // The common stages use their own connections and take the withdrawal lock at binding.
        await db.CloseAsync();
        return await ReadApprovedAsync(db, extraction.ForTransfer(authorization.Online), approval, id, excerpt, Permitted, token, defer);
    }

    private static async Task<BodaccAdministrationFact[]> ReadApprovedAsync(NpgsqlConnection db, DocumentExtraction extraction,
        DocumentApproval approval, string id, string excerpt, Func<bool> Permitted, CancellationToken token, Action? defer = null)
    {
        // The parent must follow the actual queue. Temporary refusals and an
        // offline import may have the same empty facts as a final abstention.
        async Task<BodaccAdministrationFact[]> IncompleteAsync()
        {
            if (defer is not null && await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT FROM knowledge.enrichment_request q
                    JOIN ingestion.available_document_reading d ON d.id = q.input_revision
                    WHERE q.kind = @Kind AND d.id = @DocumentId
                      AND (q.next_attempt_at IS NOT NULL OR q.continuation IS NOT NULL
                           OR q.analysis_budget_wait_usd IS NOT NULL)
                      AND NOT ingestion.bodacc_notice_withdrawn(@id))
                """, new { DocumentExtraction.Kind, approval.DocumentId, id }, cancellationToken: token)))
                defer();
            return [];
        }

        var reading = await extraction.ReadAsync(approval, Permitted, token, requireCurrentEdition: false, documentRelations: true);
        var request = reading.Outcome == "normalized" ? reading.Request : null;
        if (request is null || !Permitted())
            return await IncompleteAsync();

        var answer = await db.QuerySingleOrDefaultAsync<(Guid Attempt, string Facts, string Raw)>(new CommandDefinition("""
            SELECT normalized.attempt_id, normalized.facts::text, raw.anchored_facts::text
            FROM knowledge.document_normalized_facts normalized
            JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) =
                (normalized.document_id, normalized.raw_attempt_id)
            WHERE (normalized.document_id, normalized.sha256, normalized.input_sha256, normalized.request_key) =
                (@DocumentId, @Sha256, @InputSha256, @request) AND NOT ingestion.bodacc_notice_withdrawn(@id)
            """, new { approval.DocumentId, approval.Sha256, approval.InputSha256, request, id }, cancellationToken: token));
        if (answer.Facts is null || !Permitted())
            return [];

        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw)!;
        var normalized = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, JsonSerializerOptions.Web)!;
        var candidates = normalized.Select((fact, index) => (Fact: fact, Index: index + 1))
            .Where(item => item.Fact is { Modalite: "affirme", Titulaire.Length: > 0, Fonction.Length: > 0 } &&
                item.Fact.N > 0 && item.Fact.N <= raw.Length &&
                item.Fact.Nature is "nomination" or "fin_fonctions" or "exercice" or "autre").ToArray();
        if (candidates.Length == 0)
            return [];

        // The independent reading sees occurrence numbers and literal evidence only.
        var question = JsonSerializer.Serialize(candidates.Select(item => new
        {
            n = item.Index,
            citations = raw[item.Fact.N - 1].Citations
        }), JsonSerializerOptions.Web);
        var verification = await extraction.VerifyAsync(approval, question, PositionReviewKind.Relation, Permitted, token);
        if (verification is not { Outcome: "verified", Attempt: { } review } || !Permitted())
            return await IncompleteAsync();

        var fingerprint = DocumentExtraction.Digest(answer.Facts);
        var reviewFacts = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            SELECT a.anchored_facts::text FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN ingestion.available_document_reading doc ON doc.id = b.input_document_id
            WHERE (doc.id, doc.sha256, doc.input_sha256) = (@DocumentId, @Sha256, @InputSha256)
              AND b.attempt_id = @review AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
              AND a.status = 'response_received' AND a.contract_version = 'verified-positions-v1' AND a.prompt_version = '4'
              AND NOT ingestion.bodacc_notice_withdrawn(@id)
              AND EXISTS (SELECT FROM knowledge.document_normalized_facts n
                  WHERE (n.document_id, n.attempt_id, n.request_key) = (@DocumentId, @Attempt, @request)
                    AND encode(sha256(convert_to(n.facts::text, 'UTF8')), 'hex') = @fingerprint)
            """, new { approval.DocumentId, approval.Sha256, approval.InputSha256, answer.Attempt, request, review, id, fingerprint },
            cancellationToken: token));
        if (reviewFacts is null || !Permitted())
            return [];

        var witnesses = JsonSerializer.Deserialize<PositionReview[]>(reviewFacts, JsonSerializerOptions.Web)!;
        var reviewFingerprint = DocumentExtraction.Digest(reviewFacts);
        return candidates.Select(item => VerifiedFact(item.Fact, item.Index, raw, witnesses, excerpt))
            .OfType<BodaccAdministrationFact>()
            .DistinctBy(fact => (fact.Holder, fact.Representative, fact.Role, fact.Status, fact.ModificationDate, fact.StartDate, fact.EndDate, fact.EffectiveDate))
            .Select(fact => fact with
            {
                ReadingDocumentId = approval.DocumentId,
                ReadingAttemptId = answer.Attempt,
                ReadingInputSha256 = approval.InputSha256,
                ReadingFactsSha256 = fingerprint,
                ReviewAttemptId = review,
                ReviewFactsSha256 = reviewFingerprint
            }).ToArray();
    }

    private static BodaccAdministrationFact? VerifiedFact(NormalizedFact fact, int index, RawFact[] raw, PositionReview[] reviews, string excerpt)
    {
        var witnesses = reviews.Where(w => w.N == index).DistinctBy(w => JsonSerializer.Serialize(w)).ToArray();
        if (witnesses is not [var review] || !review.Affirmee || !review.Seule ||
            fact.Titulaire != review.Titulaire || fact.Fonction != review.Fonction || fact.Nature != review.Nature ||
            fact.Organisme != review.Organisme || fact.Representant != review.Representant ||
            fact.Date?.Valeur != review.Date?.Valeur || fact.Debut?.Valeur != review.Debut?.Valeur ||
            fact.Fin?.Valeur != review.Fin?.Valeur || fact.Modification?.Valeur != review.Modification?.Valeur ||
            fact.Debut?.Valeur is { } start && fact.Fin?.Valeur is { } end && PositionVerification.After(start, end))
            return null;

        var direct = raw[fact.N - 1].Citations;
        bool Supports(RawCitation citation, CitedDate? date, CitedDate? modification, CitedDate? from, CitedDate? to) =>
            citation.Passage == 1 && excerpt.Contains(citation.Quote, StringComparison.Ordinal) &&
            excerpt.IndexOf(citation.Quote, StringComparison.Ordinal) == excerpt.LastIndexOf(citation.Quote, StringComparison.Ordinal) &&
            new[] { fact.Titulaire, fact.Fonction, fact.Organisme, fact.Representant }.OfType<string>()
                .All(value => DocumentNormalization.Literal([citation], value) is not null) &&
            new[] { date, modification, from, to }.OfType<CitedDate>()
                .All(value => DocumentNormalization.CheckDate([citation], value)?.Valeur == value.Valeur);

        var anchor = review.Preuves.FirstOrDefault(citation => Supports(citation, review.Date, review.Modification, review.Debut, review.Fin) &&
            direct.Any(original => Supports(original, fact.Date, fact.Modification, fact.Debut, fact.Fin) &&
                (citation.Quote.Contains(original.Quote, StringComparison.Ordinal) || original.Quote.Contains(citation.Quote, StringComparison.Ordinal))));
        if (anchor is null)
            return null;

        var status = fact.Nature switch
        {
            "nomination" => "appointment",
            "fin_fonctions" => "departure",
            _ => "mentioned"
        };
        static DateOnly? Day(CitedDate? date) => date?.Valeur is { Length: 10 } value
            ? DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        return new BodaccAdministrationFact(fact.Titulaire!, fact.Fonction!, status, Day(fact.Modification),
            Day(fact.Debut), Day(fact.Fin), status is "appointment" or "departure" ? Day(fact.Date) : null, anchor.Quote)
        { Representative = fact.Representant };
    }

    [GeneratedRegex(@"@|https?://|\b(?:né(?:e)?\s+(?:le|à|en|de)|date de naissance|demeurant|domicilié(?:e)?|domicile personnel|résidant|habitant|adresse personnelle|numéro de sécurité sociale|téléphone|courriel|condamnation|condamné(?:e)?|incarcéré(?:e)?|état de santé)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PrivateDetails();
}
