using System.Globalization;
using System.Text.Json;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// A publication's metadata can be collected even when reproduction and transfer are reserved.
// A reading is separately bound to its exact authorized capture, and publication needs a reviewed answer.
internal static partial class ProfessionalPublication
{
    internal const string MappingVersion = "professional-publication-v1";
    internal const string Authorizations = "Canonical:ProfessionalPublications:Authorizations";
    internal const string Reviews = "Canonical:ProfessionalPublications:Reviews";
    internal enum Attribution { Dated, VerifiedPublisher }

    internal sealed record Piece(SourceDocument Document, string[] Passages, string[] Locators, string[] Aliases, bool PublisherIdentity = false,
        PublisherEdition? Publisher = null, string? PublicationKey = null);
    internal sealed record PublisherEdition(string ExternalId, string Url, string Sha256);
    internal sealed record Stored(string GrantId, string ArchiveSha256, string Authorization, string Destination,
        string[] Passages, string[] Locators, string[] Aliases, bool PublisherIdentity, PublisherEdition? Publisher, DocumentNotice Notice,
        string? PublicationKey = null);
    private sealed record Answer(Guid Attempt, string Facts, string Raw);
    internal sealed record PublisherReview(long DocumentId, Guid AttemptId, string FactsSha256, int FactIndex,
        string Siren, string EmployerName, string Request);
    internal sealed record Review(Guid AttemptId, string FactsSha256, PersonReview[] People, bool Complete, PublisherReview? Publisher = null,
        Verification[]? Verifications = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal string[] PendingHolders { get; init; } = [];
    }
    internal sealed record PersonReview(string GivenName, string FamilyName, PositionVerification[] Facts)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal (string Holder, int Passage)[] Dependencies { get; init; } = [];

        [System.Text.Json.Serialization.JsonIgnore]
        internal string Holder => GivenName + " " + FamilyName;
    }
    internal sealed record Verification(long DocumentId, string Request, Guid Attempt, string FactsSha256, int Generation);

    internal static DocumentBatchSource BatchSource(IConfiguration configuration, string source) =>
        new(source, configuration, (db, ids, token) => BatchDocument.AllowedAsync(db, source, ids, doc =>
            JsonSerializer.Deserialize<Stored>(doc.Input) is { } input && input.ArchiveSha256 == doc.Sha256 &&
            doc.Permits(DocumentTransfer.Find(configuration, Authorizations, input.GrantId, input.ArchiveSha256, publication: true)), token));

    internal static async Task<string> CaptureAsync(IServiceProvider services, string source, Piece piece, CancellationToken token)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var document = piece.Document;
        var grantId = source + ":" + document.ExternalId;
        DocumentTransfer? Grant() => DocumentTransfer.Find(configuration, Authorizations, grantId, document.Sha256, publication: true);
        var grant = piece.Passages.Length == 0 ? null : Grant();
        var keys = piece.Aliases.Concat([document.Id, document.ExternalId, document.Url, document.Sha256]);
        if (piece.Publisher is { } issuer)
            keys = keys.Concat([issuer.ExternalId, issuer.Url, issuer.Sha256]);
        var aliases = keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var references = aliases.Select(a => "document:" + a).ToArray();
        if (piece.Passages.Length != piece.Locators.Length || piece.Passages.Any(string.IsNullOrWhiteSpace) ||
            piece.Locators.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Capture professionnelle incomplète.");
        var input = grant is null ? null : JsonSerializer.Serialize(new
        {
            Contract = "document-v1",
            RequiresPermission = true,
            GrantId = grantId,
            ArchiveSha256 = document.Sha256,
            Authorization = grant.Reference,
            grant.Destination,
            piece.Passages,
            piece.Locators,
            piece.PublisherIdentity,
            piece.Publisher,
            piece.PublicationKey,
            Notice = new DocumentNotice(document.Producer, string.IsNullOrWhiteSpace(document.License) ? "Droits non spécifiés" : document.License),
            Groups = Array.Empty<object>(),
            Aliases = references
        });
        var version = MappingVersion + (input is null ? ":metadata:" : ":reading:") + DocumentExtraction.Digest(
            JsonSerializer.Serialize(new { document.PublishedAt, document.Url, aliases, input }));
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        if (piece.Passages.Length > 0 && grant != Grant())
            return "transfer-pending";
        var approved = await new ProfessionalPublicationRepository(db, tx).CaptureAsync(source, document, version, aliases, input, token);
        await tx.CommitAsync(token);
        return piece.Passages.Length == 0 ? "metadata-only" : grant is null ? "transfer-pending" : !approved ? "withdrawn" : "captured";
    }

    internal static async Task<SnapshotResult?> ResumeAsync(IServiceProvider services, string source, CancellationToken token)
    {
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var configuration = services.GetRequiredService<IConfiguration>();
        var extraction = services.GetRequiredService<DocumentExtraction>();
        await using var db = await dataSource.OpenConnectionAsync(token);
        var due = await ProfessionalPublicationRepository.ResumeDueAsync(db, source,
            configuration.GetSection(Authorizations).GetChildren().ToArray(), token);
        SnapshotResult? result = null;
        SnapshotResult? admitted = null;
        var processed = 0;
        foreach (var item in due)
        {
            if (processed == 20)
                break;
            if (item.Json is null)
            {
                processed++;
                await DocumentAdmission.FinishAsync(db, null, [item.Id], "withdrawn", token);
                continue;
            }
            var capture = JsonSerializer.Deserialize<Stored>(item.Json)!;
            DocumentTransfer? Grant() => DocumentTransfer.Find(configuration, Authorizations, capture.GrantId,
                capture.ArchiveSha256, publication: true);
            var grant = Grant();
            bool Permitted() => grant is not null && Grant() == grant && grant.Reference == capture.Authorization &&
                grant.Destination == capture.Destination;
            if (!Permitted())
                continue;
            processed++;
            var approval = await ProfessionalPublicationRepository.ApprovalAsync(db, item.Id, token);
            if (approval is null)
            {
                await DocumentAdmission.FinishAsync(db, null, [item.Id], "withdrawn", token);
                continue;
            }
            var reader = extraction.ForTransfer(grant!.Online);
            var reading = await reader.ReadAsync(approval, Permitted, token, requireCurrentEdition: false);
            if (reading is not { Outcome: "normalized", Request: { } request })
            {
                if (reading.Outcome is "no-anchored-fact" or "withdrawn" or "openai-rejected")
                    await DocumentAdmission.FinishAsync(db, null, [item.Id], reading.Outcome, token);
                else
                    await ProfessionalPublicationRepository.DeferReadingAsync(db, item.Id, reading.Outcome, token);
                result = new SnapshotResult(null, 0, reading.Outcome, 0);
                continue;
            }
            var reconciliation = await DocumentExtraction.ReconcileAsync(db, approval, request, token);
            if (reconciliation != "normalized")
            {
                if (reconciliation == "withdrawn")
                    await DocumentAdmission.FinishAsync(db, null, [item.Id], reconciliation, token);
                else
                    await ProfessionalPublicationRepository.DeferReadingAsync(db, item.Id, reconciliation, token);
                continue;
            }
            if (capture.PublisherIdentity)
            {
                await DocumentAdmission.FinishAsync(db, null, [item.Id], "documented", token);
                continue;
            }
            var publisher = services.GetServices<ProfessionalPublisher>().Single(p => p.Source == source);
            var admission = await AdmitAsync(dataSource, configuration, extraction, source, publisher.Attribution, approval, capture,
                item, request, Permitted, grant!, token);
            result = admission?.Receipt ?? new SnapshotResult(null, 0, grant.MayPublish ? "evidence-pending" : "publication-pending", 0);
            var outcome = result.Outcome;
            if (outcome == "superseded")
                continue;
            if (admission is not null && outcome is "accepted" or "unchanged" or "unverified")
            {
                // Even an abstention may complete coverage for a correction between two other editions.
                var complete = await ProfessionalPublicationRevisions.ReviewAsync(db, configuration, extraction, source,
                    admission.PublicationKey, item.Id, token);
                if (outcome != "unverified")
                {
                    if (admitted is null || outcome == "accepted")
                        admitted = result;
                    outcome = "admitted";
                }
                if (!complete || admission.Pending)
                    outcome = "evidence-pending";
            }
            await DocumentAdmission.FinishAsync(db, null, [item.Id], outcome, token);
        }
        return admitted ?? result;
    }

    private static async Task<Admission?> AdmitAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, string source, Attribution attribution,
        DocumentApproval approval, Stored capture, ProfessionalPublicationRepository.Work work, string request,
        Func<bool> permitted, DocumentTransfer grant, CancellationToken token)
    {
        if (!grant.MayPublish || !permitted())
            return null;
        var review = await ReadIndependentReviewAsync(dataSource, configuration, extraction, source, attribution,
            approval, capture, request, permitted, grant.Online, token);
        if (review is not { People: not null })
            return null;
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        if (!permitted() || !AllowsPublication(configuration, capture, review))
            return null;
        var repository = new ProfessionalPublicationRepository(db, tx);
        if (!await repository.IsCurrentAsync(work, token))
            return new(new SnapshotResult(null, 0, "superseded", 0), "", false);
        var answer = await ReadAnswerAsync(db, approval, request, token, tx);
        if (answer is null || answer.Attempt != review.AttemptId || DocumentExtraction.Digest(answer.Facts) != review.FactsSha256)
            return null;
        var metadata = await repository.MetadataAsync(approval, token);
        if (metadata is null)
            return null;
        var collected = DateTimeOffset.Parse(metadata.CollectedAt, CultureInfo.InvariantCulture);
        var published = metadata.PublishedOn is null ? (DateOnly?)null : DateOnly.Parse(metadata.PublishedOn, CultureInfo.InvariantCulture);
        var document = new ObservationDocument(metadata.ExternalId, metadata.Version, metadata.Producer, metadata.Title,
            metadata.Url, metadata.License, collected, published, metadata.Sha256);
        var publicationKey = DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            source,
            id = capture.PublicationKey ?? document.ExternalId,
            document.PublishedOn
        }));
        if (review.People.Length == 0)
        {
            await repository.ClassifyAsync(approval.DocumentId, review.PendingHolders, token);
            await tx.CommitAsync(token);
            return review.Complete ? new(new SnapshotResult(null, 0, "unverified", 0), publicationKey, false) : null;
        }
        if (review.Verifications is not { Length: > 0 })
            return null;
        var employer = attribution == Attribution.VerifiedPublisher;
        var observed = employer ? DateOnly.FromDateTime(collected.UtcDateTime) : published;
        if (observed is null || observed > DateOnly.FromDateTime(collected.UtcDateTime))
            return null;
        var publisher = employer ? await VerifyPublisherAsync(db, tx, configuration, source, review, capture, document, observed.Value, token) : null;
        if (employer && publisher is null)
            return null;
        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, DocumentaryFields)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw, DocumentaryFields)!;
        // A later article does not supersede an earlier attribution. Keep the two
        // editorial editions independent, including when their delivery is reversed.
        var edition = DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            document.ExternalId,
            document.Url,
            document.Sha256,
            document.PublishedOn,
            capture.Publisher
        }));
        var prefix = source + ":" + edition;
        // A receipt predating occurrence-level admission already covers the full edition.
        if (await repository.AcceptedAsync(source, prefix, token) is { } legacy)
            return new(legacy, publicationKey, false);

        document = document with { WithdrawalAliases = capture.Aliases.Select(a => a["document:".Length..]).ToArray() };
        if (publisher is not null)
            document = document with { WithdrawalAliases = document.WithdrawalAliases.Concat(publisher.Aliases).Distinct().ToArray() };
        var verified = new VerifiedEdition(document, approval, capture, request, facts, raw, observed.Value, publisher, edition, publicationKey);
        var released = await PublishOccurrencesAsync(db, tx, repository, source, verified, review, token);
        if (!permitted() || !AllowsPublication(configuration, capture, review) ||
            publisher is not null && !publisher.Permitted())
            return null;
        await tx.CommitAsync(token);
        return released;
    }

    // A configured review may veto a release. It cannot provide or replace a missing independent reading.
    private static bool AllowsPublication(IConfiguration configuration, Stored capture, Review review)
    {
        var configured = configuration.GetSection(Reviews).GetChildren().Where(item => item["Id"] == capture.GrantId &&
            item["Sha256"] == capture.ArchiveSha256 && item["Reference"] == capture.Authorization).Take(2).ToArray();
        if (configured.Length == 0)
            return true;
        if (configured is not [var item] || item["Review"] is not { } json ||
            JsonSerializer.Deserialize<Review>(json, DocumentaryFields) is not { } supplied)
            return false;
        return JsonSerializer.Serialize(supplied with { Verifications = null }, DocumentaryFields) ==
            JsonSerializer.Serialize(review with { Verifications = null }, DocumentaryFields);
    }

    private sealed record PublisherEvidence(long Id, string Siren, string EmployerName, string Locator,
        string[] Aliases, Func<bool> Permitted);

    private static async Task<PublisherEvidence?> VerifyPublisherAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        IConfiguration configuration, string source, Review review, Stored profile, ObservationDocument document, DateOnly observed, CancellationToken token)
    {
        if (profile.Publisher is not { } edition || review.Publisher is not { FactIndex: > 0 } publisher ||
            review.People is not [var person] ||
            publisher.Siren.Length != 9 || !publisher.Siren.All(char.IsAsciiDigit))
            return null;
        var repository = new ProfessionalReadingRepository(db, tx);
        var lead = await repository.LeadAsync(profile, token);
        if (lead is null || lead.Siren != publisher.Siren || lead.EmployerName != publisher.EmployerName ||
            !MatchesLead(person, lead) || DateOnly.FromDateTime(lead.AfterOn) >= observed ||
            !PublisherSiteMatches(lead.WebsiteOrigin, edition.Url, document.Url))
            return null;
        var grant = DocumentTransfer.Find(configuration, Authorizations, source + ":" + edition.ExternalId, edition.Sha256, publication: true);
        if (grant is not { MayPublish: true } || grant.Destination != profile.Destination)
            return null;
        var reading = await repository.PublisherAsync(source, lead, profile, edition, grant.Reference, token);
        if (reading is null || reading.DocumentId != publisher.DocumentId)
            return null;
        var answer = await ReadAnswerAsync(db, new(reading.DocumentId, reading.Sha256, reading.InputSha256),
            publisher.Request, token, tx);
        if (answer is null || answer.Attempt != publisher.AttemptId || DocumentExtraction.Digest(answer.Facts) != publisher.FactsSha256)
            return null;
        var capture = JsonSerializer.Deserialize<Stored>(reading.Json)!;
        bool Permitted() => DocumentTransfer.Find(configuration, Authorizations, capture.GrantId, capture.ArchiveSha256, publication: true) is
        { MayPublish: true } grant && grant.Reference == capture.Authorization && grant.Destination == capture.Destination;
        if (!Permitted())
            return null;
        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, DocumentaryFields)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw, DocumentaryFields)!;
        if (publisher.FactIndex > facts.Length || facts[publisher.FactIndex - 1] is not { Modalite: "affirme" } fact)
            return null;
        var citations = fact.Citations(raw);
        // The independent reviewer identifies the publisher statement; the original quotation must carry its legal identifier.
        var witness = citations.FirstOrDefault(c => c.Passage > 0 && c.Passage <= capture.Passages.Length &&
            capture.Passages[c.Passage - 1].Contains(c.Quote, StringComparison.Ordinal) &&
            DocumentNormalization.Literal([c], publisher.EmployerName) is not null &&
            SirenQuoted(c, publisher.Siren));
        return witness is null ? null : new(publisher.DocumentId, publisher.Siren, publisher.EmployerName,
            capture.Locators[witness.Passage - 1], capture.Aliases.Select(a => a["document:".Length..]).ToArray(), Permitted);
    }
}
