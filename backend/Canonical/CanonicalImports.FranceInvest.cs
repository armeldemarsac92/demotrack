using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalImports
{
    private const int PublicationDateWindowDays = 31;
    private static readonly TimeZoneInfo StudyPublicationTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    internal static (DateOnly From, DateOnly Through)? ParsePublicationDateWindow(string selector)
    {
        var dates = selector.Split("..", 2);
        if (dates.Length != 2 ||
            !DateOnly.TryParseExact(dates[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
            !DateOnly.TryParseExact(dates[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var through) ||
            through.DayNumber - from.DayNumber is < 0 or >= PublicationDateWindowDays)
            return null;

        return (from, through);
    }

    private async Task<SnapshotResult> ImportFranceInvestStudiesAsync(string selector, CancellationToken token, CollectionLease? lease)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), StudyPublicationTimeZone).DateTime);
        var (from, through) = ParsePublicationDateWindow(selector) ?? (today.AddDays(-PublicationDateWindowDays + 1), today);
        if (through > today)
            throw new ArgumentOutOfRangeException(nameof(selector));

        var articles = await franceInvest.ReadCatalogueAsync(from, through, token);
        var summary = new SnapshotResult(null, 0, "no-result", 0);
        var accepted = false;
        var failed = false;
        foreach (var article in articles)
        {
            var studies = new List<FranceInvestStudy>();
            try
            {
                foreach (var pdf in article.PdfUrls.OrderBy(url => url.AbsoluteUri, StringComparer.Ordinal))
                    studies.Add(await franceInvest.ReadStudyAsync(article, pdf, token));
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is InvalidDataException or IOException or OperationCanceledException
                    or HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests })
            {
                failed = true;
                logger.LogWarning("Études France Invest pour {Article} non importées. {Reason}", article.ArticleUrl.AbsolutePath, error.Message);
                continue;
            }

            var result = await store.AcceptAsync(BuildStudySnapshot(article, studies), token, lease);
            logger.LogInformation("Études France Invest pour {Article} {Outcome}, révision {Revision}. {Count} observations.",
                article.ArticleUrl.AbsolutePath, result.Outcome, result.Revision, result.Observations);
            accepted |= result.Outcome == "accepted";
            if (result.BatchId is not null && result.Revision >= summary.Revision)
                summary = summary with { BatchId = result.BatchId, Revision = result.Revision };
            if (summary.Outcome != "unchanged")
                summary = summary with { Outcome = result.Outcome };
            summary = summary with { Observations = summary.Observations + result.Observations };
        }

        return failed ? summary with { Outcome = "partial" }
            : accepted ? summary with { Outcome = "accepted" } : summary;
    }

    private static ObservationSnapshot BuildStudySnapshot(FranceInvestCatalogueArticle entry, IReadOnlyList<FranceInvestStudy> studies)
    {
        var article = entry.ArticleUrl.AbsoluteUri;
        var scope = HashStudyValue(article);
        const string version = "rules:1";
        var metadata = HashStudyValue(JsonSerializer.Serialize(new { entry.PublishedOn, entry.Title }));
        var attachmentVersion = $"{version}:{metadata}";
        var documents = studies.Select(study => new ObservationDocument($"{scope}:{HashStudyValue(study.Document.Url)}",
            attachmentVersion, study.Document.Producer, study.Document.Title, study.Document.Url, study.Document.License,
            DateTimeOffset.Parse(study.Document.CollectedAt, CultureInfo.InvariantCulture), entry.PublishedOn, study.Document.Sha256))
            .ToArray();
        var fingerprint = HashStudyValue(JsonSerializer.Serialize(new
        {
            entry.PublishedOn, entry.Title, Attachments = documents.Select(item => new { item.Url, item.Sha256 })
        }));
        var document = new ObservationDocument(scope, version, FranceInvestStudiesConnector.Publisher, entry.Title, article,
            FranceInvestStudiesConnector.License, entry.CapturedAt, entry.PublishedOn, fingerprint);
        var observations = new List<Observation>();
        var positionCount = 0;
        foreach (var (study, attachment) in studies.Zip(documents))
            positionCount += AddStudyObservations(scope, article, attachment, study.Roles, entry.PublishedOn, observations);

        return new ObservationSnapshot(FranceInvestStudiesConnector.Source, document, observations, positionCount, 0,
            new Dictionary<string, int>(), PublicationScope: scope, DocumentWithdrawalAliases: [article],
            TrackDocumentCorrections: true);
    }

    private static int AddStudyObservations(string scope, string article, ObservationDocument attachment,
        IReadOnlyList<FranceInvestStudyRole> roles, DateOnly publicationDay, List<Observation> observations)
    {
        ObservationWithdrawalKey[] withdrawals = [new("document", article), new("document", attachment.Url)];
        var added = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var role in roles)
        {
            var organizationHash = HashStudyValue(ObservationNames.Normalize(role.Organization));
            var personHash = HashStudyValue(ObservationNames.Normalize($"{role.GivenName} {role.FamilyName}"));
            var normalizedTitle = ObservationNames.Normalize(role.Title);
            var organizationKey = $"{attachment.ExternalId}:organization:{organizationHash}";
            var personKey = $"{attachment.ExternalId}:person:{organizationHash}:{personHash}";
            var positionKey = $"{attachment.ExternalId}:position:{organizationHash}:{personHash}:{HashStudyValue(normalizedTitle)}";
            if (!added.Add(positionKey))
                continue;

            var evidence = new ObservationEvidence(positionKey, role.Locator, "declaration", publicationDay, [article],
                SourceRecordId: scope, WithdrawalKeys: withdrawals, Document: attachment);
            if (added.Add(personKey))
                observations.Add(new PersonObservation(evidence with { ExternalId = personKey }, personKey, role.GivenName, role.FamilyName));
            if (added.Add(organizationKey))
                observations.Add(new OrganizationObservation(evidence with { ExternalId = organizationKey }, organizationKey,
                    role.Organization, "documented_organization", "unknown", null, [], []));
            observations.Add(new PositionObservation(evidence, personKey, organizationKey, role.Title,
                ProfessionalAffiliation.PositionKind(normalizedTitle), "observed_current", SourcePublishedOn: publicationDay,
                AffiliationIdentityRole: AffiliationIdentityRole.Mention, AffiliationOrganizationLabel: role.Organization));
            count++;
        }

        return count;
    }

    private static string HashStudyValue(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
