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

    public static IResult Csv(
        Dictionary<string, object?>[] items, object criteria, DateTimeOffset generatedAt,
        string scope, int resultLimit, bool truncated)
    {
        var csv = new StringBuilder();
        csv.Append("row_type,criteria,generated_at,scope,result_limit,truncated,")
            .AppendJoin(',', ResultColumns)
            .Append("\r\n");
        string[] metadata =
        [
            JsonSerializer.Serialize(criteria), generatedAt.ToString("O", CultureInfo.InvariantCulture),
            scope, resultLimit.ToString(CultureInfo.InvariantCulture), truncated ? "true" : "false"
        ];

        if (items.Length == 0)
        {
            WriteRow(csv, "metadata", metadata, new string?[ResultColumns.Length]);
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
                    WriteRow(csv, "result", metadata,
                    [
                        Field(item, "id"), Field(item, "kind"), Field(item, "name"), Field(item, "subtitle"),
                        Field(position, "id"), Field(position, "title"), Field(organization, "id"), Field(organization, "name"),
                        Field(position, "kind"), Field(position, "status"), Field(position, "sector"),
                        start, Field(position, "startPrecision") ?? DatePrecision(start),
                        end, Field(position, "endPrecision") ?? DatePrecision(end),
                        Field(source, "id"), Field(source, "url"), Field(source, "recordUrl"), Field(source, "locator"),
                        Value(source, "locators") is { } locators ? JsonSerializer.Serialize(locators) : null,
                        Field(source, "nature"), Field(source, "publishedAt"),
                        Value(source, "declaredRetained") switch { true => "true", false => "false", _ => null }
                    ]);
                }
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "demotrack-recherche.csv");
    }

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

    private static void WriteRow(StringBuilder csv, string rowType, string[] metadata, string?[] values)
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
