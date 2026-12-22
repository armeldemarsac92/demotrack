using System.Globalization;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal sealed record AssociationAccountReference(string Id, string Siren, DateOnly ClosingDate)
{
    internal static AssociationAccountReference? Parse(string? id) =>
        id is { Length: 18 } && id[9] == '_' &&
        EntrepriseConnector.IsSiren(id[..9]) &&
        DateOnly.TryParseExact(id.AsSpan(10), "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var closing) &&
        closing != default
            ? new(id, id[..9], closing) : null;
}

internal sealed record AssociationAccountDeposit(string RecordId, AssociationAccountReference Reference,
    string Title, string Closing, DateOnly ClosingDate, string PublishedAt, DateOnly PublishedOn, int Revision)
{
    internal const string DilaRecords = "https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records";
    internal const string Fields = "id,source,titre,dca_siren,dca_datecloture,dca_rectificatif_version,dateparution";
    internal const string Producer = "Direction de l’information légale et administrative";

    internal string Url => $"{DilaRecords}/{RecordId}";

    internal static AssociationAccountDeposit? Read(JsonElement record)
    {
        var recordId = record.GetProperty("id").GetString();
        var entry = record.GetProperty("fields");
        var reference = AssociationAccountReference.Parse(entry.GetProperty("id").GetString());
        var title = entry.GetProperty("titre").GetString();
        var closingField = entry.GetProperty("dca_datecloture");
        var closing = closingField.GetString();
        var publishedAt = entry.GetProperty("dateparution").GetString();
        if (recordId is not { Length: 40 } || !recordId.All(char.IsAsciiHexDigit) ||
            reference is null || entry.GetProperty("source").GetString() != "dca" ||
            entry.GetProperty("dca_siren").GetString() != reference.Siren ||
            string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl) ||
            closing is null || !closingField.TryGetDateTimeOffset(out var date) ||
            DateOnly.FromDateTime(date.Date) != reference.ClosingDate ||
            publishedAt is null || !DateOnly.TryParseExact(publishedAt, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var publishedOn) ||
            publishedOn < reference.ClosingDate ||
            !entry.GetProperty("dca_rectificatif_version").TryGetInt32(out var revision) || revision < 0)
            return null;

        return new(recordId, reference, title, closing, DateOnly.FromDateTime(date.Date), publishedAt, publishedOn, revision);
    }
}
