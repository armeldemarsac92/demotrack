using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;
using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal sealed record AssociationAct(string Id, string Producer, string Dataset, Uri Url, string Title,
    DateOnly PublishedAt, string Filename, string Locator, Uri RecordUrl);

internal sealed record AssociationCorroboration(Uri NoticeUrl, string OrganizationId, string Designation,
    string PositionTitle, string Siren, string LegalName, DateOnly ClosingDate, AssociationAct Act)
{
    public string DepositId => Siren + "_" + ClosingDate.ToString("ddMMyyyy", CultureInfo.InvariantCulture);
}

internal static class BiographyAssociationEvidence
{
    private const string ManifestPath = "Data/biographies-associations.json";
    private const string DilaRecords = "https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records";
    private const int MaxResponseBytes = 32 * 1024;
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<ILookup<string, AssociationCorroboration>> ReadManifestAsync(CancellationToken token)
    {
        await using var manifest = File.OpenRead(Path.Combine(AppContext.BaseDirectory, ManifestPath));
        if (manifest.Length > 128 * 1024)
            throw new InvalidDataException("Le manifeste des dépôts de comptes dépasse la taille maximale.");

        var entries = await JsonSerializer.DeserializeAsync<AssociationCorroboration[]>(manifest, ManifestJson, token);
        if (entries is null || entries.Any(entry => entry is null || !ValidEntry(entry)) ||
            entries.Select(entry => (entry.NoticeUrl, entry.OrganizationId, entry.PositionTitle)).Distinct().Count() != entries.Length)
            throw new InvalidDataException("Le manifeste des dépôts de comptes contient un rattachement invalide ou dupliqué.");

        return entries.ToLookup(entry => entry.NoticeUrl.AbsoluteUri, StringComparer.Ordinal);
    }

    private static bool ValidEntry(AssociationCorroboration entry) =>
        entry.NoticeUrl is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        EntrepriseConnector.IsSiren(entry.Siren) && entry.ClosingDate != default &&
        entry.Act.Url is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        entry.Act.RecordUrl is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        entry.Act.PublishedAt != default && entry.Act.PublishedAt <= entry.ClosingDate &&
        entry.Designation.Split(" ou ", StringSplitOptions.TrimEntries).Contains(entry.LegalName, StringComparer.OrdinalIgnoreCase) &&
        !new[] { entry.OrganizationId, entry.Designation, entry.PositionTitle, entry.LegalName, entry.Act.Id,
            entry.Act.Producer, entry.Act.Dataset, entry.Act.Title, entry.Act.Filename, entry.Act.Locator }
            .Any(string.IsNullOrWhiteSpace);

    public static bool Matches(AssociationCorroboration entry, BiographyPosition position) =>
        position.OrganizationId == entry.OrganizationId && position.OrganizationDesignation == entry.Designation &&
        position.Title == entry.PositionTitle && position.Sector == "private" && position.Kind == "management" &&
        WithinPosition(position, entry.ClosingDate);

    public static async Task<BiographyOrganizationAttestation?> ObserveAsync(
        HttpClient client, TimeProvider clock, AssociationCorroboration evidence, CancellationToken token, bool verifyAct = false)
    {
        var fields = "id,source,titre,dca_siren,dca_datecloture,dca_rectificatif_version,dateparution";
        var filter = Uri.EscapeDataString($"id = '{evidence.DepositId}'");
        var url = $"{DilaRecords}?where={filter}&select={fields}&limit=2";
        using var activity = Telemetry.Activities.StartActivity("organization.resolve");
        activity?.SetTag("source", "comptes-associations");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;

        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        var root = json.RootElement;
        if (root.GetProperty("total_count").GetInt32() != 1 || root.GetProperty("records").GetArrayLength() != 1)
            return null;

        var record = root.GetProperty("records")[0].GetProperty("record");
        var recordId = record.GetProperty("id").GetString();
        var entry = record.GetProperty("fields");
        var closing = entry.GetProperty("dca_datecloture").GetString();
        var publishedAt = entry.GetProperty("dateparution").GetString();
        if (recordId is not { Length: 40 } || !recordId.All(char.IsAsciiHexDigit) ||
            entry.GetProperty("id").GetString() != evidence.DepositId || entry.GetProperty("source").GetString() != "dca" ||
            entry.GetProperty("dca_siren").GetString() != evidence.Siren ||
            entry.GetProperty("titre").GetString() != evidence.LegalName ||
            !DateTimeOffset.TryParse(closing, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            DateOnly.FromDateTime(date.Date) != evidence.ClosingDate ||
            !DateOnly.TryParseExact(publishedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !entry.GetProperty("dca_rectificatif_version").TryGetInt32(out var revision) || revision < 0)
        {
            return null;
        }

        var facts = JsonSerializer.SerializeToUtf8Bytes(new { recordId, closing, publishedAt, revision });
        var hash = Convert.ToHexStringLower(SHA256.HashData(verifyAct ? Encoding.UTF8.GetBytes(record.GetRawText()) : facts));
        var observedAt = clock.GetUtcNow().ToString("O");
        var deposit = new SourceDocument($"comptes-associations:{recordId}:{hash}",
            "Direction de l’information légale et administrative", "Comptes associations", evidence.DepositId,
            $"{DilaRecords}/{recordId}", $"Dépôt des comptes de {evidence.LegalName}",
            observedAt, publishedAt, "", "Licence Ouverte", hash);
        var act = evidence.Act;
        var actSha = verifyAct ? await VerifyActAsync(client, evidence, token) : "";
        if (actSha is null)
            return null;
        var bulletin = new SourceDocument($"bulletin-travail:{act.Id}", act.Producer, act.Dataset, act.Id,
            act.Url.AbsoluteUri, act.Title, observedAt, act.PublishedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            act.Filename, "Référence à un acte officiel", actSha);
        return new BiographyOrganizationAttestation(evidence.Siren,
        [
            new(bulletin, act.Locator, "official-act", act.RecordUrl.AbsoluteUri)
            {
                Support = new("bulletin-travail", OrganizationSupportKind.EpisodeOrganization)
            },
            new(deposit, "$.record.fields (titre, dca_siren, dca_datecloture)", "administrative",
                ObservedOrganizationOn: evidence.ClosingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                VerifiedFactsJson: verifyAct ? JsonSerializer.Serialize(new { recordId, evidence.DepositId, evidence.Siren,
                    evidence.LegalName, closing, publishedAt, revision }) : null)
            {
                Support = new("comptes-associations", OrganizationSupportKind.Identifier, evidence.Siren)
            }
        ], evidence.Designation.Split(" ou ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    private static async Task<string?> VerifyActAsync(HttpClient client, AssociationCorroboration evidence, CancellationToken token)
    {
        var act = evidence.Act;
        if (!act.Url.Fragment.StartsWith("#page=", StringComparison.Ordinal) ||
            !int.TryParse(act.Url.Fragment.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            return null;
        var url = new UriBuilder(act.Url) { Fragment = "" }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != "application/pdf")
            return null;
        await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, timeout.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        try
        {
            using var pdf = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = false });
            if (number > pdf.NumberOfPages)
                return null;
            var text = Normalize(ContentOrderTextExtractor.GetText(pdf.GetPage(number), true));
            var names = evidence.Designation.Split(" ou ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!text.Contains(Normalize(act.Id), StringComparison.OrdinalIgnoreCase) ||
                !names.All(name => text.Contains(Normalize(name), StringComparison.OrdinalIgnoreCase)))
                return null;
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException)
        {
            return null;
        }

        static string Normalize(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Normalize();
    }

    private static bool WithinPosition(BiographyPosition position, DateOnly date)
    {
        var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return position.StartsAt is { } start && position.EndsAt is { } end &&
            string.CompareOrdinal(start, day[..start.Length]) < 0 &&
            string.CompareOrdinal(end, day[..end.Length]) > 0;
    }
}
