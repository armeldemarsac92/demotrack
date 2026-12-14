using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Canonical.Ingestion;

// Public lines grant disclosure only. An exercise needs independent evidence on the same numbered input.
internal sealed record MobilityApproval(string DocumentSha256, string InputSha256, string HolderName, int[] PublicLines,
    MobilityExercise[] Exercises)
{
    public override string ToString() => nameof(MobilityApproval);
}

internal sealed record MobilityExercise(string Title, string HolderMention, string Organization, string? Period,
    int[] RoleLines, int[] OrganizationLines, int[] ModalityLines)
{
    public override string ToString() => nameof(MobilityExercise);
}

internal static class MobilityAdmission
{
    internal static IReadOnlyList<Observation>? Read(ArchivedDocumentAnalysis analysis, string documentKey,
        MobilityApproval approval)
    {
        if (Hash(analysis.Input.GetRawText()) != approval.InputSha256)
            return null;

        try
        {
            var input = analysis.Input.Deserialize<Input>(Wire);
            var result = analysis.Result.Deserialize<Result>(Wire);
            if (input is null || result is not { Issue: "findings", Coverage.Reason: null } ||
                input.Excerpts.Any(part => part is not { Page: > 0, Lines.Length: > 0 }) ||
                !input.Excerpts.Select(e => e.Page).Distinct().Order().SequenceEqual(result.Coverage.Pages.Order()))
                return null;
            var lines = ReadLines(input.Excerpts);
            if (lines is null)
                return null;

            var items = new Dictionary<string, Item>(StringComparer.Ordinal);
            foreach (var item in result.Observations)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Id) || !items.TryAdd(item.Id, item) ||
                    item.Uncertainty is not null || item.Citations.Length == 0 ||
                    item.Citations.Any(c => c is null || !lines.ContainsKey(c.LineId) ||
                        (item is Post ? c.Supports is not { Length: > 0 } || c.Supports.Any(field => field is not
                            ("holder" or "role" or "organization" or "modality" or "start" or "end" or "classification"))
                            : c.Supports is not null)) ||
                    item.Citations.DistinctBy(c => c.LineId).Count() != item.Citations.Length)
                    return null;
            }
            return Build(input, documentKey, approval, lines, items);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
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
        Dictionary<int, Line> lines, Dictionary<string, Item> items)
    {
        var people = items.Values.OfType<Person>().ToArray();
        if (people is not [var person] || string.IsNullOrWhiteSpace(person.GivenName) ||
            string.IsNullOrWhiteSpace(person.FamilyName))
            return null;
        var name = $"{person.GivenName} {person.FamilyName}";
        if (!Same(name, approval.HolderName) || !Public(person) || !Cites(lines, person, name))
            return null;

        var personKey = documentKey + ":subject";
        var accepted = new List<Observation>
        {
            new PersonObservation(Evidence(person, personKey, true), personKey, person.GivenName, person.FamilyName)
        };
        var organizations = new Dictionary<string, OrganizationObservation>();
        var remaining = approval.Exercises.ToList();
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
                return null;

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
                return null;

            var publish = status != "planned";
            if (publish)
            {
                if (!Public(post) || !Public(org) || post.StartsOn?.Value > input.OpinionOn ||
                    remaining.RemoveAll(proof => Same(proof.Title, post.Title) &&
                        Same(proof.HolderMention, post.HolderMention) &&
                        Same(proof.Organization, org.Name) && proof.Period == post.ExercisePeriod &&
                        Supports(post, "role").SequenceEqual(proof.RoleLines.Order()) &&
                        Supports(post, "organization").SequenceEqual(proof.OrganizationLines.Order()) &&
                        Supports(post, "modality").SequenceEqual(proof.ModalityLines.Order())) != 1)
                    return null;
            }

            var orgKey = documentKey + ":organization:" + Hash(ObservationNames.Normalize(org.Name));
            if (!organizations.TryGetValue(org.Id, out var existing) || publish && !existing.Evidence.IsPublic)
                organizations[org.Id] = new(Evidence(org, orgKey, publish), orgKey, org.Name,
                    "documented_organization", "unknown", null, [], []);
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
            accepted.Add(new PositionObservation(Evidence(post, key, publish), personKey, orgKey, post.Title, kind,
                status, post.StartsOn?.Value, post.EndsOn?.Value, mandate));
        }
        accepted.AddRange(organizations.Values);
        if (approval.Exercises.Length == 0 || remaining.Count != 0 ||
            accepted.DistinctBy(o => o.Evidence.ExternalId).Count() != accepted.Count)
            return null;
        return accepted;

        bool Public(Item item) => item.Citations.All(c => approval.PublicLines.Contains(c.LineId));

        ObservationEvidence Evidence(Item item, string key, bool publish)
        {
            var citations = Supports(item).Select(id => lines[id]).Select(line =>
                FormattableString.Invariant($"Citation localisée, page {line.Page}, octets UTF-8 [{line.Start}, {line.End}) — {line.Text}"));
            return new(key, string.Join('\n', citations), publish ? "official_record" : "assertion",
                input.OpinionOn, [], publish);
        }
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
    private sealed record Result(string Issue, Coverage Coverage, Item[] Observations);
    private sealed record Coverage(int[] Pages, string? Reason);
    private sealed record Citation(int LineId, string[]? Supports = null);
    private sealed record Bound(string Raw, DateOnly? Value, string? Precision);
    private sealed record Classification(string? Code = null, string? Label = null);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(Person), "person")]
    [JsonDerivedType(typeof(Organization), "organization")]
    [JsonDerivedType(typeof(Post), "position")]
    private abstract record Item(string Id, Citation[] Citations, string? Uncertainty);
    private sealed record Person(string Id, Citation[] Citations, string? Uncertainty, string GivenName, string FamilyName)
        : Item(Id, Citations, Uncertainty);
    private sealed record Organization(string Id, Citation[] Citations, string? Uncertainty, string Name, string? OriginalType)
        : Item(Id, Citations, Uncertainty);
    private sealed record Post(string Id, Citation[] Citations, string? Uncertainty, string PersonRef, string? OrganizationRef,
        string HolderMention, string Attribution, string Title, string? NormalizedTitle, string State, string? ExercisePeriod,
        Bound? StartsOn, Bound? EndsOn, Classification Classification) : Item(Id, Citations, Uncertainty);
}
