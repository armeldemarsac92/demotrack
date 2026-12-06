using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal sealed record BiographyOrganizationEvidence(SourceDocument Document, string Locator, string Nature, string? RecordUrl = null);

internal sealed record BiographyOrganizationAttestation(string Siren, BiographyOrganizationEvidence[] Sources);

internal static class BiographyAssociationEvidence
{
    private const string Siren = "302518667";
    private const string Denomination = "FONDS MONDIAL POUR LA NATURE FRANCE";
    internal const string WwfDualDesignation = "WWF France ou Fonds mondial pour la nature France";
    private const string DepositId = Siren + "_30062022";
    private static readonly DateOnly ClosingDate = new(2022, 6, 30);
    private const string DilaRecords = "https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records";
    private const string Decision = "SOCC0710167S";
    private const int MaxResponseBytes = 32 * 1024;

    public static bool IsWwfPresidency(BiographyProfile profile, BiographyPosition position) =>
        profile.Document.Url == "https://www.ecologie.gouv.fr/monique-barbut" &&
        position.OrganizationId == "wwf-france" && position.OrganizationDesignation == WwfDualDesignation &&
        position.Title == "Présidente" && position.Sector == "private" && position.Kind == "management" &&
        WithinPresidency(position, ClosingDate);

    public static async Task<BiographyOrganizationAttestation?> ObserveWwfAsync(
        HttpClient client, TimeProvider clock, CancellationToken token)
    {
        var fields = "id,source,titre,dca_siren,dca_datecloture,dca_rectificatif_version,dateparution";
        var filter = Uri.EscapeDataString($"id = '{DepositId}'");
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
            entry.GetProperty("id").GetString() != DepositId || entry.GetProperty("source").GetString() != "dca" ||
            entry.GetProperty("dca_siren").GetString() != Siren ||
            entry.GetProperty("titre").GetString() != Denomination ||
            !DateTimeOffset.TryParse(closing, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            DateOnly.FromDateTime(date.Date) != ClosingDate ||
            !DateOnly.TryParseExact(publishedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !entry.GetProperty("dca_rectificatif_version").TryGetInt32(out var revision) || revision < 0)
        {
            return null;
        }

        var facts = JsonSerializer.SerializeToUtf8Bytes(new { recordId, closing, publishedAt, revision });
        var hash = Convert.ToHexStringLower(SHA256.HashData(facts));
        var observedAt = clock.GetUtcNow().ToString("O");
        var deposit = new SourceDocument($"comptes-associations:{recordId}:{hash}",
            "Direction de l’information légale et administrative", "Comptes associations", DepositId,
            $"{DilaRecords}/{recordId}", "Dépôt des comptes de la fondation Fonds mondial pour la nature France",
            observedAt, publishedAt, "", "Licence Ouverte", hash);
        // The historical citation was checked in the published bulletin. The live deposit corroborates it during the presidency.
        var bulletin = new SourceDocument($"bulletin-travail:{Decision}", "Ministère de l’Emploi",
            "Bulletin officiel Travail 2007/2", Decision,
            "https://travail-emploi.gouv.fr/sites/travail-emploi/files/2024-08/TRE_20070002_0010_s000.pdf#page=267",
            "Décision du 15 décembre 2006 portant agrément des missions proposées au titre du service civil volontaire par la fondation WWF France",
            "", "2007-02-28", "TRE_20070002_0010_s000.pdf", "Référence à un acte officiel", "");
        return new BiographyOrganizationAttestation(Siren,
        [
            new(bulletin, "PDF p. 267, texte 92/109, article 1", "official-act",
                "https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000275268"),
            new(deposit, "$.record.fields (titre, dca_siren, dca_datecloture)", "administrative")
        ]);
    }

    private static bool WithinPresidency(BiographyPosition position, DateOnly date)
    {
        var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return position.StartsAt is { } start && position.EndsAt is { } end &&
            string.CompareOrdinal(start, day[..start.Length]) < 0 &&
            string.CompareOrdinal(end, day[..end.Length]) > 0;
    }
}
