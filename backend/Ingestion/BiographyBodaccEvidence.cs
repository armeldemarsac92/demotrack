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
    private const string SystemeUSiren = "304602956";
    private const string SystemeUFormerName = "SYSTEME U CENTRALE NATIONALE";
    private const string SystemeURenamedName = "COOPERATIVE U ENSEIGNE";
    private const string SystemeUFormerNameId = "B201701461424";
    private const string SystemeURenamedId = "B201701461446";
    private const string SystemeUNoticeDate = "2017-08-02";
    private const string SystemeULegalForm = "Société coopérative à forme anonyme à capital variable";
    private const string SystemeUPresident = "Président du conseil d'administration Directeur général : PAPIN Serge modification le 21 Février 2005";
    private const string DenominationModification = "Modification de la dénomination.";
    private const string ModificationFields = ",familleavis,modificationsgenerales";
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
        var url = new Uri(RecordsUrl($"id in ('{RegistrationId}','{FundId}')"));
        using var json = await ReadNoticesAsync(client, url, token);
        if (json is null)
            return null;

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

    public static async Task<BiographyOrganizationAttestation?> ObserveSystemeUAsync(HttpClient client,
        TimeProvider clock, CancellationToken token)
    {
        var url = new Uri(RecordsUrl($"id in ('{SystemeUFormerNameId}','{SystemeURenamedId}')", ModificationFields));
        using var json = await ReadNoticesAsync(client, url, token);
        if (json is null)
            return null;

        var records = json.RootElement.GetProperty("results");
        if (json.RootElement.GetProperty("total_count").GetInt32() != 2 || records.GetArrayLength() != 2)
            return null;

        var formerName = records.EnumerateArray().SingleOrDefault(record => record.GetProperty("id").GetString() == SystemeUFormerNameId);
        var renamed = records.EnumerateArray().SingleOrDefault(record => record.GetProperty("id").GetString() == SystemeURenamedId);
        if (!IsSystemeUNotice(formerName, SystemeUFormerName) || !IsSystemeUNotice(renamed, SystemeURenamedName))
            return null;

        using var changes = JsonDocument.Parse(renamed.GetProperty("modificationsgenerales").GetString() ?? "");
        if (changes.RootElement.GetProperty("descriptif").GetString()?.StartsWith(DenominationModification, StringComparison.Ordinal) != true)
            return null;

        const string companyAndRole = "registre et listepersonnes $.personne.numeroImmatriculation.numeroIdentification, $.personne.denomination, $.personne.formeJuridique, $.personne.administration (président du conseil d’administration et directeur général : Serge Papin)";
        var observedAt = clock.GetUtcNow().ToString("O");
        return new BiographyOrganizationAttestation(SystemeUSiren,
        [
            Evidence(SystemeUFormerNameId, SystemeUNoticeDate, observedAt, "Avis de modification de Système U Centrale Nationale",
                companyAndRole, "official-act", new
                {
                    name = SystemeUFormerName, siren = SystemeUSiren, personType = LegalPerson,
                    legalForm = SystemeULegalForm, role = SystemeUPresident
                }, ModificationFields),
            Evidence(SystemeURenamedId, SystemeUNoticeDate, observedAt, "Avis de changement de dénomination en Coopérative U Enseigne",
                $"{companyAndRole} ; modificationsgenerales $.descriptif (changement de dénomination)", "administrative", new
                {
                    name = SystemeURenamedName, siren = SystemeUSiren, personType = LegalPerson,
                    legalForm = SystemeULegalForm, role = SystemeUPresident, modification = DenominationModification
                }, ModificationFields)
        ]);
    }

    private static async Task<JsonDocument?> ReadNoticesAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.resolve");
        activity?.SetTag("source", "bodacc");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != "application/json")
            return null;

        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
    }

    private static bool IsSystemeUNotice(JsonElement announcement, string name)
    {
        if (announcement.ValueKind != JsonValueKind.Object || announcement.GetProperty("familleavis").GetString() != "modification")
            return false;

        using var details = ReadDetails(announcement);
        var company = details.RootElement.GetProperty("personne");
        return IsUnit(announcement, company, SystemeUNoticeDate, SystemeUSiren, name) &&
            company.GetProperty("formeJuridique").GetString() == SystemeULegalForm &&
            company.GetProperty("administration").GetString()?.Split(';', StringSplitOptions.TrimEntries)
                .Count(entry => entry == SystemeUPresident) == 1;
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

    private static string RecordsUrl(string filter, string additionalFields = "") =>
        $"{Records}?where={Uri.EscapeDataString(filter)}&select=id,dateparution,registre,listepersonnes{additionalFields}&limit=2";

    private static BiographyOrganizationEvidence Evidence(string id, string publishedAt, string observedAt, string title,
        string locator, string nature, object verifiedFacts, string additionalFields = "")
    {
        var facts = JsonSerializer.SerializeToUtf8Bytes(new { id, publishedAt, verifiedFacts });
        var hash = Convert.ToHexStringLower(SHA256.HashData(facts));
        var document = new SourceDocument($"bodacc:{id}:{hash}", "Direction de l’information légale et administrative",
            "BODACC, annonces commerciales", id, RecordsUrl($"id = '{id}'", additionalFields), title, observedAt,
            publishedAt, "", "Licence ouverte Etalab 2.0", hash);
        return new BiographyOrganizationEvidence(document, locator, nature,
            $"https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:{id}");
    }
}
