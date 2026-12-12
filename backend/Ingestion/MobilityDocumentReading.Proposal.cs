using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Ingestion;

internal static partial class MobilityDocumentReading
{
    public static string ProposalScope(string requestKey, Guid attemptId) => $"{requestKey}:responses:{attemptId:N}";

    public static ObservationSnapshot? BuildProposal(MobilityDocumentReadingDocument document, string responseJson, Guid attemptId,
        string? requestJson = null) => BuildSnapshot(document, responseJson, attemptId, requestJson, approval: null);

    public static ObservationSnapshot? BuildPublication(MobilityDocumentReadingDocument document, string responseJson, Guid attemptId,
        string requestJson, MobilityTransferApproval approval) => BuildSnapshot(document, responseJson, attemptId, requestJson, approval);

    private static ObservationSnapshot? BuildSnapshot(MobilityDocumentReadingDocument document, string responseJson, Guid attemptId,
        string? requestJson, MobilityTransferApproval? approval)
    {
        var opinion = document.Opinion;
        if (opinion.Evidence.Document is not { } catalogue ||
            ReadCompletedResponse(responseJson) is not { Issue: ReadingIssue.Findings } reading)
            return null;

        const string source = HatvpMobilityOpinionObservations.Source;
        var requestKey = opinion.Evidence.ExternalId;
        var scope = approval is null ? ProposalScope(requestKey, attemptId) : requestKey;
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
        var transmitted = ReadTransmittedInput(requestJson);
        var publicIds = new HashSet<string>(StringComparer.Ordinal);
        string? holderId = null;
        if (approval is not null)
        {
            var holder = ObservationNames.Normalize(approval.HolderName);
            var holders = local.Values.OfType<ReadingPerson>()
                .Where(person => ObservationNames.Normalize($"{person.GivenName} {person.FamilyName}") == holder &&
                    CanPublish(person, transmitted, approval.PublicPassages))
                .Take(2).ToArray();
            if (holders.Length != 1)
                return null;

            holderId = holders[0].Id;
            foreach (var post in local.Values.OfType<ReadingPosition>())
            {
                if (post.State != ReadingState.Exercised || post.PersonRef != holderId ||
                    !CanPublish(post, transmitted, approval.PublicPassages))
                    continue;

                if (post.OrganizationRef is { } organizationRef)
                {
                    if (local.GetValueOrDefault(organizationRef) is not ReadingOrganization organization ||
                        !CanPublish(organization, transmitted, approval.PublicPassages))
                        continue;
                    publicIds.Add(organizationRef);
                }

                publicIds.Add(post.Id);
            }
            if (publicIds.Count == 0)
                return null;
            publicIds.Add(holderId);
        }

        var observations = new List<Observation>();
        foreach (var item in local.Values)
        {
            var key = ObservationKey(item.Id);
            var isPublic = publicIds.Contains(item.Id);
            var evidence = new ObservationEvidence(key, CitationLocator(item.Citations, transmitted),
                isPublic ? "official_record" : "assertion", opinion.OpinionOn,
                isPublic ? PublishedReferences(item, transmitted, opinion, approval!.HolderName) : [],
                IsPublic: isPublic, WithdrawalKeys: withdrawalKeys);
            switch (item)
            {
                case ReadingPerson person:
                    observations.Add(new PersonObservation(evidence, key, StoredText(person.GivenName), StoredText(person.FamilyName)));
                    break;
                case ReadingOrganization organization:
                    observations.Add(new OrganizationObservation(evidence with
                    {
                        WithdrawalKeys = approval is null ? withdrawalKeys : [..withdrawalKeys,
                            new("observation", $"{documentKey}:employment-organization:{NameHash(organization.Name)}"),
                            new("observation", $"{documentKey}:planned-organization:{NameHash(organization.Name)}")]
                    }, key, StoredText(organization.Name),
                        "documented_organization", "unknown", organization.OriginalType is { } originalType ? StoredText(originalType) : null,
                        [], []));
                    break;
                case ReadingPosition position when local.GetValueOrDefault(position.PersonRef) is ReadingPerson &&
                    (position.OrganizationRef is null || local.GetValueOrDefault(position.OrganizationRef) is ReadingOrganization):
                    var (kind, proposedLabel) = position.Classification is { } classification
                        ? (classification.Code, classification.Label)
                        : (position.PositionKind, position.ProposedPositionKind);
                    // A selected type may lose its last supporting observation during the call.
                    var typeLabel = kind is null
                        ? proposedLabel
                        : Array.Find(transmitted.PositionTypes, option => option.Code == kind)?.Label;
                    if (string.IsNullOrWhiteSpace(kind) &&
                        (typeLabel is null || ObservationNames.Normalize(typeLabel).Length == 0))
                        break;

                    if (approval is not null)
                        evidence = evidence with { WithdrawalKeys = [..withdrawalKeys, ..LegacyPositionKeys(position)] };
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

        if (approval is not null)
        {
            observations = observations.OrderByDescending(item => item.Evidence.IsPublic)
                .DistinctBy(item => item.Evidence.ExternalId).ToList();
            if (!observations.OfType<PositionObservation>().Any(item => item.Evidence.IsPublic))
                return null;
        }
        else if (observations.Count == 0)
            return null;

        var version = FormattableString.Invariant($"{DocumentVersionPrefix}{opinion.OpinionOn:yyyy-MM-dd}");
        var pdf = new ObservationDocument(documentKey, version, catalogue.Producer,
            $"Avis de mobilité HATVP n° {opinion.Number}", opinion.ReferenceUrl, catalogue.License, document.CollectedAt,
            PublishedOn: null, document.Sha256);
        return new ObservationSnapshot(source, pdf, observations, reading.Observations.Length,
            reading.Observations.Length - observations.Count, new Dictionary<string, int>(),
            PublicationScope: scope, DocumentWithdrawalAliases: aliases);

        string ObservationKey(string id)
        {
            if (approval is null)
                return $"{documentKey}:{Hash(id)}";
            return local.GetValueOrDefault(id) switch
            {
                ReadingOrganization organization => OrganizationKey(organization),
                ReadingPosition post => $"{documentKey}:position:{Hash(JsonSerializer.Serialize(new
                {
                    Title = ObservationNames.Normalize(post.Title), Person = PersonKey(post.PersonRef),
                    Organization = post.OrganizationRef is { } org && local.GetValueOrDefault(org) is ReadingOrganization unit
                        ? OrganizationKey(unit) : null,
                    post.State, post.ExercisePeriod, Start = DateKey(post.StartsOn), End = DateKey(post.EndsOn)
                }))}",
                _ => PersonKey(id)
            };
        }

        string PersonKey(string id) => id == holderId ? documentKey + ":subject" : $"{documentKey}:{Hash(id)}";
        string OrganizationKey(ReadingOrganization item) =>
            $"{documentKey}:organization:{NameHash(item.Name)}";

        IEnumerable<ObservationWithdrawalKey> LegacyPositionKeys(ReadingPosition post)
        {
            var title = ObservationNames.Normalize(post.Title);
            if (post.State == ReadingState.Exercised)
            {
                yield return new("observation", $"{documentKey}:office:{Hash($"{title}|{DateKey(post.StartsOn)}|{DateKey(post.EndsOn)}")}");
                var rawDates = $"{post.StartsOn?.Raw}|{post.EndsOn?.Raw}";
                yield return new("observation", $"{documentKey}:office:{Hash($"{post.Title}|{rawDates}")}");
                yield return new("observation", $"{documentKey}:office:{Hash($"{post.Title},|{rawDates}")}");
            }
            if (post.OrganizationRef is { } org && local.GetValueOrDefault(org) is ReadingOrganization unit)
            {
                var organization = NameHash(unit.Name);
                if (post.State == ReadingState.Planned)
                    yield return new("observation", $"{documentKey}:planned-position:{organization}:{NameHash(post.Title)}");
                else if (post.ExercisePeriod == ExercisePeriod.Current)
                    yield return new("observation", $"{documentKey}:employment:{organization}:{Hash($"{title}|{DateKey(post.StartsOn)}")}");
            }
        }

        static string? DateKey(ReadingDate? date) => date?.Value is { } value
            ? FormattableString.Invariant($"{value:yyyy-MM-dd}:{Precision(date)}") : date?.Raw;
        static string NameHash(string name) => Hash(ObservationNames.Normalize(name));
        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static string TemporalStatus(ReadingPosition position) => (position.State, position.ExercisePeriod) switch
    {
        (ReadingState.Planned, _) => "planned",
        (ReadingState.Exercised, ExercisePeriod.Ended) => "ended",
        (ReadingState.Exercised, ExercisePeriod.Current) => "observed_current",
        _ => "unknown"
    };

    private static string? Precision(ReadingDate? date) => date?.Precision?.ToString().ToLowerInvariant();

    private static string[] PublishedReferences(ReadingObservation observation, TransmittedInput transmitted,
        EthicsOpinionObservation opinion, string holder)
    {
        var source = string.Join(' ', observation.Citations.Select(citation => ResolveCitation(citation, transmitted)?.Text));
        if (observation is ReadingPosition)
            return JorfReference().Matches(source).Select(match => $"https://www.legifrance.gouv.fr/jorf/id/{match.Value}")
                .Distinct(StringComparer.Ordinal).ToArray();
        if (observation is not ReadingPerson)
            return [];

        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in PriorOpinionReference().Matches(source))
        {
            var name = ObservationNames.Normalize(match.Groups["holder"].Value);
            var rawDate = match.Groups["date"].Value.Replace("1er", "1", StringComparison.OrdinalIgnoreCase);
            var number = OpinionNumber(match.Groups["number"].Value);
            if (name == ObservationNames.Normalize(holder) && number != OpinionNumber(opinion.Number) &&
                DateOnly.TryParse(rawDate, CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.AllowWhiteSpaces, out var date) &&
                date < opinion.OpinionOn)
                references.Add(FormattableString.Invariant($"hatvp-mobility-opinion:{number}:{date:yyyy-MM-dd}"));
        }
        return references.Order(StringComparer.Ordinal).ToArray();

        static string OpinionNumber(string value) => value.ToUpperInvariant().Replace("-A-", "-", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\bJORF(?:ARTI|TEXT)[0-9]{12}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JorfReference();

    [GeneratedRegex(@"\bl['’]avis\s+n[°º]\s*(?<number>[0-9]{4}-(?:[A-Z0-9]+-)?[0-9]{1,6})\s+du\s+(?<date>[0-9]{1,2}(?:er)?\s+\p{L}+\s+[0-9]{4})\s+relatif\s+(?:à la|au projet de)\s+(?:mobilité|reconversion)\s+professionnelle\s+de\s+(?:Madame|Monsieur)\s+(?<holder>[^;]{1,120})\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PriorOpinionReference();

    // PostgreSQL text cannot hold NUL. The exact character remains in the archived JSON.
    private static string StoredText(string value) => value.Replace("\0", "\\u0000", StringComparison.Ordinal);

    private static string CitationLocator(ReadingCitation[] citations, TransmittedInput transmitted) => citations.Length == 0
        ? "Aucune citation proposée"
        : string.Join("\n", citations.Select(citation => ResolveCitation(citation, transmitted) is { } proof
            ? LocatedCitation(proof.Page, proof.Start, proof.End, proof.Text) : citation switch
        {
            ReadingLineCitation lines => FormattableString.Invariant(
                $"Citation non résolue, lignes proposées [{lines.FirstLineId}, {lines.LastLineId}]"),
            InvalidReadingLineCitation => "Citation non résolue, identifiants de ligne invalides",
            ReadingQuoteCitation quote => $"Citation proposée, page {quote.Page}" +
                (quote.StartUtf8Offset is { } offset ? $", décalage UTF-8 proposé {offset}" : "") + $" — {StoredText(quote.Quote)}",
            _ => throw new InvalidOperationException("Type de citation inconnu.")
        }));

    private static string LocatedCitation(int page, long start, long end, string quote) =>
        FormattableString.Invariant($"Citation localisée, page {page}, octets UTF-8 [{start}, {end}) — {StoredText(quote)}");

    private static bool CanPublish(ReadingObservation observation, TransmittedInput transmitted,
        IReadOnlyList<MobilityPublicPassage> passages) => observation.Citations.Length > 0 &&
        observation.Citations.All(citation => ResolveCitation(citation, transmitted) is { } proof &&
            proof.Start <= int.MaxValue && proof.End <= int.MaxValue &&
            Covers(passages, new MobilityPublicPassage(proof.Page, (int)proof.Start, (int)proof.End)));

    private sealed record CitedPassage(int Page, long Start, long End, string Text);

    private static CitedPassage? ResolveCitation(ReadingCitation citation, TransmittedInput transmitted) => citation switch
    {
        ReadingLineCitation lines => LocateLines(lines, transmitted.Numbered),
        ReadingQuoteCitation quote when LocateQuote(quote, transmitted.Legacy) is { } location =>
            new(quote.Page, location.Start, location.End, quote.Quote),
        _ => null
    };

    private static CitedPassage? LocateLines(ReadingLineCitation citation, ReadingExcerptLines[] fragments)
    {
        if (citation.LastLineId < citation.FirstLineId)
            return null;

        foreach (var fragment in fragments)
        {
            var firstIndex = (long)citation.FirstLineId - fragment.Lines[0].Id;
            var lastIndex = (long)citation.LastLineId - fragment.Lines[0].Id;
            if (firstIndex < 0 || lastIndex >= fragment.Lines.Length)
                continue;

            var lines = fragment.Lines[(int)firstIndex..((int)lastIndex + 1)];
            var last = lines[^1];
            var end = (long)last.StartUtf8Offset + StrictUtf8.GetByteCount(last.Text);
            return new(fragment.Page, lines[0].StartUtf8Offset, end,
                string.Concat(lines.Select(line => line.Text)));
        }

        return null;
    }

    private static (long Start, long End)? LocateQuote(ReadingQuoteCitation citation, ReadingExcerpt[] transmittedExcerpts)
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

    private static (long Start, long End)? LocateQuoteAtProposedOffset(ReadingQuoteCitation citation, ReadingExcerpt[] transmittedExcerpts)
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

    private sealed record TransmittedInput(ReadingExcerpt[] Legacy, ReadingExcerptLines[] Numbered,
        PositionTypeOption[] PositionTypes)
    {
        public static readonly TransmittedInput Empty = new([], [], []);
    }

    private static TransmittedInput ReadTransmittedInput(string? requestJson)
    {
        if (requestJson is null)
            return TransmittedInput.Empty;

        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var request = JsonDocument.Parse(requestJson, options);
            if (request.RootElement.ValueKind != JsonValueKind.Object ||
                !request.RootElement.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.String)
                return TransmittedInput.Empty;

            using var transmitted = JsonDocument.Parse(input.GetString()!, options);
            if (transmitted.RootElement.ValueKind != JsonValueKind.Object)
                return TransmittedInput.Empty;

            var hasPages = transmitted.RootElement.TryGetProperty("pages", out var pages);
            var hasExcerpts = transmitted.RootElement.TryGetProperty("excerpts", out var excerpts);
            if (hasPages == hasExcerpts)
                return TransmittedInput.Empty;

            var positionTypes = transmitted.RootElement.TryGetProperty("position_types", out var types)
                ? types.Deserialize<PositionTypeOption[]>(Wire) ?? []
                : [];

            if (hasPages)
            {
                var fullPages = pages.Deserialize<ReadingPage[]>(Wire);
                return fullPages is not null && fullPages.All(page => page is { Page: > 0 })
                    ? new(fullPages.Select(page => new ReadingExcerpt(page.Page, 0, page.Text)).ToArray(), [], positionTypes)
                    : TransmittedInput.Empty;
            }

            if (excerpts.ValueKind == JsonValueKind.Array && excerpts.GetArrayLength() > 0 &&
                excerpts[0].ValueKind == JsonValueKind.Object && excerpts[0].TryGetProperty("lines", out _))
            {
                var numbered = excerpts.Deserialize<ReadingExcerptLines[]>(Wire);
                return numbered is not null && AreContiguousLines(numbered)
                    ? new([], numbered, positionTypes) : TransmittedInput.Empty;
            }

            var fragments = excerpts.Deserialize<ReadingExcerpt[]>(Wire);
            return fragments is not null && fragments.All(fragment => fragment is { Page: > 0, StartUtf8Offset: >= 0 })
                ? new(fragments, [], positionTypes) : TransmittedInput.Empty;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException or EncoderFallbackException)
        {
            // Unreadable request payloads still leave the original proposed citations visible.
            return TransmittedInput.Empty;
        }
    }

    private static bool AreContiguousLines(ReadingExcerptLines[] excerpts)
    {
        var nextId = 1;
        foreach (var fragment in excerpts)
        {
            if (fragment is not { Page: > 0, Lines.Length: > 0 } ||
                fragment.Lines[0] is not { StartUtf8Offset: >= 0 } first)
                return false;

            long nextOffset = first.StartUtf8Offset;
            foreach (var line in fragment.Lines)
            {
                if (line is not { Text.Length: > 0 } || line.Id != nextId || line.StartUtf8Offset != nextOffset)
                    return false;
                nextId++;
                nextOffset += StrictUtf8.GetByteCount(line.Text);
            }
        }
        return true;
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
                ? JsonSerializer.Deserialize<ReadingEnvelope>(text.GetString()!, ArchivedResponseWire)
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

    private sealed record InvalidReadingLineCitation : ReadingCitation;

    private sealed class ArchivedCitationConverter : JsonConverter<ReadingCitation>
    {
        public override ReadingCitation? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var citation = document.RootElement;
            if (citation.ValueKind == JsonValueKind.Object && citation.TryGetProperty("line_id", out var line))
                return line.ValueKind == JsonValueKind.Number && line.TryGetInt32(out var id)
                    ? new ReadingLineCitation(id, id) : new InvalidReadingLineCitation();
            if (citation.ValueKind != JsonValueKind.Object ||
                (!citation.TryGetProperty("first_line_id", out _) && !citation.TryGetProperty("last_line_id", out _)))
                return citation.Deserialize<ReadingQuoteCitation>(Wire);

            try
            {
                return citation.Deserialize<ReadingLineCitation>(Wire);
            }
            catch (JsonException)
            {
                return new InvalidReadingLineCitation();
            }
        }

        public override void Write(Utf8JsonWriter writer, ReadingCitation value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
