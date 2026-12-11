using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal static partial class MobilityDocumentReading
{
    public static string ProposalScope(string requestKey, Guid attemptId) => $"{requestKey}:responses:{attemptId:N}";

    public static ObservationSnapshot? BuildProposal(MobilityDocumentReadingDocument document, string responseJson, Guid attemptId,
        string? requestJson = null)
    {
        var opinion = document.Opinion;
        if (opinion.Evidence.Document is not { } catalogue ||
            ReadCompletedResponse(responseJson) is not { Issue: ReadingIssue.Findings } reading)
            return null;

        const string source = HatvpMobilityOpinionObservations.Source;
        var requestKey = opinion.Evidence.ExternalId;
        var scope = ProposalScope(requestKey, attemptId);
        var legacyDocumentKey = $"{source}:{requestKey}";
        var documentKey = $"{source}:{scope}";
        string[] aliases = [opinion.ReferenceUrl, legacyDocumentKey, requestKey];
        ObservationWithdrawalKey[] withdrawalKeys =
        [
            ..aliases.Select(alias => new ObservationWithdrawalKey("document", alias)),
            new("observation", requestKey),
            new("observation", legacyDocumentKey + ":subject")
        ];

        // A position referring to an ambiguous, missing or differently typed key cannot be staged.
        var local = reading.Observations
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var transmittedExcerpts = ReadTransmittedExcerpts(requestJson);
        var observations = new List<Observation>();
        foreach (var item in local.Values)
        {
            var key = ObservationKey(item.Id);
            var evidence = new ObservationEvidence(key, CitationLocator(item.Citations, transmittedExcerpts), "assertion",
                opinion.OpinionOn, [], IsPublic: false, WithdrawalKeys: withdrawalKeys);
            switch (item)
            {
                case ReadingPerson person:
                    observations.Add(new PersonObservation(evidence, key, StoredText(person.GivenName), StoredText(person.FamilyName)));
                    break;
                case ReadingOrganization organization:
                    observations.Add(new OrganizationObservation(evidence, key, StoredText(organization.Name),
                        "documented_organization", "unknown", organization.OriginalType is { } originalType ? StoredText(originalType) : null,
                        [], []));
                    break;
                case ReadingPosition position when local.GetValueOrDefault(position.PersonRef) is ReadingPerson &&
                    (position.OrganizationRef is null || local.GetValueOrDefault(position.OrganizationRef) is ReadingOrganization):
                    var (kind, proposedLabel) = position.Classification is { } classification
                        ? (classification.Code, classification.Label)
                        : (position.PositionKind, position.ProposedPositionKind);
                    var typeLabel = kind is null ? proposedLabel : null;
                    if (string.IsNullOrWhiteSpace(kind) &&
                        (typeLabel is null || ObservationNames.Normalize(typeLabel).Length == 0))
                        break;

                    observations.Add(new PositionObservation(evidence, ObservationKey(position.PersonRef),
                        position.OrganizationRef is { } organizationRef ? ObservationKey(organizationRef) : null,
                        StoredText(position.Title), StoredText(kind ?? ""),
                        TemporalStatus(position), position.StartsOn?.Value, position.EndsOn?.Value,
                        Precision(position.StartsOn), Precision(position.EndsOn),
                        position.StartsOn is { } starts ? StoredText(starts.Raw) : null,
                        position.EndsOn is { } ends ? StoredText(ends.Raw) : null,
                        PositionTypeLabel: typeLabel is null ? null : StoredText(typeLabel)));
                    break;
            }
        }

        if (observations.Count == 0)
            return null;

        var version = FormattableString.Invariant($"{DocumentVersionPrefix}{opinion.OpinionOn:yyyy-MM-dd}");
        var pdf = new ObservationDocument(documentKey, version, catalogue.Producer,
            $"Avis de mobilité HATVP n° {opinion.Number}", opinion.ReferenceUrl, catalogue.License, document.CollectedAt,
            PublishedOn: null, document.Sha256);
        return new ObservationSnapshot(source, pdf, observations, reading.Observations.Length,
            reading.Observations.Length - observations.Count, new Dictionary<string, int>(),
            PublicationScope: scope, DocumentWithdrawalAliases: aliases);

        string ObservationKey(string id) => $"{documentKey}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))}";
    }

    private static string TemporalStatus(ReadingPosition position) => (position.State, position.ExercisePeriod) switch
    {
        (ReadingState.Planned, _) => "planned",
        (ReadingState.Exercised, ExercisePeriod.Ended) => "ended",
        (ReadingState.Exercised, ExercisePeriod.Current) => "observed_current",
        _ => "unknown"
    };

    private static string? Precision(ReadingDate? date) => date?.Precision?.ToString().ToLowerInvariant();

    // PostgreSQL text cannot hold NUL. The exact character remains in the archived JSON.
    private static string StoredText(string value) => value.Replace("\0", "\\u0000", StringComparison.Ordinal);

    private static string CitationLocator(ReadingCitation[] citations, ReadingExcerpt[] transmittedExcerpts) => citations.Length == 0
        ? "Aucune citation proposée"
        : string.Join("\n", citations.Select(citation =>
            LocateQuote(citation, transmittedExcerpts) is { } location
                ? FormattableString.Invariant($"Citation localisée, page {citation.Page}, octets UTF-8 [{location.Start}, {location.End}) — {StoredText(citation.Quote)}")
                : $"Citation proposée, page {citation.Page}" +
                    (citation.StartUtf8Offset is { } offset ? $", décalage UTF-8 proposé {offset}" : "") +
                    $" — {StoredText(citation.Quote)}"));

    private static (long Start, long End)? LocateQuote(ReadingCitation citation, ReadingExcerpt[] transmittedExcerpts)
    {
        if (citation.Quote.Length == 0)
            return null;

        long? start = null;
        foreach (var excerpt in transmittedExcerpts)
        {
            if (excerpt.Page != citation.Page)
                continue;

            var match = excerpt.Text.IndexOf(citation.Quote, StringComparison.Ordinal);
            if (match < 0)
                continue;
            if (start is not null || excerpt.Text.IndexOf(citation.Quote, match + 1, StringComparison.Ordinal) >= 0)
                return LocateQuoteAtProposedOffset(citation, transmittedExcerpts);

            start = (long)excerpt.StartUtf8Offset + Encoding.UTF8.GetByteCount(excerpt.Text.AsSpan(0, match));
        }

        return start is { } offset ? (offset, offset + Encoding.UTF8.GetByteCount(citation.Quote)) : null;
    }

    private static (long Start, long End)? LocateQuoteAtProposedOffset(ReadingCitation citation, ReadingExcerpt[] transmittedExcerpts)
    {
        if (citation.StartUtf8Offset is not { } offset)
            return null;

        var quote = Encoding.UTF8.GetBytes(citation.Quote);
        foreach (var excerpt in transmittedExcerpts)
        {
            if (excerpt.Page != citation.Page || offset < excerpt.StartUtf8Offset)
                continue;

            var relativeOffset = offset - excerpt.StartUtf8Offset;
            var text = Encoding.UTF8.GetBytes(excerpt.Text);
            if (relativeOffset < text.Length && text.AsSpan(relativeOffset).StartsWith(quote))
                return (offset, (long)offset + quote.Length);
        }

        return null;
    }

    private static ReadingExcerpt[] ReadTransmittedExcerpts(string? requestJson)
    {
        if (requestJson is null)
            return [];

        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var request = JsonDocument.Parse(requestJson, options);
            if (request.RootElement.ValueKind != JsonValueKind.Object ||
                !request.RootElement.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.String)
                return [];

            using var transmitted = JsonDocument.Parse(input.GetString()!, options);
            if (transmitted.RootElement.ValueKind != JsonValueKind.Object)
                return [];

            var hasPages = transmitted.RootElement.TryGetProperty("pages", out var pages);
            var hasExcerpts = transmitted.RootElement.TryGetProperty("excerpts", out var excerpts);
            if (hasPages == hasExcerpts)
                return [];

            if (hasPages)
            {
                var fullPages = pages.Deserialize<ReadingPage[]>(Wire);
                return fullPages is not null && fullPages.All(page => page is { Page: > 0 })
                    ? fullPages.Select(page => new ReadingExcerpt(page.Page, 0, page.Text)).ToArray()
                    : [];
            }

            var fragments = excerpts.Deserialize<ReadingExcerpt[]>(Wire);
            return fragments is not null && fragments.All(fragment => fragment is { Page: > 0, StartUtf8Offset: >= 0 })
                ? fragments : [];
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            // Legacy or unreadable request payloads still have their original proposed citations.
            return [];
        }
    }

    private static ReadingEnvelope? ReadCompletedResponse(string responseJson)
    {
        try
        {
            using var response = JsonDocument.Parse(responseJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = response.RootElement;
            if (!HasValue(root, "status", "completed") ||
                !root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
                return null;

            JsonElement text = default;
            foreach (var item in output.EnumerateArray())
            {
                if (!HasValue(item, "type", "message"))
                    continue;
                if (!HasValue(item, "role", "assistant") || !HasValue(item, "status", "completed") ||
                    !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                    return null;

                foreach (var part in content.EnumerateArray())
                {
                    if (text.ValueKind != JsonValueKind.Undefined || !HasValue(part, "type", "output_text") ||
                        !part.TryGetProperty("text", out text) || text.ValueKind != JsonValueKind.String)
                        return null;
                }
            }

            var reading = text.ValueKind == JsonValueKind.String
                ? JsonSerializer.Deserialize<ReadingEnvelope>(text.GetString()!, Wire)
                : null;
            return reading is not null &&
                reading.Observations.All(item => item is not null && item.Citations.All(citation => citation is not null))
                ? reading : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HasValue(JsonElement element, string property, string expected) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);
}
