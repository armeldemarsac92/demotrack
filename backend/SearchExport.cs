using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Demotrack;

internal static class SearchExport
{
    private static readonly string[] ResultColumns =
    [
        "entity_id", "entity_kind", "entity_name", "entity_subtitle",
        "position_id", "position_title", "organization_id", "organization_name",
        "relation_type", "relation_status", "sector",
        "start_date", "start_precision", "end_date", "end_precision",
        "source_id", "source_url", "source_record_url", "source_locator", "source_locators",
        "source_nature", "source_published_at", "source_declared_retained"
    ];
    private static readonly string[] InstitutionalFunctionColumns = [.. ResultColumns, "observed_at", "role_kind"];
    private static readonly string[] CollaborationColumns =
    [
        "observation_id", "relation_type", "given_name", "family_name", "deputy_id", "deputy_name", "mandate_id",
        "start_date", "end_date", "observed_at", "source_id", "source_url", "source_locator", "source_nature"
    ];
    private static readonly string[] DeclaredCollaborationColumns =
    [
        "position_id", "relation_type", "collaborator_id", "collaborator_name", "employer_id", "employer_name", "position_title",
        "start_date", "start_precision", "end_date", "end_precision", "observed_at", "source_id", "source_url",
        "source_record_url", "source_external_id", "source_locator", "source_nature"
    ];
    private static readonly string[] SharedEmployerColumns =
    [
        "group_id", "employer_id", "employer_kind", "employer_name", "employer_siren", "person_id", "person_name",
        "position_id", "position_title", "organization_id", "organization_name", "relation_type", "relation_status", "start_date", "start_precision",
        "end_date", "end_precision", "observed_at", "source_id", "source_url", "source_record_url",
        "source_external_id", "source_version", "source_filed_at", "source_locator", "source_nature"
    ];

    public static IResult Csv(
        Dictionary<string, object?>[] items, object criteria, DateTimeOffset generatedAt,
        string scope, int resultLimit, bool truncated, bool includeObservation = false)
    {
        var columns = includeObservation ? InstitutionalFunctionColumns : ResultColumns;
        var csv = CreateCsv(columns);
        var metadata = ExportMetadata(criteria, generatedAt, scope, resultLimit, truncated);

        if (items.Length == 0)
        {
            WriteRow(csv, "metadata", metadata, new string?[columns.Length]);
        }

        foreach (var item in items)
        {
            foreach (var position in Entries(item, "positions").DefaultIfEmpty())
            {
                var organization = Value(position, "organization") as IDictionary<string, object?>;
                var start = Field(position, "startDate");
                var end = Field(position, "endDate");
                // Position evidence identifies that specific role. A listing without roles uses its entity evidence.
                foreach (var source in Entries(position ?? item, "sources").DefaultIfEmpty())
                {
                    string?[] values =
                    [
                        Field(item, "id"), Field(item, "kind"), Field(item, "name"), Field(item, "subtitle"),
                        Field(position, "id"), Field(position, "title"), Field(organization, "id"), Field(organization, "name"),
                        Field(position, "relationType") ?? Field(position, "kind"), Field(position, "status"), Field(position, "sector"),
                        start, Field(position, "startPrecision") ?? DatePrecision(start),
                        end, Field(position, "endPrecision") ?? DatePrecision(end),
                        Field(source, "id"), Field(source, "url"), Field(source, "recordUrl"), Field(source, "locator"),
                        Value(source, "locators") is { } locators ? JsonSerializer.Serialize(locators) : null,
                        Field(source, "nature"), Field(source, "publishedAt"),
                        Value(source, "declaredRetained") switch { true => "true", false => "false", _ => null }
                    ];
                    WriteRow(csv, "result", metadata, includeObservation
                        ? [.. values, Field(position, "observedAt"), Field(position, "kind")]
                        : values);
                }
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-recherche.csv");
    }

    public static IResult CollaborationsCsv(Dictionary<string, object?>[] items, object criteria, DateTimeOffset generatedAt,
        string scope, int resultLimit, bool truncated)
    {
        var csv = CreateCsv(CollaborationColumns);
        var metadata = ExportMetadata(criteria, generatedAt, scope, resultLimit, truncated);
        if (items.Length == 0)
            WriteRow(csv, "metadata", metadata, new string?[CollaborationColumns.Length]);

        foreach (var item in items)
        {
            foreach (var source in Entries(item, "sources"))
            {
                WriteRow(csv, "result", metadata,
                [
                    Field(item, "id"), Field(item, "kind"), Field(item, "givenName"), Field(item, "familyName"),
                    Field(item, "deputyId"), Field(item, "deputyName"), Field(item, "mandateId"), Field(item, "startDate"),
                    Field(item, "endDate"), Field(item, "observedAt"), Field(source, "id"), Field(source, "url"),
                    Field(source, "locator"), Field(source, "nature")
                ]);
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-collaborations.csv");
    }

    public static IResult DeclaredCollaborationsCsv(Dictionary<string, object?>[] items, object criteria, DateTimeOffset generatedAt,
        string scope, int resultLimit, bool truncated)
    {
        var csv = CreateCsv(DeclaredCollaborationColumns);
        var metadata = ExportMetadata(criteria, generatedAt, scope, resultLimit, truncated);
        if (items.Length == 0)
            WriteRow(csv, "metadata", metadata, new string?[DeclaredCollaborationColumns.Length]);

        foreach (var item in items)
        {
            var collaborator = Value(item, "person") as IDictionary<string, object?>;
            var employer = Value(item, "employer") as IDictionary<string, object?>;
            foreach (var source in Entries(item, "sources"))
            {
                WriteRow(csv, "result", metadata,
                [
                    Field(item, "id"), Field(item, "relationType"), Field(collaborator, "id"), Field(collaborator, "name"),
                    Field(employer, "id"), Field(employer, "name"), Field(item, "title"),
                    Field(item, "startDate"), Field(item, "startPrecision"), Field(item, "endDate"), Field(item, "endPrecision"),
                    Field(item, "observedAt"), Field(source, "id"), Field(source, "url"), Field(source, "recordUrl"),
                    Field(source, "externalId"), Field(source, "locator"), Field(source, "nature")
                ]);
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-collaborations-declarees.csv");
    }

    public static IResult SharedEmployersCsv(Dictionary<string, object?>[] items, object criteria, DateTimeOffset generatedAt,
        string scope, int resultLimit, bool truncated)
    {
        var csv = CreateCsv(SharedEmployerColumns);
        var metadata = ExportMetadata(criteria, generatedAt, scope, resultLimit, truncated);
        if (items.Length == 0)
            WriteRow(csv, "metadata", metadata, new string?[SharedEmployerColumns.Length]);

        foreach (var group in items)
        {
            var employer = Value(group, "employer") as IDictionary<string, object?>;
            foreach (var position in Entries(group, "positions"))
            {
                var person = Value(position, "person") as IDictionary<string, object?>;
                var organization = Value(position, "organization") as IDictionary<string, object?>;
                foreach (var source in Entries(position, "sources"))
                {
                    WriteRow(csv, "result", metadata,
                    [
                        Field(group, "id"), Field(employer, "id"), Field(employer, "kind"), Field(employer, "name"),
                        Field(employer, "siren"), Field(person, "id"), Field(person, "name"), Field(position, "id"),
                        Field(position, "title"), Field(organization, "id"), Field(organization, "name"),
                        Field(position, "relationType"), Field(position, "status"),
                        Field(position, "startDate"), Field(position, "startPrecision"), Field(position, "endDate"),
                        Field(position, "endPrecision"), Field(position, "observedAt"), Field(source, "id"), Field(source, "url"),
                        Field(source, "recordUrl"), Field(source, "externalId"), Field(source, "version"), Field(source, "filedAt"),
                        Field(source, "locator"), Field(source, "nature")
                    ]);
                }
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-employeurs-communs.csv");
    }

    internal static StringBuilder CreateCsv(string[] columns) =>
        new StringBuilder("row_type,criteria,generated_at,scope,result_limit,truncated,").AppendJoin(',', columns).Append("\r\n");

    internal static string[] ExportMetadata(object criteria, DateTimeOffset generatedAt, string scope, int limit, bool truncated) =>
        [JsonSerializer.Serialize(criteria), generatedAt.ToString("O", CultureInfo.InvariantCulture),
            scope, limit.ToString(CultureInfo.InvariantCulture), truncated ? "true" : "false"];

    private static IEnumerable<IDictionary<string, object?>> Entries(IDictionary<string, object?> item, string key) =>
        Value(item, key) is IEnumerable<object> values ? values.OfType<IDictionary<string, object?>>() : [];

    private static object? Value(IDictionary<string, object?>? item, string key) =>
        item is not null && item.TryGetValue(key, out var value) ? value : null;

    private static string? Field(IDictionary<string, object?>? item, string key) => Value(item, key) as string;

    private static string? DatePrecision(string? date) => date?.Length switch
    {
        4 => "year",
        7 => "month",
        10 => "day",
        _ => null
    };

    internal static void WriteRow(StringBuilder csv, string rowType, string[] metadata, string?[] values)
    {
        csv.Append(rowType);
        foreach (var value in metadata.Concat(values))
        {
            csv.Append(',');
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            var firstContent = value.AsSpan().TrimStart();
            csv.Append('"');
            if (value[0] is '\t' or '\r' or '\n' ||
                (!firstContent.IsEmpty && firstContent[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠'))
            {
                csv.Append('\'');
            }
            csv.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }

        csv.Append("\r\n");
    }
}
