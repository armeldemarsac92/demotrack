using System.Globalization;
using System.Text.Json;
using Demotrack.Canonical.Messaging;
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
        Verification[]? Verifications = null);
    internal sealed record PersonReview(string GivenName, string FamilyName, PositionVerification[] Facts);
    internal sealed record Verification(long DocumentId, string Request, Guid Attempt, string FactsSha256, int Generation);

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
            var reading = await extraction.ReadAsync(approval, Permitted, token, requireCurrentEdition: false);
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
            result = await AdmitAsync(dataSource, configuration, extraction, source, publisher.Attribution, approval, capture, request, Permitted,
                grant!.MayPublish, token) ?? new SnapshotResult(null, 0, grant.MayPublish ? "evidence-pending" : "publication-pending", 0);
            if (result.Outcome is "accepted" or "unchanged")
            {
                var complete = await ProfessionalPublicationRevisions.ReviewAsync(db, configuration, extraction, source, item.Id, token);
                await DocumentAdmission.FinishAsync(db, null, [item.Id], complete ? "admitted" : "evidence-pending", token);
                admitted = result;
            }
            else
                await DocumentAdmission.FinishAsync(db, null, [item.Id], result.Outcome, token);
        }
        return admitted ?? result;
    }

    private static async Task<SnapshotResult?> AdmitAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, string source, Attribution attribution,
        DocumentApproval approval, Stored capture, string request, Func<bool> permitted, bool mayPublish, CancellationToken token)
    {
        if (!mayPublish || !permitted())
            return null;
        var review = await ReadIndependentReviewAsync(dataSource, configuration, extraction, source, attribution,
            approval, capture, request, permitted, token);
        if (review is not { Complete: true, People: not null })
            return null;
        if (review.People.Length == 0)
            return new SnapshotResult(null, 0, "unverified", 0);
        if (review.Verifications is not { Length: > 0 })
            return null;
        var reviewJson = JsonSerializer.Serialize(review, JsonSerializerOptions.Web);
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        if (!permitted() || !AllowsPublication(configuration, capture, review))
            return null;
        var repository = new ProfessionalPublicationRepository(db, tx);
        var answer = await ReadAnswerAsync(db, approval, request, token, tx);
        if (answer is null || answer.Attempt != review.AttemptId || DocumentExtraction.Digest(answer.Facts) != review.FactsSha256)
            return null;
        if (!await repository.ValidAsync(review.Verifications, token))
            return null;
        var metadata = await repository.MetadataAsync(approval, token);
        if (metadata is null)
            return null;
        var collected = DateTimeOffset.Parse(metadata.CollectedAt, CultureInfo.InvariantCulture);
        var published = metadata.PublishedOn is null ? (DateOnly?)null : DateOnly.Parse(metadata.PublishedOn, CultureInfo.InvariantCulture);
        var document = new ObservationDocument(metadata.ExternalId, metadata.Version, metadata.Producer, metadata.Title,
            metadata.Url, metadata.License, collected, published, metadata.Sha256);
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
        var observations = Map(document, capture, approval, review, facts, raw, observed.Value, publisher, edition);
        if (observations is not { Count: > 0 })
            return null;
        var scope = source + ":" + edition;
        // Collection and enrichment can select the same capture before either obtains the source lock.
        if (await repository.AcceptedAsync(source, scope, token) is { } accepted)
            return accepted;
        document = document with
        {
            Version = MappingVersion + ":review:" + DocumentExtraction.Digest(reviewJson),
            WithdrawalAliases = capture.Aliases.Select(a => a["document:".Length..]).ToArray()
        };
        if (publisher is not null)
            document = document with { WithdrawalAliases = document.WithdrawalAliases.Concat(publisher.Aliases).Distinct().ToArray() };
        var snapshot = new ObservationSnapshot(source, document, observations, observations.Count, 0, new Dictionary<string, int>());
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, scope, null, token);
        if (result.Outcome != "accepted")
            return result;
        if (!permitted() || !AllowsPublication(configuration, capture, review) || publisher is not null && !publisher.Permitted())
            return null;
        var publicationKey = DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            source,
            id = capture.PublicationKey ?? document.ExternalId,
            document.PublishedOn
        }));
        await repository.RecordAsync(result.BatchId!.Value, approval.DocumentId, publicationKey, request, review, token);
        var message = ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision);
        // Keep the existing admission job resumable until the comparison is durable.
        await DocumentAdmission.FinishAsync(db, tx, [approval.DocumentId], "admitted", token, message.EventId, [approval.DocumentId]);
        await tx.CommitAsync(token);
        return result;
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

    private static List<Observation>? Map(ObservationDocument document, Stored capture, DocumentApproval approval,
        Review review, NormalizedFact[] facts, RawFact[] raw, DateOnly observed, PublisherEvidence? publisher, string edition)
    {
        var observations = new List<Observation>();
        var indexes = new HashSet<int>();
        var occurrences = new HashSet<CitedSpan>();
        foreach (var person in review.People)
        {
            var holder = person.GivenName + " " + person.FamilyName;
            if (string.IsNullOrWhiteSpace(person.GivenName) || string.IsNullOrWhiteSpace(person.FamilyName) ||
                person.Facts is not { Length: > 0 })
                return null;
            CitedSpan? occurrence = null;
            foreach (var check in person.Facts)
            {
                if (check is null || !indexes.Add(check.Index) || check.Nature != "exercice" ||
                    publisher is null && check.Organization is null || check.StartsOn is not null || check.EndsOn is not null ||
                    !check.Matches(holder, publisher is null ? "assertion" : "declaration", facts, raw, capture.Passages) ||
                    facts[check.Index - 1].Fin is not null)
                    return null;
                var citations = facts[check.Index - 1].Citations(raw);
                var mentions = citations.Where(c => Mentions(c, holder, check.Title, check.Organization)).ToArray();
                if (HolderOccurrence(capture.Passages, mentions, holder) is not { } span ||
                    occurrence is not null && occurrence != span ||
                    occurrence is null && !occurrences.Add(span))
                    return null;
                occurrence = span;
                var personKey = edition + ":person:" + DocumentExtraction.Digest(JsonSerializer.Serialize(new { holder, span }));
                var locator = string.Join(" ; ", check.Passages.Order().Select(i => capture.Locators[i - 1]));
                var proof = new CapturedStatement(approval, capture.Aliases,
                    check.Passages.Select(i => new RawCitation(i, capture.Passages[i - 1])).ToArray());
                ObservationEvidence Evidence(string key) => new(key, locator, "declaration", observed, [],
                    SourceRecordId: document.ExternalId, Capture: proof);
                var organization = publisher?.EmployerName ?? check.Organization!;
                if (publisher is not null && check.Organization is not null &&
                    !string.Equals(check.Organization, organization, StringComparison.OrdinalIgnoreCase))
                    return null;
                var organizationKey = personKey + ":organization:" + DocumentExtraction.Digest(organization);
                if (!observations.Any(o => o.Evidence.ExternalId == personKey))
                    observations.Add(new PersonObservation(Evidence(personKey), personKey, person.GivenName, person.FamilyName));
                if (!observations.Any(o => o.Evidence.ExternalId == organizationKey))
                    observations.Add(new OrganizationObservation(publisher is null ? Evidence(organizationKey) :
                        Evidence(organizationKey) with { Capture = null, Locator = publisher.Locator }, organizationKey, organization,
                        "documented_organization", "unknown", null, [], publisher is null ? [] : ["siren:" + publisher.Siren]));
                var positionKey = organizationKey + ":position:" + DocumentExtraction.Digest(check.Title);
                if (observations.Any(o => o.Evidence.ExternalId == positionKey))
                    continue;
                observations.Add(new PositionObservation(Evidence(positionKey), personKey, organizationKey, check.Title,
                    "professional_affiliation", publisher is null ? "unknown" : "observed_current", SourcePublishedOn: document.PublishedOn));
            }
        }
        return observations;
    }
}
