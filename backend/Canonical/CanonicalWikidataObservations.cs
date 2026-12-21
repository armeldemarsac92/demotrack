using System.Globalization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class CanonicalWikidataObservations
{
    // Historical manifests used the local identifier of a biography.
    internal static OfficialNotice PrimaryNotice(WikidataSelection selection) => new(
        selection.NoticeSource ?? BiographyConnector.Source,
        selection.NoticePersonKey ?? $"biographies:person:{selection.BiographyId}",
        selection.BiographyUrl);

    public static ObservationSnapshot Build(WikidataSnapshot snapshot)
    {
        var source = snapshot.Document;
        var collectedAt = DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture);
        var scopeKey = $"{WikidataConnector.Source}:{snapshot.Qid}";
        var document = new ObservationDocument(source.Id, source.ExternalId, source.Producer, source.Title,
            source.Url, source.License, collectedAt, null, source.Sha256)
        { WithdrawalAliases = [snapshot.Qid, scopeKey, source.Sha256] };

        var observations = snapshot.Statements.Select(statement => new WikidataClaimObservation(
            new ObservationEvidence($"{WikidataConnector.Source}:{statement.Id}", $"{document.Url}#{statement.Id}",
                "assertion", DateOnly.FromDateTime(collectedAt.UtcDateTime), [], IsPublic: false,
                SourceRecordId: statement.Id, WithdrawalAliases: [snapshot.Qid, scopeKey]),
            snapshot.Qid, statement.Property, statement.ValueQid, statement.Rank, snapshot.BiographyId,
            snapshot.BiographyUrl, statement.StartsAt, statement.EndsAt, statement.Degrees, statement.References)).ToArray();
        return new ObservationSnapshot(WikidataConnector.Source, document, observations, Math.Max(1, observations.Length),
            0, new Dictionary<string, int>())
        { ReviewOnly = observations.Length == 0 };
    }
}
