using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal static partial class MobilityDocumentReading
{
    private const string Incomplete = "incomplete";
    private const string ModelError = "model_error";
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public static MobilityDocumentReadingResult ReadPersisted(MobilityDocumentReadingDocument document, string responsesJson,
        IReadOnlyList<MobilityPublicPassage> publicPassages)
    {
        try
        {
            using var response = JsonDocument.Parse(responsesJson);
            var root = response.RootElement;
            var status = root.GetProperty("status").GetString();
            if (status == "incomplete")
                return new(Incomplete, "provider_incomplete");
            if (status != "completed")
                return new(ModelError, "provider_not_completed");

            var text = new List<string>();
            foreach (var item in root.GetProperty("output").EnumerateArray())
            {
                var type = item.GetProperty("type").GetString();
                if (type == "reasoning")
                    continue;

                Require(type == "message" && item.GetProperty("role").GetString() == "assistant"
                    && item.GetProperty("status").GetString() == "completed", "unexpected_response_output");

                foreach (var content in item.GetProperty("content").EnumerateArray())
                {
                    switch (content.GetProperty("type").GetString())
                    {
                        case "refusal":
                            return new("provider_refusal", "provider_refusal");
                        case "output_text":
                            text.Add(content.GetProperty("text").GetString()!);
                            break;
                        default:
                            return new(ModelError, "unexpected_response_output");
                    }
                }
            }

            if (text.Count != 1 || string.IsNullOrWhiteSpace(text[0]))
                return new(ModelError, "missing_structured_output");

            using var output = JsonDocument.Parse(text[0]);
            var reading = output.RootElement.Deserialize<ReadingEnvelope>(Wire);
            if (reading is null || !JsonElement.DeepEquals(output.RootElement, JsonSerializer.SerializeToElement(reading, Wire)))
                return new(ModelError, "invalid_structured_output");

            return ValidateAndMap(document, reading, publicPassages);
        }
        catch (ReadingValidationException error)
        {
            return new(error.Outcome, error.Message);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return new(ModelError, "invalid_structured_output");
        }
    }

    private static MobilityDocumentReadingResult ValidateAndMap(MobilityDocumentReadingDocument document,
        ReadingEnvelope reading, IReadOnlyList<MobilityPublicPassage> publicPassages)
    {
        Require(HatvpMobilityOpinionObservations.IsCandidate(document.Opinion) &&
            document.Sha256.Length == 64 && document.Sha256.All(char.IsAsciiHexDigit), "invalid_document_binding");
        Require(document.Pages.Count is > 0 and <= 32 && document.Pages.All(page => page is not null), "invalid_document_pages");
        Require(reading.Coverage.Pages.All(page => page > 0 && page <= document.Pages.Count) &&
            reading.Coverage.Pages.Distinct().Count() == reading.Coverage.Pages.Length, "invalid_coverage");
        Require(reading.Observations.Length <= 80 && reading.Observations.All(item => item is not null), "invalid_observation_count");

        if (reading.Issue == ReadingIssue.Unreadable)
            return new("unreadable", "reported_unreadable_pages");
        if (reading.Issue == ReadingIssue.Incomplete)
            return new(Incomplete, "reported_incomplete_reading");
        if (reading.Observations.Length == 0 &&
            (reading.Issue != ReadingIssue.NoFindings || string.IsNullOrWhiteSpace(reading.Coverage.Reason)))
            return new("indeterminate_empty", "missing_supported_conclusion");

        Require(reading.Issue is ReadingIssue.Findings or ReadingIssue.NoFindings &&
            (reading.Issue == ReadingIssue.Findings) == (reading.Observations.Length > 0), "incoherent_reading_issue");
        if (reading.Coverage.Pages.Length != document.Pages.Count)
            return new(Incomplete, "missing_page_coverage");
        if (document.Pages.Any(string.IsNullOrWhiteSpace))
            return new("unreadable", "page_without_text");
        if (reading.Issue == ReadingIssue.NoFindings)
            return new("valid_negative", "no_supported_fact_in_document");

        var persons = reading.Observations.OfType<ReadingPerson>().ToArray();
        var organizations = reading.Observations.OfType<ReadingOrganization>().ToArray();
        var positions = reading.Observations.OfType<ReadingPosition>().ToArray();
        Require(persons.Length == 1 && positions.Length > 0, "missing_opinion_holder_or_position", Incomplete);
        var person = persons[0];
        Require(reading.Observations.All(item => IsLocalId(item.Id)) &&
            reading.Observations.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() == reading.Observations.Length,
            "invalid_local_identifiers");
        Require(reading.Observations.All(item => item.Uncertainty is null), "uncertain_assertion", Incomplete);

        var pages = document.Pages.Select(page => NormalizeWhitespace(page)).ToArray();
        var citations = reading.Observations.ToDictionary(item => item.Id,
            item => BindCitations(item.Citations, document.Pages, pages), StringComparer.Ordinal);
        Require(ValidLabel(person.GivenName, 100) && ValidLabel(person.FamilyName, 120) &&
            citations[person.Id].Any(citation => ContainsHolder(citation.Text, person)), "holder_name_not_cited");

        if (document.Opinion.NormalizedSubjectName is { } catalogueName)
            Require(ObservationNames.Normalize($"{person.GivenName} {person.FamilyName}") ==
                ObservationNames.Normalize(catalogueName), "holder_mismatch_with_catalogue");

        var organizationsById = organizations.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var position in positions)
        {
            Require(position.PersonRef == person.Id, "unresolved_holder", Incomplete);
            var organization = position.OrganizationRef is { } reference
                ? organizationsById.GetValueOrDefault(reference)
                : null;
            Require(position.OrganizationRef is null || organization is not null, "unresolved_organization", Incomplete);
            ValidatePosition(position, person, organization, citations[position.Id], document.Opinion.OpinionOn);
        }

        var exercisedOrganizations = positions.Where(position => position.State == ReadingState.Exercised)
            .Select(position => position.OrganizationRef).ToHashSet(StringComparer.Ordinal);
        var allReferencedOrganizations = positions.Select(position => position.OrganizationRef).ToHashSet(StringComparer.Ordinal);
        Require(organizations.All(item => allReferencedOrganizations.Contains(item.Id)), "unreferenced_organization");
        foreach (var organization in organizations)
        {
            var evidence = citations[organization.Id];
            Require(ValidLabel(organization.Name, 240) && evidence.Any(citation => ContainsLabel(citation.Text, organization.Name)),
                "organization_name_not_cited");
            Require(organization.OriginalType is null || ValidLabel(organization.OriginalType, 120) &&
                evidence.Any(citation => ContainsLabel(citation.Text, organization.OriginalType)), "organization_type_not_cited");
        }

        var planned = positions.Where(position => position.State == ReadingState.Planned)
            .SelectMany(position => citations[position.Id]).ToArray();
        var publicEvidence = citations[person.Id].Concat(positions.Where(position => position.State == ReadingState.Exercised)
            .SelectMany(position => citations[position.Id])).Concat(organizations.Where(item => exercisedOrganizations.Contains(item.Id))
            .SelectMany(item => citations[item.Id]));
        Require(!publicEvidence.Any(publicCitation => planned.Any(publicCitation.Overlaps)),
            "public_citation_overlaps_planned_project", Incomplete);
        ValidatePublicPassages(publicPassages, document.Pages);
        Require(publicEvidence.All(citation => publicPassages.Any(citation.IsWithin)),
            "public_citation_outside_approved_passage", Incomplete);

        return new("observations", Snapshot: BuildSnapshot(document, person, organizations, positions, citations,
            exercisedOrganizations));
    }

    private static void ValidatePosition(ReadingPosition position, ReadingPerson person, ReadingOrganization? organization,
        AnchoredCitation[] evidence, DateOnly opinionOn)
    {
        Require(ValidLabel(position.Title, 240) && ValidLabel(position.HolderMention, 160) &&
            (position.NormalizedTitle is null || ValidLabel(position.NormalizedTitle, 240)), "invalid_position_labels");
        Require(JoinedPassages(evidence).Any(passage => ContainsLabel(passage, position.HolderMention) &&
            ContainsLabel(passage, position.Title)),
            "holder_and_title_not_in_same_passage");
        Require(position.Attribution != HolderAttribution.Named || ContainsHolder(position.HolderMention, person),
            "named_attribution_mismatch");
        Require(organization is null || JoinedPassages(evidence).Any(passage => ContainsLabel(passage, organization.Name)),
            "position_organization_not_cited");

        ValidateDate(position.StartsOn, evidence);
        ValidateDate(position.EndsOn, evidence);
        Require(position.StartsOn?.Value is not { } start || position.EndsOn?.Value is not { } end ||
            start <= LatestDate(end, position.EndsOn.Precision!.Value), "inverted_position_dates");

        if (position.State == ReadingState.Planned)
        {
            Require(position.ExercisePeriod is null && position.PositionKind == ReadingPositionKind.ProfessionalAffiliation,
                "project_claims_exercise");
        }
        else
        {
            Require(position.ExercisePeriod is not null &&
                (position.ExercisePeriod != ExercisePeriod.Current || position.EndsOn is null) &&
                !(position.StartsOn?.Value > opinionOn || position.EndsOn?.Value > opinionOn), "invalid_exercise_period");
        }
    }

    private static void ValidateDate(ReadingDate? date, AnchoredCitation[] evidence)
    {
        if (date is null)
            return;
        Require(ValidLabel(date.Raw, 120) && evidence.Any(citation => ContainsLabel(citation.Text, date.Raw)), "date_not_cited");
        Require((date.Value is null) == (date.Precision is null), "inconsistent_date_precision");
        Require(date.Value is not { } value || date.Precision switch
        {
            ReadingDatePrecision.Day => true,
            ReadingDatePrecision.Month => value.Day == 1,
            ReadingDatePrecision.Year => value is { Month: 1, Day: 1 },
            _ => false
        }, "inconsistent_date_precision");
    }

    private static DateOnly LatestDate(DateOnly date, ReadingDatePrecision precision) => precision switch
    {
        ReadingDatePrecision.Year => new(date.Year, 12, 31),
        ReadingDatePrecision.Month => new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month)),
        _ => date
    };

    private static ObservationSnapshot BuildSnapshot(MobilityDocumentReadingDocument input, ReadingPerson person,
        ReadingOrganization[] organizations, ReadingPosition[] positions,
        Dictionary<string, AnchoredCitation[]> citations, HashSet<string?> exercisedOrganizations)
    {
        var opinion = input.Opinion;
        var catalogue = opinion.Evidence.Document!;
        var source = HatvpMobilityOpinionConnector.Source;
        var scope = opinion.Evidence.ExternalId;
        var documentKey = $"{source}:{scope}";
        var version = DocumentVersionPrefix + opinion.OpinionOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var document = new ObservationDocument(documentKey, version, catalogue.Producer,
            $"Avis de mobilité HATVP n° {opinion.Number}", opinion.ReferenceUrl, catalogue.License, input.CollectedAt,
            PublishedOn: null, input.Sha256);
        var personKey = documentKey + ":subject";
        ObservationWithdrawalKey[] documentKeys =
        [
            new("document", opinion.ReferenceUrl), new("document", documentKey), new("document", scope),
            new("observation", scope)
        ];
        ObservationWithdrawalKey[] positionKeys = [.. documentKeys, new("observation", personKey)];
        ObservationEvidence Evidence(ReadingObservation item, string key, bool isPublic, ObservationWithdrawalKey[] keys) =>
            new(key, string.Join(" | ", citations[item.Id].Select(citation => citation.Locator)),
                isPublic ? "official_record" : "assertion", opinion.OpinionOn, [], isPublic, scope, keys);

        var observations = new List<Observation>
        {
            new PersonObservation(Evidence(person, personKey, true, documentKeys), personKey, person.GivenName, person.FamilyName)
        };
        var organizationKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var organization in organizations)
        {
            var nameHash = Hash(ObservationNames.Normalize(organization.Name));
            var publicRoles = positions.Where(position => position.OrganizationRef == organization.Id &&
                position.State == ReadingState.Exercised).ToArray();
            var isPublic = exercisedOrganizations.Contains(organization.Id);
            var isPublicInstitution = publicRoles.Any(position => position.PositionKind != ReadingPositionKind.ProfessionalAffiliation);
            var keyKind = isPublicInstitution ? "organization" : isPublic ? "employment-organization" : "planned-organization";
            var organizationKey = $"{documentKey}:{keyKind}:{nameHash}";
            organizationKeys.Add(organization.Id, organizationKey);
            observations.Add(new OrganizationObservation(Evidence(organization, organizationKey, isPublic, positionKeys),
                organizationKey, organization.Name, "documented_organization",
                isPublicInstitution ? "public" : isPublic ? "unknown" : "private", organization.OriginalType, [], []));
        }

        foreach (var position in positions)
        {
            var organizationKey = position.OrganizationRef is { } reference ? organizationKeys[reference] : null;
            var organization = organizations.FirstOrDefault(item => item.Id == position.OrganizationRef);
            var title = ObservationNames.Normalize(position.Title);
            var from = DateKey(position.StartsOn);
            var to = DateKey(position.EndsOn);
            var titleHash = Hash(title);
            var organizationHash = Hash(ObservationNames.Normalize(organization?.Name ?? ""));
            var isPublic = position.State == ReadingState.Exercised;
            var status = isPublic ? position.ExercisePeriod == ExercisePeriod.Ended ? "ended" : "observed_current" : "planned";
            var positionKey = status switch
            {
                "planned" => $"{documentKey}:planned-position:{organizationHash}:{titleHash}",
                "observed_current" when position.PositionKind == ReadingPositionKind.ProfessionalAffiliation =>
                    $"{documentKey}:employment:{organizationHash}:{Hash($"{title}|{from}")}",
                _ => $"{documentKey}:office:{Hash($"{title}|{from}|{to}")}"
            };
            ObservationWithdrawalKey[] keys = status == "ended"
                ? [.. positionKeys, new("observation", $"{documentKey}:office:{Hash($"{position.Title}|{position.StartsOn?.Raw}|{position.EndsOn?.Raw}")}")]
                : positionKeys;
            var evidence = Evidence(position, positionKey, isPublic, keys);
            observations.Add(new PositionObservation(evidence, personKey, organizationKey, position.Title,
                JsonNamingPolicy.SnakeCaseLower.ConvertName(position.PositionKind.ToString()), status, position.StartsOn?.Value,
                position.EndsOn?.Value, Precision(position.StartsOn), Precision(position.EndsOn), position.StartsOn?.Raw,
                position.EndsOn?.Raw));
        }

        Require(observations.Select(observation => observation.Evidence.ExternalId).Distinct(StringComparer.Ordinal)
            .Count() == observations.Count, "duplicate_observation_key");
        return new ObservationSnapshot(source, document, observations, observations.Count, 0, NoMinimumCoverage,
            PublicationScope: scope);
    }

    private static string? Precision(ReadingDate? date) => date?.Precision?.ToString().ToLowerInvariant();

    private static string? DateKey(ReadingDate? date) => date?.Value is not { } value ? null :
        FormattableString.Invariant($"{value:yyyy-MM-dd}:{Precision(date)}");

    private static bool IsLocalId(string value) =>
        value.Length is > 0 and <= 40 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool ValidLabel(string text, int limit) =>
        text.Length <= limit && text.Any(char.IsLetterOrDigit) && text == text.Trim() &&
        text.All(character => !char.IsControl(character) || char.IsWhiteSpace(character));

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void Require(bool condition, string reason, string outcome = ModelError)
    {
        if (!condition)
            throw new ReadingValidationException(reason, outcome);
    }

    private sealed class ReadingValidationException(string reason, string outcome) : Exception(reason)
    {
        public string Outcome { get; } = outcome;
    }
}
