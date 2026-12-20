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
    private static readonly JsonSerializerOptions EvidenceFactsJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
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
        BodaccCorroboration entry, BiographyNotice biography, BiographyPosition position, CancellationToken token,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read = null,
        Action<string>? reportCorrection = null)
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
            return (await DiscoverMandatePairAsync(client, mandate, discovery.From, discovery.Through, discovery.Siren,
                observation, token, read, reportCorrection)).Attestation;

        if (entry.Primary is not { } primaryReference)
            return null;

        if (entry.Supporting is not { } reference)
            return mandate is null ? null
                : await DiscoverMandateProofAsync(client, mandate, primaryReference, lastDate, observation, token, read, reportCorrection);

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
            MandateMention? first = null;
            MandateMention? second = null;
            if (read is not null)
            {
                var left = ReadAdministrationFacts(await read(primary, company, token), mandate, primaryReference.PublishedAt);
                var right = ReadAdministrationFacts(await read(supporting, corroboratingCompany, token), mandate, reference.PublishedAt);
                if (left.Departure || right.Departure || left.Invalid || right.Invalid || left.Mention is null || right.Mention is null)
                    return null;
                (first, second) = (left.Mention, right.Mention);
            }
            var attestation = VerifyMandate(mandate, supporting, company, corroboratingCompany,
                primaryReference, reference, observedAt, first, second);
            if (attestation is not null && (read is not null || !SameDesignation(company.LegalForm, corroboratingCompany.LegalForm)) &&
                !await BodaccNotices.NoCorrectionAsync(client, [primaryReference.Id, reference.Id], primaryReference.PublishedAt,
                    DateOnly.FromDateTime(observation.UtcDateTime), token, requireComplete: read is not null, reportCorrection: reportCorrection))
                return null;

            return attestation;
        }

        MandateMention? selectedRepresentation = null;
        if (read is not null)
        {
            var representation = new MandateClaim(entry.GivenName, entry.FamilyName, position.OrganizationName,
                entry.RepresentationRole!, position.StartsAt, position.EndsAt);
            var witness = ReadAdministrationFacts(await read(supporting, corroboratingCompany, token), representation, reference.PublishedAt,
                representedOrganization: primaryReference.Name);
            if (witness is not { Departure: false, Invalid: false, Mention: not null } ||
                !await BodaccNotices.NoCorrectionAsync(client, [primaryReference.Id, reference.Id], primaryReference.PublishedAt,
                    DateOnly.FromDateTime(observation.UtcDateTime), token, requireComplete: true, reportCorrection: reportCorrection))
                return null;
            selectedRepresentation = witness.Mention;
        }
        return NamesEmployer(position.OrganizationName, company, entry.EmployerAlias)
            ? VerifyRepresentation(entry, company, corroboratingCompany, primaryReference, reference, observedAt, selectedRepresentation) : null;
    }

    public static async Task<BiographyOrganizationAttestation?> ObserveMandateAsync(HttpClient client, TimeProvider clock,
        string givenName, string familyName, string organizationName, string mandateTitle, DateOnly from, DateOnly through,
        string declaredStart, string declaredEnd, CancellationToken token) =>
        (await ObserveDeclaredMandateAsync(client, clock, givenName, familyName, organizationName, mandateTitle,
            from, through, declaredStart, declaredEnd, token)).Attestation;

    internal static Task<(BiographyOrganizationAttestation? Attestation, string? EndedSiren)> CheckMandateAsync(
        HttpClient client, TimeProvider clock, string givenName, string familyName, string organizationName,
        string mandateTitle, DateOnly from, DateOnly through, string declaredStart, string declaredEnd,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>> read,
        Action<string> reportCorrection, CancellationToken token) =>
        ObserveDeclaredMandateAsync(client, clock, givenName, familyName, organizationName, mandateTitle,
            from, through, declaredStart, declaredEnd, token, read, reportCorrection);

    private static async Task<(BiographyOrganizationAttestation? Attestation, string? EndedSiren)> ObserveDeclaredMandateAsync(
        HttpClient client, TimeProvider clock, string givenName, string familyName, string organizationName,
        string mandateTitle, DateOnly from, DateOnly through, string declaredStart, string declaredEnd, CancellationToken token,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read = null,
        Action<string>? reportCorrection = null)
    {
        var observation = clock.GetUtcNow();
        if (from == default || from >= through || through > DateOnly.FromDateTime(observation.UtcDateTime) ||
            string.IsNullOrWhiteSpace(givenName) || string.IsNullOrWhiteSpace(familyName) ||
            string.IsNullOrWhiteSpace(organizationName) || string.IsNullOrWhiteSpace(mandateTitle) ||
            declaredStart.Length is not (4 or 7 or 10) || declaredEnd.Length is not (4 or 7 or 10) ||
            !WithinPeriod(from, declaredStart, declaredEnd) || !WithinPeriod(through, declaredStart, declaredEnd))
            return default;

        var mandate = new MandateClaim(givenName, familyName, organizationName, mandateTitle,
            declaredStart, declaredEnd, FromDeclaration: true);
        try
        {
            return await DiscoverMandatePairAsync(client, mandate, from, through, null, observation, token, read, reportCorrection);
        }
        catch (JsonException)
        {
            throw new BodaccHistoryIncompleteException();
        }
    }

    private static async Task<BiographyOrganizationAttestation?> DiscoverMandateProofAsync(HttpClient client,
        MandateClaim mandate, BodaccReference primaryReference, DateOnly lastDate,
        DateTimeOffset observation, CancellationToken token,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read = null,
        Action<string>? reportCorrection = null)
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

        MandateMention? selectedPrimary = null;
        if (read is not null)
        {
            var witness = ReadAdministrationFacts(await read(primary, company, token), mandate, primaryReference.PublishedAt);
            if (witness is not { Departure: false, Invalid: false, Mention: not null })
                return null;
            selectedPrimary = witness.Mention;
        }
        BiographyOrganizationAttestation? resolved = null;
        foreach (var notice in notices.Where(notice => notice.Id != primaryReference.Id))
        {
            if (notice.PublishedAt < primaryReference.PublishedAt || notice.PublishedAt > lastDate ||
                BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company is not { } other ||
                DiscoveredReference(notice, other, primaryReference.Siren, company.Name) is not { } reference)
                continue;

            MandateMention? selectedOther = null;
            if (read is not null && !string.IsNullOrWhiteSpace(other.Administration))
            {
                var findings = await read(notice, other, token);
                if (findings.Length == 0)
                    return null;
                var witness = ReadAdministrationFacts(findings, mandate, reference.PublishedAt);
                if (witness.Departure || witness.Invalid)
                    return null;
                if (witness.Mention is null)
                    continue;
                selectedOther = witness.Mention;
            }
            else if (read is not null)
                continue;
            else if (DepartingMandate(other.Administration, mandate))
                return null;

            var candidate = VerifyMandate(mandate, notice, company, other, primaryReference, reference,
                observation.ToString("O"), selectedPrimary, selectedOther);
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
                DateOnly.FromDateTime(observation.UtcDateTime), token, requireComplete: read is not null, reportCorrection: reportCorrection))
            {
                activity?.SetTag("bodacc.outcome", "correction-unverified");
                return null;
            }
        }

        activity?.SetTag("bodacc.outcome", resolved is null ? "no-match" : "confirmed");
        return resolved;
    }

    private static async Task<(BiographyOrganizationAttestation? Attestation, string? EndedSiren)> DiscoverMandatePairAsync(HttpClient client,
        MandateClaim mandate, DateOnly from, DateOnly through, string? knownSiren,
        DateTimeOffset observation, CancellationToken token,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read = null,
        Action<string>? reportCorrection = null)
    {
        var siren = knownSiren ?? await FindMandateSirenAsync(client, mandate, from, through, token, fromRegistration: read is not null);
        if (siren is null)
            return default;

        var notices = await BodaccNotices.DiscoverBySirenAsync(client, siren, from, through, token,
            requireComplete: mandate.FromDeclaration || read is not null, includeRadiations: read is not null);
        var history = new List<(BodaccNotice Notice, BodaccCompany Company, DateOnly PublishedAt)>();
        var relevantIds = new List<string>();
        var firstRelevantDate = through;
        foreach (var notice in notices)
        {
            if (notice.PublishedAt is not { } date || date < from || date > through ||
                ReadHistoryCompany(notice, mandate.FromDeclaration) is not { } company)
            {
                if (mandate.FromDeclaration)
                    throw new BodaccHistoryIncompleteException();
                return default;
            }

            if (read is not null)
            {
                if (DiscoveredReference(notice, company, siren, includeRadiation: true) is not { } reference)
                    throw new BodaccHistoryIncompleteException();
                if (notice.Family == "radiation" || !string.IsNullOrWhiteSpace(company.Administration))
                {
                    relevantIds.Add(reference.Id);
                    firstRelevantDate = date < firstRelevantDate ? date : firstRelevantDate;
                }
            }
            history.Add((notice, company, date));
        }

        var today = DateOnly.FromDateTime(observation.UtcDateTime);
        var corrected = new HashSet<string>(StringComparer.Ordinal);
        if (relevantIds.Count > 0 && !await BodaccNotices.NoCorrectionAsync(client, relevantIds.ToArray(),
                firstRelevantDate, today, token, requireComplete: true, reportCorrection: id =>
                {
                    corrected.Add(id);
                    reportCorrection?.Invoke(id);
                }) && corrected.Count == 0)
            return default;

        var candidates = new List<(BodaccNotice Notice, BodaccCompany Company, DateOnly PublishedAt, MandateMention Role)>();
        var explicitEnd = false;
        var ambiguous = false;
        foreach (var (notice, company, date) in history)
        {
            if (notice.Id is { } id && corrected.Contains(id))
                continue;
            if (notice.Family == "radiation")
            {
                if (BodaccNotices.ReadRequiredEmbedded<BodaccRadiation>(notice.Radiation).LegalPerson != "O")
                    throw new BodaccHistoryIncompleteException();
                explicitEnd = true;
                continue;
            }

            var selectedReading = read is not null && !mandate.FromDeclaration;
            var transition = mandate.FromDeclaration ? DeclaredMandateTransition(company.Administration, mandate) : default;
            explicitEnd |= transition.Departure || !selectedReading && DepartingMandateEntry(company.Administration, mandate);
            ambiguous |= transition.AnotherHolder;

            var invalidClaim = false;
            var role = selectedReading ? null : ReadMandate(company.Administration, mandate, date, out invalidClaim, rejectAnotherHolder: true);
            var facts = read is not null && !string.IsNullOrWhiteSpace(company.Administration)
                ? await read(notice, company, token) : [];
            if (selectedReading && !string.IsNullOrWhiteSpace(company.Administration) && facts.Length == 0)
                return default;
            if (facts.Length > 0)
            {
                var normalized = ReadAdministrationFacts(facts, mandate, date);
                explicitEnd |= normalized.Departure;
                invalidClaim |= normalized.Invalid || !CompatibleMentions(role, normalized.Mention);
                if (normalized.Mention is { } mention &&
                    (role is null || role.Start is null && mention.Start is not null ||
                     role.Modification is null && mention.Modification is not null))
                    role = mention with
                    {
                        Start = role?.Start ?? mention.Start,
                        Modification = role?.Modification ?? mention.Modification,
                        AdditionalAnchor = role is not null && role.Excerpt != mention.Excerpt &&
                            (role.Start is not null && mention.Start is null ||
                             role.Modification is not null && mention.Modification is null) ? role.Excerpt : null
                    };
            }
            ambiguous |= invalidClaim;

            if (role is not null)
            {
                if (mandate.FromDeclaration && DiscoveredReference(notice, company, siren) is null)
                    ambiguous = true;
                candidates.Add((notice, company, date, role));
            }
        }

        if (explicitEnd || ambiguous)
            return (null, explicitEnd ? siren : null);

        candidates.Sort((left, right) => left.PublishedAt.CompareTo(right.PublishedAt));
        if (candidates.Count < 2 || !mandate.FromDeclaration && candidates.Count != 2)
            return default;

        var first = candidates[^2];
        var second = candidates[^1];
        if (mandate.FromDeclaration &&
            (candidates.Any(candidate => !SameHolderName(candidate.Role.Holder, second.Role.Holder)) ||
             candidates.Select(candidate => candidate.PublishedAt).Distinct().Count() != candidates.Count ||
             candidates.Count > 2 && !ConsistentRepeatedMandates(
                 candidates.Select(candidate => (candidate.Company, candidate.Role)), candidates[0].PublishedAt)))
            return default;

        if (first.PublishedAt == second.PublishedAt ||
            DiscoveredReference(first.Notice, first.Company, siren) is not { } primary ||
            DiscoveredReference(second.Notice, second.Company, siren, first.Company.Name) is not { } supporting)
            return default;

        var resolved = VerifyMandate(mandate, second.Notice, first.Company, second.Company, primary, supporting,
            observation.ToString("O"), first.Role, second.Role);
        if (resolved is null || read is null && !await BodaccNotices.NoCorrectionAsync(client, [primary.Id, supporting.Id],
                primary.PublishedAt, today, token, requireComplete: mandate.FromDeclaration))
            return default;
        return (resolved, null);
    }

    private static bool ConsistentRepeatedMandates(IEnumerable<(BodaccCompany Company, MandateMention Role)> candidates,
        DateOnly firstPublication)
    {
        var first = candidates.First();
        DateOnly? start = null;
        DateOnly? modification = null;
        foreach (var (company, role) in candidates)
        {
            if (company.Name != first.Company.Name || !SameDesignation(company.LegalForm, first.Company.LegalForm) ||
                start is { } knownStart && role.Start is { } nextStart && knownStart != nextStart ||
                role.Start > firstPublication || role.Modification < modification)
                return false;

            start ??= role.Start;
            modification = role.Modification ?? modification;
        }

        return start is null || candidates.All(candidate => candidate.Role.Modification is not { } date || date >= start);
    }

    // The name search only selects a SIREN. The full history for the requested period is checked by SIREN.
    private static async Task<string?> FindMandateSirenAsync(HttpClient client, MandateClaim mandate, DateOnly from,
        DateOnly through, CancellationToken token, bool fromRegistration)
    {
        var designation = mandate.EmployerAlias?.RegisteredName ?? mandate.OrganizationName;
        var designations = mandate.DeclaredSaBaseName is { } baseName ? new[] { designation, baseName } : [designation];
        string? legalSiren = null;
        string? found = null;
        foreach (var name in designations)
        {
            var notices = await BodaccNotices.DiscoverByNameAsync(client, name, from, through, token,
                requireComplete: mandate.FromDeclaration);
            foreach (var notice in notices)
            {
                if (notice.PublishedAt is not { } date || date < from || date > through ||
                    ReadHistoryCompany(notice, mandate.FromDeclaration) is not { } company)
                {
                    if (mandate.FromDeclaration)
                        throw new BodaccHistoryIncompleteException();
                    return null;
                }

                if (!SameDesignation(name, company.Name) || mandate.FromDeclaration && !mandate.NamesCompany(company))
                    continue;

                var siren = company.Registration?.Identifier?.Replace(" ", "");
                if (mandate.FromDeclaration)
                {
                    if (siren is null || DiscoveredReference(notice, company, siren) is null)
                        throw new BodaccHistoryIncompleteException();
                    if (legalSiren is not null && legalSiren != siren)
                        return null;
                    legalSiren = siren;
                    if (fromRegistration)
                        continue;
                }

                var role = ReadMandate(company.Administration, mandate, date, out var invalidClaim);
                if (invalidClaim)
                    return null;
                if (role is null)
                    continue;

                if (siren is null || DiscoveredReference(notice, company, siren) is null || (found is not null && found != siren))
                    return null;
                found = siren;
            }
        }

        return fromRegistration ? legalSiren : found;
    }

    private static BodaccCompany? ReadHistoryCompany(BodaccNotice notice, bool requireComplete) => requireComplete
        ? BodaccNotices.ReadRequiredEmbedded<BodaccPeople>(notice.People).Company ?? throw new BodaccHistoryIncompleteException()
        : BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company;

    private static BodaccReference? DiscoveredReference(BodaccNotice notice, BodaccCompany company, string siren,
        string? precedingName = null, bool includeRadiation = false)
    {
        if (notice is not { Id: { } id, PublishedAt: { } date } || company.Name is not { } name)
            return null;

        var reference = new BodaccReference(id, date, siren, name, $"Avis BODACC concernant {name}",
            "registre et listepersonnes $.personne.numeroImmatriculation.numeroIdentification, $.personne.denomination, "
            + "$.personne.formeJuridique, $.personne.administration"
            + (precedingName is not null && precedingName != name ? " ; modificationsgenerales $.descriptif" : ""));
        return ValidReference(reference) && MatchesRegistration(notice, reference, company, includeRadiation) ? reference : null;
    }

    private static BodaccCompany? ReadCompany(BodaccNotice notice, BodaccReference reference)
    {
        var company = BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company;
        return company is not null && MatchesRegistration(notice, reference, company) ? company : null;
    }

    private static bool MatchesRegistration(BodaccNotice notice, BodaccReference reference, BodaccCompany company,
        bool includeRadiation = false) =>
        notice is { Type: "annonce", Registry.Length: > 0 } &&
        (notice.Family is "creation" or "modification" || includeRadiation && notice.Family == "radiation") &&
        notice.PublishedAt == reference.PublishedAt && notice.Registry.All(number => SameSiren(number, reference.Siren)) &&
        company.Type == LegalPerson && company.Name == reference.Name &&
        SameSiren(company.Registration?.Identifier, reference.Siren) &&
        (reference.LegalForm is null || company.LegalForm == reference.LegalForm);

    private static bool SameSiren(string? value, string siren) => value?.Replace(" ", "") == siren;

    private static bool SameDesignation(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        CultureInfo.GetCultureInfo("fr-FR").CompareInfo.Compare(left.Trim(), right.Trim(),
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    private static bool NamesEmployer(string designation, BodaccCompany company, BodaccEmployerAlias? reviewedAlias) =>
        SameDesignation(designation, company.Name) || SameDesignation(designation, company.CommercialName) ||
        reviewedAlias is { } alias && SameDesignation(designation, alias.Designation) &&
            SameDesignation(company.Name, alias.RegisteredName);

    private static BiographyOrganizationAttestation? VerifyMandate(MandateClaim mandate,
        BodaccNotice supporting, BodaccCompany company, BodaccCompany other, BodaccReference primary, BodaccReference reference,
        string observedAt, MandateMention? firstRole = null, MandateMention? secondRole = null)
    {
        if (firstRole is null || secondRole is null)
        {
            if (DepartingMandate(company.Administration, mandate) || DepartingMandate(other.Administration, mandate))
                return null;
            firstRole = ReadMandate(company.Administration, mandate, primary.PublishedAt, out _);
            secondRole = ReadMandate(other.Administration, mandate, reference.PublishedAt, out _);
        }
        if (firstRole is null || secondRole is null || primary.Id == reference.Id || primary.Siren != reference.Siren ||
            firstRole.Start is { } firstStart && secondRole.Start is { } secondStart && firstStart != secondStart ||
            firstRole.Modification > secondRole.Modification)
            return null;

        var start = firstRole.Start ?? secondRole.Start;
        if (start > primary.PublishedAt || firstRole.Modification < start || secondRole.Modification < start ||
            string.IsNullOrWhiteSpace(company.LegalForm) || string.IsNullOrWhiteSpace(other.LegalForm))
            return null;

        if (!mandate.NamesCompany(company) && !mandate.NamesCompany(other))
            return null;

        var renamed = company.Name != other.Name;
        var transformed = !SameDesignation(company.LegalForm, other.LegalForm);
        var modification = (renamed || transformed) && supporting.Family == "modification"
            ? BodaccNotices.ReadEmbedded<BodaccModification>(supporting.Modifications) : null;
        if (mandate.RequireDenominationChange && !renamed || renamed && modification?.Changes("la dénomination") != true)
            return null;

        var evidencedRole = MandateRoleFact(mandate, secondRole);
        var facts = MandateFacts(reference, other, evidencedRole);
        if (transformed)
        {
            if (modification?.TransformsTo(other.LegalForm) != true || primary.PublishedAt >= reference.PublishedAt ||
                modification.EffectiveAt <= primary.PublishedAt || modification.EffectiveAt > reference.PublishedAt)
                return null;

            var locator = reference.Locator.Contains("$.descriptif", StringComparison.Ordinal)
                ? reference.Locator : reference.Locator + " ; modificationsgenerales $.descriptif";
            reference = reference with
            {
                Locator = modification.EffectiveAt is null ? locator : locator + " ; modificationsgenerales $.dateEffet"
            };
            facts = new
            {
                name = reference.Name,
                siren = reference.Siren,
                personType = LegalPerson,
                previousLegalForm = company.LegalForm,
                legalForm = other.LegalForm,
                role = evidencedRole,
                modification = "Transformation de la forme juridique",
                noticeEffectiveAt = modification.EffectiveAt
            };
        }
        else if (renamed)
        {
            facts = new
            {
                name = reference.Name,
                siren = reference.Siren,
                personType = LegalPerson,
                legalForm = other.LegalForm,
                role = evidencedRole,
                modification = NameChange
            };
        }

        return new BiographyOrganizationAttestation(primary.Siren,
        [
            Evidence(primary, observedAt, "official-act", MandateFacts(primary, company, MandateRoleFact(mandate, firstRole)),
                true, mandate.FromDeclaration || firstRole.Reading is not null ? firstRole : null),
            Evidence(reference, observedAt, "administrative", facts, true,
                mandate.FromDeclaration || secondRole.Reading is not null ? secondRole : null)
        ]);
    }

    private static object MandateFacts(BodaccReference reference, BodaccCompany company, object role) =>
        new { name = reference.Name, siren = reference.Siren, personType = LegalPerson, legalForm = company.LegalForm, role };

    private static object MandateRoleFact(MandateClaim mandate, MandateMention role) => role.Reading is not null
        ? new { title = mandate.Title, holder = role.Holder, startedOn = role.Start, modifiedOn = role.Modification }
        : role.Excerpt;

    private static bool DepartingMandate(string? administration, MandateClaim mandate)
    {
        var transition = mandate.FromDeclaration ? DeclaredMandateTransition(administration, mandate) : default;
        return transition.Departure || transition.AnotherHolder || DepartingMandateEntry(administration, mandate);
    }

    private static bool DepartingMandateEntry(string? administration, MandateClaim mandate) =>
        AdministrationEntries(administration, mandate.FromDeclaration).Any(entry =>
            entry.Split(" : ", 2, StringSplitOptions.None) is [var description, var holder] &&
            DepartureRole().IsMatch(description) &&
            (mandate.FromDeclaration
                ? IncludesDeclaredRole(DepartureRole().Replace(description, ""), mandate.Title)
                : DepartureRole().Replace(description, "").Split(',').Any(role =>
                    mandate.Title.Split(',').Any(evidencedRole => MatchesDepartingTitle(role, evidencedRole)))) &&
            (NamesDepartureHolder(holder, mandate.FamilyName, mandate.GivenName) ||
                mandate.FromDeclaration && ReadDeclaredHolder(holder, mandate) is not null));

    private static (bool Departure, bool AnotherHolder) DeclaredMandateTransition(string? administration, MandateClaim mandate)
    {
        var departure = false;
        var anotherHolder = false;
        foreach (var statement in AdministrationSeparator().Split(administration ?? ""))
        {
            if (MandateTransition().Match(statement) is not { Success: true } change ||
                !IncludesDeclaredRole(statement[(change.Index + change.Length)..], mandate.Title))
                continue;

            var holder = statement[..change.Index].Trim();
            var namesHolder = TransitionNamesHolder(holder, mandate);
            departure |= namesHolder && change.Groups["departure"].Success;
            anotherHolder |= !namesHolder && !change.Groups["departure"].Success;
        }

        return (departure, anotherHolder);
    }

    private static bool TransitionNamesHolder(string holder, MandateClaim mandate)
    {
        var names = UsageNameField().Split(holder);
        var birthName = names[0].Trim();
        if (ReadDeclaredHolder(birthName, mandate) is not null ||
            birthName.StartsWith($"{mandate.FamilyName} {mandate.GivenName} ", StringComparison.OrdinalIgnoreCase))
            return true;

        // A usage surname identifies the holder only with the full declared given-name segment.
        return names is [_, var usageName] && SameHolderName(usageName, mandate.FamilyName) &&
            $" {birthName} ".Contains($" {mandate.GivenName} ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesDepartingTitle(string role, string evidencedRole) =>
        SameDesignation(role, evidencedRole) ||
        CombinedChairAndDirector().Match(evidencedRole.Trim()) is { Success: true } combined &&
        (SameDesignation(role, combined.Groups[1].Value) || SameDesignation(role, combined.Groups[2].Value));

    private static bool NamesDepartureHolder(string holder, string familyName, string givenName) =>
        holder.Split(',', StringSplitOptions.TrimEntries) switch
        {
            [var fullName] => SameHolderName(fullName, $"{familyName} {givenName}"),
            [var family, var given] => SameHolderName(given, givenName) && SameHolderName(family, familyName),
            [var family, var usage, var given] when UsageName().Match(usage) is { Success: true } match =>
                SameHolderName(given, givenName) &&
                (SameHolderName(family, familyName) || SameHolderName(match.Groups[1].Value, familyName)),
            _ => false
        };

    private static bool SameHolderName(string left, string right) =>
        string.Equals(left.Trim().Normalize(), right.Trim().Normalize(), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> AdministrationEntries(string? administration, bool readInlineTitles = false)
    {
        foreach (var block in AdministrationSeparator().Split(administration ?? ""))
        {
            var firstHolder = block.IndexOf(" : ", StringComparison.Ordinal);
            if (firstHolder < 0)
                continue;

            if (readInlineTitles)
            {
                var start = 0;
                foreach (Match separator in InlineAdministrationTitle().Matches(block, firstHolder + 3))
                {
                    yield return block[start..separator.Index].Trim().TrimEnd(',').TrimEnd();
                    start = separator.Index + separator.Length;
                }
                yield return block[start..].Trim();
            }
            else
                foreach (var entry in SplitAdministrationFields(block))
                    yield return entry;
        }
    }

    private static IEnumerable<string> SplitAdministrationFields(string block)
    {
        var firstHolder = block.IndexOf(" : ", StringComparison.Ordinal);
        if (firstHolder < 0)
            yield break;

        var start = 0;
        foreach (Match separator in AdministrationFieldSeparator().Matches(block, firstHolder + 3))
        {
            yield return block[start..separator.Index].Trim();
            start = separator.Groups[1].Index;
        }
        yield return block[start..].Trim();
    }

    private const string StartMarker = " en fonction le ";
    private const string ModificationMarker = " modification le ";

    private static MandateMention? ReadMandate(string? administration, MandateClaim mandate, DateOnly publishedAt,
        out bool invalidClaim, bool rejectAnotherHolder = false)
    {
        invalidClaim = false;
        if (DepartureRole().IsMatch(mandate.Title))
            return null;

        if (mandate.FromDeclaration)
            return ReadDeclaredMandate(administration, mandate, publishedAt, rejectAnotherHolder, out invalidClaim);

        string[] labels =
        [
            $"{mandate.Title} : {mandate.FamilyName} {mandate.GivenName}",
            $"{mandate.Title} : {mandate.FamilyName}, {mandate.GivenName}"
        ];
        var matching = AdministrationEntries(administration).Select(entry => (Entry: entry, Label: labels.FirstOrDefault(label =>
            entry.Equals(label, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(label + ModificationMarker, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(label + StartMarker, StringComparison.OrdinalIgnoreCase))))
            .Where(match => match.Label is not null).ToArray();
        if (matching is not [(var excerpt, { } label)])
        {
            invalidClaim = matching.Length > 0;
            return null;
        }
        return ReadMandateDate(excerpt, "", excerpt[label.Length..], mandate, publishedAt, out invalidClaim);
    }

    private static MandateMention? ReadDeclaredMandate(string? administration, MandateClaim mandate, DateOnly publishedAt,
        bool rejectAnotherHolder, out bool invalidClaim)
    {
        invalidClaim = false;
        MandateMention? mention = null;
        foreach (var entry in AdministrationEntries(administration, readInlineTitles: true))
        {
            if (entry.Split(" : ", 2, StringSplitOptions.None) is not [var title, var text] ||
                !IncludesDeclaredRole(title, mandate.Title))
                continue;

            var startIndex = text.IndexOf(StartMarker, StringComparison.OrdinalIgnoreCase);
            var index = startIndex >= 0 ? startIndex : text.IndexOf(ModificationMarker, StringComparison.OrdinalIgnoreCase);
            var holderText = index >= 0 ? text[..index] : text;
            var holder = ReadDeclaredHolder(holderText, mandate);
            if (holder is null && !rejectAnotherHolder)
                continue;
            if (holder is null)
            {
                invalidClaim = true;
                return null;
            }
            if (!SameDeclaredTitle(title, mandate.Title))
                continue;
            if (mention is not null)
            {
                invalidClaim = true;
                return null;
            }

            mention = ReadMandateDate(entry, holder, index >= 0 ? text[index..] : "", mandate, publishedAt, out invalidClaim);
            if (invalidClaim)
                return null;
        }
        return mention;
    }

    private static (MandateMention? Mention, bool Departure, bool Invalid) ReadAdministrationFacts(
        BodaccAdministrationFact[] facts, MandateClaim mandate, DateOnly publishedAt, string? representedOrganization = null)
    {
        MandateMention? mention = null;
        var departure = false;
        var invalid = false;
        foreach (var fact in facts)
        {
            if (!IncludesDeclaredRole(fact.Role, mandate.Title) || representedOrganization is not null && fact.Holder != representedOrganization)
                continue;

            var person = representedOrganization is null
                ? fact.Representative is null ? fact.Holder : null
                : fact.Representative;
            var holder = person is null ? null : ReadDeclaredHolder(person, mandate);
            var anchored = fact.Anchor.Contains(fact.Holder, StringComparison.OrdinalIgnoreCase) &&
                fact.Anchor.Contains(fact.Role, StringComparison.OrdinalIgnoreCase) &&
                (fact.Representative is null || fact.Anchor.Contains(fact.Representative, StringComparison.OrdinalIgnoreCase));
            if (fact.Status == "departure")
            {
                departure |= (holder is not null || representedOrganization is not null) && anchored &&
                    WithinNoticePeriod(fact.EndDate, mandate, publishedAt) && WithinNoticePeriod(fact.EffectiveDate, mandate, publishedAt);
                continue;
            }

            if (holder is null || !anchored || fact.EndDate is not null)
            {
                invalid = true;
                continue;
            }
            if (!SameDeclaredTitle(fact.Role, mandate.Title))
                continue;

            var start = fact.StartDate ?? (fact.Status == "appointment" ? fact.EffectiveDate : null);
            if (mention is not null || !WithinNoticePeriod(start, mandate, publishedAt) ||
                !WithinNoticePeriod(fact.ModificationDate, mandate, publishedAt) ||
                !WithinNoticePeriod(fact.EffectiveDate, mandate, publishedAt) ||
                fact.Status == "appointment" && fact.StartDate is { } declared && fact.EffectiveDate is { } effective && declared != effective)
            {
                invalid = true;
                continue;
            }

            mention = new MandateMention(fact.Anchor, holder, start, fact.ModificationDate, Reading: fact);
        }
        return (mention, departure, invalid);
    }

    private static bool WithinNoticePeriod(DateOnly? date, MandateClaim mandate, DateOnly publishedAt) =>
        date is null || date.Value <= publishedAt && WithinPeriod(date.Value, mandate.StartsAt, mandate.EndsAt);

    private static bool CompatibleMentions(MandateMention? local, MandateMention? normalized) =>
        local is null || normalized is null ||
        SameHolderName(local.Holder, normalized.Holder) &&
        (local.Start is null || normalized.Start is null || local.Start == normalized.Start) &&
        (local.Modification is null || normalized.Modification is null || local.Modification == normalized.Modification);

    private static string? ReadDeclaredHolder(string text, MandateClaim mandate)
    {
        if (ReadExactHolder(text, mandate) is { } exact)
            return exact;

        if (text.Split(',', StringSplitOptions.TrimEntries) is [var family, var usage, var given] &&
            UsageName().Match(usage) is { Success: true } match && SameHolderName(given, mandate.GivenName) &&
            (SameHolderName(family, mandate.FamilyName) || SameHolderName(match.Groups[1].Value, mandate.FamilyName)))
            return SameHolderName(family, mandate.FamilyName) ? $"{mandate.FamilyName}, {mandate.GivenName}" : text.Trim().Normalize();

        if (UsageNameField().Split(text) is [var birthName, var usageName])
        {
            if (ReadExactHolder(birthName.TrimEnd().TrimEnd(','), mandate) is { } birthHolder)
                return birthHolder;
            if (SameHolderName(usageName, mandate.FamilyName) &&
                $" {birthName.Trim()} ".Contains($" {mandate.GivenName} ", StringComparison.OrdinalIgnoreCase))
                return text.Trim().Normalize();
        }
        return null;
    }

    private static string? ReadExactHolder(string text, MandateClaim mandate)
    {
        if (SameHolderName(text, $"{mandate.GivenName} {mandate.FamilyName}"))
            return $"{mandate.FamilyName}, {mandate.GivenName}";

        string[] labels = [$"{mandate.FamilyName} {mandate.GivenName}", $"{mandate.FamilyName}, {mandate.GivenName}"];
        foreach (var label in labels)
        {
            if (SameHolderName(text, label))
                return $"{mandate.FamilyName}, {mandate.GivenName}";
            if (!text.StartsWith(label + ",", StringComparison.OrdinalIgnoreCase))
                continue;

            var additionalNames = text[(label.Length + 1)..].Split(',', StringSplitOptions.TrimEntries);
            if (additionalNames.All(name => AdditionalGivenName().IsMatch(name.Normalize())))
                return $"{mandate.FamilyName}, {mandate.GivenName}, {string.Join(", ", additionalNames)}";
        }
        return null;
    }

    private static bool SameDeclaredTitle(string left, string right) =>
        SameDesignation(left.Replace('’', '\''), right.Replace('’', '\''));

    private static bool IncludesDeclaredRole(string reported, string declared)
    {
        if (SameDeclaredTitle(reported, declared))
            return true;

        var fragments = CombinedChairAndDirector().Match(reported.Trim()) is { Success: true } combined
            ? new[] { combined.Groups[1].Value, combined.Groups[2].Value }
            : CombinedRolesSeparator().Split(reported);
        return fragments.Any(fragment => SameDeclaredTitle(fragment, declared));
    }

    private static MandateMention? ReadMandateDate(string excerpt, string holder, string suffix, MandateClaim mandate,
        DateOnly publishedAt, out bool invalidClaim)
    {
        invalidClaim = false;
        if (suffix.Length == 0)
            return new MandateMention(excerpt, holder, null, null);

        var startsMandate = suffix.StartsWith(StartMarker, StringComparison.OrdinalIgnoreCase);
        var dateText = suffix[(startsMandate ? StartMarker.Length : ModificationMarker.Length)..];
        if (!DateOnly.TryParseExact(dateText, ["d MMMM yyyy", "dd MMMM yyyy"], CultureInfo.GetCultureInfo("fr-FR"),
                DateTimeStyles.None, out var date) || !WithinNoticePeriod(date, mandate, publishedAt))
        {
            invalidClaim = true;
            return null;
        }
        return new MandateMention(excerpt, holder, startsMandate ? date : null, startsMandate ? null : date);
    }

    private static BiographyOrganizationAttestation? VerifyRepresentation(BodaccCorroboration entry, BodaccCompany company,
        BodaccCompany other, BodaccReference primary, BodaccReference reference, string observedAt, MandateMention? witness = null)
    {
        if (primary.Id == reference.Id || primary.Siren == reference.Siren ||
            entry.RepresentationRole is not { } role || DepartureRole().IsMatch(role) ||
            BodaccNotices.ReadOffice(company.RegisteredOffice) is not { } first ||
            BodaccNotices.ReadOffice(other.RegisteredOffice) is not { } second ||
            RequiredOfficeFields.Any(field => !first.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value)) ||
            first.Count != second.Count || first.Any(field => !second.TryGetValue(field.Key, out var value) || field.Value != value))
            return null;

        var excerpt = witness?.Excerpt;
        if (excerpt is null)
        {
            var representedName = $" {primary.Name} ";
            var subject = $"représentée par {entry.FamilyName.ToUpperInvariant()}, {entry.GivenName},";
            if (other.Administration?.Split(representedName, StringSplitOptions.None) is not [var before, var after] ||
                (before != role && !before.EndsWith($", {role}", StringComparison.Ordinal)) ||
                !after.StartsWith(subject, StringComparison.Ordinal))
                return null;
            excerpt = $"{role}{representedName}{subject}";
        }
        var companyOffice = new SortedDictionary<string, string?>(first, StringComparer.Ordinal);
        var corroboratingOffice = new SortedDictionary<string, string?>(second, StringComparer.Ordinal);
        return new BiographyOrganizationAttestation(primary.Siren,
        [
            Evidence(primary, observedAt, "official-act",
                new { name = primary.Name, siren = primary.Siren, personType = LegalPerson, registeredOffice = companyOffice }, false,
                supportKind: OrganizationSupportKind.Identifier),
            Evidence(reference, observedAt, "administrative", new
            {
                name = reference.Name, siren = reference.Siren, personType = LegalPerson,
                legalForm = other.LegalForm, representation = excerpt, registeredOffice = corroboratingOffice
            }, false, witness, supportKind: OrganizationSupportKind.EpisodeOrganization)
        ]);
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool WithinPeriod(DateOnly date, string? start, string? end)
    {
        var day = IsoDate(date);
        return start is not null && string.CompareOrdinal(day[..start.Length], start) >= 0 &&
            (end is null || string.CompareOrdinal(day[..end.Length], end) <= 0);
    }

    private sealed record MandateClaim(string GivenName, string FamilyName, string OrganizationName, string Title,
        string? StartsAt, string? EndsAt, bool FromDeclaration = false, BodaccEmployerAlias? EmployerAlias = null,
        bool RequireDenominationChange = false)
    {
        public string? DeclaredSaBaseName =>
            FromDeclaration && OrganizationName.Trim() is { Length: > 3 } name &&
            name.EndsWith(" SA", StringComparison.OrdinalIgnoreCase) ? name[..^3].TrimEnd() : null;

        public bool NamesCompany(BodaccCompany company) => FromDeclaration
            ? SameDesignation(OrganizationName, company.Name) ||
                DeclaredSaBaseName is { } name && SameDesignation(name, company.Name) &&
                company.LegalForm is { } form &&
                (SameDesignation(form, "Société anonyme") ||
                 form.StartsWith("Société anonyme à ", StringComparison.OrdinalIgnoreCase))
            : NamesEmployer(OrganizationName, company, EmployerAlias);
    }

    private sealed record MandateMention(string Excerpt, string Holder, DateOnly? Start, DateOnly? Modification,
        BodaccAdministrationFact? Reading = null, string? AdditionalAnchor = null);

    private sealed record BodaccRadiation([property: JsonPropertyName("radiationPM")] string? LegalPerson);

    private static BiographyOrganizationEvidence Evidence(BodaccReference reference, string observedAt, string nature,
        object verifiedFacts, bool includesModification, MandateMention? mandate = null,
        OrganizationSupportKind supportKind = OrganizationSupportKind.Identifier | OrganizationSupportKind.EpisodeOrganization)
    {
        var id = reference.Id;
        var publishedAt = IsoDate(reference.PublishedAt);
        var facts = JsonSerializer.SerializeToUtf8Bytes(new { id, publishedAt, verifiedFacts });
        var hash = Convert.ToHexStringLower(SHA256.HashData(facts));
        var document = new SourceDocument($"bodacc:{id}:{hash}", "Direction de l’information légale et administrative",
            "BODACC, annonces commerciales", id, BodaccNotices.EvidenceUrl(id, includesModification), reference.Title, observedAt,
            publishedAt, "", "Licence ouverte Etalab 2.0", hash);
        // Keep the historical digest over its original payload. Store dates and any separate excerpt alongside it.
        var representation = mandate?.Reading is { Representative: { } representative } represented ? new
        {
            representative,
            representedOrganization = represented.Holder,
            role = represented.Role,
            start = represented.StartDate,
            modification = represented.ModificationDate,
            effective = represented.EffectiveDate
        } : null;
        var verifiedFactsJson = mandate is null ? null : JsonSerializer.Serialize(new
        {
            id,
            publishedAt,
            verifiedFacts,
            representation,
            startedOn = representation is null ? mandate.Start : null,
            transition = representation is not null ? "Représentation" : mandate.Reading?.Status == "appointment" ? "Nomination" :
                mandate.Start is not null ? "Prise de fonction" : "Fonction mentionnée",
            effectiveOn = representation is null ? mandate.Start : null,
            anchor = mandate.Reading?.Anchor,
            additionalAnchor = mandate.AdditionalAnchor,
            reading = mandate.Reading is { ReadingDocumentId: { } documentId } fact ? new
            {
                documentId,
                attemptId = fact.ReadingAttemptId,
                inputSha256 = fact.ReadingInputSha256,
                factsSha256 = fact.ReadingFactsSha256,
                reviewAttemptId = fact.ReviewAttemptId,
                reviewFactsSha256 = fact.ReviewFactsSha256
            } : null
        }, EvidenceFactsJson);
        return new BiographyOrganizationEvidence(document, reference.Locator, nature,
            $"https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:{id}", VerifiedFactsJson: verifiedFactsJson)
        {
            Support = new("bodacc", supportKind, supportKind.HasFlag(OrganizationSupportKind.Identifier) ? reference.Siren : null)
            {
                WithdrawalSources = ["hatvp-bodacc"],
                RecordWideWithdrawal = true,
                Reading = mandate?.Reading is { ReadingDocumentId: { } readingId } cited
                    ? new OrganizationSupportReading(readingId, cited.ReadingAttemptId, cited.ReadingInputSha256, cited.ReadingFactsSha256,
                        cited.ReviewAttemptId, cited.ReviewFactsSha256)
                    : null
            }
        };
    }

    [GeneratedRegex(@";\s*|\.(?:\s+|$)", RegexOptions.None, 1000)]
    private static partial Regex AdministrationSeparator();

    [GeneratedRegex(@",(?!\s*nom d['’]usage : )\s*([^,:]+?) : ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AdministrationFieldSeparator();

    [GeneratedRegex(@"\s+(?=(?:Administrat(?:eur|rice)|Commissaire aux comptes|Directeur général|Directrice générale|Gérante?|Membre|Présidente?|Vice-présidente?)(?: [^,;:]+)? : )",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex InlineAdministrationTitle();

    [GeneratedRegex(@"^\p{Lu}\p{L}*(?:[-’']\p{L}+)*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AdditionalGivenName();

    [GeneratedRegex(@"\b(?:partant(?:e)?s?|sortant(?:e)?s?|ancien(?:ne)?s?|d[ée]part|d[ée]mission\w*|cessation|r[ée]vocation|fin de)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DepartureRole();

    [GeneratedRegex(@"^nom d['’]usage\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UsageName();

    [GeneratedRegex(@"^(Président du conseil d['’]administration)\s+(Directeur général)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CombinedChairAndDirector();

    [GeneratedRegex(@",|\s+et\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CombinedRolesSeparator();

    [GeneratedRegex(@"\s+(?:(?<departure>n['’]est\s+plus|cesse\s+ses\s+fonctions\s+de)|devient)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MandateTransition();

    [GeneratedRegex(@"\s+nom d['’]usage\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UsageNameField();
}

internal sealed record BodaccCorroboration(string NoticeId, Uri NoticeUrl, string GivenName, string FamilyName, string PositionId,
    string OrganizationId, string OrganizationName, string PositionTitle, BodaccReference? Primary = null, BodaccReference? Supporting = null,
    string? MandateTitle = null, string? RepresentationRole = null, BodaccEmployerAlias? EmployerAlias = null,
    DateOnly? SupportingThrough = null, bool RequireDenominationChange = false, BodaccMandateDiscovery? Discovery = null);

internal sealed record BodaccMandateDiscovery(DateOnly From, DateOnly Through, string? Siren = null,
    Uri? SirenSource = null, string? SirenLocator = null);

internal sealed record BodaccEmployerAlias(string Designation, string RegisteredName, Uri ReferenceUrl, string Locator);

internal sealed record BodaccReference(string Id, DateOnly PublishedAt, string Siren, string Name, string Title, string Locator,
    string? LegalForm = null);

internal sealed record BodaccAdministrationFact(string Holder, string Role, string Status, DateOnly? ModificationDate,
    DateOnly? StartDate, DateOnly? EndDate, DateOnly? EffectiveDate, string Anchor)
{
    internal string? Representative { get; init; }
    internal long? ReadingDocumentId { get; init; }
    internal Guid? ReadingAttemptId { get; init; }
    internal string? ReadingInputSha256 { get; init; }
    internal string? ReadingFactsSha256 { get; init; }
    internal Guid? ReviewAttemptId { get; init; }
    internal string? ReviewFactsSha256 { get; init; }
}
