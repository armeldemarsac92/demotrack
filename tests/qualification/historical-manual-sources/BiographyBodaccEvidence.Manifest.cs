using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal static partial class BiographyBodaccEvidence
{
    private const string ManifestPath = "Data/biographies-bodacc.json";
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
        (entry.EmployerAlias is null || entry.EmployerAlias is
            { ReferenceUrl: { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } } alias &&
            !string.IsNullOrWhiteSpace(alias.Locator) && !string.IsNullOrWhiteSpace(alias.RegisteredName) &&
            SameDesignation(entry.OrganizationName, alias.Designation)) &&
        ValidProofInput(entry);

    private static bool ValidProofInput(BodaccCorroboration entry)
    {
        var mandate = !string.IsNullOrWhiteSpace(entry.MandateTitle) && entry.RepresentationRole is null;
        if (entry.RequireDenominationChange && !mandate)
            return false;

        if (entry.Discovery is { } discovery)
            return mandate && entry.Primary is null && entry.Supporting is null && entry.SupportingThrough is null &&
                discovery.From != default && discovery.From < discovery.Through &&
                (discovery is { Siren: null, SirenSource: null, SirenLocator: null } ||
                    discovery.Siren is { } siren && EntrepriseConnector.IsSiren(siren) &&
                    discovery.SirenSource is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
                    !string.IsNullOrWhiteSpace(discovery.SirenLocator));

        if (entry.Primary is not { } primary || !ValidReference(primary))
            return false;

        if (entry.Supporting is not { } supporting)
            return mandate && entry.SupportingThrough >= primary.PublishedAt;

        return entry.SupportingThrough is null && ValidReference(supporting) && primary.Id != supporting.Id &&
            primary.PublishedAt <= supporting.PublishedAt &&
            (mandate && primary.Siren == supporting.Siren ||
                entry.MandateTitle is null && !string.IsNullOrWhiteSpace(entry.RepresentationRole) &&
                primary.Siren != supporting.Siren && supporting.LegalForm is not null);
    }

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
            (biography.UpdatedAt ?? biography.PublishedAt) is not { } biographyDate ||
            (entry.Primary?.PublishedAt ?? entry.Discovery?.From) is not { } firstDate ||
            (entry.Supporting?.PublishedAt ?? entry.SupportingThrough ?? entry.Discovery?.Through) is not { } lastDate ||
            !WithinPeriod(firstDate, position.StartsAt, position.EndsAt) ||
            !WithinPeriod(lastDate, position.StartsAt, position.EndsAt) ||
            string.CompareOrdinal(IsoDate(lastDate), biographyDate) > 0)
            return null;

        var observation = clock.GetUtcNow();
        var observedAt = observation.ToString("O");
        var mandate = entry.MandateTitle is { } title
            ? new MandateClaim(entry.GivenName, entry.FamilyName, position.OrganizationName, title,
                position.StartsAt, position.EndsAt, EmployerAlias: entry.EmployerAlias,
                RequireDenominationChange: entry.RequireDenominationChange)
            : null;
        if (entry.Discovery is { } discovery && mandate is not null)
            return await DiscoverMandatePairAsync(client, mandate, discovery.From, discovery.Through, discovery.Siren,
                observation, token);

        if (entry.Primary is not { } primaryReference)
            return null;

        if (entry.Supporting is not { } reference)
            return mandate is null ? null
                : await DiscoverMandateProofAsync(client, mandate, primaryReference, lastDate, observation, token);

        var notices = await BodaccNotices.ReadAsync(client, primaryReference.Id, reference.Id, token);
        if (notices is null)
            return null;

        var primary = notices.Single(notice => notice.Id == primaryReference.Id);
        var supporting = notices.Single(notice => notice.Id == reference.Id);
        var company = ReadCompany(primary, primaryReference);
        var corroboratingCompany = ReadCompany(supporting, reference);
        if (company is null || corroboratingCompany is null)
            return null;

        if (mandate is not null)
        {
            var attestation = VerifyMandate(mandate, supporting, company, corroboratingCompany,
                primaryReference, reference, observedAt);
            if (attestation is not null && !SameDesignation(company.LegalForm, corroboratingCompany.LegalForm) &&
                !await BodaccNotices.NoCorrectionAsync(client, [primaryReference.Id, reference.Id], primaryReference.PublishedAt,
                    DateOnly.FromDateTime(observation.UtcDateTime), token))
                return null;

            return attestation;
        }

        return NamesEmployer(position.OrganizationName, company, entry.EmployerAlias)
            ? VerifyRepresentation(entry, company, corroboratingCompany, primaryReference, reference, observedAt) : null;
    }

    private static async Task<BiographyOrganizationAttestation?> DiscoverMandateProofAsync(HttpClient client,
        MandateClaim mandate, BodaccReference primaryReference, DateOnly lastDate,
        DateTimeOffset observation, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.bodacc.discover");
        var notices = await BodaccNotices.DiscoverBySirenAsync(client, primaryReference.Siren, primaryReference.PublishedAt,
            lastDate, token);
        activity?.SetTag("bodacc.notices", notices.Length);
        var primary = notices.SingleOrDefault(notice => notice.Id == primaryReference.Id);
        if (primary is null || ReadCompany(primary, primaryReference) is not { } company)
        {
            activity?.SetTag("bodacc.outcome", "unverified-primary");
            return null;
        }

        BiographyOrganizationAttestation? resolved = null;
        foreach (var notice in notices.Where(notice => notice.Id != primaryReference.Id))
        {
            if (notice.PublishedAt < primaryReference.PublishedAt || notice.PublishedAt > lastDate ||
                BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company is not { } other ||
                DiscoveredReference(notice, other, primaryReference.Siren, company.Name) is not { } reference)
                continue;

            if (DepartingMandate(other.Administration, mandate))
                return null;

            var candidate = VerifyMandate(mandate, notice, company, other, primaryReference, reference,
                observation.ToString("O"));
            if (candidate is null)
                continue;
            if (resolved is not null)
            {
                activity?.SetTag("bodacc.outcome", "ambiguous");
                return null;
            }
            resolved = candidate;
        }

        if (resolved is not null)
        {
            var ids = resolved.Sources.Select(evidence => evidence.Document.ExternalId).ToArray();
            if (!await BodaccNotices.NoCorrectionAsync(client, ids, primaryReference.PublishedAt,
                DateOnly.FromDateTime(observation.UtcDateTime), token))
            {
                activity?.SetTag("bodacc.outcome", "correction-unverified");
                return null;
            }
        }

        activity?.SetTag("bodacc.outcome", resolved is null ? "no-match" : "confirmed");
        return resolved;
    }

    private static BodaccCompany? ReadCompany(BodaccNotice notice, BodaccReference reference)
    {
        var company = BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company;
        return company is not null && MatchesRegistration(notice, reference, company) ? company : null;
    }

    private static BiographyOrganizationAttestation? VerifyRepresentation(BodaccCorroboration entry, BodaccCompany company,
        BodaccCompany other, BodaccReference primary, BodaccReference reference, string observedAt)
    {
        var representedName = $" {primary.Name} ";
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
        return new BiographyOrganizationAttestation(primary.Siren,
        [
            Evidence(primary, observedAt, "official-act",
                new { name = primary.Name, siren = primary.Siren, personType = LegalPerson, registeredOffice = companyOffice }, false),
            Evidence(reference, observedAt, "administrative", new
            {
                name = reference.Name, siren = reference.Siren, personType = LegalPerson,
                legalForm = other.LegalForm, representation = excerpt, registeredOffice = corroboratingOffice
            }, false)
        ]);
    }
}

internal sealed record BodaccCorroboration(string NoticeId, Uri NoticeUrl, string GivenName, string FamilyName, string PositionId,
    string OrganizationId, string OrganizationName, string PositionTitle, BodaccReference? Primary = null, BodaccReference? Supporting = null,
    string? MandateTitle = null, string? RepresentationRole = null, BodaccEmployerAlias? EmployerAlias = null,
    DateOnly? SupportingThrough = null, bool RequireDenominationChange = false, BodaccMandateDiscovery? Discovery = null);

internal sealed record BodaccMandateDiscovery(DateOnly From, DateOnly Through, string? Siren = null,
    Uri? SirenSource = null, string? SirenLocator = null);
