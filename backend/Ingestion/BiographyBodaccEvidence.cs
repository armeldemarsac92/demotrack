using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal static partial class BiographyBodaccEvidence
{
    private const string ManifestPath = "Data/biographies-bodacc.json";
    private const string LegalPerson = "pm";
    private const string NameChange = "Modification de la dénomination.";
    private static readonly string[] RequiredOfficeFields = ["numeroVoie", "typeVoie", "nomVoie", "codePostal", "ville"];
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<IReadOnlyDictionary<(string, string), BodaccCorroboration>> ReadManifestAsync(CancellationToken token)
    {
        await using var manifest = File.OpenRead(Path.Combine(AppContext.BaseDirectory, ManifestPath));
        if (manifest.Length > 128 * 1024)
            throw new InvalidDataException("Le manifeste BODACC dépasse la taille maximale.");

        var entries = await JsonSerializer.DeserializeAsync<BodaccCorroboration[]>(manifest, ManifestJson, token);
        if (entries is null || entries.Length > 40 || entries.Any(entry => entry is null || !ValidEntry(entry)) ||
            entries.Select(entry => (entry.NoticeId, entry.PositionId)).Distinct().Count() != entries.Length)
            throw new InvalidDataException("Le manifeste BODACC contient un rattachement invalide ou dupliqué.");

        return entries.ToDictionary(entry => (entry.NoticeId, entry.PositionId));
    }

    private static bool ValidEntry(BodaccCorroboration entry) =>
        entry.NoticeUrl is { IsAbsoluteUri: true, Scheme: "https" } &&
        !new[] { entry.NoticeId, entry.GivenName, entry.FamilyName, entry.PositionId, entry.OrganizationId,
            entry.OrganizationName, entry.PositionTitle }.Any(string.IsNullOrWhiteSpace) &&
        ValidReference(entry.Primary) && ValidReference(entry.Supporting) &&
        (entry.EmployerAlias is null || entry.EmployerAlias is
            { ReferenceUrl: { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } } alias &&
            !string.IsNullOrWhiteSpace(alias.Locator) && SameDesignation(entry.OrganizationName, alias.Designation) &&
            (SameDesignation(entry.Primary.Name, alias.RegisteredName) ||
                entry.MandateTitle is not null && SameDesignation(entry.Supporting.Name, alias.RegisteredName))) &&
        entry.Primary.Id != entry.Supporting.Id && entry.Primary.PublishedAt <= entry.Supporting.PublishedAt &&
        (entry.MandateTitle is not null && entry.RepresentationRole is null &&
            !string.IsNullOrWhiteSpace(entry.MandateTitle) && entry.Primary.Siren == entry.Supporting.Siren ||
        entry.MandateTitle is null && entry.RepresentationRole is not null &&
            !string.IsNullOrWhiteSpace(entry.RepresentationRole) && entry.Primary.Siren != entry.Supporting.Siren &&
            entry.Supporting.LegalForm is not null);

    private static bool ValidReference(BodaccReference reference) =>
        reference.Id is { Length: >= 2 and <= 32 } && reference.Id[0] is 'A' or 'B' &&
        reference.Id.Skip(1).All(char.IsAsciiDigit) &&
        reference.PublishedAt != default && EntrepriseConnector.IsSiren(reference.Siren) &&
        !string.IsNullOrWhiteSpace(reference.Name) && !string.IsNullOrWhiteSpace(reference.Title) &&
        !string.IsNullOrWhiteSpace(reference.Locator) &&
        (reference.LegalForm is null || !string.IsNullOrWhiteSpace(reference.LegalForm));

    public static bool Matches(BodaccCorroboration entry, BiographyNotice notice, BiographyPosition position) =>
        entry.NoticeId == notice.Id && entry.NoticeUrl.AbsoluteUri == notice.Url.AbsoluteUri &&
        entry.GivenName == notice.GivenName && entry.FamilyName == notice.FamilyName &&
        entry.PositionId == position.Id && entry.OrganizationId == position.OrganizationId &&
        entry.OrganizationName == position.OrganizationName && entry.PositionTitle == position.Title &&
        position.Sector == "private";

    public static async Task<BiographyOrganizationAttestation?> ObserveAsync(HttpClient client, TimeProvider clock,
        BodaccCorroboration entry, BiographyNotice biography, BiographyPosition position, CancellationToken token)
    {
        if (!Matches(entry, biography, position) ||
            !WithinPosition(entry.Primary.PublishedAt, position) || !WithinPosition(entry.Supporting.PublishedAt, position) ||
            (biography.UpdatedAt ?? biography.PublishedAt) is not { } biographyDate ||
            string.CompareOrdinal(IsoDate(entry.Supporting.PublishedAt), biographyDate) > 0)
            return null;

        var notices = await BodaccNotices.ReadAsync(client, entry.Primary.Id, entry.Supporting.Id, token);
        if (notices is null)
            return null;

        var primary = notices.Single(notice => notice.Id == entry.Primary.Id);
        var supporting = notices.Single(notice => notice.Id == entry.Supporting.Id);
        var company = ReadCompany(primary, entry.Primary);
        var corroboratingCompany = ReadCompany(supporting, entry.Supporting);
        if (company is null || corroboratingCompany is null)
            return null;

        var observedAt = clock.GetUtcNow().ToString("O");
        if (entry.MandateTitle is { } mandate)
        {
            return VerifyMandate(entry, position, supporting, company, corroboratingCompany, mandate, observedAt);
        }

        return NamesEmployer(position.OrganizationName, company, entry.EmployerAlias)
            ? VerifyRepresentation(entry, company, corroboratingCompany, observedAt) : null;
    }

    private static BodaccCompany? ReadCompany(BodaccNotice notice, BodaccReference reference)
    {
        if (notice is not { Type: "annonce", Family: "creation" or "modification", Registry.Length: > 0 } ||
            notice.PublishedAt != reference.PublishedAt || !notice.Registry.All(number => SameSiren(number, reference.Siren)))
            return null;

        var company = BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company;
        return company is { Type: LegalPerson } && company.Name == reference.Name &&
            SameSiren(company.Registration?.Identifier, reference.Siren) &&
            (reference.LegalForm is null || company.LegalForm == reference.LegalForm) ? company : null;
    }

    private static bool SameSiren(string? value, string siren) => value?.Replace(" ", "") == siren;

    private static bool SameDesignation(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        CultureInfo.GetCultureInfo("fr-FR").CompareInfo.Compare(left.Trim(), right.Trim(),
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    private static bool NamesEmployer(string designation, BodaccCompany company, BodaccEmployerAlias? reviewedAlias) =>
        SameDesignation(designation, company.Name) || SameDesignation(designation, company.CommercialName) ||
        reviewedAlias is { } alias && SameDesignation(designation, alias.Designation) &&
            SameDesignation(company.Name, alias.RegisteredName);

    private static BiographyOrganizationAttestation? VerifyMandate(BodaccCorroboration entry, BiographyPosition position,
        BodaccNotice supporting, BodaccCompany company, BodaccCompany other, string mandate, string observedAt)
    {
        var subject = $"{entry.FamilyName} {entry.GivenName}";
        var role = ReadMandate(company.Administration, mandate, subject, entry.Primary.PublishedAt, position);
        var corroboration = ReadMandate(other.Administration, mandate, subject, entry.Supporting.PublishedAt, position);
        if (role is not { } firstRole || corroboration is not { } secondRole ||
            firstRole.Start is { } firstStart && secondRole.Start is { } secondStart && firstStart != secondStart)
            return null;

        var start = firstRole.Start ?? secondRole.Start;
        if (firstRole.Modification < start || secondRole.Modification < start ||
            company.LegalForm != other.LegalForm)
            return null;

        if (!NamesEmployer(position.OrganizationName, company, entry.EmployerAlias) &&
            !NamesEmployer(position.OrganizationName, other, entry.EmployerAlias))
            return null;

        var renamed = company.Name != other.Name;
        if (renamed && (supporting.Family != "modification" ||
            BodaccNotices.ReadEmbedded<BodaccModification>(supporting.Modifications)?.Description
                ?.StartsWith(NameChange, StringComparison.Ordinal) != true))
            return null;

        return new BiographyOrganizationAttestation(entry.Primary.Siren,
        [
            Evidence(entry.Primary, observedAt, "official-act", MandateFacts(entry.Primary, company, firstRole.Excerpt), true),
            Evidence(entry.Supporting, observedAt, "administrative", renamed
                ? new
                {
                    name = entry.Supporting.Name, siren = entry.Supporting.Siren, personType = LegalPerson,
                    legalForm = other.LegalForm, role = secondRole.Excerpt, modification = NameChange
                }
                : MandateFacts(entry.Supporting, other, secondRole.Excerpt), true)
        ]);
    }

    private static object MandateFacts(BodaccReference reference, BodaccCompany company, string role) =>
        new { name = reference.Name, siren = reference.Siren, personType = LegalPerson, legalForm = company.LegalForm, role };

    private static (string Excerpt, DateOnly? Start, DateOnly? Modification)? ReadMandate(string? administration,
        string title, string subject, DateOnly publishedAt, BiographyPosition position)
    {
        if (DepartureRole().IsMatch(title))
            return null;

        const string startMarker = " en fonction le ";
        const string modificationMarker = " modification le ";
        var label = $"{title} : {subject}";
        var entries = AdministrationSeparator().Split(administration ?? "").Select(entry => entry.Trim());
        var matching = entries.Where(entry => entry.Equals(label, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(label + modificationMarker, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(label + startMarker, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching is not [var excerpt])
            return null;
        if (excerpt.Length == label.Length)
            return (excerpt, null, null);

        var suffix = excerpt[label.Length..];
        var startsMandate = suffix.StartsWith(startMarker, StringComparison.OrdinalIgnoreCase);
        var dateText = suffix[(startsMandate ? startMarker.Length : modificationMarker.Length)..];
        if (!DateOnly.TryParseExact(dateText, ["d MMMM yyyy", "dd MMMM yyyy"], CultureInfo.GetCultureInfo("fr-FR"),
                DateTimeStyles.None, out var date) || date > publishedAt || !WithinPosition(date, position))
            return null;
        return startsMandate ? (excerpt, date, null) : (excerpt, null, date);
    }

    private static BiographyOrganizationAttestation? VerifyRepresentation(BodaccCorroboration entry, BodaccCompany company,
        BodaccCompany other, string observedAt)
    {
        var representedName = $" {entry.Primary.Name} ";
        var subject = $"représentée par {entry.FamilyName.ToUpperInvariant()}, {entry.GivenName},";
        if (entry.RepresentationRole is not { } role || DepartureRole().IsMatch(role) ||
            other.Administration?.Split(representedName, StringSplitOptions.None) is not [var before, var after] ||
            (before != entry.RepresentationRole && !before.EndsWith($", {entry.RepresentationRole}", StringComparison.Ordinal)) ||
            !after.StartsWith(subject, StringComparison.Ordinal) ||
            BodaccNotices.ReadOffice(company.RegisteredOffice) is not { } first ||
            BodaccNotices.ReadOffice(other.RegisteredOffice) is not { } second ||
            RequiredOfficeFields.Any(field => !first.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value)) ||
            first.Count != second.Count || first.Any(field => !second.TryGetValue(field.Key, out var value) || field.Value != value))
            return null;

        var companyOffice = new SortedDictionary<string, string?>(first, StringComparer.Ordinal);
        var corroboratingOffice = new SortedDictionary<string, string?>(second, StringComparer.Ordinal);
        var excerpt = $"{entry.RepresentationRole}{representedName}{subject}";
        return new BiographyOrganizationAttestation(entry.Primary.Siren,
        [
            Evidence(entry.Primary, observedAt, "official-act",
                new { name = entry.Primary.Name, siren = entry.Primary.Siren, personType = LegalPerson, registeredOffice = companyOffice }, false),
            Evidence(entry.Supporting, observedAt, "administrative", new
            {
                name = entry.Supporting.Name, siren = entry.Supporting.Siren, personType = LegalPerson,
                legalForm = other.LegalForm, representation = excerpt, registeredOffice = corroboratingOffice
            }, false)
        ]);
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool WithinPosition(DateOnly date, BiographyPosition position)
    {
        var day = IsoDate(date);
        return position.StartsAt is { } start && string.CompareOrdinal(day[..start.Length], start) >= 0 &&
            (position.EndsAt is not { } end || string.CompareOrdinal(day[..end.Length], end) <= 0);
    }

    private static BiographyOrganizationEvidence Evidence(BodaccReference reference, string observedAt, string nature,
        object verifiedFacts, bool includesModification)
    {
        var id = reference.Id;
        var publishedAt = IsoDate(reference.PublishedAt);
        var facts = JsonSerializer.SerializeToUtf8Bytes(new { id, publishedAt, verifiedFacts });
        var hash = Convert.ToHexStringLower(SHA256.HashData(facts));
        var document = new SourceDocument($"bodacc:{id}:{hash}", "Direction de l’information légale et administrative",
            "BODACC, annonces commerciales", id, BodaccNotices.EvidenceUrl(id, includesModification), reference.Title, observedAt,
            publishedAt, "", "Licence ouverte Etalab 2.0", hash);
        return new BiographyOrganizationEvidence(document, reference.Locator, nature,
            $"https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:{id}");
    }

    [GeneratedRegex(@";\s*|\.(?:\s+|$)", RegexOptions.None, 1000)]
    private static partial Regex AdministrationSeparator();

    [GeneratedRegex(@"\b(?:partant(?:e)?s?|sortant(?:e)?s?|ancien(?:ne)?s?|d[ée]part|d[ée]mission\w*|cessation|r[ée]vocation|fin de)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DepartureRole();
}

internal sealed record BodaccCorroboration(string NoticeId, Uri NoticeUrl, string GivenName, string FamilyName, string PositionId,
    string OrganizationId, string OrganizationName, string PositionTitle, BodaccReference Primary, BodaccReference Supporting,
    string? MandateTitle = null, string? RepresentationRole = null, BodaccEmployerAlias? EmployerAlias = null);

internal sealed record BodaccEmployerAlias(string Designation, string RegisteredName, Uri ReferenceUrl, string Locator);

internal sealed record BodaccReference(string Id, DateOnly PublishedAt, string Siren, string Name, string Title, string Locator,
    string? LegalForm = null);
