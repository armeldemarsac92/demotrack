using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Ingestion;

internal static partial class BiographyBodaccEvidence
{
    private const string LegalPerson = "pm";
    private const string ModificationDescription = " ; modificationsgenerales $.descriptif";

    public static async Task<BodaccMandateInput?> CollectMandateAsync(HttpClient client, TimeProvider clock,
        string givenName, string familyName, string organizationName, string mandateTitle, DateOnly from, DateOnly through,
        string declaredStart, string declaredEnd, CancellationToken token)
    {
        var observation = clock.GetUtcNow();
        if (from == default || from >= through || through > DateOnly.FromDateTime(observation.UtcDateTime) ||
            string.IsNullOrWhiteSpace(givenName) || string.IsNullOrWhiteSpace(familyName) ||
            string.IsNullOrWhiteSpace(organizationName) || string.IsNullOrWhiteSpace(mandateTitle) ||
            declaredStart.Length is not (4 or 7 or 10) || declaredEnd.Length is not (4 or 7 or 10) ||
            !WithinPeriod(from, declaredStart, declaredEnd) || !WithinPeriod(through, declaredStart, declaredEnd))
            return null;

        var mandate = new MandateClaim(givenName, familyName, organizationName, mandateTitle,
            declaredStart, declaredEnd);
        var siren = await FindMandateSirenAsync(client, mandate, from, through, token);
        if (siren is null)
            return null;

        var notices = await BodaccNotices.DiscoverBySirenAsync(client, siren, from, through, token);
        var sources = new List<BodaccMandateNotice>();
        var excerpts = new List<BodaccAdministrationExcerpt>();
        var canTransfer = true;
        foreach (var notice in notices)
        {
            var company = ReadHistoryCompany(notice, from, through);
            if (DiscoveredReference(notice, company, siren) is not { } reference)
                throw new BodaccHistoryIncompleteException();
            if (company.Administration is not { } administration || string.IsNullOrWhiteSpace(administration))
                continue;
            var excerpt = MandateExcerpt(administration, mandate);
            if (!BodaccAdministrationReading.IsProfessionalFragment(excerpt))
            {
                canTransfer = false;
                continue;
            }

            excerpts.Add(new BodaccAdministrationExcerpt(reference.Id, reference.PublishedAt, PublicNoticeUrl(reference.Id),
                true, excerpt));
            sources.Add(new BodaccMandateNotice(notice, company, reference));
        }

        return new BodaccMandateInput(mandate, sources, canTransfer ? excerpts : null);
    }

    private static string MandateExcerpt(string administration, MandateClaim mandate)
    {
        var clauses = administration.Split(';');
        if (clauses.Any(clause => !clause.Contains(" : ", StringComparison.Ordinal)))
            return administration;

        var compare = CultureInfo.GetCultureInfo("fr-FR").CompareInfo;
        var matching = clauses.Select((clause, index) => (clause, index))
            .Where(item => IncludesDeclaredRole(item.clause[..item.clause.IndexOf(" : ", StringComparison.Ordinal)], mandate.Title) ||
                compare.IndexOf(item.clause, mandate.FamilyName, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0)
            .Select(item => item.index).ToArray();
        return matching.Length == 0 ? administration : string.Join(';', clauses[matching[0]..(matching[^1] + 1)]).Trim();
    }

    public static async Task<BodaccMandateAssessment> ConfirmMandateAsync(HttpClient client, TimeProvider clock,
        BodaccMandateInput input, IReadOnlyDictionary<string, BodaccAdministrationFact[]> readings, CancellationToken token,
        Action<string> reportCorrection)
    {
        var (mandate, notices, excerpts) = input;
        if (excerpts is null || excerpts.Count != readings.Count ||
            excerpts.Any(excerpt => !readings.ContainsKey(excerpt.Id)))
            return default;

        if (readings.Values.SelectMany(facts => facts).Any(fact =>
            fact.Status == "departure" && fact.Roles.Any(role => IncludesDeclaredRole(role, mandate.Title)) &&
            ReadDeclaredHolder(fact.Holder, mandate) is not null && EvidenceNamesHolderAndRole(fact) &&
            (fact.EndDate is not { } end || WithinPeriod(end, mandate.StartsAt, mandate.EndsAt))))
            return new BodaccMandateAssessment(null, ExplicitDeparture: true);

        var candidates = new List<(BodaccMandateNotice Source, MandateMention Role)>();
        foreach (var notice in notices)
        {
            if (!readings.TryGetValue(notice.Id, out var facts))
                continue;
            var role = ConfirmDeclaredMandate(facts, mandate, notice.Reference.PublishedAt, out var invalidClaim);
            if (invalidClaim)
                return default;
            if (role is not null)
                candidates.Add((notice, role));
        }

        candidates.Sort((left, right) => left.Source.Reference.PublishedAt.CompareTo(right.Source.Reference.PublishedAt));
        if (candidates.Count < 2)
            return default;

        var (first, firstRole) = candidates[^2];
        var (second, secondRole) = candidates[^1];
        if (candidates.Any(candidate => !SameHolderName(candidate.Role.Holder, secondRole.Holder)) ||
            candidates.Select(candidate => candidate.Source.Reference.PublishedAt).Distinct().Count() != candidates.Count ||
            candidates.Count > 2 && !ConsistentRepeatedMandates(
                candidates.Select(candidate => (candidate.Source.Company, candidate.Role)), candidates[0].Source.Reference.PublishedAt))
            return default;

        var observation = clock.GetUtcNow();
        BodaccMandateAssessment resolved;
        try
        {
            resolved = VerifyMandate(mandate, first, second, firstRole, secondRole, observation.ToString("O"));
        }
        catch (JsonException)
        {
            throw new BodaccHistoryIncompleteException();
        }
        if (resolved.Attestation is null || !await BodaccNotices.NoCorrectionAsync(client, [first.Id, second.Id],
            first.Reference.PublishedAt, DateOnly.FromDateTime(observation.UtcDateTime), token, reportCorrection: reportCorrection))
            return default;
        return resolved;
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
        DateOnly through, CancellationToken token)
    {
        var designation = mandate.OrganizationName;
        var designations = mandate.DeclaredSaBaseName is { } baseName ? new[] { designation, baseName } : [designation];
        string? legalSiren = null;
        foreach (var name in designations)
        {
            var notices = await BodaccNotices.DiscoverByNameAsync(client, name, from, through, token);
            foreach (var notice in notices)
            {
                var company = ReadHistoryCompany(notice, from, through);

                if (!SameDesignation(name, company.Name) || !mandate.NamesCompany(company))
                    continue;

                var siren = company.Registration?.Identifier?.Replace(" ", "");
                if (siren is null || DiscoveredReference(notice, company, siren) is null)
                    throw new BodaccHistoryIncompleteException();
                if (legalSiren is not null && legalSiren != siren)
                    return null;
                legalSiren = siren;
            }
        }

        return legalSiren;
    }

    private static BodaccCompany ReadHistoryCompany(BodaccNotice notice, DateOnly from, DateOnly through)
    {
        if (notice.PublishedAt is not { } date || date < from || date > through)
            throw new BodaccHistoryIncompleteException();
        return BodaccNotices.ReadRequiredEmbedded<BodaccPeople>(notice.People).Company ?? throw new BodaccHistoryIncompleteException();
    }

    private static BodaccReference? DiscoveredReference(BodaccNotice notice, BodaccCompany company, string siren)
    {
        if (notice is not
            {
                Id: { Length: >= 2 and <= 32 } id, PublishedAt: { } date,
                Type: "annonce", Family: "creation" or "modification", Registry: { Length: > 0 } registry
            } ||
            id[0] is not ('A' or 'B') || !id.Skip(1).All(char.IsAsciiDigit) || date == default ||
            !EntrepriseConnector.IsSiren(siren) || !registry.All(number => SameSiren(number, siren)) ||
            company.Type != LegalPerson || company.Name is not { } name || string.IsNullOrWhiteSpace(name) ||
            !SameSiren(company.Registration?.Identifier, siren))
            return null;

        return new BodaccReference(id, date, siren, name, $"Avis BODACC concernant {name}",
            "registre et listepersonnes $.personne.numeroImmatriculation.numeroIdentification, $.personne.denomination, "
            + "$.personne.formeJuridique, $.personne.administration");
    }

    private static bool SameSiren(string? value, string siren) => value?.Replace(" ", "") == siren;

    private static bool SameDesignation(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        CultureInfo.GetCultureInfo("fr-FR").CompareInfo.Compare(left.Trim(), right.Trim(),
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    private static BodaccMandateAssessment VerifyMandate(MandateClaim mandate, BodaccMandateNotice first,
        BodaccMandateNotice second, MandateMention firstRole, MandateMention secondRole, string observedAt)
    {
        var (_, company, primary) = first;
        var (supporting, other, reference) = second;
        if (firstRole.Start is { } firstStart && secondRole.Start is { } secondStart && firstStart != secondStart ||
            firstRole.Modification > secondRole.Modification)
            return default;

        var start = firstRole.Start ?? secondRole.Start;
        if (start > primary.PublishedAt || firstRole.Modification < start || secondRole.Modification < start ||
            string.IsNullOrWhiteSpace(company.LegalForm) || string.IsNullOrWhiteSpace(other.LegalForm))
            return default;

        if (!mandate.NamesCompany(company) && !mandate.NamesCompany(other))
            return default;

        var renamed = company.Name != other.Name;
        var transformed = !SameDesignation(company.LegalForm, other.LegalForm);
        var modification = (renamed || transformed) && supporting.Family == "modification"
            ? BodaccNotices.ReadEmbedded<BodaccModification>(supporting.Modifications) : null;
        if (renamed && modification?.Changes("la dénomination") != true)
            return default;

        if (transformed && (modification?.TransformsTo(other.LegalForm) != true ||
            modification.EffectiveAt <= primary.PublishedAt || modification.EffectiveAt > reference.PublishedAt))
            return default;

        if (renamed || transformed)
            reference = reference with
            {
                Locator = reference.Locator + ModificationDescription +
                    (transformed && modification?.EffectiveAt is not null ? " ; modificationsgenerales $.dateEffet" : "")
            };

        var firstFacts = CanonicalMandateFacts(primary, company, mandate, firstRole);
        var facts = CanonicalMandateFacts(reference, other, mandate, secondRole,
            previousName: renamed ? company.Name : null,
            previousLegalForm: transformed ? company.LegalForm : null,
            noticeEffectiveAt: transformed ? modification?.EffectiveAt : null);

        var attestation = new BiographyOrganizationAttestation(primary.Siren,
        [
            Evidence(primary, observedAt, "official-act", firstFacts),
            Evidence(reference, observedAt, "administrative", facts)
        ]);
        (string First, string Second)? legacyNoticeDigests = !renamed && !transformed
            ? (LegacyNoticeSha256(primary, company, firstRole.Anchor), LegacyNoticeSha256(reference, other, secondRole.Anchor))
            : null;
        return new BodaccMandateAssessment(attestation, ExplicitDeparture: false, legacyNoticeDigests);
    }

    // Reproduce the historical simple notice digest from the validated literal without re-reading the old excerpt format.
    private static string LegacyNoticeSha256(BodaccReference reference, BodaccCompany company, string anchor) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = reference.Id,
            publishedAt = IsoDate(reference.PublishedAt),
            verifiedFacts = new
            {
                name = reference.Name,
                siren = reference.Siren,
                personType = LegalPerson,
                legalForm = company.LegalForm,
                role = anchor
            }
        })));

    private static object CanonicalMandateFacts(BodaccReference reference, BodaccCompany company, MandateClaim mandate,
        MandateMention role, string? previousName = null, string? previousLegalForm = null, DateOnly? noticeEffectiveAt = null) =>
        new
        {
            name = reference.Name,
            siren = reference.Siren,
            personType = LegalPerson,
            legalForm = company.LegalForm,
            role = mandate.Title,
            givenName = mandate.GivenName,
            familyName = mandate.FamilyName,
            startedOn = role.Start,
            modifiedOn = role.Modification,
            previousName,
            previousLegalForm,
            noticeEffectiveAt
        };

    private static bool SameHolderName(string left, string right) =>
        string.Equals(left.Trim().Normalize(), right.Trim().Normalize(), StringComparison.OrdinalIgnoreCase);

    private static MandateMention? ConfirmDeclaredMandate(IEnumerable<BodaccAdministrationFact> facts,
        MandateClaim mandate, DateOnly publishedAt, out bool invalidClaim)
    {
        invalidClaim = false;
        MandateMention? mention = null;
        foreach (var fact in facts)
        {
            if (!fact.Roles.Any(role => IncludesDeclaredRole(role, mandate.Title)))
                continue;

            var holder = ReadDeclaredHolder(fact.Holder, mandate);
            if (fact.Status == "departure")
                continue;
            if (holder is null || fact.EndDate is not null || !EvidenceNamesHolderAndRole(fact))
            {
                invalidClaim = true;
                return null;
            }
            if (!fact.Roles.Any(role => SameDeclaredTitle(role, mandate.Title)))
                continue;

            if (mention is not null ||
                !WithinNoticePeriod(fact.StartDate, mandate, publishedAt) ||
                !WithinNoticePeriod(fact.ModificationDate, mandate, publishedAt) ||
                !WithinNoticePeriod(fact.EffectiveDate, mandate, publishedAt))
            {
                invalidClaim = true;
                return null;
            }

            mention = new MandateMention(holder, fact.StartDate, fact.ModificationDate, fact.Anchor);
        }
        return mention;
    }

    private static bool EvidenceNamesHolderAndRole(BodaccAdministrationFact fact) =>
        fact.Anchor.Contains(fact.Holder, StringComparison.OrdinalIgnoreCase) &&
        fact.Roles.All(role => fact.Anchor.Contains(role, StringComparison.OrdinalIgnoreCase));

    private static string? ReadDeclaredHolder(string text, MandateClaim mandate)
    {
        var exact = ReadExactHolder(text, mandate);
        if (exact is not null)
            return exact;

        if (text.Split(',', StringSplitOptions.TrimEntries) is [var family, var usage, var given] &&
            UsageName().Match(usage) is { Success: true } match && SameHolderName(given, mandate.GivenName) &&
            (SameHolderName(family, mandate.FamilyName) || SameHolderName(match.Groups[1].Value, mandate.FamilyName)))
            return SameHolderName(family, mandate.FamilyName) ? $"{mandate.FamilyName}, {mandate.GivenName}" : text.Trim().Normalize();

        var names = UsageNameField().Split(text);
        if (names is [var birthName, var usageName])
        {
            exact = ReadExactHolder(birthName.TrimEnd().TrimEnd(','), mandate);
            if (exact is not null)
                return exact;

            // A usage surname identifies the holder only with the full declared given-name segment.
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

    private static bool WithinNoticePeriod(DateOnly? date, MandateClaim mandate, DateOnly publishedAt) =>
        date is null || date.Value <= publishedAt && WithinPeriod(date.Value, mandate.StartsAt, mandate.EndsAt);

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool WithinPeriod(DateOnly date, string start, string end)
    {
        var day = IsoDate(date);
        return string.CompareOrdinal(day[..start.Length], start) >= 0 &&
            string.CompareOrdinal(day[..end.Length], end) <= 0;
    }

    internal sealed record MandateClaim(string GivenName, string FamilyName, string OrganizationName, string Title,
        string StartsAt, string EndsAt)
    {
        public string? DeclaredSaBaseName =>
            OrganizationName.Trim() is { Length: > 3 } name &&
            name.EndsWith(" SA", StringComparison.OrdinalIgnoreCase) ? name[..^3].TrimEnd() : null;

        public bool NamesCompany(BodaccCompany company) =>
            SameDesignation(OrganizationName, company.Name) ||
            DeclaredSaBaseName is { } name && SameDesignation(name, company.Name) &&
            company.LegalForm is { } form &&
            (SameDesignation(form, "Société anonyme") ||
             form.StartsWith("Société anonyme à ", StringComparison.OrdinalIgnoreCase));
    }

    private sealed record MandateMention(string Holder, DateOnly? Start, DateOnly? Modification, string Anchor);

    private static string PublicNoticeUrl(string id) =>
        $"https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:{id}";

    private static BiographyOrganizationEvidence Evidence(BodaccReference reference, string observedAt, string nature,
        object verifiedFacts)
    {
        var id = reference.Id;
        var publishedAt = IsoDate(reference.PublishedAt);
        var facts = JsonSerializer.SerializeToUtf8Bytes(new { id, publishedAt, verifiedFacts });
        var hash = Convert.ToHexStringLower(SHA256.HashData(facts));
        var document = new SourceDocument($"bodacc:{id}:{hash}", "Direction de l’information légale et administrative",
            "BODACC, annonces commerciales", id, BodaccNotices.EvidenceUrl(id, includesModification: true), reference.Title, observedAt,
            publishedAt, "", "Licence ouverte Etalab 2.0", hash);
        return new BiographyOrganizationEvidence(document, reference.Locator, nature, PublicNoticeUrl(id),
            VerifiedFactsJson: Encoding.UTF8.GetString(facts));
    }

    [GeneratedRegex(@"^\p{Lu}\p{L}*(?:[-’']\p{L}+)*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AdditionalGivenName();

    [GeneratedRegex(@"^nom d['’]usage\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UsageName();

    [GeneratedRegex(@"^(Président du conseil d['’]administration)\s+(Directeur général)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CombinedChairAndDirector();

    [GeneratedRegex(@",|\s+et\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CombinedRolesSeparator();

    [GeneratedRegex(@"\s+nom d['’]usage\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UsageNameField();
}

internal sealed record BodaccReference(string Id, DateOnly PublishedAt, string Siren, string Name, string Title, string Locator);

internal sealed record BodaccMandateInput(BiographyBodaccEvidence.MandateClaim Mandate,
    IReadOnlyList<BodaccMandateNotice> Notices, IReadOnlyList<BodaccAdministrationExcerpt>? Excerpts);

internal sealed record BodaccMandateNotice(BodaccNotice Notice, BodaccCompany Company, BodaccReference Reference)
{
    public string Id => Reference.Id;
}

internal readonly record struct BodaccMandateAssessment(BiographyOrganizationAttestation? Attestation, bool ExplicitDeparture,
    (string First, string Second)? LegacyNoticeDigests = null);
