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
        BodaccCorroboration entry, BiographyNotice biography, BiographyPosition position, CancellationToken token)
    {
        if (!Matches(entry, biography, position) ||
            (biography.UpdatedAt ?? biography.PublishedAt) is not { } biographyDate ||
            (entry.Primary?.PublishedAt ?? entry.Discovery?.From) is not { } firstDate ||
            (entry.Supporting?.PublishedAt ?? entry.SupportingThrough ?? entry.Discovery?.Through) is not { } lastDate ||
            !WithinPosition(firstDate, position) || !WithinPosition(lastDate, position) ||
            string.CompareOrdinal(IsoDate(lastDate), biographyDate) > 0)
            return null;

        var observation = clock.GetUtcNow();
        var observedAt = observation.ToString("O");
        if (entry.Discovery is { } discovery && entry.MandateTitle is { } discoveredMandate)
            return await DiscoverMandatePairAsync(client, entry, position, discovery, discoveredMandate, observation, token);

        if (entry.Primary is not { } primaryReference)
            return null;

        if (entry.Supporting is not { } reference)
            return await DiscoverMandateProofAsync(client, entry, position, primaryReference, lastDate, observation, token);

        var notices = await BodaccNotices.ReadAsync(client, primaryReference.Id, reference.Id, token);
        if (notices is null)
            return null;

        var primary = notices.Single(notice => notice.Id == primaryReference.Id);
        var supporting = notices.Single(notice => notice.Id == reference.Id);
        var company = ReadCompany(primary, primaryReference);
        var corroboratingCompany = ReadCompany(supporting, reference);
        if (company is null || corroboratingCompany is null)
            return null;

        if (entry.MandateTitle is { } mandate)
        {
            var attestation = VerifyMandate(entry, position, supporting, company, corroboratingCompany,
                primaryReference, reference, mandate, observedAt);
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
        BodaccCorroboration entry, BiographyPosition position, BodaccReference primaryReference, DateOnly lastDate,
        DateTimeOffset observation, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.bodacc.discover");
        var notices = await BodaccNotices.DiscoverBySirenAsync(client, primaryReference.Siren, primaryReference.PublishedAt,
            lastDate, token);
        activity?.SetTag("bodacc.notices", notices.Length);
        var primary = notices.SingleOrDefault(notice => notice.Id == primaryReference.Id);
        if (primary is null || ReadCompany(primary, primaryReference) is not { } company || entry.MandateTitle is not { } mandate)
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

            if (DepartingMandate(other.Administration, mandate, entry.FamilyName, entry.GivenName))
                return null;

            var candidate = VerifyMandate(entry, position, notice, company, other, primaryReference, reference, mandate,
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

    private static async Task<BiographyOrganizationAttestation?> DiscoverMandatePairAsync(HttpClient client,
        BodaccCorroboration entry, BiographyPosition position, BodaccMandateDiscovery discovery, string mandate,
        DateTimeOffset observation, CancellationToken token)
    {
        var siren = discovery.Siren ?? await FindMandateSirenAsync(client, entry, position, discovery, mandate, token);
        if (siren is null)
            return null;

        var notices = await BodaccNotices.DiscoverBySirenAsync(client, siren, discovery.From, discovery.Through, token);
        var candidates = new List<(BodaccNotice Notice, BodaccCompany Company, DateOnly PublishedAt)>();
        foreach (var notice in notices)
        {
            if (notice.PublishedAt is not { } date || date < discovery.From || date > discovery.Through ||
                BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company is not { } company)
                return null;

            if (DepartingMandate(company.Administration, mandate, entry.FamilyName, entry.GivenName))
                return null;

            var role = ReadMandate(company.Administration, mandate, entry.FamilyName, entry.GivenName, date, position, out var invalidClaim);
            if (invalidClaim)
                return null;

            if (role is not null)
                candidates.Add((notice, company, date));
        }

        if (candidates.OrderBy(candidate => candidate.PublishedAt).ToArray() is not [var first, var second] ||
            first.PublishedAt == second.PublishedAt ||
            DiscoveredReference(first.Notice, first.Company, siren) is not { } primary ||
            DiscoveredReference(second.Notice, second.Company, siren, first.Company.Name) is not { } supporting)
            return null;

        var resolved = VerifyMandate(entry, position, second.Notice, first.Company, second.Company, primary, supporting, mandate,
            observation.ToString("O"));
        return resolved is not null && await BodaccNotices.NoCorrectionAsync(client, [primary.Id, supporting.Id],
            primary.PublishedAt, DateOnly.FromDateTime(observation.UtcDateTime), token) ? resolved : null;
    }

    // The name search only selects a SIREN. The full history for the requested period is checked by SIREN.
    private static async Task<string?> FindMandateSirenAsync(HttpClient client, BodaccCorroboration entry,
        BiographyPosition position, BodaccMandateDiscovery discovery, string mandate, CancellationToken token)
    {
        var designation = entry.EmployerAlias?.RegisteredName ?? position.OrganizationName;
        var notices = await BodaccNotices.DiscoverByNameAsync(client, designation, discovery.From, discovery.Through, token);
        string? found = null;
        foreach (var notice in notices)
        {
            if (notice.PublishedAt is not { } date || date < discovery.From || date > discovery.Through ||
                BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company is not { } company)
                return null;

            if (!SameDesignation(designation, company.Name))
                continue;

            var role = ReadMandate(company.Administration, mandate, entry.FamilyName, entry.GivenName, date, position, out var invalidClaim);
            if (invalidClaim)
                return null;
            if (role is null)
                continue;

            var siren = company.Registration?.Identifier?.Replace(" ", "");
            if (siren is null || DiscoveredReference(notice, company, siren) is null || (found is not null && found != siren))
                return null;
            found = siren;
        }

        return found;
    }

    private static BodaccReference? DiscoveredReference(BodaccNotice notice, BodaccCompany company, string siren,
        string? precedingName = null)
    {
        if (notice is not { Id: { } id, PublishedAt: { } date } || company.Name is not { } name)
            return null;

        var reference = new BodaccReference(id, date, siren, name, $"Avis BODACC concernant {name}",
            "registre et listepersonnes $.personne.numeroImmatriculation.numeroIdentification, $.personne.denomination, "
            + "$.personne.formeJuridique, $.personne.administration"
            + (precedingName is not null && precedingName != name ? " ; modificationsgenerales $.descriptif" : ""));
        return ValidReference(reference) && MatchesRegistration(notice, reference, company) ? reference : null;
    }

    private static BodaccCompany? ReadCompany(BodaccNotice notice, BodaccReference reference)
    {
        var company = BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company;
        return company is not null && MatchesRegistration(notice, reference, company) ? company : null;
    }

    private static bool MatchesRegistration(BodaccNotice notice, BodaccReference reference, BodaccCompany company) =>
        notice is { Type: "annonce", Family: "creation" or "modification", Registry.Length: > 0 } &&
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

    private static BiographyOrganizationAttestation? VerifyMandate(BodaccCorroboration entry, BiographyPosition position,
        BodaccNotice supporting, BodaccCompany company, BodaccCompany other, BodaccReference primary, BodaccReference reference, string mandate,
        string observedAt)
    {
        var role = ReadMandate(company.Administration, mandate, entry.FamilyName, entry.GivenName, primary.PublishedAt, position, out _);
        var corroboration = ReadMandate(other.Administration, mandate, entry.FamilyName, entry.GivenName, reference.PublishedAt, position, out _);
        if (role is not { } firstRole || corroboration is not { } secondRole ||
            firstRole.Start is { } firstStart && secondRole.Start is { } secondStart && firstStart != secondStart ||
            firstRole.Modification > secondRole.Modification ||
            DepartingMandate(company.Administration, mandate, entry.FamilyName, entry.GivenName) ||
            DepartingMandate(other.Administration, mandate, entry.FamilyName, entry.GivenName))
            return null;

        var start = firstRole.Start ?? secondRole.Start;
        if (start > primary.PublishedAt || firstRole.Modification < start || secondRole.Modification < start ||
            string.IsNullOrWhiteSpace(company.LegalForm) || string.IsNullOrWhiteSpace(other.LegalForm))
            return null;

        if (!NamesEmployer(position.OrganizationName, company, entry.EmployerAlias) &&
            !NamesEmployer(position.OrganizationName, other, entry.EmployerAlias))
            return null;

        var renamed = company.Name != other.Name;
        var transformed = !SameDesignation(company.LegalForm, other.LegalForm);
        var modification = (renamed || transformed) && supporting.Family == "modification"
            ? BodaccNotices.ReadEmbedded<BodaccModification>(supporting.Modifications) : null;
        if (entry.RequireDenominationChange && !renamed || renamed && modification?.Changes("la dénomination") != true)
            return null;

        var facts = MandateFacts(reference, other, secondRole.Excerpt);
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
                name = reference.Name, siren = reference.Siren, personType = LegalPerson,
                previousLegalForm = company.LegalForm, legalForm = other.LegalForm, role = secondRole.Excerpt,
                modification = "Transformation de la forme juridique", noticeEffectiveAt = modification.EffectiveAt
            };
        }
        else if (renamed)
        {
            facts = new
            {
                name = reference.Name, siren = reference.Siren, personType = LegalPerson,
                legalForm = other.LegalForm, role = secondRole.Excerpt, modification = NameChange
            };
        }

        return new BiographyOrganizationAttestation(primary.Siren,
        [
            Evidence(primary, observedAt, "official-act", MandateFacts(primary, company, firstRole.Excerpt), true),
            Evidence(reference, observedAt, "administrative", facts, true)
        ]);
    }

    private static object MandateFacts(BodaccReference reference, BodaccCompany company, string role) =>
        new { name = reference.Name, siren = reference.Siren, personType = LegalPerson, legalForm = company.LegalForm, role };

    private static bool DepartingMandate(string? administration, string title, string familyName, string givenName) =>
        AdministrationEntries(administration).Any(entry =>
            entry.Split(" : ", 2, StringSplitOptions.None) is [var description, var holder] &&
            DepartureRole().IsMatch(description) &&
            DepartureRole().Replace(description, "").Split(',').Any(role =>
                title.Split(',').Any(evidencedRole => MatchesDepartingTitle(role, evidencedRole))) &&
            NamesDepartureHolder(holder, familyName, givenName));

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

    private static IEnumerable<string> AdministrationEntries(string? administration)
    {
        foreach (var block in AdministrationSeparator().Split(administration ?? ""))
        {
            var firstHolder = block.IndexOf(" : ", StringComparison.Ordinal);
            if (firstHolder < 0)
                continue;

            var start = 0;
            foreach (Match separator in AdministrationFieldSeparator().Matches(block, firstHolder + 3))
            {
                yield return block[start..separator.Index].Trim();
                start = separator.Groups[1].Index;
            }
            yield return block[start..].Trim();
        }
    }

    private static (string Excerpt, DateOnly? Start, DateOnly? Modification)? ReadMandate(string? administration,
        string title, string familyName, string givenName, DateOnly publishedAt, BiographyPosition position, out bool invalidClaim)
    {
        invalidClaim = false;
        if (DepartureRole().IsMatch(title))
            return null;

        const string startMarker = " en fonction le ";
        const string modificationMarker = " modification le ";
        string[] labels = [$"{title} : {familyName} {givenName}", $"{title} : {familyName}, {givenName}"];
        var matching = AdministrationEntries(administration).Select(entry => (Entry: entry, Label: labels.FirstOrDefault(label =>
            entry.Equals(label, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(label + modificationMarker, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(label + startMarker, StringComparison.OrdinalIgnoreCase))))
            .Where(match => match.Label is not null).ToArray();
        if (matching is not [(var excerpt, { } label)])
        {
            invalidClaim = matching.Length > 0;
            return null;
        }
        var suffix = excerpt[label.Length..];
        if (suffix.Length == 0)
            return (excerpt, null, null);

        var startsMandate = suffix.StartsWith(startMarker, StringComparison.OrdinalIgnoreCase);
        var dateText = suffix[(startsMandate ? startMarker.Length : modificationMarker.Length)..];
        if (!DateOnly.TryParseExact(dateText, ["d MMMM yyyy", "dd MMMM yyyy"], CultureInfo.GetCultureInfo("fr-FR"),
                DateTimeStyles.None, out var date) || date > publishedAt || !WithinPosition(date, position))
        {
            invalidClaim = true;
            return null;
        }
        return startsMandate ? (excerpt, date, null) : (excerpt, null, date);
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

    [GeneratedRegex(@",(?!\s*nom d['’]usage : )\s*([^,:]+?) : ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AdministrationFieldSeparator();

    [GeneratedRegex(@"\b(?:partant(?:e)?s?|sortant(?:e)?s?|ancien(?:ne)?s?|d[ée]part|d[ée]mission\w*|cessation|r[ée]vocation|fin de)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DepartureRole();

    [GeneratedRegex(@"^nom d['’]usage\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UsageName();

    [GeneratedRegex(@"^(Président du conseil d['’]administration)\s+(Directeur général)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CombinedChairAndDirector();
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
