using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static partial class CanonicalCadaObservations
{
    public static string StableAssertionKey(string key)
    {
        var former = VersionedAssertionKey().Match(key);
        return former.Success ? AssertionKey(former.Groups[1].Value, former.Groups[2].Value) : key;
    }

    public static async Task<ObservationSnapshot> ReadAsync(string manifestPath, string documentPath, CancellationToken token)
    {
        var connector = new CadaConnector(TimeProvider.System);
        var submission = await connector.ReadAsync(manifestPath, documentPath, token);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        activity?.SetTag("source", CadaConnector.Source);

        var source = submission.Document;
        var assertions = submission.Assertions.OrderBy(assertion => assertion.Reference, StringComparer.Ordinal).ToArray();
        // A corrected transcription is a new revision of the same piece, independently of collection time.
        var transcription = submission with { Document = source with { CollectedAt = "" }, Assertions = assertions };
        var version = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(transcription)));
        var publishedOn = DateOnly.TryParseExact(source.PublishedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var publishedDate) ? publishedDate : (DateOnly?)null;
        var document = new ObservationDocument(source.Id, version, source.Producer, source.Title, source.Url,
            source.License, DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture), publishedOn, source.Sha256);

        ObservationWithdrawalKey[] documentKeys = [new("document", source.Id), new("document", submission.CollectionId)];
        var observations = new List<Observation>(assertions.Length + 1)
        {
            new AdministrativeDocumentObservation(
                new ObservationEvidence(source.Id, submission.Locator, "official_record", ObservedOn: null,
                    [source.ExternalId], IsPublic: false, WithdrawalKeys: documentKeys),
                submission.Origin, submission.Kind, submission.CommunicatedAt, submission.UpdatedAt, source.PublishedAt)
        };

        foreach (var assertion in assertions)
        {
            // Keep the content-scoped legacy key and a separate key for a withdrawal across versions.
            var evidence = new ObservationEvidence(assertion.Id, assertion.Locator, "assertion", ObservedOn: null,
                [source.ExternalId], IsPublic: false, SourceRecordId: AssertionKey(submission.CollectionId, assertion.Reference),
                WithdrawalKeys: documentKeys);
            observations.Add(new AdministrativeAssertionObservation(evidence, assertion.Role, assertion.Organization,
                assertion.GivenName, assertion.FamilyName, assertion.SourcePersonReference, assertion.Scope,
                assertion.StartsAt, assertion.EndsAt));
        }

        return new ObservationSnapshot(CadaConnector.Source, document, observations, observations.Count, 0,
            new Dictionary<string, int> { ["administrative_document"] = 1 }, PublicationScope: submission.CollectionId);
    }

    private static string AssertionKey(string collection, string reference) => $"{collection}:assertion:{reference}";

    [GeneratedRegex(@"\A(cada:[a-f0-9]{64}):[a-f0-9]{64}:(.{1,120})\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionedAssertionKey();
}
