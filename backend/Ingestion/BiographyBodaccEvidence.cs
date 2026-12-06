using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal static class BiographyBodaccEvidence
{
    private const string Siren = "389522152";
    private const string Company = "GROUPAMA ASSET MANAGEMENT";
    private const string RegistrationId = "B200801102803";
    private const string RegistrationDate = "2008-06-25";
    private const string FundId = "B200801121165";
    private const string FundName = "SECURI - GAN ( SICAV COURT TERME )";
    private const string FundSiren = "324755966";
    private const string FundDate = "2008-06-27";
    private const string FundLegalForm = "Société d'investissements à capital variable";
    private const string LegalPerson = "pm";
    private const string Representation = "représentée par LESCURE, Roland,";
    private const string Administrator = "modification de l'Administrateur";
    private const string Records = "https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records";
    private const int MaxResponseBytes = 32 * 1024;
    private static readonly string[] RequiredOfficeFields = ["numeroVoie", "typeVoie", "nomVoie", "codePostal", "ville"];

    public static bool IsGroupamaRole(BiographyNotice notice, BiographyPosition position) =>
        notice.Id == "lescure-roland" && notice.GivenName == "Roland" && notice.FamilyName == "Lescure" &&
        notice.Url.AbsoluteUri == "https://presse.economie.gouv.fr/roland-lescure-114396/" &&
        position.Id == "direction-groupama-asset-management" && position.OrganizationId == "groupama-asset-management" &&
        position.OrganizationName == "Groupama Asset Management" && position.Sector == "private" &&
        position.Title == "Directeur général adjoint et directeur des gestions" &&
        position.StartsAt == "2006" && position.EndsAt == "2009";

    public static async Task<BiographyOrganizationAttestation?> ObserveGroupamaAsync(HttpClient client,
        TimeProvider clock, CancellationToken token)
    {
        var url = RecordsUrl($"id in ('{RegistrationId}','{FundId}')");
        using var activity = Telemetry.Activities.StartActivity("organization.resolve");
        activity?.SetTag("source", "bodacc");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            return null;

        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        var records = json.RootElement.GetProperty("results");
        if (json.RootElement.GetProperty("total_count").GetInt32() != 2 || records.GetArrayLength() != 2)
            return null;

        var registration = records.EnumerateArray().SingleOrDefault(record => record.GetProperty("id").GetString() == RegistrationId);
        var fund = records.EnumerateArray().SingleOrDefault(record => record.GetProperty("id").GetString() == FundId);
        if (registration.ValueKind != JsonValueKind.Object || fund.ValueKind != JsonValueKind.Object)
            return null;

        using var registrationDetails = ReadDetails(registration);
        using var fundDetails = ReadDetails(fund);
        var company = registrationDetails.RootElement.GetProperty("personne");
        var sicav = fundDetails.RootElement.GetProperty("personne");
        if (!IsUnit(registration, company, RegistrationDate, Siren, Company) ||
            !IsUnit(fund, sicav, FundDate, FundSiren, FundName) ||
            sicav.GetProperty("formeJuridique").GetString() != FundLegalForm ||
            !HasGroupamaRepresentative(sicav.GetProperty("administration").GetString()))
            return null;

        var companyOffice = ReadRegisteredOffice(company);
        var fundOffice = ReadRegisteredOffice(sicav);
        if (!companyOffice.SequenceEqual(fundOffice) || RequiredOfficeFields.Any(field =>
            !companyOffice.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value)))
            return null;

        var observedAt = clock.GetUtcNow().ToString("O");
        return new BiographyOrganizationAttestation(Siren,
        [
            Evidence(RegistrationId, RegistrationDate, observedAt, "Avis de modification de Groupama Asset Management",
                "registre et listepersonnes $.personne.numeroImmatriculation.numeroIdentification, $.personne.denomination, $.personne.adresseSiegeSocial",
                "official-act", new { name = Company, siren = Siren, personType = LegalPerson, registeredOffice = companyOffice }),
            Evidence(FundId, FundDate, observedAt, "Avis de modification de la SICAV SECURI-GAN",
                "registre et listepersonnes $.personne.administration (représentation de Groupama Asset Management), $.personne.adresseSiegeSocial",
                "administrative", new
                {
                    name = FundName, siren = FundSiren, personType = LegalPerson, legalForm = FundLegalForm,
                    representation = $"{Administrator} {Company} {Representation}", registeredOffice = fundOffice
                })
        ]);
    }

    private static JsonDocument ReadDetails(JsonElement record) =>
        JsonDocument.Parse(record.GetProperty("listepersonnes").GetString() ?? "");

    private static bool IsUnit(JsonElement announcement, JsonElement company, string date, string siren, string name)
    {
        var register = announcement.GetProperty("registre");
        return announcement.GetProperty("dateparution").GetString() == date &&
            register.GetArrayLength() > 0 && register.EnumerateArray().All(number => SameSiren(number, siren)) &&
            company.GetProperty("typePersonne").GetString() == LegalPerson && company.GetProperty("denomination").GetString() == name &&
            SameSiren(company.GetProperty("numeroImmatriculation").GetProperty("numeroIdentification"), siren);
    }

    private static bool SameSiren(JsonElement number, string siren) => number.GetString()?.Replace(" ", "") == siren;

    private static bool HasGroupamaRepresentative(string? administration) =>
        administration?.Split($" {Company} ", StringSplitOptions.None) is [var before, var after] &&
        (before == Administrator || before.EndsWith($", {Administrator}", StringComparison.Ordinal)) &&
        after.StartsWith(Representation, StringComparison.Ordinal);

    private static SortedDictionary<string, string?> ReadRegisteredOffice(JsonElement company)
    {
        var office = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var component in company.GetProperty("adresseSiegeSocial").EnumerateObject())
        {
            if (!office.TryAdd(component.Name, component.Value.GetString()))
                throw new InvalidDataException("Le siège social BODACC contient un champ en double.");
        }
        return office;
    }

    private static string RecordsUrl(string filter) =>
        $"{Records}?where={Uri.EscapeDataString(filter)}&select=id,dateparution,registre,listepersonnes&limit=2";

    private static BiographyOrganizationEvidence Evidence(string id, string publishedAt, string observedAt, string title,
        string locator, string nature, object verifiedFacts)
    {
        var facts = JsonSerializer.SerializeToUtf8Bytes(new { id, publishedAt, verifiedFacts });
        var hash = Convert.ToHexStringLower(SHA256.HashData(facts));
        var document = new SourceDocument($"bodacc:{id}:{hash}", "Direction de l’information légale et administrative",
            "BODACC, annonces commerciales", id, RecordsUrl($"id = '{id}'"), title, observedAt,
            publishedAt, "", "Licence ouverte Etalab 2.0", hash);
        return new BiographyOrganizationEvidence(document, locator, nature,
            $"https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:{id}");
    }
}
