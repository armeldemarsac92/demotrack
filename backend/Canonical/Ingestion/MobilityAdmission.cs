using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

// Public lines grant disclosure only. An exercise needs independent evidence on the same numbered input.
internal sealed record MobilityApproval(string DocumentSha256, string InputSha256, string HolderName, int[] PublicLines,
    MobilityExercise[] Exercises)
{
    public override string ToString() => nameof(MobilityApproval);
}

internal sealed record MobilityExercise(string Title, string HolderMention, string Organization, string? Period,
    int[] RoleLines, int[] OrganizationLines, int[] ModalityLines, string? Replaces = null, string? AppointmentId = null)
{
    public override string ToString() => nameof(MobilityExercise);
}

internal static partial class MobilityAdmission
{
    internal static bool MatchesInput(JsonElement input, string producer, string number, DateOnly day, string category)
    {
        try
        {
            return input.Deserialize<Input>(Wire) is { } source &&
                (source.Producer, source.OpinionNumber, source.OpinionOn, source.Category) == (producer, number, day, category) &&
                source.Excerpts.Length > 0 && source.Excerpts.All(excerpt => excerpt is { Page: > 0, Lines.Length: > 0 }) &&
                ReadLines(source.Excerpts) is not null &&
                source.PositionTypes.All(type => type is not null && !string.IsNullOrWhiteSpace(type.Code) &&
                    !string.IsNullOrWhiteSpace(type.Label));
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool MatchesHeader(ArchivedDocumentAnalysis analysis)
    {
        try
        {
            var input = analysis.Input.Deserialize<Input>(Wire);
            var result = analysis.Result.Deserialize<Result>(Wire);
            if (input is null || result?.Header is not { } header || !result.Coverage.Pages.Contains(1) ||
                header.Number != input.OpinionNumber || string.IsNullOrWhiteSpace(header.On) ||
                !DateOnly.TryParseExact(Spaces(header.On).Replace("1er ", "1 ", StringComparison.Ordinal),
                    ["d MMMM yyyy", "dd/MM/yyyy", "yyyy-MM-dd"], CultureInfo.GetCultureInfo("fr-FR"),
                    DateTimeStyles.None, out var day) || day != input.OpinionOn)
                return false;

            var lines = ReadLines(input.Excerpts);
            return lines is not null && lines.TryGetValue(header.LineId, out var line) && line.Page == 1 &&
                ContainsLiteral(line.Text, header.Quote) && ContainsLiteral(header.Quote, header.Number) &&
                ContainsLiteral(header.Quote, header.On);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<Observation>? Read(ArchivedDocumentAnalysis analysis, string documentKey,
        MobilityApproval approval, ISet<string>? replacements = null)
    {
        if (Hash(analysis.Input.GetRawText()) != approval.InputSha256)
            return null;

        try
        {
            var input = analysis.Input.Deserialize<Input>(Wire);
            var result = analysis.Result.Deserialize<Result>(Wire);
            if (input is null || result is not { Issue: "findings" or "incomplete" } ||
                input.Excerpts.Any(part => part is not { Page: > 0, Lines.Length: > 0 }))
                return null;
            var lines = ReadLines(input.Excerpts);
            if (lines is null)
                return null;

            var items = ReadItems(result.Observations, lines, result.Coverage.Pages.ToHashSet());
            return Build(input, documentKey, approval, lines, items, replacements);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static Dictionary<string, Item> ReadItems(JsonElement[] entries, Dictionary<int, Line> lines,
        HashSet<int> coveredPages)
    {
        var items = new Dictionary<string, Item>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var identifier) ||
                identifier.ValueKind != JsonValueKind.String)
                continue;

            try
            {
                var id = identifier.GetString();
                if (string.IsNullOrWhiteSpace(id) || id.Contains('\0'))
                    continue;
                // Reserve the identifier even when the observation cannot be decoded.
                if (!seen.Add(id))
                {
                    items.Remove(id);
                    continue;
                }

                if (entry.Deserialize<Item>(Wire) is { Uncertainty: null, Citations.Length: > 0 } item &&
                    item.Citations.All(c => c is not null && lines.TryGetValue(c.LineId, out var line) &&
                        coveredPages.Contains(line.Page) && (item is Post
                            ? c.Supports is { Length: > 0 } && c.Supports.All(field => field is
                                "holder" or "role" or "organization" or "modality" or "start" or "end" or "classification")
                            : c.Supports is null)) &&
                    item.Citations.DistinctBy(c => c.LineId).Count() == item.Citations.Length)
                    items.Add(id, item);
            }
            catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
            {
                // A malformed observation provides no support for a fact.
            }
        }
        return items;
    }

    private static Dictionary<int, Line>? ReadLines(Excerpt[] excerpts)
    {
        var lines = new Dictionary<int, Line>();
        foreach (var excerpt in excerpts)
        {
            long offset = excerpt.Lines[0]?.StartUtf8Offset ?? -1;
            foreach (var line in excerpt.Lines)
            {
                if (line is not { StartUtf8Offset: >= 0, Text.Length: > 0 } || line.Id != lines.Count + 1 ||
                    line.StartUtf8Offset != offset || line.Text.Contains('\0'))
                    return null;
                offset += Encoding.UTF8.GetByteCount(line.Text);
                lines.Add(line.Id, new(excerpt.Page, line.StartUtf8Offset, offset, line.Text));
            }
        }
        return lines;
    }

    private static IReadOnlyList<Observation>? Build(Input input, string documentKey, MobilityApproval approval,
        Dictionary<int, Line> lines, Dictionary<string, Item> items, ISet<string>? replacements)
    {
        var people = items.Values.OfType<Person>()
            .Where(p => Same($"{p.GivenName} {p.FamilyName}", approval.HolderName)).ToArray();
        if (people is not [var person] || string.IsNullOrWhiteSpace(person.GivenName) ||
            string.IsNullOrWhiteSpace(person.FamilyName))
            return null;
        var name = $"{person.GivenName} {person.FamilyName}";
        if (!Public(person) || !Cites(lines, person, name))
            return null;

        var personKey = documentKey + ":subject";
        var positions = new List<(PositionObservation Position, Organization Organization, MobilityExercise? Exercise)>();
        foreach (var post in items.Values.OfType<Post>())
        {
            if (post.PersonRef != person.Id || post.OrganizationRef is null ||
                items.GetValueOrDefault(post.OrganizationRef) is not Organization org ||
                !Cites(lines, org, org.Name) || !Cites(lines, post, org.Name, "organization") ||
                !Cites(lines, post, name, "holder") || !Cites(lines, post, post.HolderMention, "holder") ||
                post.Attribution is not ("named" or "anaphoric") ||
                post.Attribution == "named" && !ContainsLiteral(post.HolderMention, person.FamilyName) ||
                !Cites(lines, post, post.Title, "role") || post.NormalizedTitle is not null ||
                !Supports(post, "classification").Intersect(Supports(post, "role")).Any() ||
                !Supports(post, "modality").Any() ||
                !ValidDate(lines, post, post.StartsOn, "start") || !ValidDate(lines, post, post.EndsOn, "end") ||
                post.StartsOn?.Value > post.EndsOn?.Value ||
                post.ExercisePeriod == "ended" && post.EndsOn?.Value > input.OpinionOn ||
                post.ExercisePeriod == "current" && post.EndsOn?.Value <= input.OpinionOn)
                continue;

            var status = (post.State, post.ExercisePeriod) switch
            {
                ("exercised", "ended") => "ended",
                ("exercised", "current") => "observed_current",
                ("exercised", null) => "unknown",
                ("planned", null) => "planned",
                _ => null
            };
            var kind = post.Classification switch
            {
                { Code: { } code, Label: null } when input.PositionTypes.Any(t => t?.Code == code) => code,
                { Code: null, Label: { } label } when !string.IsNullOrWhiteSpace(label) => "documented_position",
                _ => null
            };
            if (status is null || string.IsNullOrWhiteSpace(kind) || kind.Contains('\0'))
                continue;

            var publish = status != "planned";
            MobilityExercise? exercise = null;
            if (publish)
            {
                if (!Public(post) || !Public(org) || post.StartsOn?.Value > input.OpinionOn)
                    continue;
                var proofs = approval.Exercises.Where(proof => Same(proof.Title, post.Title) &&
                    Same(proof.HolderMention, post.HolderMention) &&
                    Same(proof.Organization, org.Name) && proof.Period == post.ExercisePeriod &&
                    Supports(post, "role").SequenceEqual(proof.RoleLines.Order()) &&
                    Supports(post, "organization").SequenceEqual(proof.OrganizationLines.Order()) &&
                    Supports(post, "modality").SequenceEqual(proof.ModalityLines.Order())).ToArray();
                if (proofs is not [var matched])
                    continue;
                exercise = matched;
            }

            var orgKey = documentKey + ":organization:" + Hash(ObservationNames.Normalize(org.Name));
            var anchor = documentKey + ":exercise:" + Hash(JsonSerializer.Serialize(new
            {
                orgKey,
                Title = ObservationNames.Normalize(post.Title),
                status,
                Role = Supports(post, "role").Select(id => lines[id]),
                Modality = Supports(post, "modality").Select(id => lines[id])
            }));
            var key = documentKey + ":position:" + Hash(JsonSerializer.Serialize(new
            {
                personKey,
                orgKey,
                Title = ObservationNames.Normalize(post.Title),
                status,
                Start = post.StartsOn?.Value,
                StartPrecision = post.StartsOn?.Precision,
                End = post.EndsOn?.Value,
                EndPrecision = post.EndsOn?.Precision
            }));
            var mandate = publish && kind == "ministerial_cabinet" && status == "ended" &&
                post.StartsOn?.Precision == "day" && post.EndsOn?.Precision == "day" &&
                post.StartsOn.Value < post.EndsOn.Value
                ? CabinetMandates.Exercise(post.Title, org.Name) : null;
            positions.Add((new PositionObservation(Evidence(post, key, publish, exercise) with { SourceRecordId = anchor },
                personKey, orgKey, post.Title, kind,
                status, post.StartsOn?.Value, post.EndsOn?.Value, mandate,
                post.StartsOn?.Precision, post.EndsOn?.Precision), org, exercise));
        }

        // An independent approval establishes one exercise. Ambiguous assignments leave it unused.
        var sharedExercises = positions.Where(p => p.Exercise is not null).GroupBy(p => p.Exercise!)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var uniquePositions = positions.GroupBy(p => p.Position.Evidence.ExternalId)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(p => p.Exercise is null || !sharedExercises.Contains(p.Exercise));
        var accepted = new List<Observation>
        {
            new PersonObservation(Evidence(person, personKey, true), personKey, person.GivenName, person.FamilyName)
        };
        foreach (var group in uniquePositions.GroupBy(p => p.Position.OrganizationKey!))
        {
            var first = group.OrderByDescending(p => p.Position.Evidence.IsPublic).First();
            var org = first.Organization;
            var publish = first.Position.Evidence.IsPublic;
            if (group.Any(p => p.Position.Evidence.IsPublic == publish && p.Organization.Id != org.Id))
                continue;
            accepted.Add(new OrganizationObservation(Evidence(org, group.Key, publish), group.Key, org.Name,
                "documented_organization", "unknown", null, [], []));
            foreach (var (position, _, exercise) in group.Where(p => p.Organization.Id == org.Id))
            {
                if (exercise?.Replaces is { } key && replacements is not null && !replacements.Add(key))
                    return null;
                accepted.Add(position);
            }
        }
        return accepted.OfType<PositionObservation>().Any(p => p.Evidence.IsPublic) ? accepted : null;

        bool Public(Item item) => item.Citations.All(c => approval.PublicLines.Contains(c.LineId));

        ObservationEvidence Evidence(Item item, string key, bool publish, MobilityExercise? exercise = null)
        {
            var citations = Supports(item).Select(id => CitationText(lines[id]));
            return new(key, string.Join('\n', citations), publish ? "official_record" : "assertion",
                input.OpinionOn, publish ? PublishedReferences(item, input, lines, name, exercise) : [], publish);
        }
    }

    private static string[] PublishedReferences(Item item, Input input, Dictionary<int, Line> lines, string holder,
        MobilityExercise? exercise)
    {
        if (item is Post { AppointmentId: { } id } && exercise?.AppointmentId == id)
        {
            var url = "https://www.legifrance.gouv.fr/jorf/id/" + id;
            return OfficialActReference.Read(url) == id && Cites(lines, item, id, "role") ? [url] : [];
        }
        if (item is not Person { PriorOpinions: { } citations })
            return [];

        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (var citation in citations)
        {
            if (citation is null || !Cites(lines, item, citation.Quote) ||
                !ContainsLiteral(citation.Quote, holder) || !ContainsLiteral(citation.Quote, citation.Number) ||
                !ContainsLiteral(citation.Quote, citation.On) || !OpinionIdentifier().IsMatch(citation.Number) ||
                !DateOnly.TryParseExact(Spaces(citation.On).Replace("1er ", "1 ", StringComparison.Ordinal),
                    "d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var day) || day >= input.OpinionOn)
                continue;
            var number = OpinionNumber(citation.Number);
            if (number != OpinionNumber(input.OpinionNumber))
                references.Add(FormattableString.Invariant($"hatvp-mobility-opinion:{number}:{day:yyyy-MM-dd}"));
        }
        return references.Order(StringComparer.Ordinal).ToArray();

        static string OpinionNumber(string value) => value.ToUpperInvariant().Replace("-A-", "-", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\A[0-9]{4}-(?:[A-Z0-9]+-)?[0-9]{1,6}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OpinionIdentifier();

    private static string CitationText(Line line) =>
        FormattableString.Invariant($"Citation localisée, page {line.Page}, octets UTF-8 [{line.Start}, {line.End}) — {line.Text}");

    // A prior locator can contain line breaks inside a verbatim PDF line.
    internal static bool Covers(JsonElement input, int[] publicLines, IEnumerable<string> locators)
    {
        var lines = ReadLines(input.Deserialize<Input>(Wire)!.Excerpts)!;
        var allowed = lines.Where(k => publicLines.Contains(k.Key)).Select(k => CitationText(k.Value) + "\n").ToArray();
        foreach (var locator in locators)
        {
            var rest = (locator + "\n").AsSpan();
            foreach (var citation in allowed)
                if (rest.StartsWith(citation, StringComparison.Ordinal))
                    rest = rest[citation.Length..];
            if (!rest.IsEmpty)
                return false;
        }
        return true;
    }

    private static bool Cites(Dictionary<int, Line> lines, Item item, string value, string? field = null)
    {
        var text = new StringBuilder();
        Line? previous = null;
        foreach (var id in Supports(item, field))
        {
            var line = lines[id];
            if (previous is not null && (previous.Page != line.Page || previous.End != line.Start))
                text.Append('\0');
            text.Append(line.Text);
            previous = line;
        }
        return ContainsLiteral(text.ToString(), value);
    }

    private static bool ContainsLiteral(string text, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            return false;
        var source = Spaces(text);
        var literal = Spaces(value);
        for (var start = source.IndexOf(literal, StringComparison.OrdinalIgnoreCase); start >= 0;
             start = source.IndexOf(literal, start + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = start + literal.Length;
            if ((start == 0 || !char.IsLetterOrDigit(source[start - 1])) &&
                (end == source.Length || !char.IsLetterOrDigit(source[end])))
                return true;
        }
        return false;
    }

    private static bool ValidDate(Dictionary<int, Line> lines, Post post, Bound? bound, string field)
    {
        if (bound is null)
            return true;
        if (!Cites(lines, post, bound.Raw, field))
            return false;
        if (bound.Value is null)
            return bound.Precision is null;
        var format = bound.Precision switch { "day" => "d MMMM yyyy", "month" => "MMMM yyyy", "year" => "yyyy", _ => null };
        return format is not null && DateOnly.TryParseExact(Spaces(bound.Raw).Replace("1er ", "1 ", StringComparison.Ordinal),
            format, CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var date) && date == bound.Value;
    }

    private static IEnumerable<int> Supports(Item item, string? field = null) =>
        item.Citations.Where(c => field is null || c.Supports!.Contains(field)).Select(c => c.LineId).Order();

    private static string Spaces(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private static bool Same(string left, string right) => string.Equals(Spaces(left), Spaces(right), StringComparison.OrdinalIgnoreCase);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        AllowOutOfOrderMetadataProperties = true
    };

    private sealed record Input(string Producer, string OpinionNumber, DateOnly OpinionOn, string Category,
        Excerpt[] Excerpts, PositionType[] PositionTypes);
    private sealed record PositionType(string Code, string Label);
    private sealed record Excerpt(int Page, InputLine[] Lines);
    private sealed record InputLine(int Id, int StartUtf8Offset, string Text);
    private sealed record Line(int Page, int Start, long End, string Text);
    private sealed record OpinionHeader(string Number, string On, int LineId, string Quote);
    private sealed record Result(string Issue, Coverage Coverage, JsonElement[] Observations, OpinionHeader? Header = null);
    private sealed record Coverage(int[] Pages, string? Reason);
    private sealed record Citation(int LineId, string[]? Supports = null);
    private sealed record Bound(string Raw, DateOnly? Value, string? Precision);
    private sealed record Classification(string? Code = null, string? Label = null);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(Person), "person")]
    [JsonDerivedType(typeof(Organization), "organization")]
    [JsonDerivedType(typeof(Post), "position")]
    private abstract record Item(string Id, Citation[] Citations, string? Uncertainty);
    private sealed record PriorOpinion(string Number, string On, string Quote);
    private sealed record Person(string Id, Citation[] Citations, string? Uncertainty, string GivenName,
        string FamilyName, PriorOpinion[]? PriorOpinions = null)
        : Item(Id, Citations, Uncertainty);
    private sealed record Organization(string Id, Citation[] Citations, string? Uncertainty, string Name, string? OriginalType)
        : Item(Id, Citations, Uncertainty);
    private sealed record Post(string Id, Citation[] Citations, string? Uncertainty, string PersonRef, string? OrganizationRef,
        string HolderMention, string Attribution, string Title, string? NormalizedTitle, string State, string? ExercisePeriod,
        Bound? StartsOn, Bound? EndsOn, Classification Classification, string? AppointmentId = null)
        : Item(Id, Citations, Uncertainty);
}
